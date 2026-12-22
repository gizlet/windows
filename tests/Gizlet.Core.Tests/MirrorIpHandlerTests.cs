using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using Gizlet.Core.Flash;
using Gizlet.Core.Signing;
using Gizlet.Core.Sites;

namespace Gizlet.Core.Tests;

public sealed class MirrorIpHandlerTests
{
    static readonly IPAddress MirrorIp = IPAddress.Parse("203.0.113.10");

    public MirrorIpHandlerTests() => MirrorIpFallback.ClearCache();

    sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string?> SeenHostHeaders { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            SeenHostHeaders.Add(request.Headers.Host);
            return handler(request, cancellationToken);
        }
    }

    [Fact]
    public async Task OfficialMirrorUsesResolvedIpWithoutHostOverrideAndRestoresLogicalUri()
    {
        MirrorIpFallback.ClearCache();
        var stub = new StubHandler((req, _) =>
        {
            Assert.Equal("https://203.0.113.10/api/v1/os/releases/latest", req.RequestUri?.ToString());
            Assert.Null(req.Headers.Host);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StringContent("""{"ok":true}"""),
            };
            return Task.FromResult(response);
        });
        using var handler = new MirrorIpHandler(
            stub,
            mirrors: () => MirrorTable.Parse("cn: gizlet.cc")!,
            resolver: (_, _) => Task.FromResult<IPAddress[]>([MirrorIp]),
            hasProxy: _ => false);
        using var client = new HttpClient(handler);

        using var response = await client.GetAsync("https://gizlet.cc/api/v1/os/releases/latest");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://gizlet.cc/api/v1/os/releases/latest", response.RequestMessage?.RequestUri?.ToString());
        Assert.Single(stub.Requests);
        Assert.Null(stub.SeenHostHeaders[0]);
    }

    [Fact]
    public async Task PrimarySiteAndCdnStayOnDomain()
    {
        MirrorIpFallback.ClearCache();
        var resolved = 0;
        var stub = new StubHandler((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req }));
        using var handler = new MirrorIpHandler(
            stub,
            mirrors: () => MirrorTable.Parse("cn: gizlet.cc")!,
            resolver: (_, _) =>
            {
                resolved++;
                return Task.FromResult<IPAddress[]>([MirrorIp]);
            },
            hasProxy: _ => false);
        using var client = new HttpClient(handler);

        await client.GetAsync("https://gizlet.io/api/v1/os/releases/latest");
        await client.GetAsync("https://dl.gizway.com/assets/releases/v1.0.0/card.img.gz");

        Assert.Equal(0, resolved);
        Assert.Equal("https://gizlet.io/api/v1/os/releases/latest", stub.Requests[0].RequestUri?.ToString());
        Assert.Equal("https://dl.gizway.com/assets/releases/v1.0.0/card.img.gz", stub.Requests[1].RequestUri?.ToString());
    }

    [Fact]
    public async Task TlsFailureFallsBackToDomainAndCachesForTenMinutes()
    {
        MirrorIpFallback.ClearCache();
        var now = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        var stub = new StubHandler((req, _) =>
        {
            if (req.RequestUri?.Host == "203.0.113.10")
            {
                throw new HttpRequestException("TLS IP mismatch", new AuthenticationException("IP SAN missing"));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req });
        });
        using var handler = new MirrorIpHandler(
            stub,
            resolver: (_, _) => Task.FromResult<IPAddress[]>([MirrorIp]),
            hasProxy: _ => false,
            clock: () => now);
        using var client = new HttpClient(handler);

        using (var first = await client.GetAsync("https://gizlet.cc/api/v1/featured"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal("https://gizlet.cc/api/v1/featured", first.RequestMessage?.RequestUri?.ToString());
        }
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal("203.0.113.10", stub.Requests[0].RequestUri?.Host);
        Assert.Equal("gizlet.cc", stub.Requests[1].RequestUri?.Host);

        // Within 10-minute TTL, skips IP entirely.
        now = now.AddMinutes(5);
        using (var second = await client.GetAsync("https://gizlet.cc/api/v1/featured"))
        {
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }
        Assert.Equal(3, stub.Requests.Count);
        Assert.Equal("gizlet.cc", stub.Requests[2].RequestUri?.Host);

        // After 10 minutes, tries IP again.
        now = now.AddMinutes(6);
        using (var third = await client.GetAsync("https://gizlet.cc/api/v1/featured"))
        {
            Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        }
        Assert.Equal("203.0.113.10", stub.Requests[3].RequestUri?.Host);
    }

    [Fact]
    public async Task HttpErrorOnIpFallsBackToDomainAndCaches()
    {
        MirrorIpFallback.ClearCache();
        var stub = new StubHandler((req, _) =>
        {
            var code = req.RequestUri?.Host == "203.0.113.10" ? HttpStatusCode.MisdirectedRequest : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(code) { RequestMessage = req });
        });
        using var handler = new MirrorIpHandler(
            stub,
            resolver: (_, _) => Task.FromResult<IPAddress[]>([MirrorIp]),
            hasProxy: _ => false);
        using var client = new HttpClient(handler);

        using var response = await client.GetAsync("https://gizlet.cc/api/v1/os/releases/latest");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal("203.0.113.10", stub.Requests[0].RequestUri?.Host);
        Assert.Equal("gizlet.cc", stub.Requests[1].RequestUri?.Host);
        Assert.True(MirrorIpFallback.IsFallenBack("gizlet.cc"));
    }

    [Fact]
    public async Task EmptyIpv4OrActiveProxyBypassesIp()
    {
        MirrorIpFallback.ClearCache();
        var stub = new StubHandler((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req }));

        using (var proxyHandler = new MirrorIpHandler(
            stub,
            resolver: (_, _) => Task.FromResult<IPAddress[]>([MirrorIp]),
            hasProxy: _ => true))
        using (var proxyClient = new HttpClient(proxyHandler))
        {
            await proxyClient.GetAsync("https://gizlet.cc/api/v1/os/releases/latest");
            Assert.Equal("gizlet.cc", stub.Requests[^1].RequestUri?.Host);
        }

        using (var ipv6Handler = new MirrorIpHandler(
            stub,
            resolver: (_, _) => Task.FromResult(Array.Empty<IPAddress>()),
            hasProxy: _ => false))
        using (var ipv6Client = new HttpClient(ipv6Handler))
        {
            await ipv6Client.GetAsync("https://gizlet.cc/api/v1/os/releases/latest");
            Assert.Equal("gizlet.cc", stub.Requests[^1].RequestUri?.Host);
            Assert.True(MirrorIpFallback.IsFallenBack("gizlet.cc"));
        }
    }

    [Fact]
    public async Task OsImagesRedirectHeaderAndCdnFinalUriWorkThroughMirrorIpHandler()
    {
        MirrorIpFallback.ClearCache();
        var manifest = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "os-v0.4.4-manifest.json"));
        var signature = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "os-v0.4.4-manifest.json.sig"));
        var key = SshPublicKey.Parse(OsImages.ReleaseKey);
        var stub = new StubHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/os/releases/latest")
            {
                Assert.Equal("203.0.113.10", req.RequestUri.Host);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = req,
                    Content = new StringContent("""{"tag":"v0.4.4","manifest_url":"https://gizlet.cc/assets/releases/v0.4.4/manifest.json","signature_url":"https://gizlet.cc/assets/releases/v0.4.4/manifest.json.sig"}"""),
                });
            }
            Assert.Equal("203.0.113.10", req.RequestUri.Host);
            Assert.True(req.Headers.TryGetValues("X-Gizlet-Download-Redirect", out var values) && values.Contains("1"));
            var redirected = new HttpRequestMessage(HttpMethod.Get, $"https://dl.gizway.com{path}");
            var bytes = path.EndsWith(".sig", StringComparison.Ordinal)
                ? System.Text.Encoding.UTF8.GetBytes(signature)
                : manifest;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = redirected,
                Content = new ByteArrayContent(bytes),
            });
        });
        using var handler = new MirrorIpHandler(
            stub,
            resolver: (_, _) => Task.FromResult<IPAddress[]>([MirrorIp]),
            hasProxy: _ => false);
        using var client = new HttpClient(handler);
        var mirrors = MirrorTable.Parse("cn: gizlet.cc")!;
        var site = GizletSite.Resolve(new SitePreferences { Region = "cn" }, mirrors, null);
        var images = new OsImages(client, key, Path.GetTempPath(), site);

        var release = await images.LatestAsync();
        Assert.Equal("v0.4.4", release.Tag);
        Assert.Equal("gizlet.cc", release.Image.Host);
    }
}
