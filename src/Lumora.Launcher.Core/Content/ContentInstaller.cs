using System.Security.Cryptography;
using Lumora.Launcher.Core.Custom;

namespace Lumora.Launcher.Core.Content;

/// <summary>Result of installing a project: what was added and what the player must do by hand.</summary>
public sealed record InstallResult(IReadOnlyList<ContentEntry> Added, IReadOnlyList<string> Notes);

public sealed record ContentUpdate(ContentEntry Entry, ContentVersion Version);

/// <summary>
/// Puts catalog files into a player's build: dependencies, enabling and disabling, removal, updates and
/// recognition of files the player dropped into the folders by hand.
/// </summary>
public sealed class ContentInstaller(HttpClient http, CustomInstanceStore store, IReadOnlyList<IContentProvider> providers)
{
    /// <summary>Hosts files may come from; anything else is refused.</summary>
    public static readonly IReadOnlySet<string> AllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "cdn.modrinth.com", "github.com", "objects.githubusercontent.com", "raw.githubusercontent.com",
        "edge.forgecdn.net", "mediafilez.forgecdn.net",
    };

    public const string DisabledSuffix = ".disabled";
    private const long MaxCatalogFileBytes = 2L * 1024 * 1024 * 1024;

    public IContentProvider Provider(ContentSource source) =>
        providers.FirstOrDefault(p => p.Source == source) ?? throw new InvalidOperationException($"Каталог {source} недоступен.");

    // ---------------- install ----------------

    /// <summary>Installs the newest compatible version of a project (or the given one) with its required dependencies.</summary>
    public async Task<InstallResult> InstallAsync(CustomInstance instance, ContentSource source, string projectId, ContentKind kind,
        string? versionId = null, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var provider = Provider(source);
        var added = new List<ContentEntry>();
        var notes = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task AddAsync(string id, string? vid, ContentKind k, bool asDependency)
        {
            if (!visited.Add(id))
                return;
            var existing = instance.Content.FirstOrDefault(e => e.Source == source && e.ProjectId == id);
            if (existing is not null && (vid is null || existing.VersionId == vid))
                return;

            var version = vid is not null
                ? await provider.GetVersionAsync(id, vid, ct)
                : (await provider.GetVersionsAsync(id, k, instance.MinecraftVersion, instance.Loader, ct)).FirstOrDefault();
            if (version is null)
            {
                var project = await provider.GetProjectAsync(id, ct);
                notes.Add($"«{project.Title}» нет для Minecraft {instance.MinecraftVersion} ({instance.LoaderText}).");
                return;
            }
            var meta = await provider.GetProjectAsync(id, ct);
            progress?.Report($"{meta.Title} {version.VersionNumber}");
            if (!version.DownloadAllowed || version.PrimaryFile is null)
            {
                notes.Add($"Автор «{meta.Title}» запретил скачивание из лаунчера — скачайте файл на {meta.PageUrl} и положите в папку {ContentEntry.FolderOf(k)}.");
                return;
            }

            var entry = await DownloadAsync(instance, k, version, meta, asDependency, ct);
            if (existing is not null)
                DeleteSupersededFiles(instance, existing, entry.FileName);
            instance.Content.RemoveAll(e => e.Source == source && e.ProjectId == id);
            instance.Content.Add(entry);
            added.Add(entry);

            foreach (var dep in version.Dependencies.Where(d => d.Required))
                await AddAsync(dep.ProjectId, dep.VersionId, ContentKind.Mod, asDependency: true);
        }

        await AddAsync(projectId, versionId, kind, asDependency: false);

        // Shader packs need Iris (with Sodium) on Fabric and NeoForge.
        if (kind == ContentKind.Shader && instance.Loader != GameLoader.Vanilla && source == ContentSource.Modrinth
            && !instance.Content.Any(e => e.Kind == ContentKind.Mod && e.Title?.Contains("Iris", StringComparison.OrdinalIgnoreCase) == true))
        {
            notes.Add("Для шейдеров поставлен Iris (вместе с Sodium).");
            await AddAsync("YL57xq9U", null, ContentKind.Mod, asDependency: true); // Iris Shaders on Modrinth
        }

        store.Save(instance);
        return new InstallResult(added, notes);
    }

    private async Task<ContentEntry> DownloadAsync(CustomInstance instance, ContentKind kind, ContentVersion version, ContentProject meta,
        bool asDependency, CancellationToken ct)
    {
        var file = version.PrimaryFile!;
        if (file.Size < 0 || file.Size > MaxCatalogFileBytes)
            throw new InvalidDataException($"Размер файла каталога недопустим: {file.Size} байт.");
        var name = SafeFileName(file.FileName);
        var folder = ContentFolder(instance, kind, create: true);
        var maxBytes = file.Size > 0 ? file.Size : MaxCatalogFileBytes;
        await DownloadFileAsync(http, file.Url, ContentFilePath(instance, kind, name), file.Sha1, file.Sha512, ct,
            maxBytes, expectedBytes: file.Size > 0 ? file.Size : null);
        return new ContentEntry
        {
            Kind = kind,
            Source = version.Source,
            ProjectId = version.ProjectId,
            VersionId = version.VersionId,
            Title = meta.Title,
            VersionNumber = version.VersionNumber,
            IconUrl = meta.IconUrl,
            FileName = name,
            Sha1 = file.Sha1,
            IsDependency = asDependency,
        };
    }

    /// <summary>Downloads to a temp file, checks the host and the hash, then moves into place.</summary>
    public static async Task DownloadFileAsync(HttpClient http, string url, string target, string? sha1, string? sha512,
        CancellationToken ct, long maxBytes = MaxCatalogFileBytes, long? expectedBytes = null)
    {
        if (maxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (expectedBytes is { } declaredLength && (declaredLength < 0 || declaredLength > maxBytes))
            throw new ArgumentOutOfRangeException(nameof(expectedBytes));
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.Port != 443
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !AllowedHosts.Contains(uri.Host))
            throw new InvalidDataException($"Файл с адреса {url} не скачивается: этот сайт не входит в список доверенных.");
        EnsureNotReparsePoint(target);
        var tmp = target + ".download-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                var finalUri = response.RequestMessage?.RequestUri ?? uri;
                if (finalUri.Scheme != Uri.UriSchemeHttps || finalUri.Port != 443 || !AllowedHosts.Contains(finalUri.Host)
                    || !string.IsNullOrEmpty(finalUri.UserInfo))
                    throw new InvalidDataException("Каталог перенаправил загрузку на недоверенный хост.");
                if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
                    throw new InvalidDataException($"Файл {Path.GetFileName(target)} превышает разрешённый размер {maxBytes} байт.");
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await CopyLimitedAsync(input, output, maxBytes, Path.GetFileName(target), ct);
            }
            if (expectedBytes is { } expectedLength && new FileInfo(tmp).Length != expectedLength)
                throw new InvalidDataException($"Файл {Path.GetFileName(target)} имеет неожиданный размер.");
            if (sha512 is not null && !HashEquals(tmp, SHA512.Create(), sha512) || sha512 is null && sha1 is not null && !HashEquals(tmp, SHA1.Create(), sha1))
                throw new InvalidDataException($"Файл {Path.GetFileName(target)} повреждён: контрольная сумма не совпала.");
            EnsureNotReparsePoint(target);
            File.Move(tmp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
                File.Delete(tmp);
        }
    }

    private static async Task CopyLimitedAsync(Stream input, Stream output, long maxBytes, string fileName, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (read > maxBytes - copied)
                throw new InvalidDataException($"Файл {fileName} превысил разрешённый размер {maxBytes} байт.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            copied += read;
        }
    }

    // ---------------- manage ----------------

    public void SetEnabled(CustomInstance instance, ContentEntry entry, bool enabled)
    {
        var on = ContentFilePath(instance, entry.Kind, entry.FileName);
        var off = on + DisabledSuffix;
        EnsureNotReparsePoint(off);
        if (enabled && File.Exists(off))
            File.Move(off, on, overwrite: true);
        else if (!enabled && File.Exists(on))
            File.Move(on, off, overwrite: true);
        entry.Enabled = enabled;
        store.Save(instance);
    }

    public void Remove(CustomInstance instance, ContentEntry entry)
    {
        Delete(instance, entry);
        instance.Content.Remove(entry);
        store.Save(instance);
    }

    private void Delete(CustomInstance instance, ContentEntry entry)
    {
        var path = ContentFilePath(instance, entry.Kind, entry.FileName);
        foreach (var p in new[] { path, path + DisabledSuffix })
        {
            EnsureNotReparsePoint(p);
            if (File.Exists(p))
                File.Delete(p);
        }
    }

    private void DeleteSupersededFiles(CustomInstance instance, ContentEntry previous, string replacementFileName)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(previous.FileName, replacementFileName, comparison))
        {
            Delete(instance, previous);
            return;
        }

        var disabled = ContentFilePath(instance, previous.Kind, previous.FileName) + DisabledSuffix;
        EnsureNotReparsePoint(disabled);
        if (File.Exists(disabled))
            File.Delete(disabled);
    }

    /// <summary>Newest compatible versions for catalog content (Modrinth by hash; others by their own provider).</summary>
    public async Task<IReadOnlyList<ContentUpdate>> CheckUpdatesAsync(CustomInstance instance, CancellationToken ct = default)
    {
        var result = new List<ContentUpdate>();
        foreach (var group in instance.Content.Where(e => e.Sha1 is not null && e.Source != ContentSource.Local).GroupBy(e => (e.Source, e.Kind)))
        {
            var provider = providers.FirstOrDefault(p => p.Source == group.Key.Source && p.IsAvailable);
            if (provider is null)
                continue;
            var latest = await provider.GetUpdatesAsync(group.Select(e => e.Sha1!).ToList(), group.Key.Kind, instance.MinecraftVersion, instance.Loader, ct);
            foreach (var entry in group)
                if (latest.TryGetValue(entry.Sha1!, out var version) && version.VersionId != entry.VersionId)
                    result.Add(new ContentUpdate(entry, version));
        }
        return result;
    }

    public async Task UpdateAsync(CustomInstance instance, ContentUpdate update, CancellationToken ct = default)
    {
        var meta = await Provider(update.Version.Source).GetProjectAsync(update.Version.ProjectId, ct);
        var wasEnabled = update.Entry.Enabled;
        var entry = await DownloadAsync(instance, update.Entry.Kind, update.Version, meta, update.Entry.IsDependency, ct);
        DeleteSupersededFiles(instance, update.Entry, entry.FileName);
        instance.Content.Remove(update.Entry);
        instance.Content.Add(entry);
        store.Save(instance);
        if (!wasEnabled)
            SetEnabled(instance, entry, false);
    }

    /// <summary>
    /// Syncs the list with the folders: adds files the player dropped in by hand (and asks Modrinth what they are),
    /// forgets entries whose files were deleted.
    /// </summary>
    public async Task<int> ScanAsync(CustomInstance instance, CancellationToken ct = default)
    {
        var found = new List<ContentEntry>();
        foreach (var kind in Enum.GetValues<ContentKind>())
        {
            var folder = ContentFolder(instance, kind);
            if (!Directory.Exists(folder))
                continue;
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                if (IsReparsePoint(path))
                    continue;
                var name = Path.GetFileName(path);
                var enabled = !name.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase);
                var baseName = enabled ? name : name[..^DisabledSuffix.Length];
                if (!IsContentFile(kind, baseName) || instance.Content.Any(e => e.Kind == kind && e.FileName == baseName))
                    continue;
                found.Add(new ContentEntry
                {
                    Kind = kind,
                    Source = ContentSource.Local,
                    FileName = baseName,
                    Title = Path.GetFileNameWithoutExtension(baseName),
                    Sha1 = Sha1Of(path),
                    Enabled = enabled,
                });
            }
        }
        var removed = instance.Content.RemoveAll(e =>
        {
            var path = ContentFilePath(instance, e.Kind, e.FileName);
            return !File.Exists(path) && !File.Exists(path + DisabledSuffix);
        });

        if (found.Count > 0 && providers.FirstOrDefault(p => p.Source == ContentSource.Modrinth) is { } modrinth)
        {
            try
            {
                var known = await modrinth.IdentifyAsync(found.Select(f => f.Sha1!).ToList(), ct);
                foreach (var entry in found)
                {
                    if (!known.TryGetValue(entry.Sha1!, out var version))
                        continue;
                    var meta = await modrinth.GetProjectAsync(version.ProjectId, ct);
                    entry.Source = ContentSource.Modrinth;
                    entry.ProjectId = version.ProjectId;
                    entry.VersionId = version.VersionId;
                    entry.VersionNumber = version.VersionNumber;
                    entry.Title = meta.Title;
                    entry.IconUrl = meta.IconUrl;
                }
            }
            catch (HttpRequestException)
            {
                // Offline: keep them as local files.
            }
        }
        instance.Content.AddRange(found);
        if (found.Count > 0 || removed > 0)
            store.Save(instance);
        return found.Count;
    }

    private static bool IsContentFile(ContentKind kind, string name) => kind == ContentKind.Mod
        ? name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)
        : name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    public static string SafeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("Недопустимое пустое имя файла.");
        var clean = Path.GetFileName(name.Replace('\\', '/'));
        if (clean.Length == 0 || clean.StartsWith('.') || clean.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException($"Недопустимое имя файла: {name}");
        return clean;
    }

    private string ContentFolder(CustomInstance instance, ContentKind kind, bool create = false)
    {
        var root = Path.GetFullPath(store.Root);
        var folder = Path.GetFullPath(Path.Combine(store.GameDir(instance.Id), ContentEntry.FolderOf(kind)));
        var relative = Path.GetRelativePath(root, folder);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Папка содержимого вышла за пределы сборки.");
        EnsureNoReparsePath(root, relative);
        if (create)
            Directory.CreateDirectory(folder);
        EnsureNoReparsePath(root, relative);
        return folder;
    }

    private string ContentFilePath(CustomInstance instance, ContentKind kind, string fileName)
    {
        var safeName = SafeFileName(fileName);
        if (!string.Equals(safeName, fileName, StringComparison.Ordinal))
            throw new InvalidDataException($"Недопустимое имя установленного файла: {fileName}");
        var folder = ContentFolder(instance, kind);
        var path = Path.Combine(folder, fileName);
        EnsureNotReparsePoint(path);
        return path;
    }

    private static void EnsureNoReparsePath(string root, string relativePath)
    {
        var current = root;
        EnsureNotReparsePoint(current);
        foreach (var segment in relativePath.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            EnsureNotReparsePoint(current);
        }
    }

    private static void EnsureNotReparsePoint(string path)
    {
        if (IsReparsePoint(path))
            throw new InvalidDataException($"Путь содержимого проходит через ссылку или junction: {path}");
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string Sha1Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA1.HashData(stream));
    }

    private static bool HashEquals(string path, HashAlgorithm algorithm, string expected)
    {
        using (algorithm)
        using (var stream = File.OpenRead(path))
            return string.Equals(Convert.ToHexStringLower(algorithm.ComputeHash(stream)), expected, StringComparison.OrdinalIgnoreCase);
    }
}
