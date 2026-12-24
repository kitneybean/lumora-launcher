using System.Net;
using System.Text;
using System.Text.Json;
using Lumora.Contracts;
using Lumora.Launcher.Core.Api;
using Lumora.Launcher.Core.Services;

namespace Lumora.Launcher.Tests;

public sealed class LauncherApiResponseLimitTests
{
    private sealed class ResponseHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response);
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes, 0, bytes.Length);

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new MemoryStream(bytes, writable: false));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task Parses_a_small_launcher_manifest_under_the_limit()
    {
        var expected = new BuildManifestDto(Guid.NewGuid(), "Test build", 3, "1.21.1", LoaderType.Vanilla,
            null, 21, 4096, [], [], [], []);
        var payload = JsonSerializer.SerializeToUtf8Bytes(expected, LumoraJson.Options);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        using var http = new HttpClient(new ResponseHandler(response));
        using var api = new LumoraApiClient(() => "https://auth.test", http);
        var session = new AccountSession("access", "client", Guid.NewGuid(), "Player", null, false);

        var manifest = await api.GetManifestAsync(session, expected.Id);

        Assert.Equal(expected.Id, manifest.Id);
        Assert.Equal(expected.Revision, manifest.Revision);
        Assert.Equal(expected.MinecraftVersion, manifest.MinecraftVersion);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rejects_launcher_json_larger_than_limit_before_deserialization(bool declareLength)
    {
        const int limit = 16 * 1024 * 1024;
        var payload = new byte[limit + 1];
        HttpContent content = declareLength ? new ByteArrayContent(payload) : new UnknownLengthContent(payload);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        using var http = new HttpClient(new ResponseHandler(response));
        using var api = new LumoraApiClient(() => "https://auth.test", http);
        var session = new AccountSession("access", "client", Guid.NewGuid(), "Player", null, false);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => api.GetManifestAsync(session, Guid.NewGuid()));

        Assert.Contains("лимит 16777216 байт", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bounded_identity_reader_accepts_content_equal_to_the_limit()
    {
        using var content = new ByteArrayContent("skin"u8.ToArray());

        var bytes = await LumoraApiClient.ReadBoundedBytesAsync(content, 4, CancellationToken.None);

        Assert.Equal("skin"u8.ToArray(), bytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bounded_identity_reader_rejects_oversized_content(bool declareLength)
    {
        var bytes = "oversized"u8.ToArray();
        using HttpContent content = declareLength ? new ByteArrayContent(bytes) : new UnknownLengthContent(bytes);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LumoraApiClient.ReadBoundedBytesAsync(content, 4, CancellationToken.None));
    }

    [Fact]
    public async Task Skin_reader_does_not_request_a_texture_from_another_origin()
    {
        var textureUrl = "https://attacker.example/skin.png";
        var handler = new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = ProfileWithSkin(textureUrl),
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://auth.test", http);
        var session = new AccountSession("access", "client", Guid.NewGuid(), "Player", null, false);

        await Assert.ThrowsAsync<InvalidDataException>(() => api.GetSkinAsync(session));

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Skin_reader_rejects_a_cross_origin_redirect()
    {
        var calls = 0;
        var handler = new RoutingHandler(_ =>
        {
            calls++;
            if (calls == 1)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = ProfileWithSkin("https://auth.test/textures/" + new string('a', 64)) };

            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://attacker.example/skin.png");
            return response;
        });
        using var http = new HttpClient(handler);
        using var api = new LumoraApiClient(() => "https://auth.test", http);
        var session = new AccountSession("access", "client", Guid.NewGuid(), "Player", null, false);

        await Assert.ThrowsAsync<InvalidDataException>(() => api.GetSkinAsync(session));

        Assert.Equal(2, handler.RequestCount);
    }

    private static HttpContent ProfileWithSkin(string url)
    {
        var texturePayload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            textures = new { SKIN = new { url } },
        })));
        var profile = JsonSerializer.Serialize(new
        {
            id = Guid.NewGuid().ToString("N"),
            name = "Player",
            properties = new[] { new { name = "textures", value = texturePayload } },
        });
        return new StringContent(profile, Encoding.UTF8, "application/json");
    }
}
