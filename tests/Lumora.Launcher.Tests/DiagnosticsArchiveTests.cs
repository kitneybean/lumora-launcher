using System.IO.Compression;
using System.Text;
using Lumora.Launcher.App.Services;

namespace Lumora.Launcher.Tests;

public sealed class DiagnosticsArchiveTests
{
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

            var updaterLog = Path.Combine(updates, "launcher-update.log");
            await File.WriteAllTextAsync(updaterLog, largeContent + $"\naccessToken={secret}\n");

            await DiagnosticsArchive.CreateAsync(logs, archivePath, new Version(1, 2, 3), [updaterLog]);

            using var file = File.OpenRead(archivePath);
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            var updaterEntry = archive.GetEntry("logs/launcher-update.log");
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
            Assert.True(logEntries.Sum(entry => entry.Length) <= maxTotalBytes);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
