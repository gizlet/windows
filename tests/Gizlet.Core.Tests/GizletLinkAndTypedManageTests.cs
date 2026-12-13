using System.Net;
using System.Text;
using System.Text.Json;
using Gizlet.Core.Publish;
using Gizlet.Core.Sites;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

/// <summary>Schema 3 typed management metadata and Gizlet ID link APIs in <see cref="PublishClient"/>.</summary>
public class GizletLinkAndTypedManageTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("my-game", 6, null)]
    [InlineData("  My-Game-2  ", 6, null)]
    [InlineData("abc", 3, null)]
    [InlineData("abc", 6, PublishErrors.TooShort)]
    [InlineData("", 6, "empty")]
    [InlineData("1game-name", 6, PublishErrors.BadLink)]
    [InlineData("my--game", 6, PublishErrors.BadLink)]
    [InlineData("my-game-", 6, PublishErrors.BadLink)]
    [InlineData("my_game", 6, PublishErrors.BadLink)]
    public void LinkValidationMatchesServerRules(string raw, int minLength, string? expected)
    {
        Assert.Equal(expected, GizletLinkValidation.Validate(raw, minLength));
        Assert.Equal("too_long", GizletLinkValidation.Validate(new string('a', GizletLinkValidation.MaxLength + 1), 6));
    }

    [Fact]
    public async Task MeAndManageDecodeLinkMinLengthAndSchema3Metadata()
    {
        var handler = new Server(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/me" => Json("""{"user":{"name":"Idy","handle":"idy","link_min_length":4}}"""),
            "/api/v1/me/gizlets" => Json("""
                {
                  "gizlets":[
                    {
                      "repo":"gizlet.io/idy/micro-mages",
                      "owner":"idy",
                      "slug":"micro-mages",
                      "id":"io.gizlet.micro-mages",
                      "name":"Micro Mages",
                      "kind":"app",
                      "category":"game",
                      "platform":"nes",
                      "hosted":true,
                      "can_manage":true,
                      "link":{"id":"micromages"}
                    },
                    {
                      "repo":"github.com/gizlet/runtime-frt",
                      "owner":"gizlet",
                      "slug":"runtime-frt",
                      "id":"io.gizlet.runtime-frt",
                      "name":"FRT Runtime",
                      "kind":"runtime",
                      "hosted":false,
                      "can_manage":true
                    }
                  ]
                }
                """),
            "/api/v1/gizlets/gizlet.io/idy/micro-mages/manage" => Json("""
                {
                  "kind":"hosted",
                  "can_manage":true,
                  "repo":"gizlet.io/idy/micro-mages",
                  "owner":"idy",
                  "slug":"micro-mages",
                  "id":"io.gizlet.micro-mages",
                  "name":"Micro Mages",
                  "gizlet_kind":"app",
                  "category":"game",
                  "platform":"nes",
                  "runner":"github.com/gizlet/runtime-retroarch",
                  "runtimes":["github.com/gizlet/runtime-retroarch"],
                  "args":["--core","fceumm","--rom","game.nes"],
                  "payload":"game.nes",
                  "gizlet_id":"micromages",
                  "short_url":"https://gizlet.io/micromages",
                  "version":"0.1.0",
                  "next_build":2,
                  "builds":[]
                }
                """),
            "/api/v1/gizlets/github.com/gizlet/runtime-frt/manage" => Json("""
                {
                  "kind":"github",
                  "can_manage":true,
                  "repo":"github.com/gizlet/runtime-frt",
                  "owner":"gizlet",
                  "slug":"runtime-frt",
                  "id":"io.gizlet.runtime-frt",
                  "name":"FRT Runtime",
                  "gizlet_kind":"runtime",
                  "rootfs":"runtime.sqfs",
                  "mount_names":["frt_3.5.2","frt_3.6"],
                  "version":"3.5.2",
                  "next_build":1,
                  "builds":[]
                }
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = new PublishClient(new HttpClient(handler), GizletSite.OfficialDefault, "tok");

        var me = await client.MeAsync(Ct);
        Assert.Equal(4, me.EffectiveLinkMinLength);

        var list = await client.ListManagedAsync(Ct);
        Assert.Equal(2, list.Count);
        Assert.Equal("nes", list[0].EffectiveGamePlatform);
        Assert.Equal("micromages", list[0].EffectiveGizletId);
        Assert.True(list[1].IsRuntime);
        Assert.Null(list[1].EffectiveGamePlatform);

        var game = await client.ManageAsync(RepoKey.Parse("gizlet.io/idy/micro-mages"), Ct);
        Assert.Equal("nes", game.EffectiveGamePlatform);
        Assert.Equal("github.com/gizlet/runtime-retroarch", game.Runner);
        Assert.Equal(["--core", "fceumm", "--rom", "game.nes"], game.Args);
        Assert.Equal("game.nes", game.Payload);
        Assert.Equal("micromages", game.EffectiveGizletId);
        Assert.True(game.HasTypeDetails);

        var runtime = await client.ManageAsync(RepoKey.Parse("github.com/gizlet/runtime-frt"), Ct);
        Assert.True(runtime.IsRuntime);
        Assert.False(runtime.IsHosted);
        Assert.Equal("runtime.sqfs", runtime.Rootfs);
        Assert.Equal(["frt_3.5.2", "frt_3.6"], runtime.MountNames);
        Assert.True(runtime.HasTypeDetails);

        // Non-game category = "app" models also resolve EffectiveGamePlatform (defaulting to native); services and runtimes return null.
        var nesAppInspect = new TomlInspection { Kind = "app", Category = "app", Platform = "NES" };
        var nativeAppInspect = new TomlInspection { Kind = "app", Category = "app", Platform = null };
        var svcInspect = new TomlInspection { Kind = "service", Category = null, Platform = "nes" };
        var rtInspect = new TomlInspection { Kind = "runtime", Category = null, Platform = "nes" };
        Assert.Equal("nes", nesAppInspect.EffectiveGamePlatform);
        Assert.Equal("native", nativeAppInspect.EffectiveGamePlatform);
        Assert.Null(svcInspect.EffectiveGamePlatform);
        Assert.Null(rtInspect.EffectiveGamePlatform);

        var nesAppSummary = new HostedSummary { Kind = "app", Category = "app", Platform = "nes" };
        var nativeAppSummary = new HostedSummary { Kind = "app", Category = "app", Platform = null };
        var svcSummary = new HostedSummary { Kind = "service", Category = null, Platform = null };
        Assert.Equal("nes", nesAppSummary.EffectiveGamePlatform);
        Assert.Equal("native", nativeAppSummary.EffectiveGamePlatform);
        Assert.Null(svcSummary.EffectiveGamePlatform);

        var nesAppState = new HostedState { GizletKind = "app", Category = "app", Platform = "nes" };
        var nativeAppState = new HostedState { GizletKind = "app", Category = "app", Platform = null };
        var svcState = new HostedState { GizletKind = "service", Category = null, Platform = null };
        Assert.Equal("nes", nesAppState.EffectiveGamePlatform);
        Assert.Equal("native", nativeAppState.EffectiveGamePlatform);
        Assert.Null(svcState.EffectiveGamePlatform);
    }

    [Fact]
    public async Task LinkCheckSaveAndRemoveTalkToExpectedEndpoints()
    {
        var handler = new Server(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/api/v1/links/free-id")
            {
                return Json("""{"error":{"code":"not_found","available":true}}""", HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Get && path == "/api/v1/links/cooldown-id")
            {
                return Json("""{"error":{"code":"not_found","available":false}}""", HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Get && path == "/api/v1/links/mine-id")
            {
                return Json("""{"id":"mine-id","repo":"gizlet.io/idy/snail","url":"https://gizlet.io/mine-id"}""");
            }
            if (request.Method == HttpMethod.Get && path == "/api/v1/links/other-id")
            {
                return Json("""{"id":"other-id","repo":"github.com/other/game","url":"https://gizlet.io/other-id"}""");
            }
            if (request.Method == HttpMethod.Get && path == "/api/v1/links/explore")
            {
                return Json("""{"error":{"code":"reserved","message":"reserved"}}""", HttpStatusCode.BadRequest);
            }
            if (request.Method == HttpMethod.Get && path == "/api/v1/links/abc")
            {
                return Json("""{"error":{"code":"too_short","message":"too short"}}""", HttpStatusCode.BadRequest);
            }
            if (request.Method == HttpMethod.Put && path == "/api/v1/me/gizlets/github.com/gizlet/overeaten/link")
            {
                return Json("""{"id":"overeaten","repo":"github.com/gizlet/overeaten","url":"https://gizlet.io/overeaten"}""");
            }
            if (request.Method == HttpMethod.Delete && path == "/api/v1/me/gizlets/github.com/gizlet/overeaten/link")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var client = new PublishClient(new HttpClient(handler), GizletSite.OfficialDefault, "tok");

        Assert.Equal(GizletLinkStatus.Available, (await client.CheckLinkAsync("free-id", "gizlet.io/idy/snail", Ct)).Status);
        Assert.Equal(GizletLinkStatus.Taken, (await client.CheckLinkAsync("cooldown-id", "gizlet.io/idy/snail", Ct)).Status);
        Assert.Equal(GizletLinkStatus.OwnedByCurrent, (await client.CheckLinkAsync("mine-id", "gizlet.io/idy/snail", Ct)).Status);
        Assert.Equal(GizletLinkStatus.Taken, (await client.CheckLinkAsync("other-id", "gizlet.io/idy/snail", Ct)).Status);
        Assert.Equal(GizletLinkStatus.Reserved, (await client.CheckLinkAsync("explore", "gizlet.io/idy/snail", Ct)).Status);
        Assert.Equal(GizletLinkStatus.TooShort, (await client.CheckLinkAsync("abc", "gizlet.io/idy/snail", Ct)).Status);

        var key = RepoKey.Parse("github.com/gizlet/overeaten");
        var saved = await client.SetLinkAsync(key, "OverEaten", Ct);
        Assert.Equal("overeaten", saved.Id);
        using (var doc = JsonDocument.Parse(handler.Bodies.Last()))
        {
            Assert.Equal("overeaten", doc.RootElement.GetProperty("id").GetString());
        }

        await client.RemoveLinkAsync(key, Ct);
        Assert.Equal(HttpMethod.Delete, handler.Methods.Last());
    }

    sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpMethod> Methods { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Methods) Methods.Add(request.Method);
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            var response = answer(request);
            response.RequestMessage ??= request;
            return response;
        }
    }

    static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
