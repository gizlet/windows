using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Gizlet.Core.Publish;
using Gizlet.Core.Sites;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

/// <summary>A stand-in for the hosted publishing API: answers by method and path, and records each request.</summary>
sealed class PublishServer(Func<PublishServer.Asked, HttpResponseMessage> answer) : HttpMessageHandler
{
    public sealed record Asked(HttpMethod Method, string Path, string Query, string? Client, string? Authorization, byte[] Body)
    {
        public string Text => Encoding.UTF8.GetString(Body);
        public JsonNode? Json => Body.Length == 0 ? null : JsonNode.Parse(Body);
        public override string ToString() => $"{Method} {Path}";
    }

    public List<Asked> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var asked = new Asked(request.Method, request.RequestUri!.AbsolutePath, request.RequestUri.Query,
            request.Headers.TryGetValues(PublishClient.ClientHeader, out var client) ? client.Single() : null,
            request.Headers.Authorization?.ToString(), body);
        lock (Requests) Requests.Add(asked);
        var response = answer(asked);
        response.RequestMessage ??= request;
        return response;
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(HttpStatusCode status, string code, string extra = "") =>
        Json($$$"""{"error":{"code":"{{{code}}}","message":"{{{code}}} happened"{{{extra}}}}}""", status);

    public PublishClient Client(string? token = "tok") => new(new HttpClient(this), GizletSite.OfficialDefault, token);

    public const string H = "/api/v1/gizlets/gizlet.io/idy/rocket-snail";

    public static RepoKey Key { get; } = RepoKey.Parse("gizlet.io/idy/rocket-snail");

    public static string State(string builds = "[]", string version = "0.2.0", int nextBuild = 11) => $$"""
        {"repo":"gizlet.io/idy/rocket-snail","owner":"idy","slug":"rocket-snail","id":"io.gizlet.rocket-snail","name":"Rocket Snail","repository_id":1000000000042,
         "version":"{{version}}","next_build":{{nextBuild}},"stable":"v0.1.0","dev":"v0.2.0-dev.10",
         "github":{"repo":"github.com/idy/rocket-snail","repository_id":812345678,"private":false,"bound_by":"idy","bound_at":"2026-12-07T10:00:00Z"},
         "short_link":"k3x9","share_url":"https://gizlet.io/idy/rocket-snail","visibility":"published","visibility_reason":"awaiting editorial approval",
         "builds":{{builds}}}
        """;
}

