using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lumora.Launcher.Core.Updates;

/// <summary>A newer launcher release found on GitHub.</summary>
public sealed record ReleaseInfo(Version Version, string Tag, string? Notes, string HtmlUrl, string AssetName, string AssetUrl, long Size, string? Sha256);

/// <summary>
/// Self-update from GitHub Releases. A release (tag <c>v1.2.3</c>) carries one archive per platform,
/// <c>Lumora-1.2.3-win-x64.zip</c>, and <c>checksums.txt</c> with SHA-256 sums (see .github/workflows/release.yml).
/// The update is unpacked next to the launcher and swapped in by a small script after the launcher exits.
/// </summary>
public sealed class UpdateService(HttpClient http, Func<string?> repository)
{
    public const string ChecksumsAsset = "checksums.txt";
    private const long MaxUpdateArchiveBytes = 1024L * 1024 * 1024;
    private const int MaxReleaseMetadataBytes = 4 * 1024 * 1024;
    private const int MaxChecksumsBytes = 64 * 1024;
    private const int MaxUpdateArchiveEntries = 20_000;
    private const long MaxUpdateEntryBytes = 1024L * 1024 * 1024;
    private const long MaxUpdateExpandedBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Version of the running launcher (the entry assembly, e.g. Lumora.exe).</summary>
    public static Version CurrentVersion { get; } = ParseVersion(
        (Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly).GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0") ?? new Version(0, 0, 0);

    /// <summary>Repository baked into release builds (-p:LumoraUpdateRepo=owner/name).</summary>
    public static string? BuiltInRepository { get; } =
        (Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly).GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "LumoraUpdateRepo")?.Value is { Length: > 0 } repo ? repo : null;

    /// <summary>The supported release RID (win-x64 or linux-x64), otherwise null.</summary>
    public static string? CurrentRid => RuntimeInformation.OSArchitecture != Architecture.X64
        ? null
        : OperatingSystem.IsWindows() ? "win-x64" : OperatingSystem.IsLinux() ? "linux-x64" : null;

    internal static bool SupportsReleaseRid(string? rid) => rid is "win-x64" or "linux-x64";

    public string? Repository => repository() is { Length: > 0 } r ? r.Trim() : null;

