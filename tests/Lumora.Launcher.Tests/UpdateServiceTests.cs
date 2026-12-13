using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lumora.Launcher.Core.Updates;

namespace Lumora.Launcher.Tests;

public class UpdateServiceTests
{
    private static async Task<string?> ReadLogAsync(string path, int attempts = 1)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException) when (attempt + 1 < attempts) { await Task.Delay(50); }
            catch (IOException) { return null; }
        }
        return null;
    }

    private static void WriteUnixExecutable(string path, string body)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Unix test executables can only run on Unix-like systems.");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\nset -eu\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task StopRecordedUnixLaunchersAsync(string log)
    {
        var logText = await ReadLogAsync(log, 20);
        if (logText is null)
            return;

        foreach (Match match in Regex.Matches(logText, @"(?:Started updated launcher process|Previous installation restored and restarted as process) (\d+)"))
        {
            if (!int.TryParse(match.Groups[1].Value, out var processId))
                continue;
            try
            {
                await StopProcessAsync(Process.GetProcessById(processId));
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    private static async Task StopProcessAsync(Process process)
    {
        using (process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    private sealed class FakeGitHub(Dictionary<string, Func<HttpResponseMessage>> routes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(routes.TryGetValue(request.RequestUri!.ToString(), out var r) ? r() : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static byte[] Zip(params (string Name, string Content)[] files)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in files)
                using (var w = new StreamWriter(zip.CreateEntry(name).Open()))
                    w.Write(content);
        return ms.ToArray();
    }

    private static (UpdateService Service, byte[] Archive) Setup(string tag, string? checksumOverride = null, bool prerelease = false)
    {
        var archive = Zip(("Lumora.exe", "new launcher"), ("README.txt", "hi"));
        var sha = checksumOverride ?? Convert.ToHexStringLower(SHA256.HashData(archive));
        var version = tag.TrimStart('v');
        var json = $$"""
            {"tag_name":"{{tag}}","html_url":"https://github.com/o/r/releases/{{tag}}","body":"Что нового","draft":false,"prerelease":{{(prerelease ? "true" : "false")}},
             "assets":[
               {"name":"Lumora-{{version}}-win-x64.zip","browser_download_url":"https://dl/win.zip","size":{{archive.Length}}},
               {"name":"Lumora-{{version}}-linux-x64.zip","browser_download_url":"https://dl/linux.zip","size":1},
               {"name":"checksums.txt","browser_download_url":"https://dl/checksums.txt","size":10}]}
            """;
        var routes = new Dictionary<string, Func<HttpResponseMessage>>
        {
            ["https://api.github.com/repos/o/r/releases/latest"] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) },
            ["https://dl/checksums.txt"] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{sha}  Lumora-{version}-win-x64.zip\nabc  Lumora-{version}-linux-x64.zip\n") },
            ["https://dl/win.zip"] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) },
        };
        return (new UpdateService(new HttpClient(new FakeGitHub(routes)), () => "o/r"), archive);
    }

    [Fact]
    public async Task Finds_newer_release_for_this_platform_with_checksum()
    {
        var (service, archive) = Setup("v0.3.0");

        var release = await service.CheckAsync(new Version(0, 2, 0), "win-x64");

        Assert.NotNull(release);
        Assert.Equal(new Version(0, 3, 0), release.Version);
        Assert.Equal("Lumora-0.3.0-win-x64.zip", release.AssetName);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(archive)), release.Sha256);
    }

    [Theory]
    [InlineData("v0.3.0", "0.3.0", "win-x64")]   // same version
    [InlineData("v0.3.0", "0.4.0", "win-x64")]   // older
    [InlineData("v0.3.0", "0.2.0", "osx-arm64")] // no archive for the platform
    public async Task Ignores_releases_that_do_not_apply(string tag, string current, string rid)
    {
        var (service, _) = Setup(tag);
        Assert.Null(await service.CheckAsync(Version.Parse(current), rid));
    }

    [Fact]
    public async Task Ignores_prereleases() =>
        Assert.Null(await Setup("v9.0.0", prerelease: true).Service.CheckAsync(new Version(0, 1, 0), "win-x64"));

    [Fact]
    public async Task Rejects_a_release_without_a_checksums_asset()
    {
        using var http = new HttpClient(new FakeGitHub([]));
        var service = new UpdateService(http, () => "o/r");
        var release = new UpdateService.GitHubRelease("v0.3.0", "https://github.com/o/r/releases/v0.3.0", null,
            false, false,
            [new UpdateService.GitHubAsset("Lumora-0.3.0-win-x64.zip", "https://dl/win.zip", 1)]);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.SelectAsync(release, new Version(0, 2, 0), "win-x64", CancellationToken.None));
    }

    [Fact]
    public async Task Rejects_a_checksums_asset_without_the_selected_platform_hash()
    {
        using var http = new HttpClient(new FakeGitHub(new Dictionary<string, Func<HttpResponseMessage>>
        {
            ["https://dl/checksums.txt"] = () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new string('a', 64) + "  Lumora-0.3.0-linux-x64.zip\n"),
            },
        }));
        var service = new UpdateService(http, () => "o/r");
        var release = new UpdateService.GitHubRelease("v0.3.0", "https://github.com/o/r/releases/v0.3.0", null,
            false, false,
            [
                new UpdateService.GitHubAsset("Lumora-0.3.0-win-x64.zip", "https://dl/win.zip", 1),
                new UpdateService.GitHubAsset("checksums.txt", "https://dl/checksums.txt", 1),
            ]);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.SelectAsync(release, new Version(0, 2, 0), "win-x64", CancellationToken.None));
    }

    [Fact]
    public async Task Refuses_to_download_a_release_without_a_valid_hash()
    {
        using var http = new HttpClient(new FakeGitHub([]));
        var service = new UpdateService(http, () => "o/r");
        var release = new ReleaseInfo(new Version(0, 3, 0), "v0.3.0", null,
            "https://github.com/o/r/releases/v0.3.0", "Lumora-0.3.0-win-x64.zip", "https://dl/win.zip", 1, null);
        var dir = Path.Combine(Path.GetTempPath(), "lumora-update-no-hash-" + Guid.NewGuid().ToString("N"));

        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(release, dir, null));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task Downloads_and_unpacks_or_rejects_a_corrupted_archive()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lumora-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (good, _) = Setup("v0.3.0");
            var release = (await good.CheckAsync(new Version(0, 1, 0), "win-x64"))!;
            var staging = await good.DownloadAsync(release, dir, null);
            Assert.Equal("new launcher", File.ReadAllText(Path.Combine(staging, "Lumora.exe")));

            var (bad, _) = Setup("v0.3.0", checksumOverride: new string('0', 64));
            var badRelease = (await bad.CheckAsync(new Version(0, 1, 0), "win-x64"))!;
            await Assert.ThrowsAsync<InvalidDataException>(() => bad.DownloadAsync(badRelease, dir, null));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("v0.2.0-beta.1", "0.2.0")]
    [InlineData("0.1.0+abc123", "0.1.0")]
    public void Parses_versions(string text, string expected) => Assert.Equal(Version.Parse(expected), UpdateService.ParseVersion(text));

    [Fact]
    public async Task Missing_repository_is_reported() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => new UpdateService(new HttpClient(), () => null).CheckAsync());

    /// <summary>Runs the real update script from paths with spaces and checks a live new process survives startup validation.</summary>
    [Fact]
    public async Task Windows_script_swaps_files_and_restarts()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(Path.GetTempPath(), "lumora apply " + Guid.NewGuid().ToString("N"));
        var install = Directory.CreateDirectory(Path.Combine(root, "install")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(root, "staging")).FullName;
        var waitingDir = Directory.CreateDirectory(Path.Combine(root, "running launcher")).FullName;
        var fakeLauncher = Path.Combine(AppContext.BaseDirectory, "fake-updater");
        try
        {
            foreach (var file in Directory.EnumerateFiles(fakeLauncher))
                File.Copy(file, Path.Combine(waitingDir, Path.GetFileName(file)));
            File.WriteAllText(Path.Combine(waitingDir, "version.txt"), "wait");
            foreach (var file in Directory.EnumerateFiles(fakeLauncher))
                File.Copy(file, Path.Combine(install, Path.GetFileName(file)));
            foreach (var file in Directory.EnumerateFiles(fakeLauncher))
                File.Copy(file, Path.Combine(staging, Path.GetFileName(file)));
            File.WriteAllText(Path.Combine(install, "version.txt"), "old");
            File.WriteAllText(Path.Combine(staging, "version.txt"), "updated");
            File.WriteAllText(Path.Combine(install, "user-file.txt"), "keep me");

            using var running = Process.Start(new ProcessStartInfo(Path.Combine(waitingDir, "Lumora.Launcher.FakeUpdater.exe"))
            {
                WorkingDirectory = waitingDir,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            UpdateService.ApplyAndRestart(staging, install + Path.DirectorySeparatorChar, "Lumora.Launcher.FakeUpdater.exe", running.Id);

            var log = Path.Combine(root, "launcher-update.log");
            string? logText = null;
            for (var i = 0; i < 100; i++)
            {
                logText = await ReadLogAsync(log);
                if (logText?.Contains("Update applied", StringComparison.OrdinalIgnoreCase) == true &&
                    !Directory.Exists(install + ".update-backup") && !Directory.Exists(staging))
                    break;
                await Task.Delay(250);
            }

            Assert.Contains("Update applied", logText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("updated", File.ReadAllText(Path.Combine(install, "version.txt")));
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(install, "user-file.txt")));
            Assert.False(Directory.Exists(install + ".update-backup"));
            Assert.False(Directory.Exists(staging));
        }
        finally
        {
            await Task.Delay(500);
            var log = Path.Combine(root, "launcher-update.log");
            var logText = await ReadLogAsync(log, 20);
            if (logText is not null)
            {
                foreach (Match match in Regex.Matches(logText, @"(?:Started updated launcher process|Previous installation restored and restarted as process) (\d+)"))
                {
                    if (!int.TryParse(match.Groups[1].Value, out var processId))
                        continue;
                    try
                    {
                        using var updated = Process.GetProcessById(processId);
                        var executablePath = updated.MainModule?.FileName;
                        if (updated.HasExited || executablePath is null ||
                            !Path.GetFullPath(executablePath).Equals(Path.GetFullPath(Path.Combine(install, "Lumora.Launcher.FakeUpdater.exe")), StringComparison.OrdinalIgnoreCase))
                            continue;
                        updated.Kill(entireProcessTree: true);
                        await updated.WaitForExitAsync();
                    }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
            }
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Windows_script_restores_previous_installation_when_updated_process_exits()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var root = Path.Combine(Path.GetTempPath(), "lumora rollback " + Guid.NewGuid().ToString("N"));
        var install = Directory.CreateDirectory(Path.Combine(root, "install")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(root, "staging")).FullName;
        var fakeLauncher = Path.Combine(AppContext.BaseDirectory, "fake-updater");
        try
        {
            foreach (var file in Directory.EnumerateFiles(fakeLauncher))
            {
                File.Copy(file, Path.Combine(install, Path.GetFileName(file)));
                File.Copy(file, Path.Combine(staging, Path.GetFileName(file)));
            }
            File.WriteAllText(Path.Combine(install, "version.txt"), "old");
            File.WriteAllText(Path.Combine(install, "user-file.txt"), "keep me");
            File.WriteAllText(Path.Combine(staging, "version.txt"), "fail");

            UpdateService.ApplyAndRestart(staging, install + Path.DirectorySeparatorChar, "Lumora.Launcher.FakeUpdater.exe", int.MaxValue);

            var log = Path.Combine(root, "launcher-update.log");
            const string restoredMessage = "Previous installation restored and restarted as process";
            string? logText = null;
            for (var i = 0; i < 120; i++)
            {
                logText = await ReadLogAsync(log);
                if (logText?.Contains(restoredMessage, StringComparison.OrdinalIgnoreCase) == true)
                    break;
                await Task.Delay(250);
            }

            Assert.Contains("Update failed", logText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(restoredMessage, logText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("old", File.ReadAllText(Path.Combine(install, "version.txt")));
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(install, "user-file.txt")));
        }
        finally
        {
            var log = Path.Combine(root, "launcher-update.log");
            var logText = await ReadLogAsync(log, 20);
            if (logText is not null)
            {
                foreach (Match match in Regex.Matches(logText, @"(?:Started updated launcher process|Previous installation restored and restarted as process) (\d+)"))
                {
                    if (!int.TryParse(match.Groups[1].Value, out var processId))
                        continue;
                    try
                    {
                        using var updated = Process.GetProcessById(processId);
                        var executablePath = updated.MainModule?.FileName;
                        if (updated.HasExited || executablePath is null ||
                            !Path.GetFullPath(executablePath).Equals(Path.GetFullPath(Path.Combine(install, "Lumora.Launcher.FakeUpdater.exe")), StringComparison.OrdinalIgnoreCase))
                            continue;
                        updated.Kill(entireProcessTree: true);
                        await updated.WaitForExitAsync();
                    }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
            }
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Unix_script_swaps_files_restarts_and_preserves_existing_install_files()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Path.Combine(Path.GetTempPath(), "lumora unix update '" + Guid.NewGuid().ToString("N"));
        var updates = Directory.CreateDirectory(Path.Combine(root, "updates")).FullName;
        var install = Directory.CreateDirectory(Path.Combine(root, "install")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(updates, "staging")).FullName;
        var log = Path.Combine(updates, "launcher-update.log");
        Process? updater = null;
        try
        {
            WriteUnixExecutable(Path.Combine(install, "Lumora"), "printf old > old-started.marker\nsleep 30");
            WriteUnixExecutable(Path.Combine(staging, "Lumora"), "printf new > new-started.marker\nsleep 30");
            File.WriteAllText(Path.Combine(install, "version.txt"), "old");
            File.WriteAllText(Path.Combine(install, "user-file.txt"), "keep me");
            File.WriteAllText(Path.Combine(staging, "version.txt"), "updated");

            var script = Path.Combine(updates, "apply-update.sh");
            File.WriteAllText(script, UpdateService.UnixScript(staging, install + Path.DirectorySeparatorChar, "Lumora", int.MaxValue));
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            updater = Process.Start(new ProcessStartInfo("/bin/sh", [script])
            {
                WorkingDirectory = updates,
                UseShellExecute = false,
            })!;
            await updater.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));

            Assert.Equal(0, updater.ExitCode);
            Assert.Contains("Update applied and launcher restarted", await ReadLogAsync(log, 20), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("updated", File.ReadAllText(Path.Combine(install, "version.txt")));
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(install, "user-file.txt")));
            Assert.True(File.Exists(Path.Combine(install, "new-started.marker")));
            Assert.False(Directory.Exists(staging));
            Assert.Empty(Directory.GetFileSystemEntries(root, "install.update-backup.*"));
        }
        finally
        {
            if (updater is not null)
                await StopProcessAsync(updater);
            await StopRecordedUnixLaunchersAsync(log);
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Unix_script_restores_previous_installation_when_updated_process_exits()
    {
        if (OperatingSystem.IsWindows())
            return;

        var root = Path.Combine(Path.GetTempPath(), "lumora unix rollback '" + Guid.NewGuid().ToString("N"));
        var updates = Directory.CreateDirectory(Path.Combine(root, "updates")).FullName;
        var install = Directory.CreateDirectory(Path.Combine(root, "install")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(updates, "staging")).FullName;
        var log = Path.Combine(updates, "launcher-update.log");
        Process? updater = null;
        try
        {
            WriteUnixExecutable(Path.Combine(install, "Lumora"), "printf old > old-started.marker\nsleep 30");
            WriteUnixExecutable(Path.Combine(staging, "Lumora"), "printf new > new-started.marker\nexit 1");
            File.WriteAllText(Path.Combine(install, "version.txt"), "old");
            File.WriteAllText(Path.Combine(install, "user-file.txt"), "keep me");
            File.WriteAllText(Path.Combine(staging, "version.txt"), "failed");

            var script = Path.Combine(updates, "apply-update.sh");
            File.WriteAllText(script, UpdateService.UnixScript(staging, install + Path.DirectorySeparatorChar, "Lumora", int.MaxValue));
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            updater = Process.Start(new ProcessStartInfo("/bin/sh", [script])
            {
                WorkingDirectory = updates,
                UseShellExecute = false,
            })!;
            await updater.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));

            var logText = await ReadLogAsync(log, 20);
            Assert.Equal(1, updater.ExitCode);
            Assert.Contains("Update failed: updated launcher exited during startup", logText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Previous installation restored and restarted as process", logText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("old", File.ReadAllText(Path.Combine(install, "version.txt")));
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(install, "user-file.txt")));
            Assert.True(File.Exists(Path.Combine(install, "old-started.marker")));
            Assert.True(Directory.Exists(staging));
            Assert.Empty(Directory.GetFileSystemEntries(root, "install.update-backup.*"));
        }
        finally
        {
            if (updater is not null)
                await StopProcessAsync(updater);
            await StopRecordedUnixLaunchersAsync(log);
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
