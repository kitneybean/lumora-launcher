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
    [Fact]
    public void Unix_updater_waits_for_a_running_parent_and_treats_zombies_as_exited()
    {
        var script = UpdateService.UnixScript("/tmp/lumora-staging", "/tmp/lumora-install", "Lumora", 1234);

        Assert.Contains("case \"$process_state\" in Z*|z*) return 1 ;; esac", script);
        Assert.Contains("while process_is_running \"$process_id\"; do sleep 1; done", script);
        Assert.Contains("find \"$staging\" -type l -print -quit", script);
        Assert.Contains("find \"$install_dir\" -type l -print -quit", script);
        Assert.DoesNotContain("while kill -0 \"$process_id\"", script);
    }

    [Fact]
    public void Windows_updater_rejects_reparse_points_before_copying()
    {
        Assert.Contains("function Assert-NoReparsePoints", UpdateService.WindowsScript);
        Assert.Contains("Assert-NoReparsePoints $Staging", UpdateService.WindowsScript);
        Assert.Contains("Assert-NoReparsePoints $InstallDir", UpdateService.WindowsScript);
    }

    [Fact]
    public void CanWrite_does_not_follow_a_precreated_probe_symlink()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symlinks may require elevated privileges on Windows.

        var install = Directory.CreateTempSubdirectory("lumora-write-probe");
        try
        {
            var outside = Path.Combine(install.Parent!.FullName, Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(outside, "private");
            File.CreateSymbolicLink(Path.Combine(install.FullName, ".lumora-write-test"), outside);

            Assert.True(UpdateService.CanWrite(install.FullName));
            Assert.Equal("private", File.ReadAllText(outside));
            Assert.NotNull(new FileInfo(Path.Combine(install.FullName, ".lumora-write-test")).LinkTarget);
            File.Delete(outside);
        }
        finally
        {
            install.Delete(recursive: true);
        }
    }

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
                    process.Kill();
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

    private static byte[] Zip(params (string Name, string Content)[] files) => Zip(false, files);

    private static byte[] Zip(bool includeSymlink, params (string Name, string Content)[] files)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
                using (var w = new StreamWriter(zip.CreateEntry(name).Open()))
                    w.Write(content);
            if (includeSymlink)
            {
                var link = zip.CreateEntry("outside-link");
                link.ExternalAttributes = unchecked((int)(0xA000u << 16));
                using var writer = new StreamWriter(link.Open());
                writer.Write("../../outside");
            }
        }
        return ms.ToArray();
    }

    private static (UpdateService Service, byte[] Archive) Setup(string tag, string? checksumOverride = null, bool prerelease = false,
        string? assetUrlOverride = null, string? checksumUrlOverride = null, int checksumPadding = 0, bool includeSymlink = false,
        string? extraArchivePath = null)
    {
        var archiveFiles = new List<(string Name, string Content)> { ("Lumora.exe", "new launcher"), ("README.txt", "hi") };
        if (extraArchivePath is not null) archiveFiles.Add((extraArchivePath, "device"));
        var archive = Zip(includeSymlink, archiveFiles.ToArray());
        var sha = checksumOverride ?? Convert.ToHexStringLower(SHA256.HashData(archive));
        var version = tag.TrimStart('v');
        var archiveUrl = assetUrlOverride ?? $"https://github.com/o/r/releases/download/{tag}/Lumora-{version}-win-x64.zip";
        var checksumUrl = checksumUrlOverride ?? $"https://github.com/o/r/releases/download/{tag}/checksums.txt";
        var json = $$"""
            {"tag_name":"{{tag}}","html_url":"https://github.com/o/r/releases/{{tag}}","body":"Что нового","draft":false,"prerelease":{{(prerelease ? "true" : "false")}},
             "assets":[
               {"name":"Lumora-{{version}}-win-x64.zip","browser_download_url":"{{archiveUrl}}","size":{{archive.Length}}},
               {"name":"Lumora-{{version}}-linux-x64.zip","browser_download_url":"https://github.com/o/r/releases/download/{{tag}}/Lumora-{{version}}-linux-x64.zip","size":1},
               {"name":"checksums.txt","browser_download_url":"{{checksumUrl}}","size":10}]}
            """;
        var routes = new Dictionary<string, Func<HttpResponseMessage>>
        {
            ["https://api.github.com/repos/o/r/releases/latest"] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) },
            [$"https://github.com/o/r/releases/download/{tag}/checksums.txt"] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{sha}  Lumora-{version}-win-x64.zip\nabc  Lumora-{version}-linux-x64.zip\n" + new string(' ', checksumPadding)) },
            [$"https://github.com/o/r/releases/download/{tag}/Lumora-{version}-win-x64.zip"] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) },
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
        Assert.Equal("https://github.com/o/r/releases/tag/v0.3.0", release.HtmlUrl);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(archive)), release.Sha256);
    }

    [Theory]
    [InlineData("o/r", "https://github.com/o/r/releases")]
    [InlineData("https://evil.example", null)]
    [InlineData("o/../r", null)]
    public void Repository_release_link_is_created_only_for_a_safe_repository(string repository, string? expected) =>
        Assert.Equal(expected, UpdateService.RepositoryReleasesPage(repository));

    [Theory]
    [InlineData("https://evil.example/update.zip")]
    [InlineData("https://github.com.evil.example/o/r/releases/download/v0.3.0/update.zip")]
    [InlineData("https://github.com@evil.example/o/r/releases/download/v0.3.0/update.zip")]
    [InlineData("http://github.com/o/r/releases/download/v0.3.0/Lumora-0.3.0-win-x64.zip")]
    [InlineData("https://github.com/other/repo/releases/download/v0.3.0/Lumora-0.3.0-win-x64.zip")]
    public async Task Rejects_release_asset_urls_outside_the_configured_repository(string url)
    {
        var (service, _) = Setup("v0.3.0", assetUrlOverride: url);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync(new Version(0, 2, 0), "win-x64"));
    }

    [Fact]
    public async Task Refuses_to_download_an_archive_from_an_untrusted_host()
    {
        var (service, _) = Setup("v0.3.0");
        var release = new ReleaseInfo(new Version(0, 3, 0), "v0.3.0", null,
            "https://github.com/o/r/releases/tag/v0.3.0", "Lumora-0.3.0-win-x64.zip",
            "https://evil.example/Lumora-0.3.0-win-x64.zip", 10, new string('a', 64));
        var directory = Path.Combine(Path.GetTempPath(), "lumora-untrusted-update-" + Guid.NewGuid().ToString("N"));

        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(release, directory, null));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task Refuses_an_archive_redirect_to_an_untrusted_host()
    {
        var archive = Zip(("Lumora.exe", "new launcher"));
        const string sourceUrl = "https://github.com/o/r/releases/download/v0.3.0/Lumora-0.3.0-win-x64.zip";
        using var http = new HttpClient(new FakeGitHub(new Dictionary<string, Func<HttpResponseMessage>>
        {
            [sourceUrl] = () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archive),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://evil.example/archive.zip"),
            },
        }));
        var service = new UpdateService(http, () => "o/r");
        var release = new ReleaseInfo(new Version(0, 3, 0), "v0.3.0", null,
            "https://github.com/o/r/releases/tag/v0.3.0", "Lumora-0.3.0-win-x64.zip", sourceUrl,
            archive.Length, Convert.ToHexStringLower(SHA256.HashData(archive)));
        var directory = Path.Combine(Path.GetTempPath(), "lumora-redirect-update-" + Guid.NewGuid().ToString("N"));

        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(release, directory, null));
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
        Directory.Delete(directory);
    }

    [Fact]
    public async Task Rejects_oversized_release_metadata_and_checksums()
    {
        using var oversizedMetadataHttp = new HttpClient(new FakeGitHub(new Dictionary<string, Func<HttpResponseMessage>>
        {
            ["https://api.github.com/repos/o/r/releases/latest"] = () => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent(new byte[4 * 1024 * 1024 + 1]) },
        }));
        var metadataService = new UpdateService(oversizedMetadataHttp, () => "o/r");
        await Assert.ThrowsAsync<InvalidDataException>(() => metadataService.CheckAsync(new Version(0, 2, 0), "win-x64"));

        var (checksumsService, _) = Setup("v0.3.0", checksumPadding: 64 * 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => checksumsService.CheckAsync(new Version(0, 2, 0), "win-x64"));
    }

    [Theory]
    [InlineData("v0.3.0", "0.3.0", "win-x64")]   // same version
    [InlineData("v0.3.0", "0.4.0", "win-x64")]   // older
    [InlineData("v0.3.0", "0.2.0", "osx-arm64")] // unsupported platform
    public async Task Ignores_releases_that_do_not_apply(string tag, string current, string rid)
    {
        var (service, _) = Setup(tag);
        Assert.Null(await service.CheckAsync(Version.Parse(current), rid));
    }

    [Theory]
    [InlineData("osx-x64")]
    [InlineData("osx-arm64")]
    [InlineData("win-arm64")]
    [InlineData("linux-arm64")]
    public async Task Does_not_offer_updates_for_unsupported_platforms_even_if_archive_exists(string rid)
    {
        using var http = new HttpClient(new FakeGitHub([]));
        var service = new UpdateService(http, () => "o/r");
        var name = $"Lumora-0.3.0-{rid}.zip";
        var release = new UpdateService.GitHubRelease("v0.3.0", "https://github.com/o/r/releases/v0.3.0", null,
            false, false, [new UpdateService.GitHubAsset(name, $"https://github.com/o/r/releases/download/v0.3.0/{name}", 1)]);

        Assert.Null(await service.CheckAsync(new Version(0, 2, 0), rid));
        Assert.Null(await service.SelectAsync(release, new Version(0, 2, 0), rid, CancellationToken.None));
    }

    [Theory]
    [InlineData("win-x64", true)]
    [InlineData("linux-x64", true)]
    [InlineData("osx-x64", false)]
    [InlineData("osx-arm64", false)]
    [InlineData(null, false)]
    public void Supported_release_platforms_are_explicit(string? rid, bool expected) =>
        Assert.Equal(expected, UpdateService.SupportsReleaseRid(rid));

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
            ["https://github.com/o/r/releases/download/v0.3.0/checksums.txt"] = () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new string('a', 64) + "  Lumora-0.3.0-linux-x64.zip\n"),
            },
        }));
        var service = new UpdateService(http, () => "o/r");
        var release = new UpdateService.GitHubRelease("v0.3.0", "https://github.com/o/r/releases/v0.3.0", null,
            false, false,
            [
                new UpdateService.GitHubAsset("Lumora-0.3.0-win-x64.zip", "https://github.com/o/r/releases/download/v0.3.0/Lumora-0.3.0-win-x64.zip", 1),
                new UpdateService.GitHubAsset("checksums.txt", "https://github.com/o/r/releases/download/v0.3.0/checksums.txt", 1),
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
            Assert.Empty(Directory.EnumerateFiles(dir, ".update-*.zip"));

            var (bad, _) = Setup("v0.3.0", checksumOverride: new string('0', 64));
            var badRelease = (await bad.CheckAsync(new Version(0, 1, 0), "win-x64"))!;
            await Assert.ThrowsAsync<InvalidDataException>(() => bad.DownloadAsync(badRelease, dir, null));
            Assert.Empty(Directory.EnumerateFiles(dir, ".update-*.zip"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Rejects_symbolic_links_in_release_archive()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lumora-update-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (service, _) = Setup("v0.3.0", includeSymlink: true);
            var release = (await service.CheckAsync(new Version(0, 1, 0), "win-x64"))!;
            await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(release, dir, null));
            Assert.Empty(Directory.EnumerateDirectories(dir, ".staging-*"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$.txt")]
    public async Task Rejects_windows_console_device_names_in_release_archive(string archivePath)
    {
        var dir = Path.Combine(Path.GetTempPath(), "lumora-update-device-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (service, _) = Setup("v0.3.0", extraArchivePath: archivePath);
            var release = (await service.CheckAsync(new Version(0, 1, 0), "win-x64"))!;
            await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(release, dir, null));
            Assert.Empty(Directory.EnumerateDirectories(dir, ".staging-*"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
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

    [Fact]
    public async Task Update_helper_does_not_confirm_readiness_when_staged_executable_is_missing()
    {
        var root = Path.Combine(Path.GetTempPath(), "lumora update readiness " + Guid.NewGuid().ToString("N"));
        var install = Directory.CreateDirectory(Path.Combine(root, "install")).FullName;
        var staging = Directory.CreateDirectory(Path.Combine(root, "staging")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(install, "version.txt"), "old");
            await Assert.ThrowsAsync<InvalidOperationException>(() => UpdateService.ApplyAndRestartAsync(
                staging, install, "Lumora.Launcher.exe", int.MaxValue));

            Assert.Equal("old", File.ReadAllText(Path.Combine(install, "version.txt")));
            Assert.True(Directory.Exists(staging));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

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
            await UpdateService.ApplyAndRestartAsync(staging, install + Path.DirectorySeparatorChar, "Lumora.Launcher.FakeUpdater.exe", running.Id);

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

            await UpdateService.ApplyAndRestartAsync(staging, install + Path.DirectorySeparatorChar, "Lumora.Launcher.FakeUpdater.exe", int.MaxValue);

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
            WriteUnixExecutable(Path.Combine(install, "Lumora"), "printf old > old-started.marker\nexec sleep 30");
            WriteUnixExecutable(Path.Combine(staging, "Lumora"), "printf new > new-started.marker\nexec sleep 30");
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
            WriteUnixExecutable(Path.Combine(install, "Lumora"), "printf old > old-started.marker\nexec sleep 30");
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
