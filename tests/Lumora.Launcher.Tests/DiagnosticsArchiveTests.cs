using System.IO.Compression;
using System.Text;
using Lumora.Launcher.App.Services;

namespace Lumora.Launcher.Tests;

public sealed class DiagnosticsArchiveTests
{
    [Fact]
    public async Task Keeps_the_additional_updater_log_when_recent_game_logs_fill_the_archive_limit()
    {
        var root = Directory.CreateTempSubdirectory("lumora-diagnostics-priority");
        var logs = Directory.CreateDirectory(Path.Combine(root.FullName, "logs")).FullName;
        var updates = Directory.CreateDirectory(Path.Combine(root.FullName, "updates")).FullName;
        var archivePath = Path.Combine(root.FullName, "diagnostics.zip");
        try
        {
            for (var i = 0; i < 12; i++)
                await File.WriteAllTextAsync(Path.Combine(logs, $"game-{i}.log"), $"game log {i}");

            var updaterLog = Path.Combine(updates, "launcher-update.log");
            await File.WriteAllTextAsync(updaterLog, "update outcome");
            File.SetLastWriteTimeUtc(updaterLog, DateTime.UtcNow.AddDays(-30));

            await DiagnosticsArchive.CreateAsync(logs, archivePath, new Version(1, 2, 3), [updaterLog]);

            using var archive = ZipFile.OpenRead(archivePath);
            Assert.NotNull(archive.GetEntry("updates/launcher-update.log"));
            Assert.Equal(10, archive.Entries.Count(entry => entry.FullName.StartsWith("logs/", StringComparison.Ordinal)) + 1);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Skips_symlinked_logs_outside_the_log_directory()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symlinks may require elevated privileges on Windows.

        var root = Directory.CreateTempSubdirectory("lumora-diagnostics-link");
        var logs = Directory.CreateDirectory(Path.Combine(root.FullName, "logs")).FullName;
        var outside = Path.Combine(root.FullName, "private.log");
        var archivePath = Path.Combine(root.FullName, "diagnostics.zip");
        try
        {
            await File.WriteAllTextAsync(outside, "private unrelated content");
            File.CreateSymbolicLink(Path.Combine(logs, "external.log"), outside);

            await DiagnosticsArchive.CreateAsync(logs, archivePath, new Version(1, 2, 3));

            using var archive = ZipFile.OpenRead(archivePath);
            Assert.Null(archive.GetEntry("logs/external.log"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Removes_partial_archive_when_a_log_cannot_be_read()
    {
        var root = Directory.CreateTempSubdirectory("lumora-diagnostics-partial");
        var logs = Directory.CreateDirectory(Path.Combine(root.FullName, "logs")).FullName;
        var logPath = Path.Combine(logs, "locked.log");
        var archivePath = Path.Combine(root.FullName, "diagnostics.zip");
        try
        {
            await File.WriteAllTextAsync(logPath, "log");
            await using var exclusive = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.None);

            await Assert.ThrowsAsync<IOException>(() => DiagnosticsArchive.CreateAsync(
                logs, archivePath, new Version(1, 2, 3)));

            Assert.False(File.Exists(archivePath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Includes_and_redacts_external_updater_log_within_archive_limits()
    {
        const int maxFileBytes = 5 * 1024 * 1024;
        const int maxTotalBytes = 20 * 1024 * 1024;
        const string secret = "updater-private-token-1234567890";
        var root = Path.Combine(Path.GetTempPath(), "lumora diagnostics " + Guid.NewGuid().ToString("N"));
        var logs = Directory.CreateDirectory(Path.Combine(root, "logs")).FullName;
        var updates = Directory.CreateDirectory(Path.Combine(root, "updates")).FullName;
        var archivePath = Path.Combine(root, "diagnostics.zip");

        try
        {
            var largeContent = new string('x', maxFileBytes + 1024);
            for (var i = 0; i < 5; i++)
                await File.WriteAllTextAsync(Path.Combine(logs, $"launcher-{i}.log"), largeContent);
            await File.WriteAllTextAsync(Path.Combine(logs, "launcher-update.log"), "regular launcher log");

            var updaterLog = Path.Combine(updates, "launcher-update.log");
            await File.WriteAllTextAsync(updaterLog, largeContent + $"\naccessToken={secret}\n");

            await DiagnosticsArchive.CreateAsync(logs, archivePath, new Version(1, 2, 3), [updaterLog]);

            using var file = File.OpenRead(archivePath);
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            var updaterEntry = archive.GetEntry("updates/launcher-update.log");
            Assert.NotNull(updaterEntry);
            Assert.True(updaterEntry.Length <= maxFileBytes);

            using var reader = new StreamReader(updaterEntry.Open(), Encoding.UTF8);
            var updaterText = await reader.ReadToEndAsync();
            Assert.DoesNotContain(secret, updaterText, StringComparison.Ordinal);
            Assert.Contains("[REDACTED]", updaterText, StringComparison.Ordinal);
            Assert.Contains("[Earlier log content omitted due to size limit]", updaterText, StringComparison.Ordinal);

            var logEntries = archive.Entries.Where(entry => entry.FullName.StartsWith("logs/", StringComparison.Ordinal)).ToArray();
            Assert.InRange(logEntries.Length, 1, 10);
            Assert.All(logEntries, entry => Assert.True(entry.Length <= maxFileBytes));
            Assert.Single(logEntries.Where(entry => entry.FullName == "logs/launcher-update.log"));
            Assert.Single(archive.Entries.Where(entry => entry.FullName == "updates/launcher-update.log"));
            Assert.Equal(archive.Entries.Count, archive.Entries.Select(entry => entry.FullName).Distinct(StringComparer.Ordinal).Count());
            Assert.True(logEntries.Sum(entry => entry.Length) <= maxTotalBytes);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
