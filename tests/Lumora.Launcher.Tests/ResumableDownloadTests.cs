using System.Net;
using System.Net.Http.Headers;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Lumora.Launcher.Core.Api;

namespace Lumora.Launcher.Tests;

public sealed class ResumableDownloadTests
{
    private sealed class CancelAfterPrefixStream(byte[] prefix) : Stream
    {
        private bool _sentPrefix;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentPrefix)
            {
                _sentPrefix = true;
                prefix.CopyTo(buffer);
                return prefix.Length;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class CancelThenRangeHandler(byte[] prefix, byte[] suffix) : HttpMessageHandler
    {
        public List<long?> RequestedOffsets { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var offset = request.Headers.Range?.Ranges.Single().From;
            RequestedOffsets.Add(offset);
            if (RequestedOffsets.Count == 1)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new CancelAfterPrefixStream(prefix)),
                });

            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(suffix),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(prefix.Length, prefix.Length + suffix.Length - 1,
                prefix.Length + suffix.Length);
            return Task.FromResult(response);
        }
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public RangeHeaderValue? RequestedRange { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedRange = request.Headers.Range;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class TransportFailureHandler(int failures, Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            return Attempts <= failures
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("synthetic TLS handshake failure"))
                : Task.FromResult(respond());
        }
    }

    private sealed class ByteCounter : IProgress<long>
    {
        public long Total { get; private set; }
        public void Report(long value) => Total += value;
    }

    private sealed class LengthlessContent(byte[] payload) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(payload, 0, payload.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static Task WritePartialSourceAsync(string target, string url) => File.WriteAllTextAsync(
        target + ".part.source",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))),
        Encoding.ASCII);

    private static async Task AssertInvalidRangeIsDiscardedAsync(ContentRangeHeaderValue contentRange)
    {
        const string url = "https://files.example/mod.jar";
        var prefix = "existing prefix"u8.ToArray();
        var handler = new CaptureHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent("partial body"u8.ToArray()),
            };
            response.Content.Headers.ContentRange = contentRange;
            return response;
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-range-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "mod.jar");
        await File.WriteAllBytesAsync(target + ".part", prefix);
        await WritePartialSourceAsync(target, url);

        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => api.DownloadAsync(url, target, null, null));

            Assert.False(File.Exists(target + ".part"));
            Assert.False(File.Exists(target + ".part.source"));
            Assert.False(File.Exists(target));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Retries_a_transient_tls_transport_failure_without_weakening_certificate_validation()
    {
        var content = "verified download after a transient TLS failure"u8.ToArray();
        var handler = new TransportFailureHandler(1, () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(content),
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-tls-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "mod.jar");

        try
        {
            await api.DownloadAsync("https://files.example/mod.jar", target, null, null);

            Assert.Equal(2, handler.Attempts);
            Assert.Equal(content, await File.ReadAllBytesAsync(target));
            Assert.False(File.Exists(target + ".part"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Keeps_failing_tls_requests_fatal_after_bounded_retries()
    {
        var handler = new TransportFailureHandler(3, () => throw new InvalidOperationException("response should not be requested"));
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-tls-retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "mod.jar");

        try
        {
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => api.DownloadAsync(
                "https://files.example/mod.jar", target, null, null));

            Assert.Equal("synthetic TLS handshake failure", error.Message);
            Assert.Equal(3, handler.Attempts);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Resumes_partial_file_with_range_and_counts_only_transferred_bytes()
    {
        var content = "unchanged prefix and downloaded suffix"u8.ToArray();
        var prefix = content[..14];
        var suffix = content[14..];
        var handler = new CaptureHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(suffix),
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(prefix.Length, content.Length - 1, content.Length);
            return response;
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-range-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "mod.jar");
        await File.WriteAllBytesAsync(target + ".part", prefix);
        await WritePartialSourceAsync(target, "https://files.example/mod.jar");
        var networkBytes = new ByteCounter();
        var resumedBytes = new ByteCounter();

        try
        {
            await api.DownloadAsync("https://files.example/mod.jar", target, null, networkBytes,
                resumedBytes: resumedBytes, maxBytes: content.Length);

            Assert.Equal((long?)prefix.Length, handler.RequestedRange?.Ranges.Single().From);
            Assert.Equal(content, await File.ReadAllBytesAsync(target));
            Assert.Equal(suffix.Length, networkBytes.Total);
            Assert.Equal(prefix.Length, resumedBytes.Total);
            Assert.False(File.Exists(target + ".part"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Restarts_cleanly_when_server_ignores_range_request()
    {
        var content = "complete replacement payload"u8.ToArray();
        var handler = new CaptureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(content),
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-range-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "mod.jar");
        await File.WriteAllBytesAsync(target + ".part", "stale prefix"u8.ToArray());
        await WritePartialSourceAsync(target, "https://files.example/mod.jar");
        var networkBytes = new ByteCounter();

        try
        {
            await api.DownloadAsync("https://files.example/mod.jar", target, null, networkBytes);

            Assert.NotNull(handler.RequestedRange);
            Assert.Equal(content, await File.ReadAllBytesAsync(target));
            Assert.Equal(content.Length, networkBytes.Total);
            Assert.False(File.Exists(target + ".part"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Discards_partial_file_when_revision_url_changes()
    {
        var oldUrl = "https://files.example/files/old-sha1";
        var newUrl = "https://files.example/files/new-sha1";
        var oldContent = "old revision partial"u8.ToArray();
        var newContent = "complete new revision"u8.ToArray();
        var handler = new CaptureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(newContent),
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-range-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "same-mod-name.jar");
        await File.WriteAllBytesAsync(target + ".part", oldContent);
        await WritePartialSourceAsync(target, oldUrl);

        try
        {
            await api.DownloadAsync(newUrl, target, null, null);

            Assert.Null(handler.RequestedRange);
            Assert.Equal(newContent, await File.ReadAllBytesAsync(target));
            Assert.False(File.Exists(target + ".part"));
            Assert.False(File.Exists(target + ".part.source"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Discards_partial_file_when_source_fingerprint_sidecar_is_oversized()
    {
        const string url = "https://files.example/files/current-sha1";
        var content = "complete current revision"u8.ToArray();
        var handler = new CaptureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(content),
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-range-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "same-mod-name.jar");
        await File.WriteAllBytesAsync(target + ".part", "stale prefix"u8.ToArray());
        await File.WriteAllTextAsync(target + ".part.source", new string('x', 1024 * 1024));

        try
        {
            await api.DownloadAsync(url, target, null, null);

            Assert.Null(handler.RequestedRange);
            Assert.Equal(content, await File.ReadAllBytesAsync(target));
            Assert.False(File.Exists(target + ".part"));
            Assert.False(File.Exists(target + ".part.source"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Cancelled_download_keeps_partial_file_and_retry_resumes_from_its_offset()
    {
        var content = "mod data preserved across cancellation"u8.ToArray();
        var prefix = content[..12];
        var suffix = content[12..];
        var handler = new CancelThenRangeHandler(prefix, suffix);
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-range-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "mod.jar");

        try
        {
            using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.DownloadAsync(
                    "https://files.example/mod.jar", target, null, null, cancellation.Token,
                    maxBytes: content.Length));

            Assert.Equal(prefix, await File.ReadAllBytesAsync(target + ".part"));

            var networkBytes = new ByteCounter();
            await api.DownloadAsync("https://files.example/mod.jar", target, null, networkBytes,
                maxBytes: content.Length);

            Assert.Equal(new long?[] { null, prefix.Length }, handler.RequestedOffsets);
            Assert.Equal(content, await File.ReadAllBytesAsync(target));
            Assert.Equal(suffix.Length, networkBytes.Total);
            Assert.False(File.Exists(target + ".part"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public Task Rejects_range_that_stops_before_end_of_source() =>
        AssertInvalidRangeIsDiscardedAsync(new ContentRangeHeaderValue(15, 26, 100));

    [Fact]
    public Task Rejects_range_without_total_source_length() =>
        AssertInvalidRangeIsDiscardedAsync(new ContentRangeHeaderValue(15, 26));

    [Fact]
    public async Task Enforces_manifest_size_from_content_length_before_writing()
    {
        var handler = new CaptureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent("oversized"u8.ToArray()),
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-size-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "mod.jar");

        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => api.DownloadAsync(
                "https://files.example/mod.jar", target, null, null, maxBytes: 4));

            Assert.False(File.Exists(target + ".part"));
            Assert.False(File.Exists(target + ".part.source"));
            Assert.False(File.Exists(target));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Enforces_manifest_size_while_streaming_without_content_length()
    {
        var handler = new CaptureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new LengthlessContent("oversized"u8.ToArray()),
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-size-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "mod.jar");

        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => api.DownloadAsync(
                "https://files.example/mod.jar", target, null, null, maxBytes: 4));

            Assert.False(File.Exists(target + ".part"));
            Assert.False(File.Exists(target + ".part.source"));
            Assert.False(File.Exists(target));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Preserves_size_limit_after_server_rejects_range_request()
    {
        var requestCount = 0;
        var handler = new CaptureHandler(request =>
        {
            requestCount++;
            return request.Headers.Range is not null
                ? new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("oversized"u8.ToArray()),
                };
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-size-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "mod.jar");
        await File.WriteAllBytesAsync(target + ".part", "old"u8.ToArray());
        await WritePartialSourceAsync(target, "https://files.example/mod.jar");

        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => api.DownloadAsync(
                "https://files.example/mod.jar", target, null, null, maxBytes: 4));

            Assert.Equal(2, requestCount);
            Assert.False(File.Exists(target + ".part"));
            Assert.False(File.Exists(target + ".part.source"));
            Assert.False(File.Exists(target));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Replaces_a_symlinked_partial_file_without_writing_through_it()
    {
        var handler = new CaptureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent("safe downloaded content"u8.ToArray()),
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://lumora.example", http);
        var directory = Path.Combine(Path.GetTempPath(), "lumora-range-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "mod.jar");
        var external = Path.Combine(directory, "outside.bin");
        await File.WriteAllTextAsync(external, "must stay untouched");
        try
        {
            try { File.CreateSymbolicLink(target + ".part", external); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
            {
                return; // This host does not permit creating symbolic links for the regression case.
            }

            await api.DownloadAsync("https://files.example/mod.jar", target, null, null);

            Assert.Equal("must stay untouched", await File.ReadAllTextAsync(external));
            Assert.Equal("safe downloaded content", await File.ReadAllTextAsync(target));
            Assert.False(File.Exists(target + ".part"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
