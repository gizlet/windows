using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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

    [Fact]
    public async Task AuthenticatedAndNonIdempotentRequestsStayOnDomain()
    {
        MirrorIpFallback.ClearCache();
        var stub = new StubHandler((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req }));
        using var handler = new MirrorIpHandler(
            stub,
            resolver: (_, _) => Task.FromResult<IPAddress[]>([MirrorIp]),
            hasProxy: _ => false);
        using var client = new HttpClient(handler);

        using var authGet = new HttpRequestMessage(HttpMethod.Get, "https://gizlet.cc/api/v1/me");
        authGet.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret-token");
        await client.SendAsync(authGet);

        using var postReq = new HttpRequestMessage(HttpMethod.Post, "https://gizlet.cc/api/v1/gateways")
        {
            Content = new StringContent("""{"name":"home"}"""),
        };
        await client.SendAsync(postReq);

        Assert.Equal("gizlet.cc", stub.Requests[0].RequestUri?.Host);
        Assert.Equal("gizlet.cc", stub.Requests[1].RequestUri?.Host);
    }

    [Fact]
    public async Task RedirectBackToLogicalDomainWithErrorRetriesOriginalRequestOnDomain()
    {
        MirrorIpFallback.ClearCache();
        var stub = new StubHandler((req, _) =>
        {
            if (req.RequestUri?.Host == "203.0.113.10")
            {
                // Simulate SocketsHttpHandler having followed a redirect to gizlet.cc that failed with 401.
                var redirected = new HttpRequestMessage(HttpMethod.Get, "https://gizlet.cc/api/v1/featured");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { RequestMessage = redirected });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req });
        });
        using var handler = new MirrorIpHandler(
            stub,
            resolver: (_, _) => Task.FromResult<IPAddress[]>([MirrorIp]),
            hasProxy: _ => false);
        using var client = new HttpClient(handler);

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://gizlet.cc/api/v1/featured");
        request.Headers.Add("X-Gizlet-Device", "dev-123");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal("203.0.113.10", stub.Requests[0].RequestUri?.Host);
        Assert.Equal("gizlet.cc", stub.Requests[1].RequestUri?.Host);
        Assert.True(stub.Requests[1].Headers.TryGetValues("X-Gizlet-Device", out var dev) && dev.Contains("dev-123"));
        Assert.True(MirrorIpFallback.IsFallenBack("gizlet.cc"));
    }

    [Fact]
    public async Task StalledIpAttemptTimesOutAndFallsBackBeforeCallerTokenCancels()
    {
        MirrorIpFallback.ClearCache();
        var stub = new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri?.Host == "203.0.113.10")
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req };
        });
        using var handler = new MirrorIpHandler(
            stub,
            resolver: (_, _) => Task.FromResult<IPAddress[]>([MirrorIp]),
            hasProxy: _ => false,
            ipAttemptTimeout: TimeSpan.FromMilliseconds(100));
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

        using var response = await client.GetAsync("https://gizlet.cc/api/v1/os/releases/latest");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal("203.0.113.10", stub.Requests[0].RequestUri?.Host);
        Assert.Equal("gizlet.cc", stub.Requests[1].RequestUri?.Host);
        Assert.True(MirrorIpFallback.IsFallenBack("gizlet.cc"));
    }

    [Fact]
    public void RequiredDnsAppliesOnlyToDirectIpTargetAndNotRedirectedCdn()
    {
        Assert.Equal("gizlet.cc", MirrorIpHandler.RequiredDnsForTarget("203.0.113.10", "gizlet.cc"));
        Assert.Equal("gizlet.cc", MirrorIpHandler.RequiredDnsForTarget(null, "gizlet.cc"));
        Assert.Null(MirrorIpHandler.RequiredDnsForTarget("dl.gizway.com", "gizlet.cc"));
    }

    [Fact]
    public async Task DirectIpUsesDedicatedConnectionBoundHandlerFactory()
    {
        MirrorIpFallback.ClearCache();
        string? boundHost = null;
        var ipStub = new StubHandler((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req }));
        var domainStub = new StubHandler((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req }));
        using var handler = new MirrorIpHandler(
            domainStub,
            resolver: (_, _) => Task.FromResult<IPAddress[]>([MirrorIp]),
            hasProxy: _ => false,
            directIpHandlerFactory: host =>
            {
                boundHost = host;
                return ipStub;
            });
        using var client = new HttpClient(handler);

        using var response = await client.GetAsync("https://gizlet.cc/api/v1/os/releases/latest");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("gizlet.cc", boundHost);
        Assert.Single(ipStub.Requests);
        Assert.Empty(domainStub.Requests);
    }

    [Fact]
    public void ValidateCertificateRequiresMatchingLogicalDnsSan()
    {
        static X509Certificate2 MakeCert(Action<SubjectAlternativeNameBuilder> addSans)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            addSans(san);
            req.CertificateExtensions.Add(san.Build());
            return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        using var ipOnly = MakeCert(san => san.AddIpAddress(MirrorIp));
        using var wrongDns = MakeCert(san => { san.AddIpAddress(MirrorIp); san.AddDnsName("evil.example"); });
        using var dualSan = MakeCert(san => { san.AddIpAddress(MirrorIp); san.AddDnsName("gizlet.cc"); });

        Assert.False(MirrorIpHandler.ValidateCertificate(ipOnly, SslPolicyErrors.None, "gizlet.cc"));
        Assert.False(MirrorIpHandler.ValidateCertificate(wrongDns, SslPolicyErrors.None, "gizlet.cc"));
        Assert.True(MirrorIpHandler.ValidateCertificate(dualSan, SslPolicyErrors.None, "gizlet.cc"));
        Assert.False(MirrorIpHandler.ValidateCertificate(dualSan, SslPolicyErrors.RemoteCertificateChainErrors, "gizlet.cc"));
        Assert.True(MirrorIpHandler.ValidateCertificate(ipOnly, SslPolicyErrors.None, null));
    }
}
