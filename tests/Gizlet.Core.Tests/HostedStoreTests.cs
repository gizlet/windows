using System.Net;
using System.Text;
using Gizlet.Core;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

/// <summary>Hosted gizlets (<c>gizlet.io/owner/slug</c>) in the Store: listed, installed and updated like GitHub ones.</summary>
public class HostedStoreTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("github.com/gizlet/os", "github.com", "gizlet", "os", false, "gizlet/os")]
    [InlineData("github.com/Li3G/Little.Prince_2", "github.com", "Li3G", "Little.Prince_2", false, "Li3G/Little.Prince_2")]
    [InlineData("gizlet.io/idy/rocket-snail", "gizlet.io", "idy", "rocket-snail", true, "gizlet.io/idy/rocket-snail")]
    public void KeysOfBothHostsParse(string text, string host, string owner, string name, bool hosted, string display)
    {
        Assert.True(RepoKey.TryParse(text, out var key));
        Assert.Equal(host, key.Host);
        Assert.Equal(owner, key.Owner);
        Assert.Equal(name, key.Name);
        Assert.Equal(hosted, key.IsHosted);
        Assert.Equal(display, key.Display);
        Assert.Equal(text, key.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("gitlab.com/a/b")]
    [InlineData("https://gizlet.io/idy/rocket-snail")]
    [InlineData("gizlet.cc/idy/rocket-snail")]
    [InlineData("gizlet.io/idy")]
    [InlineData("gizlet.io/idy/rocket-snail/x")]
    [InlineData("gizlet.io/Idy/rocket-snail")]
    [InlineData("gizlet.io/idy/Rocket-Snail")]
    [InlineData("gizlet.io/idy/..")]
    [InlineData("github.com/a/b c")]
    [InlineData("github.com/a/b?x=1")]
    public void OtherKeysDoNot(string? text) => Assert.False(RepoKey.TryParse(text, out _));

    [Theory]
    [InlineData("rocket-snail", true)]
    [InlineData("Rocket.Snail_2", true)]
    [InlineData("a", true)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("rocket snail", false)]
    [InlineData("火箭蜗牛", false)]
    [InlineData("a/b", false)]
    public void SlugsFollowGitHubRepositoryNames(string slug, bool valid)
    {
        Assert.Equal(valid, RepoKey.IsValidSlug(slug));
        Assert.True(RepoKey.IsValidSlug(new string('x', 100)));
        Assert.False(RepoKey.IsValidSlug(new string('x', 101)));
    }

    [Fact]
    public void AHostedKeyIsLowerCase() => Assert.Equal("gizlet.io/idy/rocket-snail", RepoKey.Hosted("Idy", "Rocket-Snail").ToString());

    [Fact]
    public async Task ListsAskForHostedGizlets()
    {
        var handler = new Server(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/featured" => Json("""{"hero":[],"sections":[{"id":"new","title":"New","gizlets":[{"repo":"gizlet.io/idy/rocket-snail","id":"io.gizlet.rocket-snail","name":"Rocket Snail","kind":"app","targets":["x86_64-pc-windows-msvc"]}]}]}"""),
            "/api/v1/gizlets" => Json("""{"gizlets":[{"repo":"gizlet.io/idy/rocket-snail","id":"io.gizlet.rocket-snail","name":"Rocket Snail","kind":"app","targets":["x86_64-pc-windows-msvc"]}]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var store = new StoreClient(new HttpClient(handler), new WindowsTarget(System.Runtime.InteropServices.Architecture.X64));
        var featured = await store.FeaturedAsync(Ct);
        var search = await store.SearchAsync("snail", cancellationToken: Ct);
        Assert.Equal("gizlet.io/idy/rocket-snail", featured.Sections.Single().Gizlets.Single().Repo);
        Assert.Equal("gizlet.io/idy/rocket-snail", search.Gizlets.Single().Repo);
        Assert.All(handler.Requests, r => Assert.Contains("hosted=1", r.Query, StringComparison.Ordinal));
        Assert.All(handler.Requests, r => Assert.Contains("channel=dev", r.Query, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SearchKeepsTheApiDefaultOrderAcrossPages()
    {
        var handler = new Server(request => request.RequestUri!.Query.Contains("cursor=2", StringComparison.Ordinal)
            ? Json("""{"gizlets":[{"repo":"github.com/owner/b","name":"B","fame":0}]}""")
            : Json("""
                {"gizlets":[{"repo":"gizlet.io/owner/z","name":"Z","fame":100},
                            {"repo":"github.com/owner/a","name":"A","fame":90}],"next_cursor":"2"}
                """));
        var store = new StoreClient(new HttpClient(handler), new WindowsTarget(System.Runtime.InteropServices.Architecture.X64));
        var first = await store.SearchAsync("game", limit: 2, cancellationToken: Ct);
        var second = await store.SearchAsync("game", first.NextCursor, 2, Ct);
        Assert.Equal(["Z", "A", "B"], first.Gizlets.Concat(second.Gizlets).Select(g => g.Name));
        Assert.All(handler.Requests, request => Assert.DoesNotContain("sort=", request.Query, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AHostedGizletInstallsAndUpdatesUnderItsKey()
    {
        var package = new TestPackage { Id = "io.gizlet.rocket-snail", Version = "0.2.0-dev.9" }.Build();
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(package));
        var handler = new Server(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/gizlets/gizlet.io/idy/rocket-snail" => Json("""
                {"repo":"gizlet.io/idy/rocket-snail","id":"io.gizlet.rocket-snail","name":"Rocket Snail","kind":"app","owner":"Idy Name","targets":["x86_64-pc-windows-msvc"],
                 "channels":{"stable":null,"dev":{"version":"0.2.0-dev.9","tag":"v0.2.0-dev.9"}}}
                """),
            "/api/v1/gizlets/gizlet.io/idy/rocket-snail/install" => Json($$"""
                {"repo":"gizlet.io/idy/rocket-snail","repository_id":1000000000042,"id":"io.gizlet.rocket-snail","name":"Rocket Snail","kind":"app","version":"0.2.0-dev.9","tag":"v0.2.0-dev.9",
                 "package":{"file":"a.gzl","target":"x86_64-pc-windows-msvc","tier":"full","size":{{package.Length}},"sha256":"{{sha}}",
                            "url":"https://gizlet.io/assets/gizlet.io/idy/rocket-snail/v0.2.0-dev.9/a.gzl"} }
                """),
            "/assets/gizlet.io/idy/rocket-snail/v0.2.0-dev.9/a.gzl" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(package) },
            "/api/v1/updates" => Json("""{"gizlets":[{"repo":"gizlet.io/idy/rocket-snail","repository_id":1000000000042,"id":"io.gizlet.rocket-snail","installed":"0.2.0-dev.9","channel":"dev","status":"current","version":"0.2.0-dev.9"}]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var target = new WindowsTarget(System.Runtime.InteropServices.Architecture.X64);
        var store = new StoreClient(new HttpClient(handler), target);
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Combine("data"));
        var library = new AppLibrary(layout, target);

        var gizlet = await store.GizletAsync("gizlet.io/idy/rocket-snail", Ct);
        var install = await store.InstallAsync(gizlet, ReleaseChannel.Dev, Ct);
        var file = await store.DownloadAsync(install.Package!, layout.Downloads, cancellationToken: Ct);
        var app = library.Install(file, new AppOrigin(install.Repo, install.RepositoryId, install.Tag) { Channel = "dev" }, _ => false);

        // origins.json keeps the gizlet.io key, and updates ask about it unchanged.
        Assert.Equal("gizlet.io/idy/rocket-snail", app.Origin!.Repo);
        Assert.Contains("\"repo\": \"gizlet.io/idy/rocket-snail\"", File.ReadAllText(layout.Origins), StringComparison.Ordinal);
        var updates = await store.UpdatesAsync([(new StoreInstalled(app.Origin.Repo, app.Origin.RepositoryId, app.Id, app.Manifest.Version, ReleaseChannel.Dev), install.Package!.Target)], Ct);
        Assert.Equal("current", updates.Single().Status);
        var asked = System.Text.Json.Nodes.JsonNode.Parse(handler.Bodies.Single())!["installed"]![0]!;
        Assert.Equal("gizlet.io/idy/rocket-snail", (string?)asked["repo"]);
        Assert.Equal(1000000000042, (long?)asked["repository_id"]);
        Assert.Equal("dev", (string?)asked["channel"]);
    }

    [Fact]
    public async Task AKeyOfAnotherHostIsNeverRequested()
    {
        var handler = new Server(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var store = new StoreClient(new HttpClient(handler), new WindowsTarget(System.Runtime.InteropServices.Architecture.X64));
        await Assert.ThrowsAsync<GizletException>(() => store.GizletAsync("gizlet.cc/idy/rocket-snail", Ct));
        await Assert.ThrowsAsync<GizletException>(() => store.GizletAsync("gizlet.io/idy/../x", Ct));
        Assert.Empty(handler.Requests);
    }

    sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.RequestUri!);
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            var response = answer(request);
            response.RequestMessage ??= request;
            return response;
        }
    }

    static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
