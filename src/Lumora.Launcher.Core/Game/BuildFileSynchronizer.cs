using Lumora.Contracts;
using Lumora.Launcher.Core.Api;
using Lumora.Launcher.Core.Services;
using Lumora.Launcher.Core.Settings;
using Lumora.Shared.Sync;

namespace Lumora.Launcher.Core.Game;

/// <summary>Synchronizes a build manifest into its instance using hashes and a shared content-addressed cache.</summary>
internal sealed class BuildFileSynchronizer(
    LumoraApiClient api,
    SettingsStore store,
    Func<LauncherSettings> settings)
{
    private const string MetaFolder = ".lumora";
    private static readonly SemaphoreSlim[] CacheGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly HashSet<string> ReservedPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "saves", "screenshots", "logs", "crash-reports", "servers.dat", "launcher_profiles.json", MetaFolder,
    };

    public async Task SyncAsync(AccountSession session, BuildManifestDto manifest, InstanceSettings instance,
        Action<long, long, long, int, string>? reportProgress, Action<string>? log, CancellationToken ct)
    {
        var currentSettings = settings();
        var root = store.Paths.InstanceDirectory(currentSettings, manifest.Id);
        Directory.CreateDirectory(root);
        var index = new FileHashIndex(root, SafeInstancePath(root, MetaFolder + "/files.json", allowReserved: true));

        foreach (var file in manifest.Files)
            _ = SafeInstancePath(root, file.Path);
        foreach (var rule in manifest.SyncRules)
            _ = SafeInstancePath(root, rule.Path);

        var strictContents = new List<string>();
        foreach (var rule in manifest.SyncRules.Where(r => r.Policy == SyncPolicy.Strict))
        {
            var dir = SafeInstancePath(root, rule.Path);
            if (Directory.Exists(dir))
                strictContents.AddRange(EnumerateStrictFiles(root, dir));
            else if (File.Exists(dir))
                strictContents.Add(rule.Path);
        }

        var plan = await Task.Run(() => FileSyncPlanner.Plan(manifest.Files, manifest.SyncRules,
            instance.OptionalFiles, path =>
            {
                _ = SafeInstancePath(root, path);
                return index.Sha1Of(path);
            }, strictContents), ct);

        var total = plan.Downloads.Sum(f => f.Size);
        var summary = $"Изменено {plan.Downloads.Count} файлов · {total / 1024.0 / 1024:0.0} МБ · удалено {plan.Deletions.Count}";
        if (plan.Downloads.Count > 0 || plan.Deletions.Count > 0)
        {
            long done = 0;
            long networkBytes = 0;
            var cachedFiles = 0;
            var cacheDir = store.Paths.FileCacheDirectory(currentSettings);
            using var gate = new SemaphoreSlim(Math.Clamp(currentSettings.DownloadThreads, 1, 32));
            var bytes = new SyncProgress<long>(n =>
            {
                var d = Interlocked.Add(ref done, n);
                reportProgress?.Invoke(d, total, Interlocked.Read(ref networkBytes), Volatile.Read(ref cachedFiles), summary);
            });
            var networkProgress = new SyncProgress<long>(n =>
            {
                Interlocked.Add(ref networkBytes, n);
                bytes.Report(n);
            });

            await Task.WhenAll(plan.Downloads.Select(async file =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var cached = CachePath(cacheDir, file.Sha1);
                    var hashGate = CacheGate(file.Sha1);
                    await hashGate.WaitAsync(ct);
                    try
                    {
                        if (!File.Exists(cached) || !FileHashIndex.FileSha1(cached).Equals(file.Sha1, StringComparison.OrdinalIgnoreCase))
                        {
                            await api.DownloadAsync(file.Url, cached, session, networkProgress, ct, resumedBytes: bytes);
                            if (!FileHashIndex.FileSha1(cached).Equals(file.Sha1, StringComparison.OrdinalIgnoreCase))
                            {
                                File.Delete(cached);
                                throw new InvalidDataException($"Файл {file.Path} повреждён при загрузке. Попробуйте ещё раз.");
                            }
                        }
                        else
                        {
                            Interlocked.Increment(ref cachedFiles);
                            ((IProgress<long>)bytes).Report(file.Size);
                        }
                    }
                    finally
                    {
                        hashGate.Release();
                    }
                }
                finally
                {
                    gate.Release();
                }
            }));

            // Prepare all new files away from the live instance. A failed or cancelled network
            // transfer must not leave a mixture of two build revisions in the player's folder.
            var transactionName = "sync-" + Guid.NewGuid().ToString("N");
            var transactionRoot = SafeInstancePath(root, MetaFolder + "/" + transactionName, allowReserved: true);
            var stagedRelativeRoot = MetaFolder + "/" + transactionName + "/new";
            var backupRelativeRoot = MetaFolder + "/" + transactionName + "/backup";
            var stagedRoot = SafeInstancePath(root, stagedRelativeRoot, allowReserved: true);
            var backupRoot = SafeInstancePath(root, backupRelativeRoot, allowReserved: true);
            var keepRecoveryFiles = false;
            try
            {
                foreach (var file in plan.Downloads)
                {
                    ct.ThrowIfCancellationRequested();
                    var cached = CachePath(cacheDir, file.Sha1);
                    var staged = SafeInstancePath(root, stagedRelativeRoot + "/" + file.Path, allowReserved: true);
                    Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                    File.Copy(cached, staged);
                }

                var moved = new List<(string Target, string? Backup, bool Installed)>();
                try
                {
                    foreach (var file in plan.Downloads)
                    {
                        ct.ThrowIfCancellationRequested();
                        var target = SafeInstancePath(root, file.Path);
                        var staged = SafeInstancePath(root, stagedRelativeRoot + "/" + file.Path, allowReserved: true);
                        var backup = SafeInstancePath(root, backupRelativeRoot + "/" + file.Path, allowReserved: true);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        if (File.Exists(target))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                            File.Move(target, backup);
                        }
                        try
                        {
                            File.Move(staged, target);
                            moved.Add((target, File.Exists(backup) ? backup : null, true));
                        }
                        catch
                        {
                            if (File.Exists(backup))
                            {
                                try { File.Move(backup, target); }
                                catch (Exception restoreError)
                                {
                                    keepRecoveryFiles = true;
                                    throw new AggregateException($"Не удалось восстановить {file.Path}; резервная копия сохранена: {backup}", restoreError);
                                }
                            }
                            throw;
                        }
                    }

                    foreach (var path in plan.Deletions)
                    {
                        ct.ThrowIfCancellationRequested();
                        var target = SafeInstancePath(root, path);
                        if (!File.Exists(target))
                            continue;
                        var backup = SafeInstancePath(root, backupRelativeRoot + "/" + path, allowReserved: true);
                        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                        File.Move(target, backup);
                        moved.Add((target, backup, false));
                    }

                    foreach (var file in plan.Downloads)
                    {
                        index.Remember(file.Path, file.Sha1);
                        log?.Invoke($"[Lumora] Обновлён {file.Path}");
                    }
                    foreach (var path in plan.Deletions)
                    {
                        index.Forget(path);
                        log?.Invoke($"[Lumora] Удалён {path}");
                    }
                    index.Save();
                }
                catch (Exception failure)
                {
                    var rollbackErrors = new List<Exception>();
                    foreach (var change in moved.AsEnumerable().Reverse())
                    {
                        try
                        {
                            if (change.Installed && File.Exists(change.Target))
                                File.Delete(change.Target);
                            if (change.Backup is not null && File.Exists(change.Backup))
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(change.Target)!);
                                File.Move(change.Backup, change.Target, overwrite: true);
                            }
                        }
                        catch (Exception rollbackError)
                        {
                            rollbackErrors.Add(rollbackError);
                        }
                    }

                    if (rollbackErrors.Count > 0)
                    {
                        keepRecoveryFiles = true;
                        throw new AggregateException($"Синхронизация не завершилась и не все файлы удалось восстановить. Резервные копии сохранены: {backupRoot}", [failure, .. rollbackErrors]);
                    }
                    throw;
                }
            }
            finally
            {
                if (!keepRecoveryFiles)
                {
                    try { Directory.Delete(transactionRoot, recursive: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            reportProgress?.Invoke(total, total, Interlocked.Read(ref networkBytes), Volatile.Read(ref cachedFiles), summary);
        }
        else
            reportProgress?.Invoke(0, 0, 0, 0, $"Файлы уже актуальны; удалено {plan.Deletions.Count}");

    }

    private static string SafeInstancePath(string root, string relativePath, bool allowReserved = false)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidDataException($"Путь сборки «{relativePath}» должен быть относительным.");

        var normalized = relativePath.Replace('\\', '/');
        var segments = normalized.Split('/');
        if (!string.Equals(normalized, relativePath, StringComparison.Ordinal)
            || segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.Trim() != segment
                || segment.Contains(':') || segment.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 || segment.Any(char.IsControl)))
            throw new InvalidDataException($"Небезопасный путь сборки: «{relativePath}».");
        if (!allowReserved && ReservedPaths.Contains(segments[0]))
            throw new InvalidDataException($"Манифест сборки не может изменять зарезервированные данные «{segments[0]}».");

        var fullRoot = Path.GetFullPath(root);
        var rootPrefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(segments)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(rootPrefix, comparison))
            throw new InvalidDataException($"Путь сборки «{relativePath}» выходит из папки игры.");

        var current = fullRoot;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { break; }
            catch (DirectoryNotFoundException) { break; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Путь сборки «{relativePath}» проходит через ссылку или junction, синхронизация остановлена.");
        }
        return fullPath;
    }

    private static string CachePath(string cacheRoot, string sha1)
    {
        if (sha1.Length != 40 || !sha1.All(Uri.IsHexDigit))
            throw new InvalidDataException("Манифест сборки содержит некорректный SHA-1.");
        var normalized = sha1.ToLowerInvariant();
        return SafeInstancePath(cacheRoot, normalized[..2] + "/" + normalized);
    }

    private static SemaphoreSlim CacheGate(string sha1)
    {
        var stripe = StringComparer.OrdinalIgnoreCase.GetHashCode(sha1) & int.MaxValue;
        return CacheGates[stripe % CacheGates.Length];
    }

    private static IEnumerable<string> EnumerateStrictFiles(string root, string directory)
    {
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var current))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (Directory.Exists(entry))
                    pending.Push(entry);
                else if (File.Exists(entry))
                    yield return Path.GetRelativePath(root, entry).Replace('\\', '/');
            }
        }
    }
}
