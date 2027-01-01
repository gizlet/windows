using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;

namespace Gizlet.Core.Tests;

/// <summary>A handheld's server in a test: answers by method and path, and records each request.</summary>
sealed class FakeHandheld(Func<FakeHandheld.Asked, HttpResponseMessage> answer) : HttpMessageHandler
{
    public sealed record Asked(HttpMethod Method, string Path, string Query, string? Authorization, string? Client, string? Range, byte[] Body)
    {
        public JsonNode? Json => Body.Length == 0 ? null : JsonNode.Parse(Body);
        public override string ToString() => $"{Method} {Path}";
    }

    public List<Asked> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var asked = new Asked(request.Method, request.RequestUri!.AbsolutePath, request.RequestUri.Query, request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues(HandheldClient.ClientHeader, out var client) ? client.Single() : null,
            request.Content?.Headers.ContentRange?.ToString(), body);
        lock (Requests) Requests.Add(asked);
        var response = answer(asked);
        response.RequestMessage ??= request;
        return response;
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public HandheldClient Client(Func<string, CancellationToken, Task<string>>? tickets = null) =>
        new(new Uri("https://10.0.8.23/"), LanTests.KeyA, this, tickets);
}

public class LanTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static readonly string KeyA = new('a', 64);
    internal static readonly string KeyB = new('b', 64);
    internal static readonly string KeyC = new('c', 64);

    static AccountDevice Handheld(string id, string? key, bool access = true, params string[] addresses) => new()
    {
        Id = id,
        ClientId = AccountDevice.HandheldClient,
        Name = id,
        Lan = key is null ? null : new LanInfo { Key = key, Host = id, Addresses = [.. addresses], Access = access },
    };

    // --- States ----------------------------------------------------------------------------------

    [Fact]
    public void TheListShowsEachHandheldByWhatItReportedAndWhatWasFound()
    {
        var old = Handheld("old", null);
        var off = Handheld("off", KeyA, access: false);
        var on = Handheld("on", KeyB);
        var bad = Handheld("bad", "not-a-key");

        Assert.Equal(HandheldState.NeedsUpdate, HandheldStates.Of(old, null));
        Assert.Equal(HandheldState.NeedsUpdate, HandheldStates.Of(bad, new HandheldPresence(PresenceKind.Found)));
        Assert.Equal(HandheldState.AccessOff, HandheldStates.Of(off, new HandheldPresence(PresenceKind.Found)));
        Assert.Equal(HandheldState.Searching, HandheldStates.Of(on, null));
        Assert.Equal(HandheldState.OnNetwork, HandheldStates.Of(on, new HandheldPresence(PresenceKind.Found, IPAddress.Loopback)));
        Assert.Equal(HandheldState.NotOnNetwork, HandheldStates.Of(on, HandheldPresence.Absent));
        Assert.Equal(HandheldState.Mismatch, HandheldStates.Of(on, new HandheldPresence(PresenceKind.Mismatch, IPAddress.Loopback, KeyC)));
    }

    [Fact]
    public void OnlyHandheldsAreListedThoseThatCanBeReachedFirst()
    {
        var list = HandheldStates.Handhelds(
        [
            Handheld("zeta-old", null),
            new AccountDevice { Id = "pc", ClientId = "gizlet-desktop", Name = "PC" },
            Handheld("beta-off", KeyA, access: false),
            Handheld("alpha-on", KeyB),
            Handheld("", KeyC),
        ]);
        Assert.Equal(["alpha-on", "beta-off", "zeta-old"], list.Select(d => d.Id));
    }

    [Fact]
    public void ReportedAddressesLeaveOutLinkLocalAndWhatIsNotAnAddress()
    {
        var lan = new LanInfo { Addresses = ["10.0.8.23", "fe80::1", "2001:db8::5", "gizlet-a1b2.local", "10.0.8.23", ""] };
        Assert.Equal([IPAddress.Parse("10.0.8.23"), IPAddress.Parse("2001:db8::5")], lan.Reachable());
    }

    // --- Keys --------------------------------------------------------------------------------------

    static X509Certificate2 SelfSigned(out string key)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        key = LanKey.OfSpki(ecdsa.ExportSubjectPublicKeyInfo());
        var request = new CertificateRequest("CN=gizlet-a1b2", ecdsa, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
    }

    [Fact]
    public void ACertificateIsTheHandheldsOnlyWhenItsPublicKeyHashesToTheKeyGizletIoRecorded()
    {
        using var certificate = SelfSigned(out var key);
        Assert.True(LanKey.IsKey(key));
        Assert.Equal(key, LanKey.Of(certificate));
        Assert.True(LanKey.Check(certificate, key, out var presented));
        Assert.Equal(key, presented);

        Assert.False(LanKey.Check(certificate, KeyA, out presented));
        Assert.Equal(key, presented);
        Assert.False(LanKey.Check(null, key, out presented));
        Assert.Null(presented);
        // Upper case is not the form gizlet.io records.
        Assert.False(LanKey.Check(certificate, key.ToUpperInvariant(), out _));
    }

    [Fact]
    public void ThePinRemembersWhatAnsweredInsteadOfTheHandheld()
    {
        using var mine = SelfSigned(out var key);
        using var other = SelfSigned(out var otherKey);
        var pin = new LanPin(key);
        Assert.True(pin.Accept(mine));
        Assert.Null(pin.Presented);
        Assert.False(pin.Accept(other));
        Assert.Equal(otherKey, pin.Presented);
    }

    [Fact]
    public void TheMdnsTxtKNamesAKeyByItsFirstSixteenHexDigits()
    {
        var key = "0123456789abcdef" + new string('0', 48);
        Assert.True(LanKey.HasPrefix(key, "0123456789abcdef"));
        Assert.False(LanKey.HasPrefix(key, "0123456789ABCDEF"));
        Assert.False(LanKey.HasPrefix(key, "0123456789abcde"));
        Assert.False(LanKey.HasPrefix(key, null));
        Assert.False(LanKey.HasPrefix("short", "0123456789abcdef"));
    }

    // --- gizlet.io -------------------------------------------------------------------------------

    [Fact]
    public async Task TheAccountsDevicesComeWithTheirWiFiAccess()
    {
        var server = new PublishServer(_ => PublishServer.Json($$$"""
            {"devices":[
              {"id":"s1","client_id":"gizlet-os","name":"gizlet-a1b2","model":"R36S","os_version":"0.7.0","user_agent":null,
               "signed_in_at":"2026-12-01T00:00:00Z","last_active_at":"2026-12-10T05:00:00Z",
               "lan":{"key":"{{{KeyA}}}","host":"gizlet-a1b2","addresses":["10.0.8.23"],"access":true}},
              {"id":"s2","client_id":"gizlet-os","name":"old","model":"R36S","os_version":"0.6.4","lan":null},
              {"id":"s3","client_id":"gizlet-desktop","name":"PC"}]}
            """));
        var devices = await server.Client().DevicesAsync(Ct);

        Assert.Equal("GET /api/v1/me/devices", server.Requests.Single().ToString());
        Assert.Equal("Bearer tok", server.Requests.Single().Authorization);
        Assert.Equal(3, devices.Count);
        var a1b2 = devices[0];
        Assert.True(a1b2.IsHandheld);
        Assert.Equal(KeyA, a1b2.ValidLan!.Key);
        Assert.Equal(["10.0.8.23"], a1b2.Lan!.Addresses);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 5, 0, 0, TimeSpan.Zero), a1b2.LastActiveAt);
        Assert.Null(devices[1].Lan);
        Assert.False(devices[2].IsHandheld);
    }

    [Fact]
    public async Task ATicketIsAskedForTheHandheldsNonceWithThisPcsName()
    {
        var server = new PublishServer(asked => asked.Path == "/api/v1/me/devices/s%201/lan-ticket" || asked.Path == "/api/v1/me/devices/s 1/lan-ticket"
            ? PublishServer.Json("""{"ticket":"eyJ.t.sig","expires_in":120}""")
            : PublishServer.Error(HttpStatusCode.NotFound, "not_found"));
        var ticket = await server.Client().LanTicketAsync("s 1", "nonce-0123456789abcdef", "Yan's PC", Ct);

        var asked = server.Requests.Single();
        Assert.Equal("eyJ.t.sig", ticket);
        Assert.Equal(HttpMethod.Post, asked.Method);
        Assert.Equal("nonce-0123456789abcdef", (string?)asked.Json!["nonce"]);
        Assert.Equal("Yan's PC", (string?)asked.Json!["name"]);

        var refused = new PublishServer(_ => PublishServer.Error(HttpStatusCode.NotFound, "not_found"));
        var e = await Assert.ThrowsAsync<PublishException>(() => refused.Client().LanTicketAsync("s2", "nonce-0123456789abcdef", null, Ct));
        Assert.Equal("not_found", e.Code);
        Assert.Null(refused.Requests.Single().Json!["name"]);
    }

    [Fact]
    public async Task ADeviceCanBeRemovedFromTheAccount()
    {
        var server = new PublishServer(asked => asked.Method == HttpMethod.Delete && (asked.Path == "/api/v1/me/devices/s%201" || asked.Path == "/api/v1/me/devices/s 1")
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : PublishServer.Error(HttpStatusCode.NotFound, "not_found"));
        await server.Client().RemoveDeviceAsync("s 1", Ct);

        var asked = server.Requests.Single();
        Assert.Equal(HttpMethod.Delete, asked.Method);
        Assert.Equal("Bearer tok", asked.Authorization);

        var missing = new PublishServer(_ => PublishServer.Error(HttpStatusCode.NotFound, "not_found"));
        var e = await Assert.ThrowsAsync<PublishException>(() => missing.Client().RemoveDeviceAsync("s2", Ct));
        Assert.Equal(404, e.Status);
        Assert.Equal("not_found", e.Code);

        await Assert.ThrowsAsync<ArgumentException>(() => server.Client().RemoveDeviceAsync("", Ct));
    }

    // --- The handheld --------------------------------------------------------------------------

    const string Nonce = "n0nce-0123456789abcdefXYZ";

    static HttpResponseMessage Standard(FakeHandheld.Asked asked) => (asked.Method.Method, asked.Path) switch
    {
        ("GET", "/lan/v1/challenge") => FakeHandheld.Json($$"""{"nonce":"{{Nonce}}"}"""),
        ("POST", "/lan/v1/session") => FakeHandheld.Json("""{"token":"session-1","expires_in":43200}"""),
        ("GET", "/api/info") => FakeHandheld.Json("""{"device":"gizlet-a1b2","places":[{"id":"home","path":"/home"}],"uploads":"/data/device/remote-uploads","system":{"launcher":"v0.7.0","model":"R36S","gizlet_os":true,"storage":[{"id":"data","path":"/data","fs":"ext4","free":5,"total":9}]}}"""),
        _ => FakeHandheld.Json("""{"code":"not_found","message":"no such request"}""", HttpStatusCode.NotFound),
    };

    [Fact]
    public async Task ASessionIsATicketForTheHandheldsOwnNonceAndTheAccountTokenNeverGoesThere()
    {
        var handheld = new FakeHandheld(Standard);
        var nonces = new List<string>();
        using var client = handheld.Client((nonce, _) =>
        {
            nonces.Add(nonce);
            return Task.FromResult("ticket-for-" + nonce);
        });
        await client.SignInAsync(Ct);
        var info = await client.InfoAsync(Ct);

        Assert.Equal([Nonce], nonces);
        Assert.Equal("session-1", client.Token);
        Assert.Equal(["GET /lan/v1/challenge", "POST /lan/v1/session", "GET /api/info"], handheld.Requests.Select(r => r.ToString()));
        Assert.Equal("ticket-for-" + Nonce, (string?)handheld.Requests[1].Json!["ticket"]);
        Assert.Null(handheld.Requests[0].Authorization);
        Assert.Null(handheld.Requests[1].Authorization);
        Assert.Equal("Bearer session-1", handheld.Requests[2].Authorization);
        Assert.All(handheld.Requests, r => Assert.NotNull(r.Client));
        Assert.Equal("R36S", info.System.Model);
        Assert.Equal(5, info.System.Storage.Single().Free);
        Assert.Equal("/home", info.Places.Single().Path);
    }

    [Fact]
    public async Task ASessionThatEndedIsGotAgainOnceAndTheRequestSentAgain()
    {
        var sessions = 0;
        var handheld = new FakeHandheld(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", "/lan/v1/session") => FakeHandheld.Json($$"""{"token":"session-{{++sessions}}","expires_in":43200}"""),
            ("GET", "/api/apps") when asked.Authorization == "Bearer session-2" => FakeHandheld.Json("""{"programs":[{"id":"io.gizlet.live","name":"Live","version":"1.0.0","kind":"app","source":"github.com/gizlet/live"}]}"""),
            ("GET", "/api/apps") => FakeHandheld.Json("""{"code":"unauthorized","message":"no session"}""", HttpStatusCode.Unauthorized),
            _ => Standard(asked),
        });
        using var client = handheld.Client((nonce, _) => Task.FromResult("t"));
        await client.SignInAsync(Ct);
        var programs = await client.ProgramsAsync(Ct);

        Assert.Equal("io.gizlet.live", programs.Programs.Single().Id);
        Assert.Equal("github.com/gizlet/live", programs.Programs.Single().Source);
        Assert.Equal(["GET /lan/v1/challenge", "POST /lan/v1/session", "GET /api/apps", "GET /lan/v1/challenge", "POST /lan/v1/session", "GET /api/apps"],
            handheld.Requests.Select(r => r.ToString()));

        // Refused again with the new session: said, not tried forever.
        var refusing = new FakeHandheld(asked => asked.Path == "/api/apps"
            ? FakeHandheld.Json("""{"code":"unauthorized","message":"no session"}""", HttpStatusCode.Unauthorized)
            : Standard(asked));
        using var stubborn = refusing.Client((_, _) => Task.FromResult("t"));
        var e = await Assert.ThrowsAsync<HandheldException>(() => stubborn.ProgramsAsync(Ct));
        Assert.True(e.IsUnauthorized);
        Assert.Equal(2, refusing.Requests.Count(r => r.Path == "/api/apps"));
    }

    [Fact]
    public async Task WhatTheHandheldRefusesComesBackWithItsCodeAndMessage()
    {
        var handheld = new FakeHandheld(_ => FakeHandheld.Json("""{"code":"failed","message":"io.gizlet.x is not installed"}""", HttpStatusCode.UnprocessableEntity));
        using var client = handheld.Client();
        client.Token = "s";
        var e = await Assert.ThrowsAsync<HandheldException>(() => client.UninstallAsync("io.gizlet.x", Ct));
        Assert.Equal(422, e.Status);
        Assert.Equal("failed", e.Code);
        Assert.Equal("io.gizlet.x is not installed", e.Message);
        Assert.Equal("POST /api/apps/io.gizlet.x/uninstall", handheld.Requests.Single().ToString());

        var silent = new FakeHandheld(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var other = silent.Client();
        Assert.Equal("not_found", (await Assert.ThrowsAsync<HandheldException>(() => other.InfoAsync(Ct))).Code);
    }

    [Fact]
    public async Task AFileGoesUpInPiecesGoingOnFromWhereTheHandheldSaysItIs()
    {
        var file = Path.Combine(Path.GetTempPath(), $"gizlet-upload-{Guid.NewGuid():N}.gzl");
        var size = HandheldClient.Chunk * 2 + 1000;
        await File.WriteAllBytesAsync(file, RandomNumberGenerator.GetBytes(size), Ct);
        try
        {
            var puts = 0;
            var received = new List<string>();
            var handheld = new FakeHandheld(asked =>
            {
                switch (asked.Method.Method, asked.Path)
                {
                    case ("POST", "/api/uploads"):
                        return FakeHandheld.Json($$"""{"id":"u7","path":"{{(string?)asked.Json!["path"]}}","offset":0}""", HttpStatusCode.Created);
                    case ("PUT", "/api/uploads/u7"):
                        received.Add(asked.Range!);
                        puts++;
                        // The answer to the first piece was lost: the handheld says where it is.
                        if (puts == 2) return FakeHandheld.Json($$"""{"code":"offset","message":"the upload is elsewhere","offset":{{HandheldClient.Chunk}}}""", HttpStatusCode.Conflict);
                        var end = long.Parse(asked.Range!.Split('-', '/')[1], System.Globalization.CultureInfo.InvariantCulture) + 1;
                        return FakeHandheld.Json(end == size ? $$"""{"offset":{{end}},"done":true}""" : $$"""{"offset":{{(puts == 1 ? 0 : end)}}}""");
                    case ("POST", "/api/install"):
                        return FakeHandheld.Json("""{"id":"io.gizlet.live","name":"Live","version":"1.2.0","kind":"app","updated":true}""");
                    default:
                        return Standard(asked);
                }
            });
            using var client = handheld.Client();
            client.Token = "s";
            long progress = 0;
            var installed = await client.InstallFileAsync(file, "/data/device/remote-uploads", new SyncProgress(n => progress += n), Ct);

            var start = handheld.Requests[0];
            var remote = (string)start.Json!["path"]!;
            Assert.Matches(@"^/data/device/remote-uploads/[0-9a-f]{16}/gizlet-upload-[0-9a-f]{32}\.gzl$", remote);
            Assert.Equal(size, (long)start.Json!["size"]!);
            Assert.False((bool)start.Json!["replace"]!);
            Assert.Equal([$"bytes 0-{HandheldClient.Chunk - 1}/{size}", $"bytes 0-{HandheldClient.Chunk - 1}/{size}",
                $"bytes {HandheldClient.Chunk}-{HandheldClient.Chunk * 2 - 1}/{size}", $"bytes {HandheldClient.Chunk * 2}-{size - 1}/{size}"], received);
            var install = handheld.Requests.Last();
            Assert.Equal("POST /api/install", install.ToString());
            Assert.Equal(remote, (string?)install.Json!["path"]);
            Assert.True(installed.Updated);
            Assert.Equal(size, progress);
            Assert.DoesNotContain(handheld.Requests, r => r.Method == HttpMethod.Delete);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task AnUploadThatFailsIsCancelledOnTheHandheld()
    {
        var file = Path.Combine(Path.GetTempPath(), $"gizlet-upload-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(file, new byte[5000], Ct);
        try
        {
            var handheld = new FakeHandheld(asked => (asked.Method.Method, asked.Path) switch
            {
                ("POST", "/api/uploads") => FakeHandheld.Json("""{"id":"u8","path":"/home/a.bin","offset":0}""", HttpStatusCode.Created),
                ("PUT", "/api/uploads/u8") => FakeHandheld.Json("""{"code":"space","message":"the card is full"}""", HttpStatusCode.InsufficientStorage),
                ("DELETE", "/api/uploads/u8") => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => Standard(asked),
            });
            using var client = handheld.Client();
            client.Token = "s";
            var e = await Assert.ThrowsAsync<HandheldException>(() => client.UploadAsync(file, "/home/a.bin", replace: false, cancellationToken: Ct));
            Assert.Equal("space", e.Code);
            Assert.Equal("DELETE /api/uploads/u8", handheld.Requests.Last().ToString());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task AnUploadTheHandheldStopsTakingIsGivenUpButAProgressingOneIsNot()
    {
        var file = Path.Combine(Path.GetTempPath(), $"gizlet-upload-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(file, new byte[3000], Ct);
        try
        {
            var stuck = new FakeHandheld(asked => (asked.Method.Method, asked.Path) switch
            {
                ("POST", "/api/uploads") => FakeHandheld.Json("""{"id":"u9","path":"/home/b.bin","offset":0}""", HttpStatusCode.Created),
                ("PUT", "/api/uploads/u9") => FakeHandheld.Json("""{"offset":0}"""),
                ("DELETE", "/api/uploads/u9") => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => Standard(asked),
            });
            using var client = stuck.Client();
            client.Token = "s";
            var e = await Assert.ThrowsAsync<HandheldException>(() => client.UploadAsync(file, "/home/b.bin", replace: false, cancellationToken: Ct));
            Assert.Equal("stuck", e.Code);
            Assert.InRange(stuck.Requests.Count(r => r.Method == HttpMethod.Put), 2, 30);
            Assert.Equal("DELETE /api/uploads/u9", stuck.Requests.Last().ToString());
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>A body that gives its first bytes and then nothing more, as a handheld that stopped answering.</summary>
    sealed class SilentStream : Stream
    {
        bool sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sent)
            {
                sent = true;
                buffer.Span[0] = 42;
                return 1;
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task ADownloadThatStopsComingIsGivenUp()
    {
        var handheld = new FakeHandheld(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SilentStream()) });
        using var client = handheld.Client();
        client.Token = "s";
        client.Idle = TimeSpan.FromMilliseconds(300);
        using var into = new MemoryStream();
        var e = await Assert.ThrowsAsync<HandheldException>(() => client.DownloadAsync("/home/notes.txt", into, cancellationToken: Ct));
        Assert.Equal(HandheldException.Network, e.Code);
        Assert.Equal(1, into.Length);
        // Cancelled by the caller: said as cancelled, not as the handheld.
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        client.Idle = TimeSpan.FromMinutes(5);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DownloadAsync("/home/notes.txt", Stream.Null, cancellationToken: cancel.Token));
    }

    [Fact]
    public void AStoreInstallIsRecordedWholeAndEverythingElseInTheOriginsIsKept()
    {
        var existing = """
            {"io.gizlet.other":{"repo":"github.com/gizlet/other","category":"game","repository_id":7,"version":"1.0.0","tag":"v1.0.0","sha256":"aa","channel":"dev","later":"kept"},
             "io.gizlet.live":{"repo":"github.com/old/live","version":"0.1.0","tag":"v0.1.0","sha256":"bb","future":{"x":1}}}
            """u8;
        var origin = new HandheldOrigin("github.com/gizlet/live", 42, "1.2.0", "v1.2.0", new string('c', 64), Store.ReleaseChannel.Dev, "app");
        var written = JsonNode.Parse(HandheldOrigins.With(existing, "io.gizlet.live", origin))!.AsObject();

        var live = written["io.gizlet.live"]!.AsObject();
        Assert.Equal("github.com/gizlet/live", (string?)live["repo"]);
        Assert.Equal(42, (long?)live["repository_id"]);
        Assert.Equal("1.2.0", (string?)live["version"]);
        Assert.Equal("v1.2.0", (string?)live["tag"]);
        Assert.Equal(new string('c', 64), (string?)live["sha256"]);
        Assert.Equal("dev", (string?)live["channel"]);
        Assert.Equal("app", (string?)live["category"]);
        Assert.Equal(1, (int?)live["future"]!["x"]);
        Assert.Equal("kept", (string?)written["io.gizlet.other"]!["later"]);
        Assert.Equal("dev", (string?)written["io.gizlet.other"]!["channel"]);

        var channels = HandheldOrigins.Channels(HandheldOrigins.With(existing, "io.gizlet.live", origin with { Channel = Store.ReleaseChannel.Stable }));
        Assert.Equal(Store.ReleaseChannel.Dev, channels["io.gizlet.other"]);
        Assert.Equal(Store.ReleaseChannel.Stable, channels["io.gizlet.live"]);

        // No file yet, or one the handheld cannot read: the record alone, with a category it may lack.
        foreach (var start in new[] { ""u8.ToArray(), "not json"u8.ToArray(), "[1]"u8.ToArray() })
        {
            var fresh = JsonNode.Parse(HandheldOrigins.With(start, "io.gizlet.live", origin with { Category = null, RepositoryId = null }))!.AsObject();
            Assert.Single(fresh);
            Assert.Null(fresh["io.gizlet.live"]!["category"]);
            Assert.True(fresh["io.gizlet.live"]!.AsObject().ContainsKey("repository_id"));
        }
        Assert.Empty(HandheldOrigins.Channels("garbage"u8));
    }

    [Fact]
    public void MarksAppsTheHandheldFollowsOnDev()
    {
        var channels = HandheldOrigins.Channels("""{"io.gizlet.recettear":{"channel":"dev"},"io.gizlet.live":{"channel":"stable"},"io.gizlet.old":{}}"""u8);
        Assert.True(HandheldOrigins.FollowsDev(channels, "io.gizlet.recettear"));
        Assert.False(HandheldOrigins.FollowsDev(channels, "io.gizlet.live"));
        Assert.False(HandheldOrigins.FollowsDev(channels, "io.gizlet.old"));
        Assert.False(HandheldOrigins.FollowsDev(channels, "io.gizlet.from-a-file"));
        Assert.False(HandheldOrigins.FollowsDev(HandheldOrigins.Channels(""u8), "io.gizlet.recettear"));
    }

    [Fact]
    public void ReadsTheBatteryWhenTheHandheldReportsIt()
    {
        static HandheldInfo Read(string system) => System.Text.Json.JsonSerializer.Deserialize<HandheldInfo>(
            $$"""{"device":"gizlet-a1b2","places":[],"system":{{system}}}""", JsonFile.Options)!;
        var charging = Read("""{"launcher":"v0.7.2","storage":[],"battery":{"percent":82,"charging":true}}""").System.Battery;
        Assert.NotNull(charging);
        Assert.Equal(82, charging.Shown);
        Assert.True(charging.Charging);
        Assert.Equal(100, Read("""{"battery":{"percent":104}}""").System.Battery!.Shown);
        Assert.False(Read("""{"battery":{"percent":5}}""").System.Battery!.Charging);
        // Older Gizlet OS, and a computer, say nothing of a battery.
        Assert.Null(Read("""{"launcher":"v0.6.4","storage":[]}""").System.Battery);
        Assert.Null(Read("""{"battery":null}""").System.Battery);
    }

    /// <summary>
    /// A handheld that keeps its origins.json and takes uploads and file installs in memory, answering slowly
    /// enough that two installs run side by side would interleave. With <paramref name="recordsOrigins"/> it
    /// records the origin <c>/api/install</c> names, as Gizlet OS does since it takes one; without, it is a
    /// handheld from before, which installs every package as a file.
    /// </summary>
    sealed class StoreHandheld(bool recordsOrigins = false) : HttpMessageHandler
    {
        readonly Lock gate = new();
        readonly Dictionary<string, (string Path, MemoryStream Data)> uploads = [];
        readonly Dictionary<string, byte[]> files = new() { ["/data/device/store/origins.json"] = """{"io.gizlet.kept":{"repo":"github.com/gizlet/kept","version":"1.0.0","tag":"v1.0.0","sha256":"aa"}}"""u8.ToArray() };
        int next;

        public byte[] Origins { get { lock (gate) return files["/data/device/store/origins.json"]; } }

        /// <summary>How many packages the handheld was asked to install.</summary>
        public int Installs { get; private set; }

        /// <summary>Where each upload went.</summary>
        public List<string> Uploaded { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(30, cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            lock (gate)
            {
                switch (request.Method.Method, path)
                {
                    case ("GET", "/api/file"):
                        return files.TryGetValue(query["path"]!, out var file)
                            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) }
                            : FakeHandheld.Json("""{"code":"not_found","message":"no such file"}""", HttpStatusCode.NotFound);
                    case ("POST", "/api/uploads"):
                    {
                        var start = JsonNode.Parse(body)!;
                        var id = $"u{++next}";
                        uploads[id] = ((string)start["path"]!, new MemoryStream());
                        Uploaded.Add((string)start["path"]!);
                        return FakeHandheld.Json($$"""{"id":"{{id}}","path":"{{(string)start["path"]!}}","offset":0}""", HttpStatusCode.Created);
                    }
                    case ("PUT", _) when path.StartsWith("/api/uploads/", StringComparison.Ordinal):
                    {
                        var (target, data) = uploads[path["/api/uploads/".Length..]];
                        data.Write(body);
                        var total = request.Content!.Headers.ContentRange!.Length!.Value;
                        if (data.Length < total) return FakeHandheld.Json($$"""{"offset":{{data.Length}}}""");
                        files[target] = data.ToArray();
                        return FakeHandheld.Json($$"""{"offset":{{data.Length}},"done":true}""");
                    }
                    case ("POST", "/api/install"):
                    {
                        Installs++;
                        var asked = JsonNode.Parse(body)!;
                        var at = (string)asked["path"]!;
                        var id = Path.GetFileNameWithoutExtension(at);
                        // As the handheld's installer does: whatever has the ID is replaced, and its record with it.
                        var origins = JsonNode.Parse(files["/data/device/store/origins.json"])!.AsObject();
                        var recorded = recordsOrigins && asked["origin"] is JsonObject;
                        if (recorded) origins[id] = asked["origin"]!.DeepClone();
                        else origins.Remove(id);
                        files["/data/device/store/origins.json"] = Encoding.UTF8.GetBytes(origins.ToJsonString());
                        var answer = $$"""{"id":"{{id}}","name":"{{id}}","version":"1.0.0","kind":"app","updated":false""";
                        return FakeHandheld.Json(answer + (recordsOrigins ? $$""","origin_recorded":{{(recorded ? "true" : "false")}}}""" : "}"));
                    }
                    default:
                        return FakeHandheld.Json("""{"code":"not_found","message":"no such request"}""", HttpStatusCode.NotFound);
                }
            }
        }
    }

    [Fact]
    public async Task StoreInstallsSideBySideBothKeepTheirOrigins()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"gizlet-origins-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var handheld = new StoreHandheld();
            using var client = new HandheldClient(new Uri("https://10.0.8.23/"), KeyA, handheld) { Token = "s" };
            async Task<HandheldInstalled> Install(string id, Store.ReleaseChannel channel)
            {
                var file = Path.Combine(folder, id + ".gzl");
                await File.WriteAllBytesAsync(file, new byte[2000], Ct);
                return await client.InstallStoreFileAsync(file, "/data/device/remote-uploads", "/data/device", id,
                    new HandheldOrigin($"github.com/gizlet/{id}", 1, "1.0.0", "v1.0.0", new string('d', 64), channel), cancellationToken: Ct);
            }
            var installs = await Task.WhenAll(Install("io.gizlet.one", Store.ReleaseChannel.Dev), Install("io.gizlet.two", Store.ReleaseChannel.Stable));

            Assert.All(installs, i => Assert.True(i.OriginRecorded));
            var channels = HandheldOrigins.Channels(handheld.Origins);
            Assert.Equal(Store.ReleaseChannel.Dev, channels["io.gizlet.one"]);
            Assert.Equal(Store.ReleaseChannel.Stable, channels["io.gizlet.two"]);
            Assert.True(channels.ContainsKey("io.gizlet.kept"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A Store install from a PC of its own: each PC has its own connection, and so its own turns.</summary>
    static async Task<HandheldInstalled> InstallFromAnotherPc(StoreHandheld handheld, string folder, string id)
    {
        using var client = new HandheldClient(new Uri("https://10.0.8.23/"), KeyA, handheld, disposeHandler: false) { Token = "s" };
        var file = Path.Combine(folder, id + ".gzl");
        await File.WriteAllBytesAsync(file, new byte[1500], Ct);
        return await client.InstallStoreFileAsync(file, "/data/device/remote-uploads", "/data/device", id,
            new HandheldOrigin($"github.com/gizlet/{id}", 3, "2.0.0", "v2.0.0", new string('f', 64), Store.ReleaseChannel.Dev), cancellationToken: Ct);
    }

    [Fact]
    public async Task PcsInstallingSideBySideAllKeepTheirOrigins()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"gizlet-origins-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            // Gizlet OS 0.6.4 and later record each origin with its install, under the installer's lock.
            var handheld = new StoreHandheld(recordsOrigins: true);
            var installs = await Task.WhenAll(
                InstallFromAnotherPc(handheld, folder, "io.gizlet.left"),
                InstallFromAnotherPc(handheld, folder, "io.gizlet.right"),
                InstallFromAnotherPc(handheld, folder, "io.gizlet.third"));

            Assert.All(installs, i => Assert.True(i.OriginRecorded));
            var channels = HandheldOrigins.Channels(handheld.Origins);
            Assert.Equal(["io.gizlet.kept", "io.gizlet.left", "io.gizlet.right", "io.gizlet.third"], channels.Keys.Order());
            Assert.Equal(Store.ReleaseChannel.Dev, channels["io.gizlet.left"]);
            Assert.DoesNotContain("/data/device/store/origins.json", handheld.Uploaded);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task PcsInstallingOnAnOlderHandheldInstallEverything()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"gizlet-origins-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            // A handheld from before Gizlet OS 0.6.4 takes no origin with an install, so each PC patches
            // origins.json afterwards (HandheldClient.RecordOriginAsync). Installs at the same moment can
            // lose one of those records, so here only what holds however they interleave is checked.
            var handheld = new StoreHandheld();
            await Task.WhenAll(
                InstallFromAnotherPc(handheld, folder, "io.gizlet.left"),
                InstallFromAnotherPc(handheld, folder, "io.gizlet.right"),
                InstallFromAnotherPc(handheld, folder, "io.gizlet.third"));
            Assert.Equal(3, handheld.Installs);
            var channels = HandheldOrigins.Channels(handheld.Origins);
            Assert.True(channels.ContainsKey("io.gizlet.kept"), "a record nobody changed stays");
            Assert.All(channels.Where(c => c.Key != "io.gizlet.kept"), c => Assert.Equal(Store.ReleaseChannel.Dev, c.Value));

            // One after another, from PCs of their own, every record stays.
            foreach (var id in new[] { "io.gizlet.four", "io.gizlet.five", "io.gizlet.six" })
            {
                Assert.True((await InstallFromAnotherPc(handheld, folder, id)).OriginRecorded);
            }
            channels = HandheldOrigins.Channels(handheld.Origins);
            Assert.All(new[] { "io.gizlet.kept", "io.gizlet.four", "io.gizlet.five", "io.gizlet.six" }, id => Assert.True(channels.ContainsKey(id), id));
            Assert.Equal(6, handheld.Installs);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task AStorePackageReplacesAnAppInstalledFromAnotherRepository()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"gizlet-origins-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var current in new[] { false, true })
            {
                var handheld = new StoreHandheld(recordsOrigins: current);
                using var client = new HandheldClient(new Uri("https://10.0.8.23/"), KeyA, handheld) { Token = "s" };
                var file = Path.Combine(folder, "io.gizlet.kept.gzl");
                await File.WriteAllBytesAsync(file, new byte[500], Ct);
                // io.gizlet.kept came from github.com/gizlet/kept: another repository's package replaces it, and its record.
                var replaced = await client.InstallStoreFileAsync(file, "/data/device/remote-uploads", "/data/device", "io.gizlet.kept",
                    new HandheldOrigin("github.com/someone-else/kept", 9, "2.0.0", "v2.0.0", new string('e', 64), Store.ReleaseChannel.Dev), cancellationToken: Ct);
                Assert.True(replaced.OriginRecorded);
                Assert.Equal(1, handheld.Installs);
                var record = JsonNode.Parse(handheld.Origins)!["io.gizlet.kept"]!;
                Assert.Equal(("github.com/someone-else/kept", 9L, "dev"), ((string?)record["repo"], (long?)record["repository_id"], (string?)record["channel"]));
                // A handheld that records it with the install leaves origins.json to its own installer.
                Assert.Equal(!current, handheld.Uploaded.Contains("/data/device/store/origins.json"));

                // The first repository again replaces that.
                var back = await client.InstallStoreFileAsync(file, "/data/device/remote-uploads", "/data/device", "io.gizlet.kept",
                    new HandheldOrigin("github.com/gizlet/kept", 1, "2.0.0", "v2.0.0", new string('e', 64), Store.ReleaseChannel.Stable), cancellationToken: Ct);
                Assert.True(back.OriginRecorded);
                Assert.Equal("github.com/gizlet/kept", (string?)JsonNode.Parse(handheld.Origins)!["io.gizlet.kept"]!["repo"]);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task TheOriginGoesWithTheInstallWhenTheHandheldRecordsIt()
    {
        var file = Path.Combine(Path.GetTempPath(), $"gizlet-origin-{Guid.NewGuid():N}.gzl");
        await File.WriteAllBytesAsync(file, new byte[700], Ct);
        try
        {
            var handheld = new StoreHandheld(recordsOrigins: true);
            using var client = new HandheldClient(new Uri("https://10.0.8.23/"), KeyA, handheld) { Token = "s" };
            var origin = new HandheldOrigin("gizlet.io/idy/rocket-snail", 1_000_000_000_042, "0.3.0", "v0.3.0", new string('c', 64), Store.ReleaseChannel.Stable, "games");
            var installed = await client.InstallStoreFileAsync(file, "/data/device/remote-uploads", "/data/device", Path.GetFileNameWithoutExtension(file), origin, cancellationToken: Ct);
            Assert.True(installed.OriginRecorded);
            Assert.DoesNotContain("/data/device/store/origins.json", handheld.Uploaded);
            var record = JsonNode.Parse(handheld.Origins)![installed.Id]!.AsObject();
            Assert.Equal(HandheldOrigins.Record(origin).ToJsonString(), record.ToJsonString());
            Assert.True(HandheldOrigins.Has(handheld.Origins, installed.Id, origin));
            // A package installed as a file sends none, and its record goes.
            var plain = await client.InstallFileAsync(file, "/data/device/remote-uploads", cancellationToken: Ct);
            Assert.False(plain.OriginRecorded);
            Assert.Null(JsonNode.Parse(handheld.Origins)![plain.Id]);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ClosingTheConnectionEndsWhatIsRunningAndWhatWaitsForIt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hanging = new HangingHandler(started);
        var client = new HandheldClient(new Uri("https://10.0.8.23/"), KeyA, hanging) { Token = "s" };
        var file = Path.Combine(Path.GetTempPath(), $"gizlet-hang-{Guid.NewGuid():N}.gzl");
        await File.WriteAllBytesAsync(file, new byte[100], Ct);
        try
        {
            var installing = client.InstallFileAsync(file, "/data/device/remote-uploads", cancellationToken: Ct);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            var uninstalling = client.UninstallAsync("io.gizlet.live", Ct);
            client.Dispose();
            var first = await Assert.ThrowsAsync<HandheldException>(() => installing.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            var second = await Assert.ThrowsAsync<HandheldException>(() => uninstalling.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Equal(HandheldException.Closed, first.Code);
            Assert.Equal(HandheldException.Closed, second.Code);
            Assert.Equal(HandheldException.Closed, (await Assert.ThrowsAsync<HandheldException>(() => client.InfoAsync(Ct))).Code);
            Assert.Equal(1, hanging.Requests);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task DisconnectingStopsWhatRunsBeforeTheSessionIsRevoked()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hanging = new HangingHandler(started);
        var client = new HandheldClient(new Uri("https://10.0.8.23/"), KeyA, hanging) { Token = "s" };
        var file = Path.Combine(Path.GetTempPath(), $"gizlet-hang-{Guid.NewGuid():N}.gzl");
        await File.WriteAllBytesAsync(file, new byte[100], Ct);
        try
        {
            var installing = client.InstallFileAsync(file, "/data/device/remote-uploads", cancellationToken: Ct);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            var uninstalling = client.UninstallAsync("io.gizlet.live", Ct);
            // The revoke hangs too: the install and the uninstall waiting its turn end long before it gives up.
            var closing = client.CloseAsync(TimeSpan.FromSeconds(3));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(HandheldException.Closed, (await Assert.ThrowsAsync<HandheldException>(() => installing.WaitAsync(TimeSpan.FromSeconds(10), Ct))).Code);
            Assert.Equal(HandheldException.Closed, (await Assert.ThrowsAsync<HandheldException>(() => uninstalling.WaitAsync(TimeSpan.FromSeconds(10), Ct))).Code);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
            Assert.False(closing.IsCompleted);
            await closing.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Null(client.Token);
            // The upload's start, then the revoke; never the uninstall.
            Assert.Equal(2, hanging.Requests);
            Assert.Equal(HandheldException.Closed, (await Assert.ThrowsAsync<HandheldException>(() => client.ProgramsAsync(Ct))).Code);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>A handheld that takes the first request and never answers it.</summary>
    sealed class HangingHandler(TaskCompletionSource started) : HttpMessageHandler
    {
        public int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public void HandheldPathsArePosixPaths()
    {
        Assert.Equal("/home/a", HandheldPaths.Join("/home", "a"));
        Assert.Equal("/a", HandheldPaths.Join("/", "a"));
        Assert.Equal("/home", HandheldPaths.Parent("/home/a"));
        Assert.Equal("/", HandheldPaths.Parent("/home"));
        Assert.Equal("/", HandheldPaths.Parent("/"));
        Assert.True(HandheldPaths.IsName("save 1.zip"));
        Assert.False(HandheldPaths.IsName("a/b"));
        Assert.False(HandheldPaths.IsName(".."));
        Assert.False(HandheldPaths.IsName(""));
    }

    [Fact]
    public async Task TheDemoHandheldAnswersAsAHandheldDoes()
    {
        using var client = new HandheldClient(new Uri("https://10.0.8.23/"), KeyA, DemoHandhelds.Server(), (_, _) => Task.FromResult("t"));
        await client.SignInAsync(Ct);
        var before = (await client.ProgramsAsync(Ct)).Programs.Count;
        await client.UninstallAsync("io.gizlet.lights-on", Ct);
        var folder = await client.ListAsync("/home", Ct);
        Assert.Equal(before - 1, (await client.ProgramsAsync(Ct)).Programs.Count);
        Assert.Contains(folder.Entries, e => e.Dir && e.Name == "Screenshots");
        Assert.Contains("Wi-Fi access", await client.LogsAsync(cancellationToken: Ct), StringComparison.Ordinal);
        Assert.Contains("[launcher] ready", await client.LogsAsync(unit: HandheldLogs.SessionUnit, cancellationToken: Ct), StringComparison.Ordinal);
        var devices = DemoHandhelds.Devices(DateTimeOffset.UnixEpoch);
        HandheldState State(string id) => HandheldStates.Of(devices.Single(d => d.Id == id), DemoHandhelds.Found.Presence.GetValueOrDefault(id));
        Assert.Equal([HandheldState.OnNetwork, HandheldState.NotOnNetwork, HandheldState.AccessOff, HandheldState.NeedsUpdate],
            new[] { "demo-a1b2", "demo-max2", "demo-kid", "demo-77c0" }.Select(State));
        Assert.Equal(4, HandheldStates.Handhelds(devices).Count);
    }

    [Fact]
    public void ComputerNamesAreOneLineOfAtMost64Characters()
    {
        Assert.Equal("Yan's PC", ComputerName.Clean("  Yan's PC "));
        Assert.Equal("a b", ComputerName.Clean("a\tb"));
        Assert.Equal("Windows PC", ComputerName.Clean("\n\t"));
        Assert.Equal(64, ComputerName.Clean(new string('x', 100)).Length);
        Assert.False(string.IsNullOrWhiteSpace(ComputerName.Current()));
    }

    // --- mDNS --------------------------------------------------------------------------------------

    [Fact]
    public void TheQueryAsksForTheServiceWithAUnicastAnswer()
    {
        var query = Mdns.Query(0x1234, (Mdns.GizletService, DnsRecord.PointerRecord));
        var expected = new List<byte> { 0x12, 0x34, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in new[] { "_gizlet", "_tcp", "local" })
        {
            expected.Add((byte)label.Length);
            expected.AddRange(Encoding.ASCII.GetBytes(label));
        }
        expected.AddRange([0, 0, 12, 0x80, 1]);
        Assert.Equal(expected, query);
    }

    /// <summary>An answer as a handheld's resolved gives it: PTR, then SRV, TXT and A with compressed names.</summary>
    static byte[] Answer(string instance, string host, string k, IPAddress? address, ushort port = 443)
    {
        var bytes = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, (byte)(address is null ? 3 : 4), 0, 0, 0, 0 };
        void U16(int value)
        {
            bytes.Add((byte)(value >> 8));
            bytes.Add((byte)value);
        }
        void Labels(params string[] labels)
        {
            foreach (var label in labels)
            {
                bytes.Add((byte)label.Length);
                bytes.AddRange(Encoding.UTF8.GetBytes(label));
            }
        }
        void Header(ushort type, int length)
        {
            U16(type);
            U16(0x8001);
            bytes.AddRange([0, 0, 0x11, 0x94]);
            U16(length);
        }
        // _gizlet._tcp.local, at offset 12.
        Labels("_gizlet", "_tcp", "local");
        bytes.Add(0);
        var instanceAt = bytes.Count + 10;
        Header(DnsRecord.PointerRecord, 1 + instance.Length + 2);
        Labels(instance);
        bytes.AddRange([0xC0, 12]);
        // The instance's SRV, its name a pointer to the PTR's target.
        bytes.AddRange([0xC0, (byte)instanceAt]);
        var hostAt = bytes.Count + 10 + 6;
        Header(DnsRecord.Srv, 6 + 1 + host.Length + 7);
        U16(0);
        U16(0);
        U16(port);
        Labels(host, "local");
        bytes.Add(0);
        bytes.AddRange([0xC0, (byte)instanceAt]);
        var text = new[] { "v=1", "k=" + k, "k=ignored" };
        Header(DnsRecord.Txt, text.Sum(t => t.Length + 1));
        foreach (var t in text)
        {
            bytes.Add((byte)t.Length);
            bytes.AddRange(Encoding.ASCII.GetBytes(t));
        }
        if (address is not null)
        {
            bytes.AddRange([0xC0, (byte)hostAt]);
            Header(DnsRecord.A, 4);
            bytes.AddRange(address.GetAddressBytes());
        }
        return [.. bytes];
    }

    [Fact]
    public void AnAnswerGivesTheInstanceItsHostPortTxtAndAddress()
    {
        var packet = Answer("gizlet-a1b2", "gizlet-a1b2", "0123456789abcdef", IPAddress.Parse("10.0.8.23"));
        var records = Mdns.Parse(packet, IPAddress.Parse("10.0.8.99"));
        var service = Assert.Single(Mdns.Collect(records, Mdns.GizletService));

        Assert.Equal("gizlet-a1b2", service.Instance);
        Assert.Equal("gizlet-a1b2.local", service.Host);
        Assert.Equal(443, service.Port);
        Assert.Equal("1", service["v"]);
        Assert.Equal("0123456789abcdef", service["k"]);
        Assert.Equal([IPAddress.Parse("10.0.8.23")], service.Addresses);
    }

    [Fact]
    public void AnAnswerWithoutAnAddressGivesTheAddressItCameFrom()
    {
        var records = Mdns.Parse(Answer("gizlet-a1b2", "gizlet-a1b2", "0123456789abcdef", null), IPAddress.Parse("10.0.8.23"));
        Assert.Equal([IPAddress.Parse("10.0.8.23")], Assert.Single(Mdns.Collect(records, Mdns.GizletService)).Addresses);
    }

    [Fact]
    public void QueriesAndBrokenPacketsGiveNoRecords()
    {
        Assert.Empty(Mdns.Parse(Mdns.Query(1, (Mdns.GizletService, DnsRecord.PointerRecord))));
        Assert.Empty(Mdns.Parse(new byte[5]));
        var packet = Answer("gizlet-a1b2", "gizlet-a1b2", "0123456789abcdef", IPAddress.Parse("10.0.8.23"));
        // Cut in the middle: what came before the cut stays.
        Assert.Single(Mdns.Parse(packet.AsSpan(0, 60)));
        // A pointer to itself is not followed forever.
        var looping = (byte[])packet.Clone();
        looping[12] = 0xC0;
        looping[13] = 12;
        Assert.Empty(Mdns.Parse(looping));
    }

    // --- Finding ----------------------------------------------------------------------------------

    sealed class Probe(Dictionary<string, string?> keys) : IHandheldProbe
    {
        public List<IPAddress> Asked { get; } = [];

        public Task<string?> KeyAtAsync(IPAddress address, CancellationToken cancellationToken)
        {
            lock (Asked) Asked.Add(address);
            return Task.FromResult(keys.GetValueOrDefault(address.ToString()));
        }
    }

    static MdnsService Service(string name, string? k, params string[] addresses) =>
        new(name, name + ".local", 443, k is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["k"] = k, ["v"] = "1" },
            addresses.Select(IPAddress.Parse).ToList());

    [Fact]
    public async Task AHandheldIsFoundWhereItsOwnKeyAnswers()
    {
        var probe = new Probe(new() { ["10.0.8.23"] = KeyA, ["10.0.8.50"] = KeyB });
        var finder = new HandheldFinder(probe, _ => Task.FromResult<IReadOnlyList<MdnsService>>(
        [
            Service("b", KeyB[..16], "10.0.8.50"),
            Service("stranger", "ffffffffffffffff", "10.0.8.77"),
            Service("stranger", "ffffffffffffffff", "10.0.8.77"),
            Service("off", KeyC[..16], "10.0.8.60"),
        ]));
        var found = await finder.FindAsync(
        [
            Handheld("a", KeyA, true, "10.0.8.23"),
            Handheld("b", KeyB, true, "10.0.8.12"),
            Handheld("off", KeyC, false, "10.0.8.60"),
            Handheld("old", null),
        ], cancellationToken: Ct);

        Assert.Equal(new HandheldPresence(PresenceKind.Found, IPAddress.Parse("10.0.8.23")), found.Presence["a"]);
        // Moved since it last said where it was: mDNS has it.
        Assert.Equal(new HandheldPresence(PresenceKind.Found, IPAddress.Parse("10.0.8.50")), found.Presence["b"]);
        Assert.False(found.Presence.ContainsKey("off"));
        Assert.False(found.Presence.ContainsKey("old"));
        // A handheld with access off is still the account's; the stranger counts once.
        Assert.Equal(1, found.Others);
        // Each address read once; nothing for the handheld with access off.
        Assert.Equal(probe.Asked.Distinct().Count(), probe.Asked.Count);
        Assert.DoesNotContain(IPAddress.Parse("10.0.8.60"), probe.Asked);
    }

    [Fact]
    public async Task AnotherOfTheAccountsHandheldsAtAnOldAddressIsNotAMismatchButAStrangersKeyIs()
    {
        var finder = new HandheldFinder(new Probe(new() { ["10.0.8.23"] = KeyB, ["10.0.8.24"] = KeyC }), null);
        var found = await finder.FindAsync(
        [
            Handheld("a", KeyA, true, "10.0.8.23"),
            Handheld("b", KeyB, true),
            Handheld("c", "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd", true, "10.0.8.24"),
        ], cancellationToken: Ct);

        Assert.Equal(HandheldPresence.Absent, found.Presence["a"]);
        Assert.Equal(new HandheldPresence(PresenceKind.Mismatch, IPAddress.Parse("10.0.8.24"), KeyC), found.Presence["c"]);
        Assert.Equal(HandheldPresence.Absent, found.Presence["b"]);
    }

    [Fact]
    public async Task ATypedAddressFindsWhicheverHandheldAnswersThereAndBlamesNone()
    {
        var finder = new HandheldFinder(new Probe(new() { ["192.168.1.9"] = KeyB, ["192.168.1.10"] = KeyC }), null);
        var found = await finder.FindAsync([Handheld("a", KeyA), Handheld("b", KeyB)],
            [IPAddress.Parse("192.168.1.9"), IPAddress.Parse("192.168.1.10")], Ct);
        Assert.Equal(HandheldPresence.Absent, found.Presence["a"]);
        Assert.Equal(new HandheldPresence(PresenceKind.Found, IPAddress.Parse("192.168.1.9")), found.Presence["b"]);
    }

    [Fact]
    public async Task AnMdnsServiceAdvertisingTheHandheldWithAnotherKeyIsAMismatch()
    {
        var finder = new HandheldFinder(new Probe(new() { ["10.0.8.66"] = KeyC }),
            _ => Task.FromResult<IReadOnlyList<MdnsService>>([Service("a", KeyA[..16], "10.0.8.66")]));
        var found = await finder.FindAsync([Handheld("a", KeyA, true, "10.0.8.23")], cancellationToken: Ct);
        Assert.Equal(new HandheldPresence(PresenceKind.Mismatch, IPAddress.Parse("10.0.8.66"), KeyC), found.Presence["a"]);
        Assert.Equal(0, found.Others);
    }

    [Fact]
    public async Task MdnsThatFailsLeavesTheReportedAddresses()
    {
        var finder = new HandheldFinder(new Probe(new() { ["10.0.8.23"] = KeyA }),
            _ => throw new System.Net.Sockets.SocketException(10013));
        var found = await finder.FindAsync([Handheld("a", KeyA, true, "10.0.8.23")], cancellationToken: Ct);
        Assert.Equal(PresenceKind.Found, found.Presence["a"].Kind);
    }

    [Fact]
    public async Task RemoteInstallsAndSystemUpdatesReportInstallingStageBeforeApplyRequest()
    {
        var file = Path.Combine(Path.GetTempPath(), $"gizlet-stage-{Guid.NewGuid():N}.gzl");
        var payload = new byte[4096];
        await File.WriteAllBytesAsync(file, payload, Ct);
        try
        {
            var events = new List<string>();
            var handheld = new FakeHandheld(asked =>
            {
                events.Add($"{asked.Method.Method} {asked.Path}");
                return (asked.Method.Method, asked.Path) switch
                {
                    ("POST", "/api/uploads") => FakeHandheld.Json($$"""{"id":"u1","path":"{{(string?)asked.Json!["path"]}}","offset":0}""", HttpStatusCode.Created),
                    ("PUT", "/api/uploads/u1") => FakeHandheld.Json($$"""{"offset":{{payload.Length}},"done":true}"""),
                    ("POST", "/api/install") => FakeHandheld.Json("""{"id":"io.gizlet.demo","name":"Demo","version":"1.0.0","kind":"app","updated":false,"origin_recorded":true}"""),
                    ("POST", "/api/system/launcher") => FakeHandheld.Json("""{"output":"Updated"}"""),
                    _ => Standard(asked),
                };
            });
            using var client = handheld.Client();
            client.Token = "s";

            var progress = new SyncProgress(n => events.Add($"bytes:{n}"));
            var stage = new SyncStageProgress(s => events.Add($"stage:{s}"));
            await client.InstallFileAsync(file, "/data/device/remote-uploads", null, progress, stage, Ct);

            Assert.Equal([
                "stage:Uploading",
                "POST /api/uploads",
                $"bytes:{payload.Length}",
                "PUT /api/uploads/u1",
                "stage:Installing",
                "POST /api/install",
            ], events);

            events.Clear();
            var origin = new HandheldOrigin("github.com/gizlet/demo", 1, "1.0.0", "v1.0.0", new string('a', 64), Store.ReleaseChannel.Stable);
            await client.InstallStoreFileAsync(file, "/data/device/remote-uploads", "/data/device", "io.gizlet.demo", origin, null, progress, stage, Ct);

            Assert.Equal([
                "stage:Uploading",
                "POST /api/uploads",
                $"bytes:{payload.Length}",
                "PUT /api/uploads/u1",
                "stage:Installing",
                "POST /api/install",
            ], events);

            events.Clear();
            var output = await client.UpdateSystemFromFileAsync("launcher", file, "/data/device/remote-uploads", progress, stage, Ct);
            Assert.Equal("Updated", output);
            Assert.Equal([
                "stage:Uploading",
                "POST /api/uploads",
                $"bytes:{payload.Length}",
                "PUT /api/uploads/u1",
                "stage:Installing",
                "POST /api/system/launcher",
            ], events);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task HandheldLogsBuildsQueriesAndFiltersClearedHistory()
    {
        Assert.Equal("api/logs?unit=%2A&download=1&lines=500", HandheldLogs.QueryString(null));
        Assert.Equal("api/logs?unit=%2A&download=1&lines=500", HandheldLogs.QueryString("   "));
        Assert.Equal("api/logs?unit=session&download=1&lines=300", HandheldLogs.QueryString(HandheldLogs.SessionUnit, 300));
        Assert.Equal("api/logs?unit=gizlet-power.service&download=1&lines=20000", HandheldLogs.QueryString(HandheldLogs.PowerUnit, 999_999));
        Assert.Equal("gizlet-service-io.gizlet.tailscale.service", HandheldLogs.ServiceUnit(new HandheldProgram { Id = "io.gizlet.tailscale", Kind = "service" }));
        Assert.Equal("custom.service", HandheldLogs.ServiceUnit(new HandheldProgram { Id = "io.gizlet.tailscale", Kind = "service", Unit = "custom.service" }));

        // No checkpoint returns normalized lines as-is.
        Assert.Equal("a\nb", HandheldLogs.AfterCheckpoint(null, "a\r\nb\r\n"));
        // Unchanged snapshot stays empty after clear.
        Assert.Equal("", HandheldLogs.AfterCheckpoint("a\nb\n", "a\nb\n"));
        // Newly appended lines after clear are returned.
        Assert.Equal("c\nd", HandheldLogs.AfterCheckpoint("a\nb\n", "a\nb\nc\nd\n"));
        // Sliding journal window overlap returns only lines after the cleared tail.
        Assert.Equal("d\ne", HandheldLogs.AfterCheckpoint("a\nb\nc\n", "b\nc\nd\ne\n"));
        // Repeated lines prefer the longest suffix-prefix overlap.
        Assert.Equal("x", HandheldLogs.AfterCheckpoint("x\nx\n", "x\nx\nx\n"));
        // Shorter snapshot (such as /run/gizlet-session.log resetting on restart) shows fresh lines.
        Assert.Equal("boot 2", HandheldLogs.AfterCheckpoint("line 1\nline 2\nline 3\n", "boot 2\n"));
        // Full rollover with no overlap shows all current lines.
        Assert.Equal("new 1\nnew 2", HandheldLogs.AfterCheckpoint("old 1\nold 2\n", "new 1\nnew 2\n"));

        // Status change detection for lightweight polling.
        var baseSystem = new HandheldSystem
        {
            Battery = new HandheldBattery { Percent = 80, Charging = false },
            Storage = [new HandheldStorage { Id = "data", Path = "/data", Fs = "ext4", Free = 5000, Total = 8000 }],
        };
        var sameSystem = new HandheldSystem
        {
            Battery = new HandheldBattery { Percent = 80, Charging = false },
            Storage = [new HandheldStorage { Id = "data", Path = "/data", Fs = "ext4", Free = 5000, Total = 8000 }],
        };
        Assert.False(HandheldLogs.StatusChanged(baseSystem, sameSystem));
        Assert.True(HandheldLogs.StatusChanged(baseSystem, baseSystem with { Battery = new HandheldBattery { Percent = 79, Charging = false } }));
        Assert.True(HandheldLogs.StatusChanged(baseSystem, baseSystem with { Battery = new HandheldBattery { Percent = 80, Charging = true } }));
        Assert.True(HandheldLogs.StatusChanged(baseSystem, baseSystem with
        {
            Storage = [new HandheldStorage { Id = "data", Path = "/data", Fs = "ext4", Free = 4999, Total = 8000 }],
        }));

        // Client sends unit=session on /api/logs requests.
        var handler = new FakeHandheld(asked => asked.Path switch
        {
            "/lan/v1/challenge" => FakeHandheld.Json("""{"nonce":"0123456789abcdef"}"""),
            "/lan/v1/session" => FakeHandheld.Json("""{"token":"s1","expires_in":43200}"""),
            "/api/logs" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[launcher] boot\n", Encoding.UTF8, "text/plain"),
            },
            _ => FakeHandheld.Json("""{"code":"not_found"}""", HttpStatusCode.NotFound),
        });
        using var client = handler.Client();
        var sessionLog = await client.LogsAsync(250, HandheldLogs.SessionUnit, Ct);
        Assert.Equal("[launcher] boot\n", sessionLog);
        Assert.Equal(["?unit=session&download=1&lines=250"], handler.Requests.Where(r => r.Path == "/api/logs").Select(r => r.Query));
    }

    [Fact]
    public async Task UploadStreamsSubChunkProgressMonotonicallyAcrossRetriesAndRewinds()
    {
        const int size = 256 * 1024; // 4 x 64 KiB slices within a single 8 MiB chunk.
        var payload = RandomNumberGenerator.GetBytes(size);
        var putAttempts = 0;
        var sessions = 0;
        var handheld = new FakeHandheld(asked => (asked.Method.Method, asked.Path) switch
        {
            ("GET", "/lan/v1/challenge") => FakeHandheld.Json($$"""{"nonce":"{{Nonce}}"}"""),
            ("POST", "/lan/v1/session") => FakeHandheld.Json($$"""{"token":"s-{{++sessions}}","expires_in":43200}"""),
            ("POST", "/api/uploads") => FakeHandheld.Json("""{"id":"u-stream","path":"/home/big.bin","offset":0}""", HttpStatusCode.Created),
            ("PUT", "/api/uploads/u-stream") => ++putAttempts switch
            {
                // First attempt hits 401 session expiry -> SendAsync refreshes session and retries body.
                1 => FakeHandheld.Json("""{"code":"unauthorized"}""", HttpStatusCode.Unauthorized),
                // Second attempt hits 409 offset rewind -> UploadAsync resends from 0.
                2 => FakeHandheld.Json("""{"code":"offset","offset":0}""", HttpStatusCode.Conflict),
                // Third attempt completes cleanly.
                _ => FakeHandheld.Json($$"""{"offset":{{size}},"done":true}"""),
            },
            _ => Standard(asked),
        });

        using var client = handheld.Client((_, _) => Task.FromResult("ticket"));
        client.Token = "s-0";
        var deltas = new List<long>();
        using var stream = new MemoryStream(payload, writable: false);
        var remote = await client.UploadAsync(stream, size, "/home/big.bin", replace: false, new SyncProgress(d => deltas.Add(d)), Ct);

        Assert.Equal("/home/big.bin", remote);
        Assert.Equal(3, putAttempts);
        // Must have reported in 64 KiB sub-chunk steps, never double-counting across 401/409 retries.
        Assert.Equal([65536L, 65536L, 65536L, 65536L], deltas);
        Assert.Equal(size, deltas.Sum());
    }

    [Fact]
    public async Task EnsureDirectoryCreatesMissingSegmentsVerifiesExistingDirsAndRejectsFileConflicts()
    {
        var dirs = new HashSet<string>(StringComparer.Ordinal) { "/", "/home", "/home/existing" };
        var files = new HashSet<string>(StringComparer.Ordinal) { "/home/file.txt" };
        var mkdirCalls = new List<string>();
        var listCalls = new List<string>();

        var handheld = new FakeHandheld(asked =>
        {
            if (asked.Method == HttpMethod.Post && asked.Path == "/api/mkdir")
            {
                var path = (string)asked.Json!["path"]!;
                mkdirCalls.Add(path);
                if (dirs.Contains(path) || files.Contains(path))
                    return FakeHandheld.Json("""{"code":"exists","message":"already exists"}""", HttpStatusCode.Conflict);
                dirs.Add(path);
                return FakeHandheld.Json("{}");
            }
            if (asked.Method == HttpMethod.Get && asked.Path == "/api/list")
            {
                var path = System.Web.HttpUtility.ParseQueryString(asked.Query)["path"]!;
                listCalls.Add(path);
                if (dirs.Contains(path))
                    return FakeHandheld.Json($$"""{"path":"{{path}}","entries":[]}""");
                return FakeHandheld.Json("""{"code":"not_dir","message":"not a directory"}""", HttpStatusCode.BadRequest);
            }
            return Standard(asked);
        });

        using var client = handheld.Client();
        client.Token = "s";

        var known = new HashSet<string>(StringComparer.Ordinal) { "/", "/home" };
        await client.EnsureDirectoryAsync("/home/existing/sub/leaf", known, Ct);

        Assert.Equal(["/home/existing", "/home/existing/sub", "/home/existing/sub/leaf"], mkdirCalls);
        Assert.Equal(["/home/existing"], listCalls);
        Assert.Contains("/home/existing/sub/leaf", known);

        // Second call hits cache and makes zero RPCs.
        mkdirCalls.Clear();
        listCalls.Clear();
        await client.EnsureDirectoryAsync("/home/existing/sub/leaf", known, Ct);
        Assert.Empty(mkdirCalls);
        Assert.Empty(listCalls);

        // Existing regular file at segment path must fail with 409 exists.
        var conflict = await Assert.ThrowsAsync<HandheldException>(() => client.EnsureDirectoryAsync("/home/file.txt/sub", known, Ct));
        Assert.Equal(409, conflict.Status);
        Assert.Equal(HandheldException.Exists, conflict.Code);
    }

    [Fact]
    public async Task UploadOpenFailureThrowsLocalTransferExceptionBeforeContactingHandheld()
    {
        var handheld = new FakeHandheld(Standard);
        using var client = handheld.Client();
        client.Token = "s";
        var missing = Path.Combine(Path.GetTempPath(), $"gizlet-missing-{Guid.NewGuid():N}.gba");

        var ex = await Assert.ThrowsAsync<LocalTransferException>(() => client.UploadAsync(missing, "/home/missing.gba", replace: false, cancellationToken: Ct));

        Assert.Equal(LocalTransferStage.Open, ex.Stage);
        Assert.Equal(LocalTransferFailureKind.NotFound, ex.Kind);
        Assert.Equal(missing, ex.LocalPath);
        Assert.Empty(handheld.Requests);
    }

    [Fact]
    public async Task UploadReadFailureThrowsLocalTransferExceptionAndCleansUpRemoteUpload()
    {
        var handheld = new FakeHandheld(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", "/api/uploads") => FakeHandheld.Json("""{"id":"u-fail","path":"/home/zelda.gba","offset":0}""", HttpStatusCode.Created),
            ("DELETE", "/api/uploads/u-fail") => FakeHandheld.Json("{}"),
            _ => Standard(asked),
        });
        using var client = handheld.Client();
        client.Token = "s";

        var err433 = new IOException("指定不存在的设备。", unchecked((int)0x800701B1));
        await using (var failing = new FaultingReadStream(1024, err433))
        {
            var ex = await Assert.ThrowsAsync<LocalTransferException>(() => client.UploadAsync(failing, 1024, "/home/zelda.gba", replace: false, cancellationToken: Ct));
            Assert.Equal(LocalTransferStage.Read, ex.Stage);
            Assert.Equal(LocalTransferFailureKind.DeviceUnavailable, ex.Kind);
            Assert.Equal(LocalTransferException.ErrorNoSuchDevice, ex.Win32Error);
        }
        Assert.Equal(["POST /api/uploads", "DELETE /api/uploads/u-fail"], handheld.Requests.Select(r => r.ToString()));

        // A file that shrinks mid-upload triggers EndOfStreamException -> LocalTransferFailureKind.FileChanged.
        handheld.Requests.Clear();
        using (var shrunk = new MemoryStream(new byte[16], writable: false))
        {
            var ex = await Assert.ThrowsAsync<LocalTransferException>(() => client.UploadAsync(shrunk, 1024, "/home/shrunk.gba", replace: false, cancellationToken: Ct));
            Assert.Equal(LocalTransferStage.Read, ex.Stage);
            Assert.Equal(LocalTransferFailureKind.FileChanged, ex.Kind);
        }
        Assert.Equal(["POST /api/uploads", "DELETE /api/uploads/u-fail"], handheld.Requests.Select(r => r.ToString()));
    }

    [Fact]
    public async Task DownloadKeepsLocalDestinationWriteErrorsDistinctFromHandheldNetworkErrors()
    {
        var payload = new byte[4096];
        RandomNumberGenerator.Fill(payload);
        var handheld = new FakeHandheld(asked => (asked.Method.Method, asked.Path) switch
        {
            ("GET", "/api/file") => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) },
            ("GET", "/api/zip") => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) },
            _ => Standard(asked),
        });
        using var client = handheld.Client();
        client.Token = "s";

        var diskFull = new IOException("Disk full.", unchecked((int)0x80070070));
        await using (var dest = new FaultingWriteStream(diskFull))
        {
            var ex = await Assert.ThrowsAsync<IOException>(() => client.DownloadAsync("/home/rom.gba", dest, cancellationToken: Ct));
            Assert.Same(diskFull, ex);
        }

        var deviceGone = new IOException("指定不存在的设备。", unchecked((int)0x800701B1));
        await using (var dest = new FaultingWriteStream(deviceGone))
        {
            var ex = await Assert.ThrowsAsync<IOException>(() => client.ZipAsync("/home/saves", dest, cancellationToken: Ct));
            Assert.Same(deviceGone, ex);
        }
    }

    sealed class FaultingReadStream(long length, Exception error) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw error;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException<int>(error);
        public override long Seek(long offset, SeekOrigin origin) => Position = offset;
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    sealed class FaultingWriteStream(Exception error) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw error;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException(error);
    }

    sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    sealed class SyncStageProgress(Action<HandheldInstallStage> report) : IProgress<HandheldInstallStage>
    {
        public void Report(HandheldInstallStage value) => report(value);
    }
}
