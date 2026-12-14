using System.Net;
using System.Security.Cryptography;
using System.Text;
using Lumora.Contracts;
using Lumora.Launcher.Core.Api;
using Lumora.Launcher.Core.Game;
using Lumora.Launcher.Core.Services;
using Lumora.Launcher.Core.Settings;
using Lumora.Shared.Sync;

namespace Lumora.Launcher.Tests;

public sealed class BuildFileSynchronizerTests : IDisposable
{
    private sealed class FileHandler(IReadOnlyDictionary<string, byte[]> files) : HttpMessageHandler
    {
        public long TransferredBytes { get; private set; }
        public List<string> RequestedHashes { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var hash = request.RequestUri!.Segments[^1];
            RequestedHashes.Add(hash);
            if (!files.TryGetValue(hash, out var bytes))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            TransferredBytes += bytes.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }

    private sealed class BlockingFileHandler(string expectedHash, byte[] payload) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requestCount;

        public Task RequestStarted => _requestStarted.Task;
        public int RequestCount => Volatile.Read(ref _requestCount);
        public void ReleaseResponse() => _releaseResponse.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            _requestStarted.TrySetResult();
            await _releaseResponse.Task.WaitAsync(cancellationToken);
            if (!request.RequestUri!.Segments[^1].Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }
    }

    private readonly string _root = Directory.CreateTempSubdirectory("lumora-sync-revisions").FullName;

    [Fact]
    public async Task Second_revision_transfers_only_changed_and_added_file_bytes()
    {
        var unchanged = Encoding.UTF8.GetBytes("unchanged shared mod");
        var oldVersion = Encoding.UTF8.GetBytes("old version");
        var newVersion = Encoding.UTF8.GetBytes("replacement mod payload");
        var removed = Encoding.UTF8.GetBytes("removed old mod");
        var added = Encoding.UTF8.GetBytes("new mod");
        var allBytes = new[] { unchanged, oldVersion, newVersion, removed, added };
        var payloads = allBytes.ToDictionary(Sha1, bytes => bytes);
        var handler = new FileHandler(payloads);
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://auth.test", http);
        var settings = new LauncherSettings { DataDirectory = _root, DownloadThreads = 1 };
        var store = new SettingsStore(new LauncherPaths(_root));
        var sync = new BuildFileSynchronizer(api, store, () => settings);
        var buildId = Guid.NewGuid();
        var session = new AccountSession("access", "client", Guid.NewGuid(), "Player", null, false);
        var instance = new InstanceSettings();

        await sync.SyncAsync(session, Manifest(buildId, 1,
        [
            File("mods/unchanged.jar", unchanged),
            File("mods/changed.jar", oldVersion),
            File("mods/removed.jar", removed),
        ]), instance, null, null, CancellationToken.None);

        var firstRevisionBytes = handler.TransferredBytes;
        Assert.Equal((long)unchanged.Length + oldVersion.Length + removed.Length, firstRevisionBytes);
        Assert.Equal(3, handler.RequestedHashes.Count);

        var syncProgress = new List<(long Processed, long Total, long Network, int Cached, string Summary)>();
        await sync.SyncAsync(session, Manifest(buildId, 2,
        [
            File("mods/unchanged.jar", unchanged),
            File("mods/changed.jar", newVersion),
            File("mods/added.jar", added),
        ]), instance, (processed, total, network, cached, summary) =>
            syncProgress.Add((processed, total, network, cached, summary)), null, CancellationToken.None);

        var secondRevisionBytes = handler.TransferredBytes - firstRevisionBytes;
        Assert.Equal((long)newVersion.Length + added.Length, secondRevisionBytes);
        Assert.Equal(5, handler.RequestedHashes.Count);
        Assert.Equal(new[] { Sha1(unchanged), Sha1(oldVersion), Sha1(removed), Sha1(newVersion), Sha1(added) }, handler.RequestedHashes);

        Assert.NotEmpty(syncProgress);
        Assert.All(syncProgress, p => Assert.InRange(p.Processed, 0, p.Total));
        var finalProgress = syncProgress[^1];
        Assert.Equal((long)newVersion.Length + added.Length, finalProgress.Total);
        Assert.Equal(finalProgress.Total, finalProgress.Processed);
        Assert.Equal(secondRevisionBytes, finalProgress.Network);
        Assert.Equal(0, finalProgress.Cached);
        Assert.Contains("Изменено 2 файлов", finalProgress.Summary);

        var instanceRoot = store.Paths.InstanceDirectory(settings, buildId);
        Assert.Equal(unchanged, await System.IO.File.ReadAllBytesAsync(Path.Combine(instanceRoot, "mods", "unchanged.jar")));
        Assert.Equal(newVersion, await System.IO.File.ReadAllBytesAsync(Path.Combine(instanceRoot, "mods", "changed.jar")));
        Assert.Equal(added, await System.IO.File.ReadAllBytesAsync(Path.Combine(instanceRoot, "mods", "added.jar")));
        Assert.False(System.IO.File.Exists(Path.Combine(instanceRoot, "mods", "removed.jar")));
    }

