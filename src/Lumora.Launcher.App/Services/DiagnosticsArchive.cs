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
    private const int MaxFileBytes = 5 * 1024 * 1024;
    private const int MaxTotalBytes = 20 * 1024 * 1024;

    public static async Task CreateAsync(string logsDirectory, string destination, Version launcherVersion, IEnumerable<string>? additionalLogFiles = null)
    {
        Directory.CreateDirectory(logsDirectory);
        var selected = Directory.EnumerateFiles(logsDirectory, "*.log", SearchOption.TopDirectoryOnly)
            .Concat(additionalLogFiles ?? [])
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Take(MaxFiles)
            .ToArray();
        var included = new List<object>();
        var usedBytes = 0;

        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true);
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            foreach (var file in selected)
            {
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

                var entry = archive.CreateEntry($"logs/{Path.GetFileName(file.Name)}", CompressionLevel.Fastest);
                await using (var stream = entry.Open())
                    await stream.WriteAsync(bytes);
                usedBytes += bytes.Length;
                included.Add(new { name = Path.GetFileName(file.Name), originalBytes = file.Length, includedBytes = bytes.Length, truncated });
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
                limits = new { maxFiles = MaxFiles, maxFileBytes = MaxFileBytes, maxTotalBytes = MaxTotalBytes },
                redaction = "Credential fields, Bearer/Basic authorization, cookies, JWTs, common GitHub/OpenAI token prefixes, PEM private keys and the current user's home path are masked. Review before sharing."
            };
            var manifest = archive.CreateEntry("diagnostics.json", CompressionLevel.Fastest);
            await using var manifestStream = manifest.Open();
            await JsonSerializer.SerializeAsync(manifestStream, metadata, new JsonSerializerOptions { WriteIndented = true });
        }
    }

    private static async Task<(byte[] Content, bool Truncated)> ReadTailAsync(string path, int maxBytes)
    {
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

}
