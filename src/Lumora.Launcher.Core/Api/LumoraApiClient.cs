using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lumora.Contracts;
using Lumora.Launcher.Core.Services;

namespace Lumora.Launcher.Core.Api;

/// <summary>
/// HTTP client for Lumora Auth: Yggdrasil login (<c>/api/yggdrasil</c>) and the launcher API (<c>/api/launcher</c>).
/// </summary>
public sealed class LumoraApiClient : ILumoraApi, IDisposable
{
    private static readonly TimeSpan[] TransportRetryDelays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(750)];
    private const int MaxLauncherJsonBytes = 16 * 1024 * 1024;
    private const int MaxIdentityJsonBytes = 1024 * 1024;
    private const int MaxIdentityMetadataBytes = 2 * 1024 * 1024;
    private const int MaxSkinBytes = 1024 * 1024;
    private readonly HttpClient _http;
    private readonly Func<string> _serverUrl;
    private readonly bool _ownsClient;

    /// <param name="serverUrl">Read on every call so changing it in settings applies immediately.</param>
    public LumoraApiClient(Func<string> serverUrl, HttpClient? http = null)
    {
        _serverUrl = serverUrl;
        _ownsClient = http is null;
        _http = http ?? CreateHttpClient(null);
    }

    public static HttpClient CreateHttpClient(string? proxyUrl)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            handler.Proxy = new WebProxy(proxyUrl);
            handler.UseProxy = true;
        }
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"LumoraLauncher/{typeof(LumoraApiClient).Assembly.GetName().Version?.ToString(3) ?? "0"}");
        return http;
    }

    public string ServerUrl => Lumora.Shared.CredentialEndpoint.Parse(_serverUrl()).AbsoluteUri.TrimEnd('/');

    public string YggdrasilUrl => ServerUrl + "/api/yggdrasil";

    // ------------------------------------------------------------------ auth

    public async Task<AccountSession> LoginAsync(string login, string password, CancellationToken ct = default)
    {
        using var response = await PostYggdrasilAsync("/authserver/authenticate", new
        {
            username = login,
            password,
            requestUser = false,
            agent = new { name = "Minecraft", version = 1 },
        }, ct);
        var auth = await ReadBoundedJsonAsync<AuthResponse>(response.Content, MaxIdentityJsonBytes, ct) ?? throw Unexpected();
        return await ToSessionAsync(auth.AccessToken, auth.ClientToken, auth.SelectedProfile, ct);
    }

    public async Task<AccountSession> RefreshAsync(AccountSession session, CancellationToken ct = default)
    {
        HttpResponseMessage response;
        try
        {
            response = await PostYggdrasilAsync("/authserver/refresh", new
            {
                accessToken = session.AccessToken,
                clientToken = session.ClientToken,
                requestUser = false,
            }, ct);
        }
        catch (AuthenticationFailedException e)
        {
            throw new SessionExpiredException(e.Message);
        }
        using (response)
        {
            var auth = await ReadBoundedJsonAsync<AuthResponse>(response.Content, MaxIdentityJsonBytes, ct) ?? throw Unexpected();
            return await ToSessionAsync(auth.AccessToken, auth.ClientToken, auth.SelectedProfile, ct);
        }
    }

    public async Task LogoutAsync(AccountSession session, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, YggdrasilUrl + "/authserver/invalidate")
        {
            Content = JsonContent.Create(new { accessToken = session.AccessToken, clientToken = session.ClientToken }, options: Json),
        };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private async Task<AccountSession> ToSessionAsync(string accessToken, string clientToken, ProfileRef? profile, CancellationToken ct)
    {
        if (profile is null)
            throw new AuthenticationFailedException("У аккаунта нет игрового профиля. Придумайте ник на сайте, в разделе «Мой аккаунт».");
        var id = Guid.ParseExact(profile.Id, "N");
        var (skinUrl, slim) = await GetTexturesAsync(id, ct);
        return new AccountSession(accessToken, clientToken, id, profile.Name, skinUrl, slim);
    }

    // ------------------------------------------------------------------ skins

    public async Task<byte[]?> GetSkinAsync(AccountSession session, CancellationToken ct = default)
    {
        var (url, _) = await GetTexturesAsync(session.ProfileId, ct);
        if (url is null)
            return null;
        if (!IsServerOrigin(url))
            throw new InvalidDataException("Сервер профиля вернул недопустимый адрес текстуры.");
        using var response = await SendGetWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
        response.EnsureSuccessStatusCode();
        if (!IsServerOrigin(response.RequestMessage?.RequestUri?.ToString() ?? url))
            throw new InvalidDataException("Загрузка текстуры перенаправлена на другой сервер.");
        return await ReadBoundedBytesAsync(response.Content, MaxSkinBytes, ct);
    }

    public async Task<AccountSession> UploadSkinAsync(AccountSession session, byte[] png, bool slim, CancellationToken ct = default)
    {
        var file = new ByteArrayContent(png);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using var form = new MultipartFormDataContent
        {
            { new StringContent(slim ? "slim" : ""), "model" },
            { file, "file", "skin.png" },
        };
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{YggdrasilUrl}/api/user/profile/{session.ProfileId:N}/skin") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureYggdrasilSuccessAsync(response, ct);
        var (url, isSlim) = await GetTexturesAsync(session.ProfileId, ct);
        return session with { SkinUrl = url, SlimModel = isSlim };
    }

    private async Task<(string? Url, bool Slim)> GetTexturesAsync(Guid profileId, CancellationToken ct)
    {
        using var response = await SendGetWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"{YggdrasilUrl}/sessionserver/session/minecraft/profile/{profileId:N}"), ct);
        if (response.StatusCode != HttpStatusCode.OK)
            return (null, false);
        var profile = await ReadBoundedJsonAsync<GameProfile>(response.Content, MaxIdentityMetadataBytes, ct);
        var textures = profile?.Properties.FirstOrDefault(p => p.Name == "textures")?.Value;
        if (textures is null)
            return (null, false);

        using var doc = JsonDocument.Parse(Convert.FromBase64String(textures));
        if (!doc.RootElement.TryGetProperty("textures", out var t) || !t.TryGetProperty("SKIN", out var skin))
            return (null, false);
        var slim = skin.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("model", out var model) && model.GetString() == "slim";
        return (skin.GetProperty("url").GetString(), slim);
    }

    // ------------------------------------------------------------------ launcher API

    public async Task<IReadOnlyList<LauncherServerDto>> GetServersAsync(AccountSession session, CancellationToken ct = default) =>
        await GetLauncherAsync<List<LauncherServerDto>>(session, "/servers", ct);

    public async Task<BuildManifestDto> GetManifestAsync(AccountSession session, Guid buildId, CancellationToken ct = default) =>
        await GetLauncherAsync<BuildManifestDto>(session, $"/builds/{buildId}/manifest", ct);

    public async Task<AuthlibInjectorDto> GetAuthlibInjectorAsync(CancellationToken ct = default)
    {
        using var response = await SendGetWithRetryAsync(
            () => new HttpRequestMessage(HttpMethod.Get, ServerUrl + "/api/launcher/authlib-injector"), ct);
        response.EnsureSuccessStatusCode();
        return await ReadBoundedJsonAsync<AuthlibInjectorDto>(response.Content, MaxIdentityJsonBytes, ct) ?? throw Unexpected();
    }

    /// <summary>Raw Yggdrasil metadata JSON (passed to authlib-injector as prefetched data).</summary>
    public async Task<string> GetYggdrasilMetadataAsync(CancellationToken ct = default)
    {
        using var response = await SendGetWithRetryAsync(() => new HttpRequestMessage(HttpMethod.Get, YggdrasilUrl + "/"), ct);
        response.EnsureSuccessStatusCode();
        return Encoding.UTF8.GetString(await ReadBoundedBytesAsync(response.Content, MaxIdentityMetadataBytes, ct));
    }

    /// <summary>Downloads a file to <paramref name="target"/>; launcher files need the access token.</summary>
    public async Task DownloadAsync(string url, string target, AccountSession? session, IProgress<long>? bytes, CancellationToken ct = default,
        IProgress<long>? resumedBytes = null, long? maxBytes = null)
    {
        if (maxBytes is < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(target))!);
        var tmp = target + ".part";
        var sourceFile = tmp + ".source";
        EnsureNoReparseAncestors(Path.GetDirectoryName(Path.GetFullPath(target))!);
        var sourceFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        // Resume files live across launcher restarts, so their names are stable. Remove
        // planted links (including dangling links, which File.Exists misses) before
        // reading or opening either sidecar.
        if (IsReparsePoint(tmp) || IsReparsePoint(sourceFile))
        {
            DeletePathEntry(tmp);
            DeletePathEntry(sourceFile);
        }
        if (PathEntryExists(tmp) && !await SourceFingerprintMatchesAsync(sourceFile, sourceFingerprint, ct))
        {
            DeletePathEntry(tmp);
            DeletePathEntry(sourceFile);
        }
        else if (!PathEntryExists(tmp) && PathEntryExists(sourceFile))
        {
            DeletePathEntry(sourceFile);
        }
        if (!PathEntryExists(tmp))
        {
            await using var sourceMetadata = new FileStream(sourceFile, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await sourceMetadata.WriteAsync(Encoding.ASCII.GetBytes(sourceFingerprint), ct);
        }

        if (IsReparsePoint(tmp))
            throw new InvalidDataException("Файл состояния докачки является ссылкой; загрузка отменена.");
        var offset = PathEntryExists(tmp) ? new FileInfo(tmp).Length : 0;
        if (maxBytes is { } maxSize && offset > maxSize)
        {
            DeletePathEntry(tmp);
            DeletePathEntry(sourceFile);
            throw new InvalidDataException($"Загружаемый файл превысил разрешённый размер ({maxSize} байт).");
        }
        using var response = await SendGetWithRetryAsync(() =>
        {
            var request = CreateDownloadRequest(url, session);
            if (offset > 0)
                request.Headers.Range = new RangeHeaderValue(offset, null);
            return request;
        }, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SessionExpiredException("Сессия истекла. Войдите заново.");
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0)
        {
            response.Dispose();
            DeletePathEntry(tmp);
            await DownloadAsync(url, target, session, bytes, ct, resumedBytes, maxBytes);
            return;
        }
        response.EnsureSuccessStatusCode();

        var append = offset > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        long? expectedFileBytes = response.Content.Headers.ContentLength;
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            var isCompleteRange = range is not null
                && range.Unit == "bytes"
                && range.From == offset
                && offset > 0
                && range.To is { } rangeEnd
                && range.Length is { } totalLength
                && rangeEnd >= offset
                && rangeEnd == totalLength - 1
                && (response.Content.Headers.ContentLength is not { } contentLength
                    || contentLength == rangeEnd - offset + 1);
            if (!isCompleteRange)
            {
                DeletePathEntry(tmp);
                DeletePathEntry(sourceFile);
                throw new InvalidDataException("Сервер вернул неполный или неверный диапазон при докачке файла.");
            }
            expectedFileBytes = range!.Length;
        }
        var expectedResponseBytes = response.Content.Headers.ContentLength;
        var existingBytes = append ? offset : 0;
        if (maxBytes is { } byteLimit && expectedResponseBytes is { } declaredLength
            && declaredLength > byteLimit - existingBytes)
        {
            DeletePathEntry(tmp);
            DeletePathEntry(sourceFile);
            throw new InvalidDataException($"Скачиваемый файл больше разрешённого размера ({byteLimit} байт).");
        }
        if (append)
            resumedBytes?.Report(offset);

        long transferredBytes = 0;
        var exceededLimit = false;
        if (IsReparsePoint(tmp))
            throw new InvalidDataException("Файл состояния докачки стал ссылкой во время загрузки.");
        if (!append)
            DeletePathEntry(tmp);
        await using (var source = await response.Content.ReadAsStreamAsync(ct))
        await using (var file = new FileStream(tmp, append ? FileMode.Append : FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (maxBytes is { } limit && read > limit - existingBytes - transferredBytes)
                {
                    exceededLimit = true;
                    break;
                }
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                transferredBytes += read;
                bytes?.Report(read);
            }
            await file.FlushAsync(ct);
        }

        if (exceededLimit)
        {
            DeletePathEntry(tmp);
            DeletePathEntry(sourceFile);
            throw new InvalidDataException($"Скачиваемый файл превысил разрешённый размер ({maxBytes} байт).");
        }

        var actualFileBytes = new FileInfo(tmp).Length;
        if (expectedResponseBytes is { } expectedReadBytes && actualFileBytes - (append ? offset : 0) != expectedReadBytes
            || expectedFileBytes is { } expectedTotalBytes && actualFileBytes != expectedTotalBytes)
            throw new InvalidDataException("Сервер завершил передачу файла раньше ожидаемого размера. Повторите загрузку.");
        File.Move(tmp, target, overwrite: true);
        DeletePathEntry(sourceFile);
    }

    private static async Task<bool> SourceFingerprintMatchesAsync(string path, string expected, CancellationToken ct)
    {
        if (expected.Length != 64)
            return false;
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return false;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64, useAsync: true);
        if (stream.Length != expected.Length)
            return false;
        var bytes = new byte[expected.Length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(offset), ct);
            if (read == 0)
                return false;
            offset += read;
        }
        if (await stream.ReadAsync(new byte[1], ct) != 0)
            return false;
        return string.Equals(Encoding.ASCII.GetString(bytes), expected, StringComparison.Ordinal);
    }

    private static bool PathEntryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static void DeletePathEntry(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if ((attributes & FileAttributes.Directory) != 0)
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(path, recursive: false);
            else
                throw new InvalidDataException($"Файл состояния загрузки не может быть каталогом: {path}");
        }
        else
            File.Delete(path);
    }

    private static void EnsureNoReparseAncestors(string path)
    {
        var current = new DirectoryInfo(path);
        while (current is not null)
        {
            if (IsReparsePoint(current.FullName))
                throw new InvalidDataException($"Путь загрузки проходит через ссылку или junction: {current.FullName}");
            current = current.Parent;
        }
    }

    private HttpRequestMessage CreateDownloadRequest(string url, AccountSession? session)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (session is not null && IsServerOrigin(url))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return request;
    }

    private bool IsServerOrigin(string url)
    {
        if (!Uri.TryCreate(ServerUrl, UriKind.Absolute, out var server)
            || !Uri.TryCreate(url, UriKind.Absolute, out var target)
            || !string.IsNullOrEmpty(server.UserInfo)
            || !string.IsNullOrEmpty(target.UserInfo))
            return false;

        return string.Equals(server.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(server.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase)
            && server.Port == target.Port;
    }

    private async Task<HttpResponseMessage> SendGetWithRetryAsync(Func<HttpRequestMessage> createRequest, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = createRequest();
            try
            {
                return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException e) when (e.StatusCode is null && attempt < TransportRetryDelays.Length)
            {
                await Task.Delay(TransportRetryDelays[attempt], ct);
            }
        }
    }

    private async Task<T> GetLauncherAsync<T>(AccountSession session, string path, CancellationToken ct)
    {
        using var response = await SendGetWithRetryAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, ServerUrl + "/api/launcher" + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            return request;
        }, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SessionExpiredException("Сессия истекла. Войдите заново.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } declaredLength && declaredLength > MaxLauncherJsonBytes)
            throw new InvalidDataException($"Ответ API лаунчера превышает лимит {MaxLauncherJsonBytes} байт.");

        using var content = new MemoryStream();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (read > MaxLauncherJsonBytes - content.Length)
                throw new InvalidDataException($"Ответ API лаунчера превышает лимит {MaxLauncherJsonBytes} байт.");
            content.Write(buffer, 0, read);
        }
        return JsonSerializer.Deserialize<T>(content.GetBuffer().AsSpan(0, checked((int)content.Length)), LumoraJson.Options)
            ?? throw Unexpected();
    }

    // ------------------------------------------------------------------ helpers

    private async Task<HttpResponseMessage> PostYggdrasilAsync(string path, object body, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, YggdrasilUrl + path)
            {
                Content = JsonContent.Create(body, options: Json),
            };
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException e)
        {
            throw new HttpRequestException($"Сервер {ServerUrl} недоступен. Проверьте интернет и адрес в настройках.", e);
        }
        await EnsureYggdrasilSuccessAsync(response, ct);
        return response;
    }

    private static async Task EnsureYggdrasilSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;
        ErrorBody? error = null;
        try
        {
            error = await ReadBoundedJsonAsync<ErrorBody>(response.Content, 64 * 1024, ct);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
        }
        var message = error?.ErrorMessage switch
        {
            null or "" => $"Сервер ответил ошибкой {(int)response.StatusCode}.",
            var m when m.StartsWith("Invalid credentials", StringComparison.Ordinal) => "Неверный логин или пароль.",
            "Invalid token." => "Сессия истекла. Войдите заново.",
            var m => m,
        };
        response.Dispose();
        throw new AuthenticationFailedException(message);
    }

    internal static async Task<T?> ReadBoundedJsonAsync<T>(HttpContent content, int maxBytes, CancellationToken ct)
    {
        var bytes = await ReadBoundedBytesAsync(content, maxBytes, ct);
        return JsonSerializer.Deserialize<T>(bytes, Json);
    }

    internal static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (content.Headers.ContentLength is { } length && length > maxBytes)
            throw new InvalidDataException($"Ответ сервера превышает лимит {maxBytes} байт.");

        await using var input = await content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (read > maxBytes - output.Length)
                throw new InvalidDataException($"Ответ сервера превышает лимит {maxBytes} байт.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return output.ToArray();
    }

    private static InvalidOperationException Unexpected() => new("Сервер вернул неожиданный ответ.");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record ProfileRef(string Id, string Name);

    private sealed record AuthResponse(string AccessToken, string ClientToken, ProfileRef? SelectedProfile);

    private sealed record Property(string Name, string Value);

    private sealed record GameProfile(string Id, string Name, List<Property> Properties);

    private sealed record ErrorBody([property: JsonPropertyName("error")] string? Error, [property: JsonPropertyName("errorMessage")] string? ErrorMessage);

    public void Dispose()
    {
        if (_ownsClient)
            _http.Dispose();
    }
}