    [Fact]
    public async Task Concurrent_build_syncs_download_shared_content_once()
    {
        var payload = Encoding.UTF8.GetBytes("content shared by two builds");
        var hash = Sha1(payload);
        var handler = new BlockingFileHandler(hash, payload);
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://auth.test", http);
        var settings = new LauncherSettings { DataDirectory = _root, DownloadThreads = 2 };
        var store = new SettingsStore(new LauncherPaths(_root));
        var sync = new BuildFileSynchronizer(api, store, () => settings);
        var firstBuild = Guid.NewGuid();
        var secondBuild = Guid.NewGuid();
        var session = new AccountSession("access", "client", Guid.NewGuid(), "Player", null, false);
        var manifest = (Guid id) => Manifest(id, 1, [File("mods/shared.jar", payload)]);

        var firstSync = sync.SyncAsync(session, manifest(firstBuild), new InstanceSettings(), null, null, CancellationToken.None);
        await handler.RequestStarted.WaitAsync(TimeSpan.FromSeconds(5));

        var secondSync = sync.SyncAsync(session, manifest(secondBuild), new InstanceSettings(), null, null, CancellationToken.None);
        var secondRoot = store.Paths.InstanceDirectory(settings, secondBuild);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!Directory.Exists(secondRoot) && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        var secondSyncStarted = Directory.Exists(secondRoot);

        try
        {
            // Keep the first transfer in flight while the second build reaches the shared cache.
            await Task.Delay(50);
        }
        finally
        {
            handler.ReleaseResponse();
        }

        await Task.WhenAll(firstSync, secondSync).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(secondSyncStarted);
        Assert.Equal(1, handler.RequestCount);
        foreach (var buildId in new[] { firstBuild, secondBuild })
        {
            var path = Path.Combine(store.Paths.InstanceDirectory(settings, buildId), "mods", "shared.jar");
            Assert.Equal(payload, await System.IO.File.ReadAllBytesAsync(path));
        }
    }

    [Fact]
    public async Task Renamed_file_uses_content_cache_and_removes_old_path()
    {
        var payload = Encoding.UTF8.GetBytes("same content, new path");
        var hash = Sha1(payload);
        var handler = new FileHandler(new Dictionary<string, byte[]> { [hash] = payload });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://auth.test", http);
        var settings = new LauncherSettings { DataDirectory = _root, DownloadThreads = 1 };
        var store = new SettingsStore(new LauncherPaths(_root));
        var sync = new BuildFileSynchronizer(api, store, () => settings);
        var buildId = Guid.NewGuid();
        var session = new AccountSession("access", "client", Guid.NewGuid(), "Player", null, false);
        var instance = new InstanceSettings();
        var first = Manifest(buildId, 1, [File("mods/old-name.jar", payload)]);
        var renamed = Manifest(buildId, 2, [File("mods/new-name.jar", payload)]);

        await sync.SyncAsync(session, first, instance, null, null, CancellationToken.None);
        var transferredAfterFirst = handler.TransferredBytes;
        await sync.SyncAsync(session, renamed, instance, null, null, CancellationToken.None);

        var root = store.Paths.InstanceDirectory(settings, buildId);
        Assert.Equal((long)payload.Length, transferredAfterFirst);
        Assert.Equal(transferredAfterFirst, handler.TransferredBytes);
        Assert.Single(handler.RequestedHashes);
        Assert.False(System.IO.File.Exists(Path.Combine(root, "mods", "old-name.jar")));
        Assert.Equal(payload, await System.IO.File.ReadAllBytesAsync(Path.Combine(root, "mods", "new-name.jar")));
    }

