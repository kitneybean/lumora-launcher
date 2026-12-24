using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Lumora.Launcher.Core.Diagnostics;

namespace Lumora.Launcher.App.Services;

/// <summary>Creates a bounded support archive without settings, account data, or credentials.</summary>
internal static class DiagnosticsArchive
{
    private const int MaxFiles = 10;
    private const int MaxCandidateFiles = 4096;
    private const int MaxFileBytes = 5 * 1024 * 1024;
    private const int MaxTotalBytes = 20 * 1024 * 1024;

    public static async Task CreateAsync(string logsDirectory, string destination, Version launcherVersion, IEnumerable<string>? additionalLogFiles = null)
    {
        if (IsReparsePoint(logsDirectory))
            throw new InvalidDataException("Каталог журналов перенаправлен ссылкой; пакет диагностики не создан.");
        Directory.CreateDirectory(logsDirectory);
        if (IsReparsePoint(logsDirectory))
            throw new InvalidDataException("Каталог журналов перенаправлен ссылкой; пакет диагностики не создан.");
        var candidates = new List<(FileInfo File, string EntryName)>();
        var candidatePaths = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
        var candidateEntryNames = new HashSet<string>(StringComparer.Ordinal);
        var candidateCountExceeded = false;
        var inspectedCandidateCount = 0;
        var candidatePathsToInspect = (additionalLogFiles ?? [])
            .Select(path => (Path: path, EntryName: $"updates/{Path.GetFileName(path)}"))
            .Concat(Directory.EnumerateFiles(logsDirectory, "*.log", SearchOption.TopDirectoryOnly)
                .Select(path => (Path: path, EntryName: $"logs/{Path.GetFileName(path)}")));
        foreach (var (path, requestedEntryName) in candidatePathsToInspect)
        {
            var entryName = requestedEntryName;
            if (inspectedCandidateCount == MaxCandidateFiles)
            {
                candidateCountExceeded = true;
                break;
            }
            inspectedCandidateCount++;
            if (!candidatePaths.Add(Path.GetFullPath(path)) || !IsSafeRegularFile(path))
                continue;
            if (!candidateEntryNames.Add(entryName))
            {
                var directory = Path.GetDirectoryName(entryName)?.Replace('\\', '/') ?? "logs";
                var name = Path.GetFileNameWithoutExtension(entryName);
                var extension = Path.GetExtension(entryName);
                entryName = $"{directory}/{name}-{inspectedCandidateCount}{extension}";
                candidateEntryNames.Add(entryName);
            }
            candidates.Add((new FileInfo(path), entryName));
        }
        var selected = candidates.OrderBy(candidate => candidate.EntryName.StartsWith("updates/", StringComparison.Ordinal) ? 0 : 1)
            .ThenByDescending(candidate => candidate.File.LastWriteTimeUtc)
            .Take(MaxFiles)
            .ToArray();
        var included = new List<object>();
        var usedBytes = 0;

        var destinationCreated = false;
        try
        {
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true);
            destinationCreated = true;
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
            {
                foreach (var candidate in selected)
                {
                    var file = candidate.File;
                    var allowance = Math.Min(MaxFileBytes, MaxTotalBytes - usedBytes);
                    if (allowance <= 0)
                        break;

                    var (content, truncated) = await ReadTailAsync(file.FullName, allowance);
                    var text = Encoding.UTF8.GetString(content);
                    var redacted = DiagnosticLogRedactor.Redact(text);
                    var bytes = Encoding.UTF8.GetBytes(redacted);
                    // Redaction markers can enlarge the file slightly; enforce the aggregate ZIP input cap.
                    if (bytes.Length > allowance)
                        bytes = bytes[^allowance..];

                    var entry = archive.CreateEntry(candidate.EntryName, CompressionLevel.Fastest);
                    await using (var stream = entry.Open())
                        await stream.WriteAsync(bytes);
                    usedBytes += bytes.Length;
                    included.Add(new { name = Path.GetFileName(file.Name), archivePath = candidate.EntryName,
                        originalBytes = file.Length, includedBytes = bytes.Length, truncated });
                }

                var metadata = new
                {
                    formatVersion = 1,
                    createdUtc = DateTimeOffset.UtcNow,
                    launcherVersion = launcherVersion.ToString(),
                    operatingSystem = RuntimeInformation.OSDescription,
                    architecture = RuntimeInformation.OSArchitecture.ToString(),
                    runtime = RuntimeInformation.FrameworkDescription,
                    logs = included,
                    candidateSearchTruncated = candidateCountExceeded,
                    limits = new { maxFiles = MaxFiles, maxFileBytes = MaxFileBytes, maxTotalBytes = MaxTotalBytes },
                    redaction = "Credential fields, Authorization values, cookies, JWTs, common GitHub/OpenAI token prefixes, PEM private keys and the current user's home path are masked. Review before sharing."
                };
                var manifest = archive.CreateEntry("diagnostics.json", CompressionLevel.Fastest);
                await using var manifestStream = manifest.Open();
                await JsonSerializer.SerializeAsync(manifestStream, metadata, new JsonSerializerOptions { WriteIndented = true });
            }
        }
        catch
        {
            if (destinationCreated)
            {
                try { File.Delete(destination); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    private static async Task<(byte[] Content, bool Truncated)> ReadTailAsync(string path, int maxBytes)
    {
        if (!IsSafeRegularFile(path))
            throw new InvalidDataException("Файл журналов заменён ссылкой или больше недоступен.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
        var truncated = stream.Length > maxBytes;
        if (truncated)
            stream.Seek(-maxBytes, SeekOrigin.End);
        var buffer = new byte[(int)Math.Min(stream.Length, maxBytes)];
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset));
            if (read == 0) break;
            offset += read;
        }
        if (offset != buffer.Length) Array.Resize(ref buffer, offset);
        if (truncated)
        {
            var newline = Array.IndexOf(buffer, (byte)'\n');
            if (newline >= 0) buffer = buffer[(newline + 1)..];
            var marker = Encoding.UTF8.GetBytes("[Earlier log content omitted due to size limit]\n");
            buffer = marker.Concat(buffer).ToArray();
        }
        return (buffer, truncated);
    }

    private static bool IsSafeRegularFile(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

}
