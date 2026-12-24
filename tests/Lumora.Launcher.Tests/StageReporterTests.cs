using System.Globalization;
using System.Collections.Concurrent;
using Lumora.Launcher.Core.Game;
using Lumora.Launcher.Core.Services;

namespace Lumora.Launcher.Tests;

public sealed class StageReporterTests
{
    [Fact]
    public void Build_sync_progress_reports_processed_network_and_cache_bytes()
    {
        const long totalBytes = 300L * 1024 * 1024;
        const long networkBytes = 180L * 1024 * 1024;
        var reports = new List<InstallProgress>();
        var reporter = new StageReporter(new SyncProgress<InstallProgress>(reports.Add));

        reporter.Begin("Файлы сборки", 0.70, 0.25);
        reporter.ReportBuildSync(totalBytes, totalBytes, networkBytes, 9, "Изменено 20 файлов · удалено 2");

        Assert.Equal(2, reports.Count);
        var progress = reports[^1];
        var currentCulture = CultureInfo.CurrentCulture;
        var totalMb = (totalBytes / 1024.0 / 1024).ToString("0.0", currentCulture);
        var networkMb = (networkBytes / 1024.0 / 1024).ToString("0.0", currentCulture);
        Assert.Equal(0.95, progress.Fraction!.Value, precision: 5);
        Assert.Contains("Изменено 20 файлов", progress.Detail);
        Assert.Contains($"обработано {totalMb}/{totalMb} МБ", progress.Detail);
        Assert.Contains($"сеть {networkMb} МБ", progress.Detail);
        Assert.Contains("кэш 9 файлов", progress.Detail);
    }

    [Fact]
    public void Concurrent_build_sync_progress_is_monotonic_and_finishes_at_one()
    {
        var reports = new ConcurrentQueue<InstallProgress>();
        var reporter = new StageReporter(new SyncProgress<InstallProgress>(reports.Enqueue));
        reporter.Begin("Файлы сборки", 0.70, 0.25);

        Parallel.For(1, 1001, processed =>
            reporter.ReportBuildSync(processed, 1000, processed, 0, "Загрузка"));

        var fractions = reports.Select(report => report.Fraction!.Value).ToArray();
        Assert.Equal(fractions.Order().ToArray(), fractions);
        Assert.Equal(0.95, fractions[^1], precision: 5);
    }
}