    /// <summary>Latest release newer than <paramref name="current"/> with an archive for this platform, or null.</summary>
    public async Task<ReleaseInfo?> CheckAsync(Version? current = null, string? rid = null, CancellationToken ct = default)
    {
        rid ??= CurrentRid;
        if (!SupportsReleaseRid(rid))
            return null;
        var repo = Repository ?? throw new InvalidOperationException("Не задан репозиторий обновлений.");
        if (!IsSafeRepository(repo))
            throw new InvalidDataException("Репозиторий обновлений должен иметь формат owner/name.");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
        request.Headers.UserAgent.ParseAdd($"LumoraLauncher/{CurrentVersion}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null; // no releases yet
        response.EnsureSuccessStatusCode();
        var metadata = await ReadBoundedBytesAsync(response, MaxReleaseMetadataBytes, ct);
        var release = JsonSerializer.Deserialize<GitHubRelease>(metadata)
            ?? throw new InvalidDataException("Пустой ответ GitHub.");
        return await SelectAsync(release, current ?? CurrentVersion, rid!, ct);
    }

    internal async Task<ReleaseInfo?> SelectAsync(GitHubRelease release, Version current, string rid, CancellationToken ct)
    {
        if (!SupportsReleaseRid(rid) || release.Draft || release.Prerelease
            || ParseVersion(release.TagName) is not { } version || version <= current)
            return null;
        var matchingAssets = release.Assets.Where(a => IsSafeAssetName(a.Name)
            && a.Name.EndsWith($"-{rid}.zip", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matchingAssets.Length == 0)
            return null;
        if (matchingAssets.Length != 1)
            throw new InvalidDataException($"Релиз содержит несколько архивов для платформы {rid}.");
        var asset = matchingAssets[0];
        if (asset.Size <= 0 || asset.Size > MaxUpdateArchiveBytes)
            throw new InvalidDataException($"Размер архива обновления выходит за допустимый предел в {MaxUpdateArchiveBytes} байт.");
        if (!IsSafeReleaseAssetUrl(asset.DownloadUrl, Repository, release.TagName, asset.Name))
            throw new InvalidDataException("Ссылка архива не соответствует GitHub release этого репозитория.");

        var checksumAssets = release.Assets.Where(a => a.Name == ChecksumsAsset).ToArray();
        if (checksumAssets.Length != 1)
            throw new InvalidDataException("Релиз должен содержать ровно один checksums.txt; безопасное обновление недоступно.");
        var sums = checksumAssets[0];
        if (!IsSafeReleaseAssetUrl(sums.DownloadUrl, Repository, release.TagName, ChecksumsAsset))
            throw new InvalidDataException("Ссылка checksums.txt не соответствует GitHub release этого репозитория.");
        using var checksumResponse = await http.GetAsync(sums.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        checksumResponse.EnsureSuccessStatusCode();
        var checksumUri = checksumResponse.RequestMessage?.RequestUri ?? new Uri(sums.DownloadUrl);
        if (!IsTrustedGitHubDownloadUri(checksumUri))
            throw new InvalidDataException("Загрузка checksums.txt перенаправлена на недоверенный хост.");
        var checksumBytes = await ReadBoundedBytesAsync(checksumResponse, MaxChecksumsBytes, ct);
        var hashes = ParseChecksums(Encoding.UTF8.GetString(checksumBytes));
        if (!hashes.TryGetValue(asset.Name, out var sha256) || !IsSha256(sha256))
            throw new InvalidDataException($"В checksums.txt отсутствует корректный SHA-256 для {asset.Name}.");
        var releasePage = $"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(release.TagName)}";
        return new ReleaseInfo(version, release.TagName, release.Body, releasePage, asset.Name, asset.DownloadUrl, asset.Size, sha256);
    }

    /// <summary>Downloads and unpacks the release next to the launcher; returns the staging folder.</summary>
    public async Task<string> DownloadAsync(ReleaseInfo release, string workDir, IProgress<double>? progress, CancellationToken ct = default)
    {
        if (!IsSha256(release.Sha256))
            throw new InvalidDataException("Для архива обновления нет корректной SHA-256 контрольной суммы.");
        if (!IsSafeAssetName(release.AssetName))
            throw new InvalidDataException("Имя архива обновления содержит недопустимый путь.");
        if (!IsSafeReleaseAssetUrl(release.AssetUrl, Repository, release.Tag, release.AssetName))
            throw new InvalidDataException("Ссылка архива не соответствует GitHub release этого репозитория.");
        if (release.Size <= 0 || release.Size > MaxUpdateArchiveBytes)
            throw new InvalidDataException($"Размер архива обновления выходит за допустимый предел в {MaxUpdateArchiveBytes} байт.");

        Directory.CreateDirectory(workDir);
        var operationId = Guid.NewGuid().ToString("N");
        var zipPath = Path.Combine(workDir, ".update-" + operationId + ".zip");
        var staging = Path.Combine(workDir, ".staging-" + operationId);
        try
        {
            using var response = await http.GetAsync(release.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var finalUri = response.RequestMessage?.RequestUri ?? new Uri(release.AssetUrl);
            if (!IsTrustedGitHubDownloadUri(finalUri))
                throw new InvalidDataException("Загрузка архива обновления перенаправлена на недоверенный хост.");
            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength is { } declaredLength && declaredLength != release.Size)
                throw new InvalidDataException("Размер скачиваемого архива не совпадает с metadata релиза.");
            var total = contentLength ?? release.Size;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var file = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (read > MaxUpdateArchiveBytes - done || read > release.Size - done)
                    throw new InvalidDataException("Скачиваемый архив превышает заявленный размер или допустимый предел.");
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0)
                    progress?.Report((double)done / total);
            }
            if (done != release.Size)
                throw new InvalidDataException("Скачиваемый архив имеет неполный размер.");
        }
        catch
        {
            try { File.Delete(zipPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }

        try
        {
            string actual;
            await using (var stream = File.OpenRead(zipPath))
                actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            if (!actual.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Обновление скачано с ошибкой (контрольная сумма не совпала). Попробуйте ещё раз.");

            await ExtractUpdateArchiveAsync(zipPath, staging, ct);
            return staging;
        }
        catch
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
        finally
        {
            try { File.Delete(zipPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task ExtractUpdateArchiveAsync(string zipPath, string staging, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxUpdateArchiveEntries)
            throw new InvalidDataException($"Архив обновления содержит более {MaxUpdateArchiveEntries} записей.");

        var root = Path.GetFullPath(staging);
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var files = new HashSet<string>(pathComparison);
        var invalidNameChars = Path.GetInvalidFileNameChars().ToHashSet();
        long expandedBytes = 0;
        Directory.CreateDirectory(staging);

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.FullName.Contains('\\'))
                throw new InvalidDataException("Архив обновления содержит обратный слеш в пути файла.");
            var isDirectory = entry.FullName.EndsWith('/');
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType != 0 && unixType != (isDirectory ? 0x4000 : 0x8000))
                throw new InvalidDataException($"Архив обновления содержит ссылку или специальный файл: {entry.FullName}.");
            var relativePath = isDirectory ? entry.FullName[..^1] : entry.FullName;
            var segments = relativePath.Split('/');
            if (relativePath.Length == 0 || segments.Any(segment => !IsSafeArchivePathSegment(segment, invalidNameChars)))
                throw new InvalidDataException($"Архив обновления содержит небезопасный путь: {entry.FullName}.");

            var outputPath = Path.GetFullPath(Path.Combine(staging, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!outputPath.StartsWith(rootPrefix, comparison))
                throw new InvalidDataException($"Путь из архива выходит за пределы каталога обновления: {entry.FullName}.");
            if (isDirectory)
            {
                Directory.CreateDirectory(outputPath);
                continue;
            }
            if (!files.Add(outputPath))
                throw new InvalidDataException($"Архив обновления содержит повторный путь: {entry.FullName}.");
            if (entry.Length < 0 || entry.Length > MaxUpdateEntryBytes || entry.Length > MaxUpdateExpandedBytes - expandedBytes)
                throw new InvalidDataException("Распакованный размер архива обновления превышает допустимый предел.");

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            await using var source = entry.Open();
            await using var target = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long entryBytes = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (read > MaxUpdateEntryBytes - entryBytes || read > MaxUpdateExpandedBytes - expandedBytes)
                    throw new InvalidDataException("Распакованный размер архива обновления превышает допустимый предел.");
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                entryBytes += read;
                expandedBytes += read;
            }
            if (entryBytes != entry.Length)
                throw new InvalidDataException($"Размер файла {entry.FullName} не совпадает с ZIP metadata.");
        }
    }

    private static bool IsSafeArchivePathSegment(string segment, HashSet<char> invalidNameChars)
    {
        if (segment.Length == 0 || segment is "." or ".." || segment[^1] is '.' or ' '
            || segment.Contains(':') || segment.Any(c => char.IsControl(c) || invalidNameChars.Contains(c)))
            return false;

        var deviceName = segment.Split('.', 2)[0].TrimEnd(' ', '.');
        if (deviceName.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || deviceName.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || deviceName.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || deviceName.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || deviceName.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || deviceName.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return false;

        return !(deviceName.Length == 4
            && (deviceName.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || deviceName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && deviceName[3] is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3');
    }

    /// <summary>True if the launcher can replace its own files (portable install in a writable folder).</summary>
    public static bool CanWrite(string installDir)
    {
        var probe = Path.Combine(installDir, ".lumora-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(probe); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Starts a detached script that confirms it is ready, waits for <paramref name="processId"/> to exit,
    /// applies the staged update, checks that <paramref name="executable"/> stays alive, and restores the
    /// previous installation if startup fails. Returns only after the helper confirms readiness.
    /// </summary>
    public static async Task ApplyAndRestartAsync(string staging, string installDir, string executable, int processId)
    {
        staging = Path.GetFullPath(staging);
        installDir = NormalizeInstallDirectory(installDir);
        var scriptDir = Path.GetDirectoryName(staging)!;
        var readyFile = Path.Combine(scriptDir, $"apply-update-{Guid.NewGuid():N}.ready");
        ProcessStartInfo start;
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(scriptDir, $"apply-update-{Guid.NewGuid():N}.ps1");
            WriteNewScript(script, WindowsScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            start = new ProcessStartInfo("powershell.exe") { CreateNoWindow = true, UseShellExecute = false };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-ExecutionPolicy");
            start.ArgumentList.Add("Bypass");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(staging);
            start.ArgumentList.Add(installDir);
            start.ArgumentList.Add(executable);
            start.ArgumentList.Add(processId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            start.ArgumentList.Add(readyFile);
        }
        else
        {
            var script = Path.Combine(scriptDir, $"apply-update-{Guid.NewGuid():N}.sh");
            WriteNewScript(script, UnixScript(staging, installDir, executable, processId, readyFile), new UTF8Encoding(false));
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            start = new ProcessStartInfo("/bin/sh", [script]) { UseShellExecute = false };
        }
        start.WorkingDirectory = scriptDir;
        using var updater = Process.Start(start)
            ?? throw new InvalidOperationException("Не удалось запустить помощник обновления.");
        var timeout = TimeSpan.FromSeconds(15);
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            if (File.Exists(readyFile))
            {
                try { File.Delete(readyFile); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return;
            }
            if (updater.HasExited)
                throw new InvalidOperationException($"Помощник обновления завершился до готовности (код {updater.ExitCode}).");
            await Task.Delay(100);
        }

        try { updater.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        try { File.Delete(readyFile); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        throw new TimeoutException("Помощник обновления не подтвердил готовность за 15 секунд; лаунчер оставлен открытым.");
    }

    private static void WriteNewScript(string path, string contents, Encoding encoding)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, encoding);
        writer.Write(contents);
    }

    public const string WindowsScript = """
        param([string]$Staging, [string]$InstallDir, [string]$Executable, [int]$ProcessId, [string]$ReadyFile)
        $ErrorActionPreference = 'Stop'
        $log = Join-Path (Split-Path -Parent $Staging) 'launcher-update.log'
        function Write-Log([string]$Message) {
            Add-Content -LiteralPath $log -Value "$(Get-Date -Format o) $Message" -Encoding UTF8
        }
        function Assert-NoReparsePoints([string]$Root) {
            $rootItem = Get-Item -LiteralPath $Root -Force
            if (($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Update path contains a reparse point: $Root"
            }
            if (-not $rootItem.PSIsContainer) { return }
            $pending = [Collections.Generic.Stack[string]]::new()
            $pending.Push($rootItem.FullName)
            while ($pending.Count -gt 0) {
                $directory = $pending.Pop()
                foreach ($item in Get-ChildItem -LiteralPath $directory -Force) {
                    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                        throw "Update path contains a reparse point: $($item.FullName)"
                    }
                    if ($item.PSIsContainer) { $pending.Push($item.FullName) }
                }
            }
        }
        $backup = "$InstallDir.update-backup"
        $backupCreated = $false
        $backupComplete = $false
        try {
            Write-Log "Updater process started; validating staged launcher files."
            if (-not (Test-Path -LiteralPath $Staging -PathType Container)) { throw "Staging folder missing: $Staging" }
            Assert-NoReparsePoints $Staging
            $stagedExe = Join-Path $Staging $Executable
            if (-not (Test-Path -LiteralPath $stagedExe -PathType Leaf)) { throw "Staged launcher executable missing: $stagedExe" }
            if (Test-Path -LiteralPath $backup) { throw "Previous update backup already exists: $backup" }
            Write-Log "Updater ready; waiting for launcher process $ProcessId to exit."
            Set-Content -LiteralPath $ReadyFile -Value 'ready' -Encoding ASCII
            $process = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
            # Wait on the process handle already returned by Get-Process. Wait-Process resolves
            # the PID again and can fail if the launcher exits between lookup and wait, leaving
            # the user with a closed launcher and no restart.
            if ($process) { $process.WaitForExit() }
            New-Item -ItemType Directory -Path $backup -Force | Out-Null
            $backupCreated = $true
            if (Test-Path -LiteralPath $InstallDir -PathType Container) {
                Assert-NoReparsePoints $InstallDir
                Get-ChildItem -LiteralPath $InstallDir -Force | Copy-Item -Destination $backup -Recurse -Force
            }
            else { New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null }
            $backupComplete = $true
            & robocopy $Staging $InstallDir /E /R:5 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
            if ($LASTEXITCODE -ge 8) { throw "File copy failed with robocopy exit code $LASTEXITCODE" }
            $exePath = Join-Path $InstallDir $Executable
            if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) { throw "Updated executable missing: $exePath" }
            $updated = Start-Process -FilePath $exePath -WorkingDirectory $InstallDir -PassThru
            Write-Log "Started updated launcher process $($updated.Id); checking startup."
            Start-Sleep -Seconds 10
            $updated.Refresh()
            if ($updated.HasExited) { throw "Updated launcher exited during startup with code $($updated.ExitCode)." }
            Write-Log 'Update applied and launcher restarted.'
            Remove-Item -LiteralPath $Staging -Recurse -Force
            Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue
            try { Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction Stop }
            catch { Write-Log "Could not remove updater script: $_" }
        }
        catch {
            Write-Log "Update failed: $_"
            if ($backupComplete -and (Test-Path -LiteralPath $backup)) {
                try {
                    if (-not (Test-Path -LiteralPath $InstallDir -PathType Container)) {
                        New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
                    }
                    Get-ChildItem -LiteralPath $InstallDir -Force | Remove-Item -Recurse -Force
                    Get-ChildItem -LiteralPath $backup -Force | Copy-Item -Destination $InstallDir -Recurse -Force
                    $oldExe = Join-Path $InstallDir $Executable
                    if (Test-Path -LiteralPath $oldExe) {
                        $restored = Start-Process -FilePath $oldExe -WorkingDirectory $InstallDir -PassThru
                        Write-Log "Previous installation restored and restarted as process $($restored.Id)."
                    }
                    else { Write-Log "Rollback could not find previous executable: $oldExe" }
                } catch { Write-Log "Rollback failed: $_" }
            }
            elseif ($backupCreated -and (Test-Path -LiteralPath $backup)) {
                try { Remove-Item -LiteralPath $backup -Recurse -Force }
                catch { Write-Log "Incomplete backup cleanup failed: $_" }
            }
            try { Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction Stop }
            catch { Write-Log "Could not remove updater script: $_" }
            exit 1
        }
        """;

    public static string UnixScript(string staging, string installDir, string executable, int pid, string? readyFile = null)
    {
        if (pid <= 0)
            throw new ArgumentOutOfRangeException(nameof(pid));
        if (string.IsNullOrWhiteSpace(executable) || Path.GetFileName(executable) != executable)
            throw new ArgumentException("Executable must be a file name, not a path.", nameof(executable));

        staging = Path.GetFullPath(staging);
        installDir = NormalizeInstallDirectory(installDir);

        return $$"""
            #!/bin/sh
            # Lumora launcher update: stage beside the install, swap with rollback, then validate startup.
            set -u
            trap 'rm -f -- "$0" || true' EXIT
            staging={{ShellQuote(staging)}}
            install_dir={{ShellQuote(installDir)}}
            executable={{ShellQuote(executable)}}
            process_id={{pid}}
            log="$(dirname "$staging")/launcher-update.log"
            {{(readyFile is null ? string.Empty : "ready_file=" + ShellQuote(Path.GetFullPath(readyFile)) + "\n")}}
            backup="${install_dir}.update-backup.$$"
            incoming="${install_dir}.update-new.$$"
            failed="${install_dir}.update-failed.$$"

            log_message() {
                printf '%s %s\n' "$(date -u '+%Y-%m-%dT%H:%M:%SZ' 2>/dev/null || date)" "$1" >> "$log"
            }

            process_is_running() {
                process_state=$(ps -p "$1" -o stat= 2>/dev/null | tr -d ' ')
                [ -n "$process_state" ] || return 1
                case "$process_state" in Z*|z*) return 1 ;; esac
                kill -0 "$1" 2>/dev/null
            }

            if ! : >> "$log"; then
                exit 1
            fi
            log_message "Updater process started; validating staged launcher files."
            if [ ! -d "$staging" ] || [ ! -f "$staging/$executable" ]; then
                log_message "Update failed: staged launcher files are missing."
                exit 1
            fi
            if [ -L "$install_dir" ]; then
                log_message "Update failed: install folder is a symbolic link."
                exit 1
            fi
            if [ -L "$staging" ] || find "$staging" -type l -print -quit | grep -q .; then
                log_message "Update failed: staging folder contains a symbolic link."
                exit 1
            fi
            if [ -d "$install_dir" ] && find "$install_dir" -type l -print -quit | grep -q .; then
                log_message "Update failed: install folder contains a symbolic link."
                exit 1
            fi
            if [ -e "$backup" ] || [ -e "$incoming" ] || [ -e "$failed" ]; then
                log_message "Update failed: temporary update path already exists."
                exit 1
            fi
            log_message "Updater ready; waiting for launcher process $process_id to exit."
            {{(readyFile is null ? string.Empty : ": > \"$ready_file\" || exit 1\n")}}
            while process_is_running "$process_id"; do sleep 1; done

            if ! mkdir -p "$(dirname "$install_dir")" || ! mkdir "$incoming"; then
                log_message "Update failed: could not create the incoming installation folder."
                exit 1
            fi
            if [ -d "$install_dir" ] && ! cp -R "$install_dir"/. "$incoming"/; then
                log_message "Update failed: could not copy the existing installation."
                rm -rf "$incoming"
                exit 1
            fi
            if ! cp -R "$staging"/. "$incoming"/; then
                log_message "Update failed: could not copy staged files."
                rm -rf "$incoming"
                exit 1
            fi
            if [ ! -f "$incoming/$executable" ]; then
                log_message "Update failed: updated executable is missing."
                rm -rf "$incoming"
                exit 1
            fi
            if ! chmod +x "$incoming/$executable"; then
                log_message "Update failed: could not mark the updated executable as runnable."
                rm -rf "$incoming"
                exit 1
            fi

            had_install=0
            if [ -d "$install_dir" ]; then
                if ! mv "$install_dir" "$backup"; then
                    log_message "Update failed: could not back up the existing installation."
                    rm -rf "$incoming"
                    exit 1
                fi
                had_install=1
            fi
            if ! mv "$incoming" "$install_dir"; then
                log_message "Update failed: could not activate the staged installation."
                if [ "$had_install" -eq 1 ]; then mv "$backup" "$install_dir" || log_message "Rollback failed: could not restore the previous installation."; fi
                rm -rf "$incoming"
                exit 1
            fi

            updated_executable="$install_dir/$executable"
            (cd "$install_dir" && exec nohup "./$executable" >> "$log" 2>&1 </dev/null) &
            updated_pid=$!
            log_message "Started updated launcher process $updated_pid; checking startup."
            sleep 10
            if process_is_running "$updated_pid"; then
                log_message "Update applied and launcher restarted."
                rm -rf "$staging"
                if [ "$had_install" -eq 1 ]; then rm -rf "$backup"; fi
                rm -f "$0"
                exit 0
            fi

            log_message "Update failed: updated launcher exited during startup."
            if [ "$had_install" -eq 1 ]; then
                if mv "$install_dir" "$failed" && mv "$backup" "$install_dir"; then
                    (cd "$install_dir" && exec nohup "./$executable" >> "$log" 2>&1 </dev/null) &
                    restored_pid=$!
                    sleep 2
                    if process_is_running "$restored_pid"; then
                        log_message "Previous installation restored and restarted as process $restored_pid."
                        rm -rf "$failed"
                    else
                        log_message "Previous installation restored, but restart exited during validation."
                    fi
                else
                    log_message "Rollback failed; backup remains at $backup."
                fi
            else
                mv "$install_dir" "$failed" || log_message "Could not move the failed installation to $failed."
                log_message "No previous installation was available for rollback."
            fi
            exit 1
            """;
    }

    private static string NormalizeInstallDirectory(string installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir))
            throw new ArgumentException("Install directory is required.", nameof(installDir));

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        var root = Path.GetPathRoot(fullPath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (root is not null && fullPath.Equals(Path.TrimEndingDirectorySeparator(root), comparison))
            throw new ArgumentException("Install directory cannot be a filesystem root.", nameof(installDir));
        return fullPath;
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var s = text.Trim().TrimStart('v', 'V');
        var cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0)
            s = s[..cut];
        return Version.TryParse(s, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    /// <summary>Parses "sha256  filename" lines (sha256sum format).</summary>
    public static Dictionary<string, string> ParseChecksums(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length != 2)
                continue;
            var name = fields[1].TrimStart('*');
            if (!result.TryAdd(name, fields[0].ToLowerInvariant()))
                throw new InvalidDataException($"checksums.txt contains duplicate entries for {name}.");
        }
        return result;
    }

    private static bool IsSha256(string? value) => value is { Length: 64 }
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static bool IsSafeAssetName(string? name) => name is { Length: > 0 and <= 240 }
        && name is not "." and not ".."
        && !name.Contains('/') && !name.Contains('\\')
        && !name.Any(c => char.IsControl(c) || "<>:\"|?*".IndexOf(c) >= 0)
        && string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal);

    private static bool IsSafeRepository(string? repository)
    {
        if (repository is null)
            return false;
        var parts = repository.Split('/');
        return parts.Length == 2 && parts.All(part => part.Length is > 0 and <= 100
            && char.IsAsciiLetterOrDigit(part[0]) && char.IsAsciiLetterOrDigit(part[^1])
            && !part.Contains("..", StringComparison.Ordinal)
            && part.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'));
    }

    public static string? RepositoryReleasesPage(string? repository) =>
        IsSafeRepository(repository) ? $"https://github.com/{repository}/releases" : null;

    private static bool IsSafeReleaseAssetUrl(string? value, string? repository, string tag, string assetName)
    {
        if (!IsSafeRepository(repository) || !IsSafeAssetName(assetName)
            || string.IsNullOrWhiteSpace(tag) || tag.Length > 100
            || tag.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '+'))
            || value is null || value.Length > 2048
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return false;

        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        var expectedPath = $"/{repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(assetName)}";
        return string.Equals(uri.AbsolutePath, expectedPath, StringComparison.Ordinal);
    }

    private static bool IsTrustedGitHubDownloadUri(Uri uri) =>
        uri.IsAbsoluteUri
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Port == 443
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is { } length && length > limit)
            throw new InvalidDataException($"Ответ GitHub превышает допустимый предел в {limit} байт.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var content = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (read > limit - content.Length)
                throw new InvalidDataException($"Ответ GitHub превышает допустимый предел в {limit} байт.");
            await content.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return content.ToArray();
    }

    internal sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("html_url")] string HtmlUrl,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("assets")] List<GitHubAsset> Assets);

    internal sealed record GitHubAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string DownloadUrl,
        [property: JsonPropertyName("size")] long Size);
}