/// <summary>The publish console's requests: each endpoint of the contract, its credential and its errors.</summary>
public class PublishClientTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryRequestSaysItIsFromWindowsAndSendsTheTokenWhereTheAccountIsNeeded()
    {
        var server = new PublishServer(asked => asked.Path switch
        {
            "/api/v1/hosted/inspect" => PublishServer.Json("""{"id":"io.gizlet.rocket-snail","name":"Rocket Snail","files":[],"packages":[]}"""),
            "/api/v1/me" => PublishServer.Json("""{"user":{"name":"Idy","handle":"idy","image":"https://gizlet.io/a.png"}}"""),
            "/api/v1/auth/device/code" => PublishServer.Json("""{"device_code":"dc","user_code":"WDJB-MJHT","verification_uri":"https://gizlet.io/device","verification_uri_complete":"https://gizlet.io/device?user_code=WDJB-MJHT","expires_in":900,"interval":5}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = server.Client("secret-token");
        var me = await client.MeAsync(Ct);
        await client.InspectAsync("id = \"io.gizlet.rocket-snail\"", Ct);
        var code = await client.DeviceCodeAsync(Ct);

        Assert.Equal("idy", me.Handle);
        Assert.Equal("Idy", me.Shown);
        Assert.Equal("WDJB-MJHT", code.UserCode);
        Assert.Equal(new Uri("https://gizlet.io/device?user_code=WDJB-MJHT"), code.VerificationUriComplete);
        Assert.All(server.Requests, r => Assert.Equal("windows", r.Client));
        Assert.Equal("Bearer secret-token", server.Requests.Single(r => r.Path == "/api/v1/me").Authorization);
        // Neither inspect nor the device flow needs the account.
        Assert.Null(server.Requests.Single(r => r.Path == "/api/v1/hosted/inspect").Authorization);
        Assert.Null(server.Requests.Single(r => r.Path == "/api/v1/auth/device/code").Authorization);
        Assert.Equal("gizlet-desktop", (string?)server.Requests.Single(r => r.Path == "/api/v1/auth/device/code").Json!["client_id"]);
        Assert.Equal("id = \"io.gizlet.rocket-snail\"", (string?)server.Requests.Single(r => r.Path == "/api/v1/hosted/inspect").Json!["gizlet_toml"]);
    }

    [Fact]
    public async Task RequestsGoToTheActiveSite()
    {
        var server = new PublishServer(asked => PublishServer.Json("""{"gizlets":[]}"""));
        Uri? asked = null;
        var http = new HttpClient(new Recorder(server, uri => asked = uri));
        var mirror = new GizletSite(new Uri("https://gizlet.cc"), MirrorTable.Empty, isOverride: false);
        await new PublishClient(http, mirror, "t").ListAsync(Ct);
        Assert.Equal(new Uri("https://gizlet.cc/api/v1/hosted"), asked);
    }

    [Fact]
    public async Task ThePlainHttpOfAnotherSiteIsRefused()
    {
        var server = new PublishServer(_ => PublishServer.Json("{}"));
        var http = new HttpClient(server);
        var plain = new GizletSite(new Uri("http://gizlet.cc"), MirrorTable.Empty, isOverride: false);
        var error = await Assert.ThrowsAsync<PublishException>(() => new PublishClient(http, plain, "t").ListAsync(Ct));
        Assert.Equal(PublishErrors.Network, error.Code);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task TheDeviceTokenAnswersATokenOrTheFlowsError()
    {
        var answers = new Queue<HttpResponseMessage>([
            PublishServer.Json("""{"error":"authorization_pending"}""", HttpStatusCode.BadRequest),
            PublishServer.Error(HttpStatusCode.BadRequest, "slow_down"),
            PublishServer.Json("""{"access_token":"tok","token_type":"Bearer"}"""),
        ]);
        var server = new PublishServer(_ => answers.Dequeue());
        var client = server.Client(null);
        Assert.Equal((null, "authorization_pending"), await client.DeviceTokenAsync("dc", Ct));
        Assert.Equal((null, "slow_down"), await client.DeviceTokenAsync("dc", Ct));
        Assert.Equal(("tok", null), await client.DeviceTokenAsync("dc", Ct));
        var body = server.Requests[0].Json!;
        Assert.Equal("urn:ietf:params:oauth:grant-type:device_code", (string?)body["grant_type"]);
        Assert.Equal("dc", (string?)body["device_code"]);
        Assert.Equal("gizlet-desktop", (string?)body["client_id"]);
    }

    [Fact]
    public async Task ListsAndCreatesHostedGizlets()
    {
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("GET", "/api/v1/hosted") => PublishServer.Json("""
                {"gizlets":[{"repo":"gizlet.io/idy/rocket-snail","owner":"idy","slug":"rocket-snail","id":"io.gizlet.rocket-snail","name":"Rocket Snail",
                  "icon_url":"https://gizlet.io/assets/x/icon.png","version":"0.2.0","next_build":11,"stable":"v0.1.0","dev":"v0.2.0-dev.10",
                  "github":"github.com/idy/rocket-snail","share_url":"https://gizlet.io/idy/rocket-snail"}]}
                """),
            ("POST", "/api/v1/hosted") => PublishServer.Json(PublishServer.State("[]", "0.1.0", 1), HttpStatusCode.Created),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = server.Client();
        var list = await client.ListAsync(Ct);
        Assert.Equal("idy/rocket-snail", list.Single().Github!.Name);
        Assert.Equal(11, list.Single().NextBuild);
        var created = await client.CreateAsync("rocket-snail", "io.gizlet.rocket-snail", "Rocket Snail", "0.1.0", Ct);
        Assert.Equal("gizlet.io/idy/rocket-snail", created.Repo);
        Assert.Equal(1, created.NextBuild);
        var body = server.Requests.Single(r => r.Method == HttpMethod.Post).Json!;
        Assert.Equal("rocket-snail", (string?)body["slug"]);
        Assert.Equal("io.gizlet.rocket-snail", (string?)body["id"]);
        Assert.Equal("Rocket Snail", (string?)body["name"]);
        Assert.Equal("0.1.0", (string?)body["version"]);

        // version is left out when the toml has none, so the server starts at 0.1.0.
        await client.CreateAsync("other", "io.gizlet.other", "Other", null, Ct);
        Assert.False(server.Requests.Last().Json!.AsObject().ContainsKey("version"));
    }

    [Fact]
    public async Task ReadsTheWholeState()
    {
        var server = new PublishServer(asked => PublishServer.Json(PublishServer.State("""
            [{"build":12,"tag":"v0.2.0-dev.12","version":"0.2.0-dev.12","channel":"dev","status":"checking","role":"pending","promotable":false,"source":{"kind":"windows"},"platforms":[],"error":null},
             {"build":11,"tag":"v0.2.0-dev.11","version":"0.2.0-dev.11","channel":"dev","status":"failed","role":"failed","promotable":false,"source":{"kind":"web"},"platforms":["windows"],"error":"entry bin/rocket-snail.exe is not a Windows executable"},
             {"build":10,"tag":"v0.2.0-dev.10","version":"0.2.0-dev.10","channel":"dev","status":"ready","role":"latest","promotable":true,"source":{"kind":"github-actions","commit":"3f9c2e1d"},"platforms":["gizlet-os","windows","macos","web"],"error":null,"created_at":"2026-12-07T10:02:00Z"},
             {"build":7,"tag":"v0.1.0","version":"0.1.0","channel":"stable","status":"ready","role":"stable","promotable":false,"source":{"kind":"web"},"platforms":["gizlet-os"],"error":{"code":"x","message":"y"}}]
            """)));
        var state = await server.Client().BuildsAsync(PublishServer.Key, Ct);
        Assert.Equal("GET " + PublishServer.H + "/builds", server.Requests.Single().ToString());
        Assert.Equal(1000000000042, state.RepositoryId);
        Assert.Equal("idy", state.Github!.BoundBy);
        Assert.Equal(812345678, state.Github.RepositoryId);
        Assert.Equal("k3x9", state.ShortLink);
        Assert.True(state.HasRelease);
        Assert.Equal(["pending", "failed", "latest", "stable"], state.Builds.Select(b => b.Role));
        Assert.Equal("entry bin/rocket-snail.exe is not a Windows executable", state.Builds[1].ErrorText);
        Assert.Equal("y", state.Builds[3].ErrorText);
        Assert.Null(state.Builds[2].ErrorText);
        Assert.Equal("0.2.0", state.Builds[2].BaseVersion);
        Assert.Equal("3f9c2e1d", state.Builds[2].Source!.Commit);
        Assert.True(state.Builds[3].IsStable);
        Assert.False(state.Builds[0].IsSettled);
    }

    [Fact]
    public async Task OpensUploadsAndSubmitsABuild()
    {
        using var temp = new TempDirectory();
        var file = temp.Combine("a.bin");
        await File.WriteAllBytesAsync(file, Enumerable.Range(0, 100).Select(i => (byte)i).ToArray(), Ct);
        var sha = new string('a', 64);
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") => PublishServer.Json($$"""{"build":9,"version":"0.2.0-dev.9","tag":"v0.2.0-dev.9","status":"uploading","part_size":64,"missing":[{"sha256":"{{sha}}","size":100,"parts":2}],"expires_at":"2026-12-08T09:30:00Z"}""", HttpStatusCode.Created),
            ("PUT", PublishServer.H + "/blobs/" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + "/1") => new HttpResponseMessage(HttpStatusCode.NoContent),
            ("PUT", PublishServer.H + "/blobs/" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + "/2") => PublishServer.Json($$"""{"sha256":"{{sha}}","size":100}""", HttpStatusCode.Created),
            ("POST", PublishServer.H + "/builds/9/submit") => PublishServer.Json("""{"build":9,"tag":"v0.2.0-dev.9","status":"checking","status_url":"https://gizlet.io/api/v1/gizlets/gizlet.io/idy/rocket-snail/releases/v0.2.0-dev.9","share_url":"https://gizlet.io/idy/rocket-snail"}""", HttpStatusCode.Accepted),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = server.Client();
        var opened = await client.OpenBuildAsync(PublishServer.Key, new OpenBuildRequest
        {
            GizletToml = "id = \"io.gizlet.rocket-snail\"",
            Files = [new BuildFile("store/icon.png", 48213, new string('9', 64))],
            Packages = [new BuildPackage("aarch64-unknown-linux-gnu", "lite", 100, sha)],
        }, Ct);
        Assert.Equal(64, opened.PartSize);
        Assert.Equal(2, opened.Missing.Single().Parts);
        var sent = 0L;
        Assert.False(await client.UploadPartAsync(PublishServer.Key, sha, 1, file, 0, 64, new Callback<long>(n => sent += n), Ct));
        Assert.True(await client.UploadPartAsync(PublishServer.Key, sha, 2, file, 64, 36, new Callback<long>(n => sent += n), Ct));
        var submitted = await client.SubmitAsync(PublishServer.Key, 9, Ct);

        Assert.Equal(100, sent);
        Assert.Equal("checking", submitted.Status);
        var open = server.Requests[0].Json!;
        Assert.Equal("id = \"io.gizlet.rocket-snail\"", (string?)open["gizlet_toml"]);
        Assert.Equal("store/icon.png", (string?)open["files"]![0]!["path"]);
        Assert.Equal(48213, (long?)open["files"]![0]!["size"]);
        Assert.Equal("aarch64-unknown-linux-gnu", (string?)open["packages"]![0]!["target"]);
        Assert.Equal("lite", (string?)open["packages"]![0]!["tier"]);
        Assert.Equal(sha, (string?)open["packages"]![0]!["sha256"]);
        Assert.Equal(Enumerable.Range(0, 64).Select(i => (byte)i), server.Requests[1].Body);
        Assert.Equal(Enumerable.Range(64, 36).Select(i => (byte)i), server.Requests[2].Body);
        await Assert.ThrowsAsync<ArgumentException>(() => client.UploadPartAsync(PublishServer.Key, "../x", 1, file, 0, 1, cancellationToken: Ct));
    }

    [Fact]
    public async Task ReleasesChangesTheVersionAndBindsARepository()
    {
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/stable") => PublishServer.Json("""{"tag":"v0.2.0","status":"checking","from":"v0.2.0-dev.9","next_version":"0.2.1"}""", HttpStatusCode.Accepted),
            ("PUT", PublishServer.H + "/version") => PublishServer.Json("""{"version":"0.3.0","next_build":10}"""),
            ("GET", "/api/v1/me/github/repos") => PublishServer.Json("""
                {"linked":true,"login":"idy","repos":[
                  {"repo":"idy/rocket-snail","permission":"admin","private":false,"bindable":true,"reason":null,"bound_to":null},
                  {"repo":"gizlet/os","permission":"write","private":false,"bindable":false,"reason":"permission","bound_to":null},
                  {"repo":"maya/snail","permission":"admin","private":false,"bindable":false,"reason":"taken","bound_to":"gizlet.io/maya/snail-race"}]}
                """),
            ("PUT", PublishServer.H + "/github") => PublishServer.Json("""{"repo":"github.com/idy/rocket-snail","repository_id":812345678,"private":false,"bound_by":"idy","bound_at":"2026-12-07T10:00:00Z"}"""),
            ("DELETE", PublishServer.H + "/github") => new HttpResponseMessage(HttpStatusCode.NoContent),
            ("DELETE", PublishServer.H) => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = server.Client();
        var stable = await client.PublishStableAsync(PublishServer.Key, 9, Ct);
        Assert.Equal(("v0.2.0", "0.2.1"), (stable.Tag, stable.NextVersion));
        Assert.Equal(9, (int?)server.Requests.Last().Json!["build"]);
        var version = await client.SetVersionAsync(PublishServer.Key, "0.3.0", Ct);
        Assert.Equal(("0.3.0", 10), (version.Version, version.NextBuild));
        Assert.Equal("0.3.0", (string?)server.Requests.Last().Json!["version"]);
        var repos = await client.GithubReposAsync(" snail ", Ct);
        Assert.Equal("?q=snail", server.Requests.Last().Query);
        Assert.Equal("gizlet.io/maya/snail-race", repos.Repos[2].BoundTo);
        Assert.Equal(GithubRepo.ReasonPermission, repos.Repos[1].Reason);
        var bound = await client.BindAsync(PublishServer.Key, "idy/rocket-snail", Ct);
        Assert.Equal("idy/rocket-snail", (string?)server.Requests.Last().Json!["repo"]);
        Assert.Equal("idy/rocket-snail", bound.Name);
        await client.UnbindAsync(PublishServer.Key, Ct);
        await client.DeleteAsync(PublishServer.Key, "rocket-snail", Ct);
        Assert.Equal("rocket-snail", (string?)server.Requests.Last().Json!["confirm"]);
        Assert.Equal(["POST", "PUT", "GET", "PUT", "DELETE", "DELETE"], server.Requests.Select(r => r.Method.Method));
        Assert.All(server.Requests, r => Assert.Equal("Bearer tok", r.Authorization));
    }

    [Fact]
    public async Task OnlyHostedKeysHaveTheHostedEndpoints() =>
        await Assert.ThrowsAsync<ArgumentException>(() => new PublishServer(_ => PublishServer.Json("{}")).Client().BuildsAsync(RepoKey.Parse("github.com/idy/rocket-snail"), Ct));

    public static TheoryData<HttpStatusCode, string> Errors => new()
    {
        { HttpStatusCode.UnprocessableEntity, PublishErrors.BadToml },
        { HttpStatusCode.BadRequest, PublishErrors.BadSlug },
        { HttpStatusCode.BadRequest, PublishErrors.BadId },
        { HttpStatusCode.BadRequest, PublishErrors.BadVersion },
        { HttpStatusCode.Forbidden, PublishErrors.Unverified },
        { HttpStatusCode.Conflict, PublishErrors.Exists },
        { HttpStatusCode.Conflict, PublishErrors.IdTaken },
        { HttpStatusCode.Conflict, PublishErrors.TooManyGizlets },
        { HttpStatusCode.UnprocessableEntity, PublishErrors.IdMismatch },
        { HttpStatusCode.UnprocessableEntity, PublishErrors.HostedMismatch },
        { HttpStatusCode.UnprocessableEntity, PublishErrors.MissingPackage },
        { HttpStatusCode.UnprocessableEntity, PublishErrors.ExtraPackage },
        { HttpStatusCode.UnprocessableEntity, PublishErrors.MissingFile },
        { HttpStatusCode.UnprocessableEntity, PublishErrors.ExtraFile },
        { HttpStatusCode.UnprocessableEntity, PublishErrors.BadFile },
        { HttpStatusCode.TooManyRequests, PublishErrors.TooManyBuilds },
        { HttpStatusCode.Forbidden, PublishErrors.Scope },
        { HttpStatusCode.Forbidden, PublishErrors.NotOwner },
        { HttpStatusCode.Forbidden, PublishErrors.NotBound },
        { HttpStatusCode.BadRequest, PublishErrors.BadPart },
        { HttpStatusCode.NotFound, PublishErrors.UnknownBlob },
        { HttpStatusCode.Gone, PublishErrors.BuildExpired },
        { HttpStatusCode.Conflict, PublishErrors.NotPromotable },
        { HttpStatusCode.Conflict, PublishErrors.StableInProgress },
        { HttpStatusCode.Conflict, PublishErrors.VersionNotHigher },
        { HttpStatusCode.Forbidden, PublishErrors.BrowserRequired },
        { HttpStatusCode.Forbidden, PublishErrors.GithubNotLinked },
        { HttpStatusCode.Forbidden, PublishErrors.Forbidden },
        { HttpStatusCode.NotFound, PublishErrors.NotFound },
        { HttpStatusCode.Conflict, PublishErrors.RepoTaken },
    };

    [Theory]
    [MemberData(nameof(Errors))]
    public async Task EveryErrorCodeComesBackAsItself(HttpStatusCode status, string code)
    {
        var server = new PublishServer(_ => PublishServer.Error(status, code));
        var error = await Assert.ThrowsAsync<PublishException>(() => server.Client().BuildsAsync(PublishServer.Key, Ct));
        Assert.Equal(code, error.Code);
        Assert.Equal((int)status, error.Status);
        Assert.Equal($"{code} happened", error.Detail);
        Assert.False(error.Transient);
    }

    [Fact]
    public async Task ErrorsCarryTheirExtraFields()
    {
        var sha = new string('b', 64);
        var incomplete = await Assert.ThrowsAsync<PublishException>(() =>
            new PublishServer(_ => PublishServer.Error(HttpStatusCode.Conflict, "incomplete", $$""","missing":["{{sha}}"]""")).Client().SubmitAsync(PublishServer.Key, 9, Ct));
        Assert.Equal([sha], incomplete.Missing);
        var app = await Assert.ThrowsAsync<PublishException>(() =>
            new PublishServer(_ => PublishServer.Error(HttpStatusCode.Forbidden, "app_not_installed", ""","install_url":"https://github.com/apps/gizlet/installations/new" """)).Client().BindAsync(PublishServer.Key, "idy/x", Ct));
        Assert.Equal(new Uri("https://github.com/apps/gizlet/installations/new"), app.InstallUrl);
    }

    [Fact]
    public async Task WhatNeverAnsweredOrFailedOnTheServerMayBeTriedAgain()
    {
        var offline = await Assert.ThrowsAsync<PublishException>(() =>
            new PublishClient(new HttpClient(new Throwing()), GizletSite.OfficialDefault, "t").ListAsync(Ct));
        Assert.Equal(PublishErrors.Network, offline.Code);
        Assert.True(offline.Transient);
        // Whether it reached the server is not known.
        Assert.False(offline.Unsent);
        var refused = await Assert.ThrowsAsync<PublishException>(() =>
            new PublishClient(new HttpClient(new Throwing(HttpRequestError.ConnectionError)), GizletSite.OfficialDefault, "t").ListAsync(Ct));
        Assert.True(refused.Unsent);
        Assert.False(refused.Refused);
        var down = await Assert.ThrowsAsync<PublishException>(() =>
            new PublishServer(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>") }).Client().ListAsync(Ct));
        Assert.Equal((502, PublishErrors.Server, true), (down.Status, down.Code, down.Transient));
        var signedOut = await Assert.ThrowsAsync<PublishException>(() =>
            new PublishServer(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)).Client().MeAsync(Ct));
        Assert.Equal((PublishErrors.Unauthorized, false), (signedOut.Code, signedOut.Transient));
        var limited = await Assert.ThrowsAsync<PublishException>(() =>
            new PublishServer(_ => PublishServer.Error(HttpStatusCode.TooManyRequests, "rate_limited")).Client().ListAsync(Ct));
        Assert.True(limited.Transient);
        Assert.True(limited.Refused);
        var quota = await Assert.ThrowsAsync<PublishException>(() =>
            new PublishServer(_ => PublishServer.Error(HttpStatusCode.TooManyRequests, "too_many_builds")).Client().ListAsync(Ct));
        Assert.False(quota.Refused);
        Assert.False(quota.Transient);
    }

    sealed class Throwing(HttpRequestError error = HttpRequestError.Unknown) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException(error, "no route to host");
    }

    sealed class Recorder(HttpMessageHandler inner, Action<Uri> seen) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            seen(request.RequestUri!);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
