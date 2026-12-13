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

    /// <summary>win-x64, linux-x64, osx-arm64 …</summary>
    public static string CurrentRid
    {
        get
        {
            var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            var arch = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                _ => "x64",
            };
            return $"{os}-{arch}";
        }
    }

    public string? Repository => repository() is { Length: > 0 } r ? r.Trim() : null;

    /// <summary>Latest release newer than <paramref name="current"/> with an archive for this platform, or null.</summary>
    public async Task<ReleaseInfo?> CheckAsync(Version? current = null, string? rid = null, CancellationToken ct = default)
    {
        var repo = Repository ?? throw new InvalidOperationException("Не задан репозиторий обновлений.");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
        request.Headers.UserAgent.ParseAdd($"LumoraLauncher/{CurrentVersion}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null; // no releases yet
        response.EnsureSuccessStatusCode();
        var release = await JsonSerializer.DeserializeAsync<GitHubRelease>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct)
            ?? throw new InvalidDataException("Пустой ответ GitHub.");
        return await SelectAsync(release, current ?? CurrentVersion, rid ?? CurrentRid, ct);
    }

    internal async Task<ReleaseInfo?> SelectAsync(GitHubRelease release, Version current, string rid, CancellationToken ct)
    {
        if (release.Draft || release.Prerelease || ParseVersion(release.TagName) is not { } version || version <= current)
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

        var checksumAssets = release.Assets.Where(a => a.Name == ChecksumsAsset).ToArray();
        if (checksumAssets.Length != 1)
            throw new InvalidDataException("Релиз должен содержать ровно один checksums.txt; безопасное обновление недоступно.");
        var sums = checksumAssets[0];
        var hashes = ParseChecksums(await http.GetStringAsync(sums.DownloadUrl, ct));
        if (!hashes.TryGetValue(asset.Name, out var sha256) || !IsSha256(sha256))
            throw new InvalidDataException($"В checksums.txt отсутствует корректный SHA-256 для {asset.Name}.");
        return new ReleaseInfo(version, release.TagName, release.Body, release.HtmlUrl, asset.Name, asset.DownloadUrl, asset.Size, sha256);
    }

    /// <summary>Downloads and unpacks the release next to the launcher; returns the staging folder.</summary>
    public async Task<string> DownloadAsync(ReleaseInfo release, string workDir, IProgress<double>? progress, CancellationToken ct = default)
    {
        if (!IsSha256(release.Sha256))
            throw new InvalidDataException("Для архива обновления нет корректной SHA-256 контрольной суммы.");
        if (!IsSafeAssetName(release.AssetName))
            throw new InvalidDataException("Имя архива обновления содержит недопустимый путь.");
        if (release.Size <= 0 || release.Size > MaxUpdateArchiveBytes)
            throw new InvalidDataException($"Размер архива обновления выходит за допустимый предел в {MaxUpdateArchiveBytes} байт.");

        Directory.CreateDirectory(workDir);
        var zipPath = Path.Combine(workDir, release.AssetName);
        try
        {
            using var response = await http.GetAsync(release.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength is { } declaredLength && declaredLength != release.Size)
                throw new InvalidDataException("Размер скачиваемого архива не совпадает с metadata релиза.");
            var total = contentLength ?? release.Size;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var file = File.Create(zipPath);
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

        {
            string actual;
            await using (var stream = File.OpenRead(zipPath))
                actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            if (!actual.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(zipPath);
                throw new InvalidDataException("Обновление скачано с ошибкой (контрольная сумма не совпала). Попробуйте ещё раз.");
            }
        }

        var staging = Path.Combine(workDir, "staging-" + release.Version);
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);
        try
        {
            await ExtractUpdateArchiveAsync(zipPath, staging, ct);
        }
        catch
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            try { File.Delete(zipPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
        File.Delete(zipPath);
        return staging;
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
            || deviceName.Equals("NUL", StringComparison.OrdinalIgnoreCase))
            return false;

        return !(deviceName.Length == 4
            && (deviceName.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || deviceName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && deviceName[3] is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3');
    }

    /// <summary>True if the launcher can replace its own files (portable install in a writable folder).</summary>
    public static bool CanWrite(string installDir)
    {
        try
        {
            var probe = Path.Combine(installDir, ".lumora-write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Starts a detached script that waits for <paramref name="processId"/> to exit, applies the staged update,
    /// checks that <paramref name="executable"/> stays alive, and restores the previous installation if startup fails.
    /// The caller must exit right after.
    /// </summary>
    public static void ApplyAndRestart(string staging, string installDir, string executable, int processId)
    {
        staging = Path.GetFullPath(staging);
        installDir = NormalizeInstallDirectory(installDir);
        var scriptDir = Path.GetDirectoryName(staging)!;
        ProcessStartInfo start;
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(scriptDir, "apply-update.ps1");
            File.WriteAllText(script, WindowsScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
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
        }
        else
        {
            var script = Path.Combine(scriptDir, "apply-update.sh");
            File.WriteAllText(script, UnixScript(staging, installDir, executable, processId));
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            start = new ProcessStartInfo("/bin/sh", [script]) { UseShellExecute = false };
        }
        start.WorkingDirectory = scriptDir;
        Process.Start(start);
    }

    public const string WindowsScript = """
        param([string]$Staging, [string]$InstallDir, [string]$Executable, [int]$ProcessId)
        $ErrorActionPreference = 'Stop'
        $log = Join-Path (Split-Path -Parent $Staging) 'launcher-update.log'
        function Write-Log([string]$Message) {
            Add-Content -LiteralPath $log -Value "$(Get-Date -Format o) $Message" -Encoding UTF8
        }
        $backup = "$InstallDir.update-backup"
        try {
            Write-Log "Waiting for launcher process $ProcessId to exit."
            $process = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
            # Wait on the process handle already returned by Get-Process. Wait-Process resolves
            # the PID again and can fail if the launcher exits between lookup and wait, leaving
            # the user with a closed launcher and no restart.
            if ($process) { $process.WaitForExit() }
            if (-not (Test-Path -LiteralPath $Staging -PathType Container)) { throw "Staging folder missing: $Staging" }
            if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
            New-Item -ItemType Directory -Path $backup -Force | Out-Null
            if (Test-Path -LiteralPath $InstallDir -PathType Container) {
                Get-ChildItem -LiteralPath $InstallDir -Force | Copy-Item -Destination $backup -Recurse -Force
            }
            else { New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null }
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
        }
        catch {
            Write-Log "Update failed: $_"
            if (Test-Path -LiteralPath $backup) {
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
            exit 1
        }
        """;

    public static string UnixScript(string staging, string installDir, string executable, int pid)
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
            staging={{ShellQuote(staging)}}
            install_dir={{ShellQuote(installDir)}}
            executable={{ShellQuote(executable)}}
            process_id={{pid}}
            log="$(dirname "$staging")/launcher-update.log"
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
            log_message "Waiting for launcher process $process_id to exit."
            while kill -0 "$process_id" 2>/dev/null; do sleep 1; done

            if [ ! -d "$staging" ]; then
                log_message "Update failed: staging folder is missing."
                exit 1
            fi
            if [ -L "$install_dir" ]; then
                log_message "Update failed: install folder is a symbolic link."
                exit 1
            fi
            if [ -e "$backup" ] || [ -e "$incoming" ] || [ -e "$failed" ]; then
                log_message "Update failed: temporary update path already exists."
                exit 1
            fi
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
