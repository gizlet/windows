using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
using Gizlet.Core.Signing;
using Gizlet.Core.Sites;
using Gizlet.Core.Store;
using Gizlet.Core.Updates;

namespace Gizlet.Core.Tests;

public class SiteSelectionTests
{
    sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public List<string?> Accepts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request.RequestUri!);
                Accepts.Add(request.Headers.Accept.ToString());
            }
            return respond(request, cancellationToken);
        }
    }

    static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK, Uri? finalUri = null) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
        RequestMessage = finalUri is null ? null : new HttpRequestMessage(HttpMethod.Get, finalUri),
    };

    [Fact]
    public void ParsesDohTxtRecordsIncludingConcatenatedQuotedSegments()
    {
        const string json = """
            {
              "Status": 0,
              "TC": false,
              "Answer": [
                { "type": 16, "name": "sites.gizlet.io.", "data": "\"cn: giz\" \"let.cc, jp: JP.GIZLET.IO; hk: jp.gizlet.io\nus: gizlet.io\"" }
              ]
            }
            """;
        var table = MirrorTable.ParseDnsJson(json);
        Assert.NotNull(table);
        Assert.True(table.Discovered);
        Assert.Equal("gizlet.cc", table.Host("cn"));
        Assert.Equal("gizlet.cc", table.Host("CN"));
        Assert.Equal("jp.gizlet.io", table.Host("jp"));
        Assert.Equal("jp.gizlet.io", table.Host("hk"));
        Assert.Equal("gizlet.io", table.Host("us"));
        Assert.Equal("gizlet.io", table.Host("de"));
        Assert.Equal("gizlet.io", table.Host(null));
        Assert.Equal(["gizlet.io", "gizlet.cc", "jp.gizlet.io"], table.Hosts());
        Assert.True(table.IsOfficial("gizlet.io"));
        Assert.True(table.IsOfficial("gizlet.cc"));
        Assert.True(table.IsOfficial("JP.GIZLET.IO"));
        Assert.False(table.IsOfficial("evil.example"));
    }

    [Theory]
    [InlineData("""{"Status":2,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: gizlet.cc"}]}""")]
    [InlineData("""{"Status":0,"TC":true,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: gizlet.cc"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"other.example.","data":"cn: gizlet.cc"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":1,"name":"sites.gizlet.io.","data":"1.2.3.4"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: gizlet.cc"},{"type":16,"name":"sites.gizlet.io.","data":"jp: jp.gizlet.io"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"\"cn: gizlet.cc\" trailing"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"\"cn: gizlet.cc"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: user@mirror.example"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: 127.0.0.1"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: mirror.example, CN: other.example"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"china: gizlet.cc"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: https://gizlet.cc"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: -bad.example"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: mirror.example/api"}]}""")]
    [InlineData("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: mirror.example:443"}]}""")]
    [InlineData("""{"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"cn: gizlet.cc"}]}""")]
    public void RejectsInvalidOrAmbiguousDohResponses(string json)
    {
        Assert.Null(MirrorTable.ParseDnsJson(json));
    }

    [Fact]
    public async Task RacesIpDohResolversInParallelAndFallsBackOnError()
    {
        Assert.Equal(
            [
                new Uri("https://223.5.5.5/resolve?name=sites.gizlet.io&type=TXT"),
                new Uri("https://1.1.1.1/dns-query?name=sites.gizlet.io&type=TXT"),
            ],
            MirrorTable.Resolvers);

        // Fast responder wins immediately and cancels the slow peer.
        using var cancelledGate = new ManualResetEventSlim();
        var slowCancelled = false;
        var raceHandler = new StubHandler(async (request, ct) =>
        {
            if (request.RequestUri!.Host == "223.5.5.5")
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    return JsonResponse("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"\"cn: slow.example\""}]}""");
                }
                catch (OperationCanceledException)
                {
                    slowCancelled = true;
                    cancelledGate.Set();
                    throw;
                }
            }
            return JsonResponse("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"\"cn: gizlet.cc\""}]}""");
        });
        using var raceHttp = new HttpClient(raceHandler);
        var winner = await MirrorTable.DiscoverAsync(raceHttp);
        Assert.NotNull(winner);
        Assert.Equal("gizlet.cc", winner.Host("cn"));
        Assert.True(cancelledGate.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(slowCancelled);
        Assert.All(raceHandler.Accepts, accept => Assert.Equal("application/dns-json", accept));

        // When one resolver fails immediately, the remaining resolver still succeeds.
        var fallbackHandler = new StubHandler(async (request, ct) =>
        {
            if (request.RequestUri!.Host == "223.5.5.5")
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
            return JsonResponse("""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"\"cn: gizlet.cc\""}]}""");
        });
        using var fallbackHttp = new HttpClient(fallbackHandler);
        var fallback = await MirrorTable.DiscoverAsync(fallbackHttp);
        Assert.NotNull(fallback);
        Assert.Equal("gizlet.cc", fallback.Host("cn"));
        Assert.Equal(2, fallbackHandler.Requests.Count);
        Assert.Contains(fallbackHandler.Requests, uri => uri.Host == "223.5.5.5");
        Assert.Contains(fallbackHandler.Requests, uri => uri.Host == "1.1.1.1");
    }

    [Fact]
    public void EnforcesMirrorCacheTtlAndMaxSize()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var table = MirrorTable.Parse("cn: gizlet.cc, jp: jp.gizlet.io")!;

        MirrorTable.WriteCache(layout.Mirrors, table, now);
        var fresh = MirrorTable.Read(layout.Mirrors, now.AddMinutes(30));
        Assert.NotNull(fresh);
        Assert.True(fresh.Value.Fresh);
        Assert.Equal("gizlet.cc", fresh.Value.Table.Host("cn"));

        var stale = MirrorTable.Read(layout.Mirrors, now.AddHours(1));
        Assert.NotNull(stale);
        Assert.False(stale.Value.Fresh);
        Assert.Equal("jp.gizlet.io", stale.Value.Table.Host("jp"));

        // Oversized cache files (> 32 KiB) are ignored.
        File.WriteAllText(layout.Mirrors, new string(' ', MirrorTable.MaxFileBytes + 1) + "cn: gizlet.cc");
        Assert.Null(MirrorTable.Read(layout.Mirrors, now));
    }

    [Fact]
    public void EmbeddedRirTableIsValidSortedAndMatchesKnownRegions()
    {
        var table = RirGeoIp.Table;
        Assert.True(RirGeoIp.SnapshotDate >= 20260101, $"snapshot_date={RirGeoIp.SnapshotDate}");
        Assert.True(table.V4Start.Length > 50_000, $"v4={table.V4Start.Length}");
        Assert.True(table.V6Start.Length > 10_000, $"v6={table.V6Start.Length}");

        for (var i = 0; i < table.V4Start.Length; i++)
        {
            Assert.True(table.V4Start[i] <= table.V4End[i]);
            if (i > 0) Assert.True(table.V4End[i - 1] < table.V4Start[i]);
        }
        for (var i = 0; i < table.V6Start.Length; i++)
        {
            Assert.True(table.V6Start[i] <= table.V6End[i]);
            if (i > 0) Assert.True(table.V6End[i - 1] < table.V6Start[i]);
        }
        foreach (var code in table.Countries)
        {
            Assert.True(SiteRegions.IsKnown(code), $"RIR table code {code} missing from territories.tsv");
        }

        (string Ip, string? Expected)[] cases =
        [
            ("114.114.114.114", "cn"),
            ("223.5.5.5", "cn"),
            ("2400:3200::1", "cn"),
            ("202.12.27.33", "jp"),
            ("1.0.16.1", "jp"),
            ("1.34.0.1", "tw"),
            ("168.95.1.1", "tw"),
            ("202.45.84.58", "hk"),
            ("8.8.8.8", "us"),
            ("2001:4860:4860::8888", "us"),
            ("193.99.144.80", "de"),
            ("::ffff:114.114.114.114", "cn"),
            ("127.0.0.1", null),
            ("10.0.0.1", null),
            ("172.16.0.1", null),
            ("192.168.1.1", null),
            ("192.0.2.1", null),
            ("::1", null),
            ("fe80::1", null),
        ];
        foreach (var (ip, expected) in cases)
        {
            Assert.Equal(expected, RirGeoIp.Lookup(IPAddress.Parse(ip)));
        }

        Assert.Null(RirGeoIp.DecodeTable(ReadOnlySpan<byte>.Empty));
        Assert.Null(RirGeoIp.DecodeTable("not-zlib"u8));
    }

    [Fact]
    public void StunRoundTripsRfc5389XorMappedMappedFallbackAndFiltersPublicIps()
    {
        byte[] txid = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        var v4 = new IPEndPoint(IPAddress.Parse("114.114.114.114"), 54321);
        var resp4 = StunClient.BuildBindingResponse(txid, v4);
        Assert.Equal(v4, StunClient.ParseBindingResponse(resp4, txid));

        var v6 = new IPEndPoint(IPAddress.Parse("2400:3200::1"), 42310);
        var resp6 = StunClient.BuildBindingResponse(txid, v6);
        Assert.Equal(v6, StunClient.ParseBindingResponse(resp6, txid));

        byte[] wrongTxid = [9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9];
        Assert.Null(StunClient.ParseBindingResponse(resp4, wrongTxid));
        Assert.Null(StunClient.ParseBindingResponse(resp4.AsSpan(0, 19), txid));

        // MAPPED-ADDRESS fallback when XOR-MAPPED-ADDRESS is absent.
        var mapped = new byte[32];
        BinaryPrimitives.WriteUInt16BigEndian(mapped.AsSpan(0, 2), 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(mapped.AsSpan(2, 2), 12);
        BinaryPrimitives.WriteUInt32BigEndian(mapped.AsSpan(4, 4), 0x2112_A442);
        txid.CopyTo(mapped.AsSpan(8, 12));
        BinaryPrimitives.WriteUInt16BigEndian(mapped.AsSpan(20, 2), 0x0001);
        BinaryPrimitives.WriteUInt16BigEndian(mapped.AsSpan(22, 2), 8);
        mapped[25] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(mapped.AsSpan(26, 2), 34567);
        mapped[28] = 202; mapped[29] = 12; mapped[30] = 27; mapped[31] = 33;
        Assert.Equal(new IPEndPoint(IPAddress.Parse("202.12.27.33"), 34567), StunClient.ParseBindingResponse(mapped, txid));

        Assert.True(StunClient.IsUsablePublicIp(IPAddress.Parse("114.114.114.114")));
        Assert.True(StunClient.IsUsablePublicIp(IPAddress.Parse("2400:3200::1")));
        Assert.False(StunClient.IsUsablePublicIp(IPAddress.Parse("127.0.0.1")));
        Assert.False(StunClient.IsUsablePublicIp(IPAddress.Parse("10.0.0.1")));
        Assert.False(StunClient.IsUsablePublicIp(IPAddress.Parse("100.64.0.1")));
        Assert.False(StunClient.IsUsablePublicIp(IPAddress.Parse("192.168.1.1")));
        Assert.False(StunClient.IsUsablePublicIp(IPAddress.Parse("fe80::1")));
        Assert.False(StunClient.IsUsablePublicIp(IPAddress.Parse("fc00::1")));

        Assert.Equal(
            ["127.0.0.1:3478", "[::1]:3478", "stun.miwifi.com:3478"],
            StunClient.ParseServerList("127.0.0.1:3478, [::1]:3478, stun.miwifi.com:3478, bad, :3478, a:0"));
        Assert.Empty(StunClient.ParseServerList("none"));

        var v4a = new IPEndPoint(IPAddress.Parse("198.51.100.1"), 3478);
        var v4b = new IPEndPoint(IPAddress.Parse("198.51.100.2"), 3478);
        var v4c = new IPEndPoint(IPAddress.Parse("198.51.100.3"), 3478);
        var v6a = new IPEndPoint(IPAddress.Parse("2001:db8::1"), 3478);
        Assert.Equal([v4a, v6a], StunClient.SelectProbeTargets([v4a, v4b, v6a]));
        Assert.Equal([v4a, v6a], StunClient.SelectProbeTargets([v6a, v4a, v4b]));
        Assert.Equal([v4a, v4b], StunClient.SelectProbeTargets([v4a, v4b, v4c]));
        Assert.Null(SiteLocation.ParseIp("12345"));
        Assert.Null(SiteLocation.ParseIp("127.1"));
    }

    [Fact]
    public async Task RacesMockStunServersAndMapsDiscoveredIpViaRirTable()
    {
        using var fast = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var slow = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var fastEp = (IPEndPoint)fast.Client.LocalEndPoint!;
        var slowEp = (IPEndPoint)slow.Client.LocalEndPoint!;
        var jpMapped = new IPEndPoint(IPAddress.Parse("202.12.27.33"), 51234);
        var cnMapped = new IPEndPoint(IPAddress.Parse("114.114.114.114"), 50000);

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fastServer = Task.Run(async () =>
        {
            var req = await fast.ReceiveAsync(serverCts.Token);
            if (req.Buffer.Length >= 20)
            {
                var resp = StunClient.BuildBindingResponse(req.Buffer.AsSpan(8, 12), jpMapped);
                await fast.SendAsync(resp, req.RemoteEndPoint, serverCts.Token);
            }
        });
        var slowServer = Task.Run(async () =>
        {
            try
            {
                var req = await slow.ReceiveAsync(serverCts.Token);
                await Task.Delay(TimeSpan.FromMilliseconds(800), serverCts.Token);
                if (req.Buffer.Length >= 20)
                {
                    var resp = StunClient.BuildBindingResponse(req.Buffer.AsSpan(8, 12), cnMapped);
                    await slow.SendAsync(resp, req.RemoteEndPoint, serverCts.Token);
                }
            }
            catch (OperationCanceledException) { }
        });

        var started = DateTimeOffset.UtcNow;
        var address = await SiteLocation.LookupAddressAsync([slowEp.ToString(), fastEp.ToString()]);
        Assert.Equal("202.12.27.33", address.Ip);
        Assert.Equal("jp", address.Region);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromMilliseconds(600));
        await serverCts.CancelAsync();
        await Task.WhenAll(fastServer, slowServer);

        // Retransmits after packet loss and succeeds on the second Binding Request.
        using var lossy = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var lossyEp = (IPEndPoint)lossy.Client.LocalEndPoint!;
        using var lossyCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var seenPackets = 0;
        var lossyServer = Task.Run(async () =>
        {
            while (!lossyCts.IsCancellationRequested)
            {
                var req = await lossy.ReceiveAsync(lossyCts.Token);
                seenPackets++;
                if (seenPackets == 1) continue; // drop first packet
                if (req.Buffer.Length >= 20)
                {
                    var resp = StunClient.BuildBindingResponse(req.Buffer.AsSpan(8, 12), cnMapped);
                    await lossy.SendAsync(resp, req.RemoteEndPoint, lossyCts.Token);
                    break;
                }
            }
        });
        var retransmitted = await SiteLocation.LookupAddressAsync([lossyEp.ToString()]);
        Assert.Equal("114.114.114.114", retransmitted.Ip);
        Assert.Equal("cn", retransmitted.Region);
        Assert.True(seenPackets >= 2);
        await lossyCts.CancelAsync();
        await lossyServer;

        // Races resolved IPv4 and IPv6 targets in parallel so a silently dropped IPv4 target never starves a working IPv6/secondary target.
        using var silentV4 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var silentV4Ep = (IPEndPoint)silentV4.Client.LocalEndPoint!;
        UdpClient? workingSecond = null;
        try
        {
            workingSecond = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        }
        catch (SocketException)
        {
            workingSecond = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        }
        using (workingSecond)
        {
            var workingEp = (IPEndPoint)workingSecond.Client.LocalEndPoint!;
            using var raceCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var workingServer = Task.Run(async () =>
            {
                var req = await workingSecond.ReceiveAsync(raceCts.Token);
                if (req.Buffer.Length >= 20)
                {
                    var resp = StunClient.BuildBindingResponse(req.Buffer.AsSpan(8, 12), jpMapped);
                    await workingSecond.SendAsync(resp, req.RemoteEndPoint, raceCts.Token);
                }
            });
            var raceStart = DateTimeOffset.UtcNow;
            var raced = await StunClient.ProbeTargetsAsync(
                "dualstack.test:3478",
                [silentV4Ep, workingEp],
                DateTimeOffset.UtcNow.AddSeconds(3),
                ip => RirGeoIp.Lookup(ip) is not null,
                CancellationToken.None);
            Assert.NotNull(raced);
            Assert.Equal(jpMapped, raced.Endpoint);
            Assert.True(DateTimeOffset.UtcNow - raceStart < TimeSpan.FromMilliseconds(600));
            await raceCts.CancelAsync();
            await workingServer;
        }
    }

    [Theory]
    [InlineData("https://gizlet.cc", "https://gizlet.cc")]
    [InlineData("HTTPS://GIZLET.CC/", "https://gizlet.cc")]
    [InlineData("https://gizlet.cc:443/", "https://gizlet.cc")]
    [InlineData("https://staging.gizlet.io:8443", "https://staging.gizlet.io:8443")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080")]
    [InlineData("http://127.0.0.1:8080/", "http://127.0.0.1:8080")]
    [InlineData("http://127.0.0.1:80", "http://127.0.0.1")]
    [InlineData("http://localhost:3000/", "http://localhost:3000")]
    [InlineData("http://[::1]:8080/", "http://[::1]:8080")]
    public void AcceptsAndNormalizesValidGizletMirrorOrigins(string input, string expected)
    {
        var parsed = GizletSite.ParseMirrorOrigin(input);
        Assert.NotNull(parsed);
        var site = new GizletSite(parsed, MirrorTable.Empty, isOverride: true);
        Assert.Equal(expected, site.OriginText);
        Assert.Equal(expected, site.DisplayText);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("gizlet.cc")]
    [InlineData("ftp://gizlet.cc")]
    [InlineData("https://gizlet.cc/api")]
    [InlineData("https://gizlet.cc//")]
    [InlineData("https://gizlet.cc?a=1")]
    [InlineData("https://gizlet.cc#frag")]
    [InlineData("https://user@gizlet.cc")]
    [InlineData("https://user:pass@gizlet.cc")]
    [InlineData("https://gizlet.cc:")]
    [InlineData("https://gizlet.cc:0")]
    [InlineData("https://gizlet.cc:99999")]
    [InlineData("http://127.1:8080")]
    [InlineData("https://gizlet.cc\\api")]
    [InlineData("https://")]
    [InlineData("http://:8080")]
    public void RejectsInvalidGizletMirrorOrigins(string input)
    {
        Assert.Null(GizletSite.ParseMirrorOrigin(input));
    }

    [Fact]
    public void ResolvesEffectiveSiteInOrderAndEnforcesHttpRestriction()
    {
        var mirrors = MirrorTable.Parse("cn: gizlet.cc, jp: jp.gizlet.io")!;
        var cnLocation = new SiteLocation { Ip = "203.0.113.1", Region = "cn", Complete = true, CheckedAt = DateTimeOffset.UtcNow };

        // 1. GIZLET_MIRROR override wins over everything.
        var overridden = GizletSite.Resolve(new SitePreferences { Region = "jp", Mirror = "gizlet.io" }, mirrors, cnLocation, "http://127.0.0.1:8080/");
        Assert.True(overridden.IsOverride);
        Assert.Equal("http://127.0.0.1:8080", overridden.OriginText);
        Assert.Equal("http://127.0.0.1:8080", overridden.DisplayText);
        Assert.True(overridden.AllowsScheme(new Uri("http://127.0.0.1:8080/api/v1/featured")));
        Assert.True(overridden.AllowsScheme(new Uri("https://example.com/file.gzl")));
        Assert.False(overridden.AllowsScheme(new Uri("http://127.0.0.1:9999/api/v1/featured")));
        Assert.False(overridden.AllowsScheme(new Uri("http://evil.example/file.gzl")));

        // Invalid GIZLET_MIRROR is ignored.
        var ignoredInvalid = GizletSite.Resolve(new SitePreferences(), mirrors, cnLocation, "https://gizlet.cc/bad-path");
        Assert.False(ignoredInvalid.IsOverride);
        Assert.Equal("https://gizlet.cc", ignoredInvalid.OriginText);
        Assert.Equal("gizlet.cc", ignoredInvalid.DisplayText);
        Assert.False(ignoredInvalid.AllowsScheme(new Uri("http://gizlet.cc/assets/a.png")));

        // 2. Official mirror preference wins over region (including pinning gizlet.io).
        var pinnedDefault = GizletSite.Resolve(new SitePreferences { Mirror = "gizlet.io" }, mirrors, cnLocation);
        Assert.Equal("https://gizlet.io", pinnedDefault.OriginText);

        var pinnedJp = GizletSite.Resolve(new SitePreferences { Mirror = "jp.gizlet.io" }, mirrors, cnLocation);
        Assert.Equal("https://jp.gizlet.io", pinnedJp.OriginText);

        // Unofficial saved mirror falls back to region's official mirror, then gizlet.io.
        var staleMirror = GizletSite.Resolve(new SitePreferences { Mirror = "removed.example" }, mirrors, cnLocation);
        Assert.Equal("https://gizlet.cc", staleMirror.OriginText);

        var unknownRegion = GizletSite.Resolve(new SitePreferences { Region = "de", Mirror = "removed.example" }, mirrors, cnLocation);
        Assert.Equal("https://gizlet.io", unknownRegion.OriginText);
    }

    [Fact]
    public void RewritesOnlyOfficialHttpsAssetUrlsToCurrentSite()
    {
        var mirrors = MirrorTable.Parse("cn: gizlet.cc, jp: jp.gizlet.io")!;
        var cnSite = GizletSite.Resolve(new SitePreferences { Region = "cn" }, mirrors, null);

        Assert.Equal(
            new Uri("https://gizlet.cc/assets/icons/app.png?v=1#top"),
            cnSite.AssetUri(new Uri("https://gizlet.io/assets/icons/app.png?v=1#top")));
        Assert.Equal(
            new Uri("https://gizlet.cc/assets/pkg/a.gzl"),
            cnSite.AssetUri(new Uri("https://jp.gizlet.io/assets/pkg/a.gzl")));
        // Non-assets, third-party, non-default-port, or plain http official URLs stay unchanged.
        Assert.Equal(
            new Uri("https://gizlet.io/api/v1/featured"),
            cnSite.AssetUri(new Uri("https://gizlet.io/api/v1/featured")));
        Assert.Equal(
            new Uri("https://raw.githubusercontent.com/gizlet/app/main/README.md"),
            cnSite.AssetUri(new Uri("https://raw.githubusercontent.com/gizlet/app/main/README.md")));
        Assert.Equal(
            new Uri("https://gizlet.io:8443/assets/a.png"),
            cnSite.AssetUri(new Uri("https://gizlet.io:8443/assets/a.png")));
        Assert.Equal(
            new Uri("http://gizlet.io/assets/a.png"),
            cnSite.AssetUri(new Uri("http://gizlet.io/assets/a.png")));

        // HTTP GIZLET_MIRROR rewrites canonical https://gizlet.io/assets/... to the local HTTP mirror.
        var localHttp = GizletSite.Resolve(new SitePreferences(), MirrorTable.Empty, null, "http://127.0.0.1:8080");
        Assert.Equal(
            new Uri("http://127.0.0.1:8080/assets/icons/app.png"),
            localHttp.AssetUri(new Uri("https://gizlet.io/assets/icons/app.png")));
    }

    [Fact]
    public async Task SiteManagerCachesOfflineFallbackRetriesAndNetworkChange()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var dohCalls = 0;
        var ipCalls = 0;
        var offline = false;
        var detected = new PublicAddress("114.114.114.114", "cn");
        var txt = "cn: gizlet.cc, jp: jp.gizlet.io";

        var handler = new StubHandler((request, _) =>
        {
            if (offline) return Task.FromException<HttpResponseMessage>(new HttpRequestException("offline"));
            if (request.RequestUri!.Host is "223.5.5.5" or "1.1.1.1")
            {
                Interlocked.Increment(ref dohCalls);
                return Task.FromResult(JsonResponse($$"""{"Status":0,"Answer":[{"type":16,"name":"sites.gizlet.io.","data":"\"{{txt}}\""}]}"""));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        using var http = new HttpClient(handler);
        using var manager = new SiteManager(
            layout,
            http,
            mirrorEnv: () => null,
            clock: () => now,
            watchNetwork: false,
            lookupAddress: _ =>
            {
                Interlocked.Increment(ref ipCalls);
                return Task.FromResult(offline ? PublicAddress.Empty : detected);
            });

        Assert.True(manager.NeedsInitialDetection);
        var siteChangedCount = 0;
        manager.SiteChanged += (_, _) => siteChangedCount++;

        await manager.InitializeAsync();
        Assert.Equal("https://gizlet.cc", manager.Current.OriginText);
        Assert.Equal("cn", manager.EffectiveRegion);
        Assert.Equal(1, siteChangedCount);
        Assert.True(File.Exists(layout.Mirrors));
        Assert.True(File.Exists(layout.SiteLocation));
        Assert.True(dohCalls is >= 1 and <= 2);

        // Within 1 hour TTL, RefreshIfStaleAsync uses disk cache without hitting the network.
        var dohAfterInit = dohCalls;
        now = now.AddMinutes(30);
        await manager.RefreshIfStaleAsync();
        Assert.Equal(dohAfterInit, dohCalls);
        Assert.Equal(1, ipCalls);

        // Network change re-detects IP while reusing fresh mirrors.txt.
        detected = new PublicAddress("202.12.27.33", "jp");
        await manager.HandleNetworkChangeAsync();
        Assert.Equal("https://jp.gizlet.io", manager.Current.OriginText);
        Assert.Equal("jp", manager.EffectiveRegion);
        Assert.Equal(dohAfterInit, dohCalls);
        Assert.Equal(2, siteChangedCount);

        // Offline manual refresh keeps the last good mirrors.txt and last known region, marking location incomplete (30s retry).
        offline = true;
        now = now.AddHours(2);
        await manager.RefreshAsync(forceMirrors: true, forceLocation: true);
        Assert.Equal("jp.gizlet.io", manager.Mirrors.Host("jp"));
        Assert.Equal("jp", manager.EffectiveRegion);
        Assert.Equal("https://jp.gizlet.io", manager.Current.OriginText);
        Assert.False(manager.Location!.Complete);
        Assert.True(manager.Location.IsFresh(now.AddSeconds(20)));
        Assert.False(manager.Location.IsFresh(now.AddSeconds(31)));
    }

    [Fact]
    public async Task GizletMirrorOverrideSkipsDohAndIpLookup()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        var handler = new StubHandler((_, _) => throw new InvalidOperationException("must not make network calls when GIZLET_MIRROR is set"));
        using var http = new HttpClient(handler);
        using var manager = new SiteManager(
            layout,
            http,
            mirrorEnv: () => "http://127.0.0.1:8080/",
            watchNetwork: false,
            lookupAddress: _ => throw new InvalidOperationException("must not run STUN when GIZLET_MIRROR is set"));

        Assert.False(manager.NeedsInitialDetection);
        Assert.True(manager.Current.IsOverride);
        Assert.Equal("http://127.0.0.1:8080", manager.Current.OriginText);
        await manager.InitializeAsync();
        await manager.RefreshAsync();
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void IgnoresLegacyMirrorJsonAndUnknownFieldsInSiteJson()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        Directory.CreateDirectory(layout.Store);
        File.WriteAllText(Path.Combine(layout.Store, "mirror.json"), "\"custom.example\"");
        Directory.CreateDirectory(layout.Settings);
        File.WriteAllText(layout.SitePreferences, """{"region":"CN","mirror":"gizlet.cc","store_mirror":"custom.example","unknown":123}""");

        var prefs = SitePreferences.Load(layout.SitePreferences);
        Assert.Equal("cn", prefs.Region);
        Assert.Equal("gizlet.cc", prefs.Mirror);

        // Without site.json, legacy store/mirror.json is completely ignored.
        File.Delete(layout.SitePreferences);
        var fresh = SitePreferences.Load(layout.SitePreferences);
        Assert.Null(fresh.Region);
        Assert.Null(fresh.Mirror);
    }

    [Fact]
    public async Task StoreClientRewritesOfficialAssetsAndEnforcesHttps()
    {
        var mirrors = MirrorTable.Parse("cn: gizlet.cc")!;
        var cnSite = GizletSite.Resolve(new SitePreferences { Region = "cn" }, mirrors, null);
        var payload = Encoding.UTF8.GetBytes("pkg-bytes");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));

        var handler = new StubHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return path switch
            {
                "/api/v1/featured" => Task.FromResult(JsonResponse("""
                    {
                      "hero": [{
                        "repo": "github.com/a/b",
                        "id": "io.gizlet.a",
                        "name": "A",
                        "kind": "app",
                        "targets": ["x86_64-pc-windows-msvc"],
                        "icon_url": "https://gizlet.io/assets/icons/a.png",
                        "cover_url": "https://gizlet.io/assets/covers/a.png",
                        "screenshots": ["https://gizlet.io/assets/shots/1.png", "http://evil.example/bad.png"],
                        "about_urls": {"en": "https://gizlet.io/assets/about/en.md", "ja": "http://evil.example/ja.md"}
                      }],
                      "sections": []
                    }
                    """)),
                "/api/v1/gizlets/github.com/a/b/install" => Task.FromResult(JsonResponse($$"""
                    {
                      "repo": "github.com/a/b",
                      "repository_id": 1,
                      "id": "io.gizlet.a",
                      "name": "A",
                      "kind": "app",
                      "version": "1.0.0",
                      "tag": "v1.0.0",
                      "package": {
                        "file": "a.gzl",
                        "target": "x86_64-pc-windows-msvc",
                        "tier": "full",
                        "entry": "a.exe",
                        "size": {{payload.Length}},
                        "sha256": "{{sha256}}",
                        "url": "https://gizlet.io/assets/packages/a.gzl"
                      }
                    }
                    """)),
                "/assets/packages/a.gzl" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload),
                    RequestMessage = request,
                }),
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
            };
        });
        using var http = new HttpClient(handler);
        var store = new StoreClient(http, new WindowsTarget(Architecture.X64), cnSite);

        var featured = await store.FeaturedAsync();
        var gizlet = Assert.Single(featured.Hero);
        Assert.Equal("https://gizlet.cc/assets/icons/a.png", gizlet.IconUrl?.ToString());
        Assert.Equal("https://gizlet.cc/assets/covers/a.png", gizlet.CoverUrl?.ToString());
        Assert.Equal([new Uri("https://gizlet.cc/assets/shots/1.png")], gizlet.Screenshots);
        Assert.Equal(new Uri("https://gizlet.cc/assets/about/en.md"), gizlet.AboutUrls["en"]);
        Assert.False(gizlet.AboutUrls.ContainsKey("ja"));

        var install = await store.InstallAsync(gizlet);
        Assert.Equal("https://gizlet.cc/assets/packages/a.gzl", install.Package!.Url?.ToString());

        using var temp = new TempDirectory();
        var downloaded = await store.DownloadAsync(install.Package!, temp.Path);
        Assert.Equal(payload, File.ReadAllBytes(downloaded));
        Assert.Contains(handler.Requests, uri => uri.ToString() == "https://gizlet.cc/assets/packages/a.gzl");

        // Plain HTTP download is refused when not matching an http:// GIZLET_MIRROR.
        var badHttp = install.Package! with { Url = new Uri("http://evil.example/a.gzl") };
        var error = await Assert.ThrowsAsync<GizletException>(() => store.DownloadAsync(badHttp, temp.Path));
        Assert.Equal(GizletError.StoreUnavailable, error.Error);
    }

    [Fact]
    public async Task UpdateCheckerUsesActiveSiteAndRespectsHttpMirrorRule()
    {
        var mirrors = MirrorTable.Parse("cn: gizlet.cc")!;
        var cnSite = GizletSite.Resolve(new SitePreferences { Region = "cn" }, mirrors, null);
        var envelopeJson = Fixtures.Text("release-v0.1.0.update.json");

        var handler = new StubHandler((request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(envelopeJson, Encoding.UTF8, "application/json"),
            RequestMessage = request,
        }));
        using var http = new HttpClient(handler);
        var checker = new UpdateChecker(http, new SemVersion(0, 0, 0), "x64", SshPublicKey.Parse(UpdateManifest.TrustedKey), cnSite);
        var update = await checker.CheckAsync();
        Assert.NotNull(update);
        Assert.Equal("https://gizlet.cc/assets/windows/update.json", handler.Requests[0].ToString());
        Assert.Equal("https://gizlet.cc/assets/windows/releases/v0.1.0/GizletSetup-0.1.0-x64.exe", update.InstallerUrl.ToString());

        // Plain HTTP is allowed when matching an http:// GIZLET_MIRROR.
        var localHttp = GizletSite.Resolve(new SitePreferences(), MirrorTable.Empty, null, "http://127.0.0.1:8080");
        var localChecker = new UpdateChecker(http, new SemVersion(0, 0, 0), "x64", SshPublicKey.Parse(UpdateManifest.TrustedKey), localHttp);
        var localUpdate = await localChecker.CheckAsync();
        Assert.NotNull(localUpdate);
        Assert.Equal("http://127.0.0.1:8080/assets/windows/releases/v0.1.0/GizletSetup-0.1.0-x64.exe", localUpdate.InstallerUrl.ToString());

        // Plain HTTP is refused without an http:// GIZLET_MIRROR override.
        var nonOverrideHttp = new UpdateChecker(http, new SemVersion(0, 0, 0), "x64", SshPublicKey.Parse(UpdateManifest.TrustedKey), new Uri("http://evil.example/update.json"));
        var bad = await Assert.ThrowsAsync<GizletException>(() => nonOverrideHttp.CheckAsync());
        Assert.Equal(GizletError.UpdateBadManifest, bad.Error);
    }

    [Fact]
    public void StripsGizletMirrorAndStunServersFromLaunchedAppEnvironment()
    {
        var previousMirror = Environment.GetEnvironmentVariable(GizletSite.MirrorEnvVar);
        var previousStun = Environment.GetEnvironmentVariable(StunClient.StunServersEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(GizletSite.MirrorEnvVar, "http://127.0.0.1:8080");
            Environment.SetEnvironmentVariable(StunClient.StunServersEnvVar, "127.0.0.1:3478");
            var manifest = new PackageManifest
            {
                Schema = 2, Kind = "app", Id = "io.gizlet.test", Name = "Test", Version = "1.0.0",
                Target = "x86_64-pc-windows-msvc", Tier = "full", Entry = "bin/test.exe",
            };
            var app = new InstalledApp(manifest, "/apps/io.gizlet.test", null);
            using var temp = new TempDirectory();
            var start = AppLaunch.StartInfo(app, "0123456789ab", new DataLayout(temp.Path), "en");
            Assert.False(start.Environment.ContainsKey(GizletSite.MirrorEnvVar));
            Assert.False(start.Environment.ContainsKey(StunClient.StunServersEnvVar));
        }
        finally
        {
            Environment.SetEnvironmentVariable(GizletSite.MirrorEnvVar, previousMirror);
            Environment.SetEnvironmentVariable(StunClient.StunServersEnvVar, previousStun);
        }
    }

    [Fact]
    public void LocalizesTerritoryDisplayNamesAcrossSupportedLanguages()
    {
        Assert.Equal("China", SiteRegions.DisplayName("cn", "en"));
        Assert.Equal("中国", SiteRegions.DisplayName("cn", "zh-CN"));
        Assert.Equal("日本", SiteRegions.DisplayName("jp", "ja"));
        Assert.Contains(SiteRegions.DisplayName("tw", "zh-TW"), new[] { "台灣", "臺灣" });
        Assert.Equal("CN · 中国", SiteRegions.Label("cn", "zh-CN"));
        Assert.Equal("US · United States", SiteRegions.Label("us", "en"));
        // Non-ISO CLDR codes in territories.tsv never throw.
        Assert.Equal("EU · European Union", SiteRegions.Label("eu", "en"));
        Assert.Equal("EU · 欧盟", SiteRegions.Label("eu", "zh-CN"));
    }

    [Fact]
    public async Task PreservesCachedRegionWhenLocationRefreshFailsAndDefaultsToGizletIoWhenCold()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var failIp = true;
        var handler = new StubHandler((request, _) =>
        {
            var host = request.RequestUri!.Host;
            if (host is "223.5.5.5" or "1.1.1.1")
            {
                return Task.FromResult(JsonResponse("""{"Status":0,"Answer":[{"name":"sites.gizlet.io.","type":16,"data":"\"cn: gizlet.cc\""}]}"""));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        using var http = new HttpClient(handler);
        using var manager = new SiteManager(
            layout,
            http,
            mirrorEnv: () => null,
            clock: () => now,
            watchNetwork: false,
            lookupAddress: _ => Task.FromResult(failIp ? PublicAddress.Empty : new PublicAddress("114.114.114.114", "cn")));

        // Cold start with no prior region and failed STUN cleanly defaults to gizlet.io.
        await manager.RefreshAsync(forceMirrors: true, forceLocation: true);
        Assert.Null(manager.EffectiveRegion);
        Assert.Equal("https://gizlet.io", manager.Current.OriginText);
        Assert.False(manager.Location!.Complete);

        // Once STUN succeeds, resolves to cn -> gizlet.cc.
        failIp = false;
        now = now.AddSeconds(35);
        await manager.RefreshAsync(forceMirrors: false, forceLocation: true);
        Assert.Equal("cn", manager.EffectiveRegion);
        Assert.Equal("https://gizlet.cc", manager.Current.OriginText);
        Assert.True(manager.Location!.Complete);

        // On a later refresh when STUN fails, preserve the last detected region and mark incomplete for retry.
        failIp = true;
        now = now.AddHours(2);
        await manager.RefreshAsync(forceMirrors: false, forceLocation: true);
        Assert.Equal("cn", manager.EffectiveRegion);
        Assert.Equal("https://gizlet.cc", manager.Current.OriginText);
        Assert.False(manager.Location!.Complete);
    }

    [Fact]
    public async Task PropagatesMirrorTableUpdateWhenOriginIsUnchanged()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var txt = "cn: gizlet.cc";
        var handler = new StubHandler((request, _) =>
        {
            var host = request.RequestUri!.Host;
            if (host is "223.5.5.5" or "1.1.1.1")
            {
                return Task.FromResult(JsonResponse($$"""{"Status":0,"Answer":[{"name":"sites.gizlet.io.","type":16,"data":"\"{{txt}}\""}]}"""));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        using var http = new HttpClient(handler);
        using var manager = new SiteManager(
            layout,
            http,
            mirrorEnv: () => null,
            clock: () => now,
            watchNetwork: false,
            lookupAddress: _ => Task.FromResult(new PublicAddress("114.114.114.114", "cn")));

        await manager.RefreshAsync(forceMirrors: true, forceLocation: true);
        Assert.Equal("https://gizlet.cc", manager.Current.OriginText);
        Assert.Equal("https://jp.gizlet.io/assets/a.png", manager.Current.AssetUri(new Uri("https://jp.gizlet.io/assets/a.png")).ToString());

        var stateChanged = 0;
        var siteChanged = 0;
        manager.StateChanged += (_, _) => stateChanged++;
        manager.SiteChanged += (_, _) => siteChanged++;

        txt = "cn: gizlet.cc, jp: jp.gizlet.io";
        now = now.AddHours(2);
        await manager.RefreshAsync(forceMirrors: true, forceLocation: false);

        Assert.Equal("https://gizlet.cc", manager.Current.OriginText);
        Assert.Equal(0, siteChanged);
        Assert.True(stateChanged > 0);
        Assert.Equal("https://gizlet.cc/assets/a.png", manager.Current.AssetUri(new Uri("https://jp.gizlet.io/assets/a.png")).ToString());
    }
}