    [Fact]
    public async Task Corrupt_content_cache_is_redownloaded_before_sync_commit()
    {
        var payload = Encoding.UTF8.GetBytes("verified build payload");
        var hash = Sha1(payload);
        var handler = new FileHandler(new Dictionary<string, byte[]> { [hash] = payload });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://auth.test", http);
        var settings = new LauncherSettings { DataDirectory = _root, DownloadThreads = 1 };
        var store = new SettingsStore(new LauncherPaths(_root));
        var sync = new BuildFileSynchronizer(api, store, () => settings);
        var buildId = Guid.NewGuid();
        var session = new AccountSession("access", "client", Guid.NewGuid(), "Player", null, false);
        var instance = new InstanceSettings();
        var manifest = Manifest(buildId, 1, [File("mods/a.jar", payload)]);

        await sync.SyncAsync(session, manifest, instance, null, null, CancellationToken.None);
        var root = store.Paths.InstanceDirectory(settings, buildId);
        System.IO.File.Delete(Path.Combine(root, "mods", "a.jar"));
        var cached = Path.Combine(store.Paths.FileCacheDirectory(settings), hash[..2], hash);
        await System.IO.File.WriteAllTextAsync(cached, "corrupt");

        await sync.SyncAsync(session, manifest, instance, null, null, CancellationToken.None);

        Assert.Equal((long)payload.Length * 2, handler.TransferredBytes);
        Assert.Equal(2, handler.RequestedHashes.Count);
        Assert.Equal(payload, await System.IO.File.ReadAllBytesAsync(Path.Combine(root, "mods", "a.jar")));
        Assert.Equal(hash, FileHashIndex.FileSha1(cached));
    }

    [Fact]
    public async Task Optional_file_toggle_removes_and_restores_content_from_cache()
    {
        var payload = Encoding.UTF8.GetBytes("optional file");
        var hash = Sha1(payload);
        var handler = new FileHandler(new Dictionary<string, byte[]> { [hash] = payload });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://auth.test", http);
        var settings = new LauncherSettings { DataDirectory = _root, DownloadThreads = 1 };
        var store = new SettingsStore(new LauncherPaths(_root));
        var sync = new BuildFileSynchronizer(api, store, () => settings);
        var buildId = Guid.NewGuid();
        var session = new AccountSession("access", "client", Guid.NewGuid(), "Player", null, false);
        var instance = new InstanceSettings();
        var path = "mods/optional.jar";
        var manifest = Manifest(buildId, 1, [File(path, payload, FileInstallMode.OptionalOn)]);
        var localPath = Path.Combine(store.Paths.InstanceDirectory(settings, buildId), "mods", "optional.jar");

        await sync.SyncAsync(session, manifest, instance, null, null, CancellationToken.None);
        var firstTransfer = handler.TransferredBytes;
        Assert.True(System.IO.File.Exists(localPath));

        instance.OptionalFiles[path] = false;
        await sync.SyncAsync(session, manifest, instance, null, null, CancellationToken.None);
        Assert.False(System.IO.File.Exists(localPath));

        instance.OptionalFiles[path] = true;
        await sync.SyncAsync(session, manifest, instance, null, null, CancellationToken.None);

        Assert.Equal(firstTransfer, handler.TransferredBytes);
        Assert.Single(handler.RequestedHashes);
        Assert.Equal(payload, await System.IO.File.ReadAllBytesAsync(localPath));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static string Sha1(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));

    private static BuildFileDto File(string path, byte[] bytes, FileInstallMode mode = FileInstallMode.Required) =>
        new(path, Sha1(bytes), bytes.Length, "https://auth.test/api/launcher/files/" + Sha1(bytes), mode, null);

    private static BuildManifestDto Manifest(Guid id, int revision, IReadOnlyList<BuildFileDto> files) =>
        new(id, "test pack", revision, "1.21.1", LoaderType.Vanilla, null, 21, 4096, [], files,
            [new SyncRuleDto("mods", SyncPolicy.Strict)], []);
}
