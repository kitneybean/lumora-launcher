using System.Text.Json;
using Lumora.Shared.Sync;

namespace Lumora.Launcher.Tests;

public sealed class FileHashIndexTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lumora-hash-index-").FullName;

    [Fact]
    public async Task Oversized_index_is_ignored_and_file_hash_is_recomputed()
    {
        var indexPath = Path.Combine(_root, ".lumora", "files.json");
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        await File.WriteAllTextAsync(indexPath, new string('x', 8 * 1024 * 1024 + 1));
        var relativePath = "mods/example.jar";
        var filePath = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllBytesAsync(filePath, "verified mod bytes"u8.ToArray());

        var index = new FileHashIndex(_root, indexPath);

        Assert.Equal(FileHashIndex.FileSha1(filePath), index.Sha1Of(relativePath));
    }

    [Fact]
    public async Task Invalid_cached_hash_is_discarded_even_when_size_and_timestamp_match()
    {
        var indexPath = Path.Combine(_root, ".lumora", "files.json");
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        var relativePath = "mods/example.jar";
        var filePath = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllBytesAsync(filePath, "valid bytes"u8.ToArray());
        var file = new FileInfo(filePath);
        var corruptEntry = new Dictionary<string, object>
        {
            [relativePath] = new { Size = file.Length, ModifiedTicks = file.LastWriteTimeUtc.Ticks, CreatedTicks = file.CreationTimeUtc.Ticks, Sha1 = "not-a-sha1" },
        };
        await File.WriteAllTextAsync(indexPath, JsonSerializer.Serialize(corruptEntry));

        var index = new FileHashIndex(_root, indexPath);

        Assert.Equal(FileHashIndex.FileSha1(filePath), index.Sha1Of(relativePath));
    }

    [Fact]
    public async Task Creation_time_mismatch_invalidates_hash_cache_when_size_and_last_write_time_match()
    {
        var indexPath = Path.Combine(_root, ".lumora", "files.json");
        Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
        var relativePath = "mods/replaced.jar";
        var filePath = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllBytesAsync(filePath, "valid payload"u8.ToArray());
        var file = new FileInfo(filePath);

        var entry = new Dictionary<string, object>
        {
            [relativePath] = new
            {
                Size = file.Length,
                ModifiedTicks = file.LastWriteTimeUtc.Ticks,
                CreatedTicks = file.CreationTimeUtc.Ticks == long.MaxValue
                    ? file.CreationTimeUtc.Ticks - 1
                    : file.CreationTimeUtc.Ticks + 1,
                Sha1 = new string('0', 40),
            },
        };
        await File.WriteAllTextAsync(indexPath, JsonSerializer.Serialize(entry));

        var index = new FileHashIndex(_root, indexPath);

        Assert.Equal(FileHashIndex.FileSha1(filePath), index.Sha1Of(relativePath));
    }

    [Fact]
    public async Task Saves_and_reloads_a_valid_index()
    {
        var indexPath = Path.Combine(_root, ".lumora", "files.json");
        var relativePath = "mods/example.jar";
        var filePath = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        await File.WriteAllBytesAsync(filePath, "valid bytes"u8.ToArray());
        var expected = FileHashIndex.FileSha1(filePath);
        var index = new FileHashIndex(_root, indexPath);
        index.Remember(relativePath, expected);

        index.Save();

        Assert.True(File.Exists(indexPath));
        var reloaded = new FileHashIndex(_root, indexPath);
        Assert.Equal(expected, reloaded.Sha1Of(relativePath));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
