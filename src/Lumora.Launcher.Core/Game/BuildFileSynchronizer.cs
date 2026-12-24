using Lumora.Contracts;
using Lumora.Launcher.Core.Api;
using Lumora.Launcher.Core.Services;
using Lumora.Launcher.Core.Settings;
using Lumora.Shared.Sync;
using System.Text.Json;

namespace Lumora.Launcher.Core.Game;

/// <summary>Synchronizes a build manifest into its instance using hashes and a shared content-addressed cache.</summary>
internal sealed class BuildFileSynchronizer(
    LumoraApiClient api,
    SettingsStore store,
    Func<LauncherSettings> settings)
{
    private const string MetaFolder = ".lumora";
    private const int MaxTransactionOperations = 100_000;
    private const int MaxManifestFiles = 100_000;
    private const int MaxManifestPathCharacters = 4096;
    private const int MaxTransactionPathCharacters = 2_000_000;
    private const int MaxTransactionJournalBytes = 16 * 1024 * 1024;
    private static readonly SemaphoreSlim[] CacheGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly SemaphoreSlim[] InstanceGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly HashSet<string> ReservedPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "saves", "screenshots", "logs", "crash-reports", "servers.dat", "launcher_profiles.json", MetaFolder,
    };

    private sealed record SyncJournal(int Version, string Phase, string[] Downloads, string[] Deletions, string[] OriginalFiles);

    public async Task SyncAsync(AccountSession session, BuildManifestDto manifest, InstanceSettings instance,
        Action<long, long, long, int, string>? reportProgress, Action<string>? log, CancellationToken ct)
    {
        var currentSettings = settings();
        var root = store.Paths.InstanceDirectory(currentSettings, manifest.Id);
        var instanceGate = InstanceGate(root);
        await instanceGate.WaitAsync(ct);
        try
        {
            await SyncLockedAsync(session, manifest, instance, reportProgress, log, currentSettings, root, ct);
        }
        finally
        {
            instanceGate.Release();
        }
    }

    private async Task SyncLockedAsync(AccountSession session, BuildManifestDto manifest, InstanceSettings instance,
        Action<long, long, long, int, string>? reportProgress, Action<string>? log,
        LauncherSettings currentSettings, string root, CancellationToken ct)
    {
        EnsureNoReparseAncestors(root);
        Directory.CreateDirectory(root);
        var indexPath = SafeInstancePath(root, MetaFolder + "/files.json", allowReserved: true);
        RecoverInterruptedTransactions(root, indexPath, log);
        var index = new FileHashIndex(root, indexPath);

        if (manifest.Files is null || manifest.SyncRules is null
            || manifest.Files.Any(file => file is null)
            || manifest.SyncRules.Any(rule => rule is null))
            throw new InvalidDataException("Манифест не содержит корректные списки файлов и правил синхронизации.");
        if (manifest.Files.Count > MaxManifestFiles)
            throw new InvalidDataException($"Манифест содержит более {MaxManifestFiles} файлов.");
        if (manifest.SyncRules.Count > MaxManifestFiles)
            throw new InvalidDataException($"Манифест содержит более {MaxManifestFiles} правил синхронизации.");
        if (manifest.Files.Any(file => file.Size < 0))
            throw new InvalidDataException("В манифесте сборки указан отрицательный размер файла.");

        var manifestPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(file.Path) || file.Path.Length > MaxManifestPathCharacters)
                throw new InvalidDataException($"Путь файла манифеста пустой или длиннее {MaxManifestPathCharacters} символов.");
            _ = SafeInstancePath(root, file.Path);
            if (!manifestPaths.Add(file.Path))
                throw new InvalidDataException($"Манифест содержит повторный путь файла: {file.Path}.");
        }
        foreach (var path in manifestPaths)
        {
            for (var separator = path.IndexOf('/'); separator >= 0; separator = path.IndexOf('/', separator + 1))
                if (manifestPaths.Contains(path[..separator]))
                    throw new InvalidDataException($"Путь файла манифеста конфликтует с вложенным путём: {path}.");
        }
        foreach (var rule in manifest.SyncRules)
            _ = SafeInstancePath(root, rule.Path);

        var strictContents = new List<string>();
        var strictEntriesScanned = 0;
        foreach (var rule in manifest.SyncRules.Where(r => r.Policy == SyncPolicy.Strict))
        {
            ct.ThrowIfCancellationRequested();
            var dir = SafeInstancePath(root, rule.Path);
            if (Directory.Exists(dir))
            {
                var remainingEntries = MaxManifestFiles - strictEntriesScanned;
                var (files, entriesScanned) = EnumerateStrictFiles(root, dir, remainingEntries, ct);
                strictContents.AddRange(files);
                strictEntriesScanned += entriesScanned;
            }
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
                    var hashGate = CacheGate(file.Sha1);
                    await hashGate.WaitAsync(ct);
                    try
                    {
                        var cached = CachePath(cacheDir, file.Sha1);
                        if (!File.Exists(cached) || !FileHashIndex.FileSha1(cached).Equals(file.Sha1, StringComparison.OrdinalIgnoreCase))
                        {
                            await api.DownloadAsync(file.Url, cached, session, networkProgress, ct,
                                resumedBytes: bytes, maxBytes: file.Size);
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
            var backupRoot = SafeInstancePath(root, backupRelativeRoot, allowReserved: true);
            var keepRecoveryFiles = false;
            try
            {
                Directory.CreateDirectory(transactionRoot);
                var journal = new SyncJournal(1, "preparing", plan.Downloads.Select(file => file.Path).ToArray(),
                    plan.Deletions.ToArray(), []);
                WriteJournal(transactionRoot, journal);
                foreach (var file in plan.Downloads)
                {
                    ct.ThrowIfCancellationRequested();
                    var hashGate = CacheGate(file.Sha1);
                    await hashGate.WaitAsync(ct);
                    try
                    {
                        var cached = CachePath(cacheDir, file.Sha1);
                        var staged = SafeInstancePath(root, stagedRelativeRoot + "/" + file.Path, allowReserved: true);
                        Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                        File.Copy(cached, staged);
                    }
                    finally
                    {
                        hashGate.Release();
                    }
                }
                var originalFiles = plan.Downloads
                    .Where(file => File.Exists(SafeInstancePath(root, file.Path)))
                    .Select(file => file.Path)
                    .ToArray();
                journal = journal with { Phase = "applying", OriginalFiles = originalFiles };
                WriteJournal(transactionRoot, journal);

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
                    WriteJournal(transactionRoot, journal with { Phase = "committed" });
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
                    DeleteRegularFileIfPresent(indexPath);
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

    private static void RecoverInterruptedTransactions(string root, string indexPath, Action<string>? log)
    {
        var metaRoot = SafeInstancePath(root, MetaFolder, allowReserved: true);
        if (!Directory.Exists(metaRoot))
            return;
        if ((File.GetAttributes(metaRoot) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Папка метаданных синхронизации перенаправлена ссылкой.");

        foreach (var transactionRoot in Directory.EnumerateDirectories(metaRoot, "sync-*", SearchOption.TopDirectoryOnly))
        {
            if ((File.GetAttributes(transactionRoot) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Незавершённая транзакция синхронизации перенаправлена ссылкой.");
            var directoryName = Path.GetFileName(transactionRoot);
            if (!directoryName.StartsWith("sync-", StringComparison.Ordinal)
                || !Guid.TryParseExact(directoryName[5..], "N", out _))
                throw new InvalidDataException("Найден каталог незнакомого формата в журнале синхронизации.");

            var journalPath = Path.Combine(transactionRoot, "journal.json");
            if (!File.Exists(journalPath))
            {
                // The transaction folder is created before any target file can be moved.
                Directory.Delete(transactionRoot, recursive: true);
                continue;
            }
            if ((File.GetAttributes(journalPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("Журнал незавершённой синхронизации является ссылкой или каталогом.");
            byte[] journalBytes;
            using (var stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length is < 1 or > MaxTransactionJournalBytes)
                    throw new InvalidDataException("Размер журнала незавершённой синхронизации недопустим.");
                journalBytes = new byte[(int)stream.Length];
                stream.ReadExactly(journalBytes);
                if (stream.ReadByte() != -1)
                    throw new InvalidDataException("Размер журнала незавершённой синхронизации изменился во время чтения.");
            }
            var journal = JsonSerializer.Deserialize<SyncJournal>(journalBytes);
            if (journal is null || journal.Version != 1 || journal.Downloads is null || journal.Deletions is null
                || journal.OriginalFiles is null)
                throw new InvalidDataException("Журнал незавершённой синхронизации повреждён.");

            if (journal.Phase == "committed")
            {
                Directory.Delete(transactionRoot, recursive: true);
                log?.Invoke("[Lumora] Завершена очистка уже зафиксированной синхронизации.");
                continue;
            }
            if (journal.Phase == "rolledback")
            {
                Directory.Delete(transactionRoot, recursive: true);
                log?.Invoke("[Lumora] Завершена очистка восстановленной синхронизации.");
                continue;
            }
            if (journal.Phase == "preparing")
            {
                Directory.Delete(transactionRoot, recursive: true);
                log?.Invoke("[Lumora] Удалены временные файлы незавершённой подготовки обновления.");
                continue;
            }
            if (journal.Phase != "applying")
                throw new InvalidDataException("Фаза журнала незавершённой синхронизации неизвестна.");
            ValidateJournalBounds(journal);

            var relativeTransactionRoot = MetaFolder + "/" + directoryName;
            var originalFiles = journal.OriginalFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in journal.Downloads.Reverse())
            {
                var target = SafeInstancePath(root, path);
                var staged = SafeInstancePath(root, relativeTransactionRoot + "/new/" + path, allowReserved: true);
                var backup = SafeInstancePath(root, relativeTransactionRoot + "/backup/" + path, allowReserved: true);
                if (File.Exists(backup))
                {
                    if (Directory.Exists(target))
                        throw new InvalidDataException($"Нельзя восстановить файл синхронизации поверх каталога: {path}");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(backup, target, overwrite: true);
                }
                else if (originalFiles.Contains(path))
                {
                    if (!File.Exists(target))
                        throw new InvalidDataException($"Не найдена резервная копия исходного файла синхронизации: {path}");
                }
                else if (!File.Exists(staged) && File.Exists(target))
                    File.Delete(target);
            }
            foreach (var path in journal.Deletions.Reverse())
            {
                var target = SafeInstancePath(root, path);
                var backup = SafeInstancePath(root, relativeTransactionRoot + "/backup/" + path, allowReserved: true);
                if (!File.Exists(backup))
                    continue;
                if (Directory.Exists(target))
                    throw new InvalidDataException($"Нельзя восстановить удалённый файл поверх каталога: {path}");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(backup, target, overwrite: true);
            }
            DeleteRegularFileIfPresent(indexPath);
            WriteJournal(transactionRoot, journal with { Phase = "rolledback" });
            Directory.Delete(transactionRoot, recursive: true);
            log?.Invoke("[Lumora] Восстановлены файлы до прерванного обновления сборки.");
        }
    }

    private static void ValidateJournalBounds(SyncJournal journal)
    {
        var downloadPaths = journal.Downloads.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (journal.Downloads.Length + journal.Deletions.Length > MaxTransactionOperations
            || journal.Downloads.Concat(journal.Deletions).Any(path => string.IsNullOrWhiteSpace(path) || path.Length > 4096)
            || journal.OriginalFiles.Any(path => !downloadPaths.Contains(path)))
            throw new InvalidDataException("Журнал незавершённой синхронизации превышает допустимый размер.");
        var allPaths = journal.Downloads.Concat(journal.Deletions).ToArray();
        if (allPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != allPaths.Length)
            throw new InvalidDataException("Журнал незавершённой синхронизации содержит повторяющиеся пути.");
        if (journal.OriginalFiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != journal.OriginalFiles.Length)
            throw new InvalidDataException("Журнал незавершённой синхронизации содержит повторяющиеся исходные пути.");
        var pathCharacters = allPaths.Concat(journal.OriginalFiles).Sum(path => (long)path.Length);
        if (pathCharacters > MaxTransactionPathCharacters)
            throw new InvalidDataException("Слишком много данных путей в журнале незавершённой синхронизации.");
    }

    private static void WriteJournal(string transactionRoot, SyncJournal journal)
    {
        ValidateJournalBounds(journal);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(journal);
        if (bytes.Length > MaxTransactionJournalBytes)
            throw new InvalidDataException("Журнал транзакции синхронизации превышает допустимый размер.");
        var path = Path.Combine(transactionRoot, "journal.json");
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void DeleteRegularFileIfPresent(string path)
    {
        if (!File.Exists(path))
            return;
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return;
        File.Delete(path);
    }

    private static string SafeInstancePath(string root, string relativePath, bool allowReserved = false)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidDataException($"Путь сборки «{relativePath}» должен быть относительным.");

        var normalized = relativePath.Replace('\\', '/');
        var segments = normalized.Split('/');
        if (!string.Equals(normalized, relativePath, StringComparison.Ordinal)
            || segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.Trim() != segment
                || segment[^1] == '.' || IsWindowsDeviceName(segment)
                || segment.Contains(':') || segment.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 || segment.Any(char.IsControl)))
            throw new InvalidDataException($"Небезопасный путь сборки: «{relativePath}».");
        if (!allowReserved && ReservedPaths.Contains(segments[0]))
            throw new InvalidDataException($"Манифест сборки не может изменять зарезервированные данные «{segments[0]}».");

        var fullRoot = Path.GetFullPath(root);
        EnsureNoReparseAncestors(fullRoot);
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

    private static bool IsWindowsDeviceName(string segment)
    {
        var name = segment.Split('.', 2)[0];
        if (name.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || name.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return true;

        return name.Length == 4
            && (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && name[3] is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3';
    }

    private static void EnsureNoReparseAncestors(string path)
    {
        var current = new DirectoryInfo(path);
        while (current is not null)
        {
            try
            {
                if ((File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Папка синхронизации проходит через ссылку или junction: {current.FullName}");
            }
            catch (FileNotFoundException)
            {
                // The build root is created before path validation; higher ancestors may be absent on unusual mounts.
            }
            catch (DirectoryNotFoundException)
            {
                // The build root is created before path validation; higher ancestors may be absent on unusual mounts.
            }
            current = current.Parent;
        }
    }

    private static string CachePath(string cacheRoot, string sha1)
    {
        if (sha1.Length != 40 || !sha1.All(Uri.IsHexDigit))
            throw new InvalidDataException("Манифест сборки содержит некорректный SHA-1.");
        var normalized = sha1.ToLowerInvariant();
        var relativePath = normalized[..2] + "/" + normalized;
        var target = Path.GetFullPath(Path.Combine(cacheRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

        // A corrupt final cache entry can be discarded safely. Parent links remain a hard error:
        // following one could redirect cache reads or writes outside the configured cache root.
        _ = SafeInstancePath(cacheRoot, normalized[..2], allowReserved: true);
        if (TryGetAttributes(target, out var attributes))
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((attributes & FileAttributes.Directory) != 0)
                    Directory.Delete(target, recursive: false);
                else
                    System.IO.File.Delete(target);
            }
            else if ((attributes & FileAttributes.Directory) != 0)
                throw new InvalidDataException("Файл кэша сборки оказался каталогом.");
        }

        return SafeInstancePath(cacheRoot, relativePath, allowReserved: true);
    }

    private static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = System.IO.File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            attributes = default;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    private static SemaphoreSlim CacheGate(string sha1)
    {
        var stripe = StringComparer.OrdinalIgnoreCase.GetHashCode(sha1) & int.MaxValue;
        return CacheGates[stripe % CacheGates.Length];
    }

    private static SemaphoreSlim InstanceGate(string root)
    {
        var hash = (StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFullPath(root)) & int.MaxValue) % InstanceGates.Length;
        return InstanceGates[hash];
    }

    internal static (List<string> Files, int EntriesScanned) EnumerateStrictFiles(
        string root, string directory, int maxEntries, CancellationToken ct)
    {
        if (maxEntries <= 0)
            throw new InvalidDataException("Слишком много файлов и папок для безопасной проверки строгих правил синхронизации.");
        var pending = new Stack<string>();
        var files = new List<string>();
        var entriesScanned = 0;
        pending.Push(directory);
        while (pending.TryPop(out var current))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                ct.ThrowIfCancellationRequested();
                if (++entriesScanned > maxEntries)
                    throw new InvalidDataException("Строгая папка синхронизации содержит слишком много файлов и папок.");
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (Directory.Exists(entry))
                    pending.Push(entry);
                else if (File.Exists(entry))
                    files.Add(Path.GetRelativePath(root, entry).Replace('\\', '/'));
            }
        }
        return (files, entriesScanned);
    }
}
