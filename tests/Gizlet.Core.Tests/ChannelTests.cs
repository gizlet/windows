using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

/// <summary>Update channels: what <c>origins.json</c> holds, what the Store is asked, and what is offered.</summary>
public class ChannelTests
{
    static bool NotRunning(string id) => false;

    static readonly WindowsTarget X64 = new(Architecture.X64);

    /// <summary><c>AppOrigin</c> as the Launcher released before channels (v0.1.14) declared it.</summary>
    sealed record PreviousAppOrigin(string Repo, long RepositoryId, string Tag);

    static (TempDirectory Temp, DataLayout Layout, AppLibrary Library) Installed(string version = "1.0.0", AppOrigin? origin = null)
    {
        var temp = new TempDirectory();
        var layout = new DataLayout(temp.Combine("data"));
        var library = new AppLibrary(layout, X64);
        library.Install(new TestPackage { Version = version }.WriteTo(temp.Combine("in")), origin ?? new AppOrigin("github.com/a/b", 1, $"v{version}"), NotRunning);
        return (temp, layout, library);
    }

    static JsonObject Entry(DataLayout layout, string id) => JsonNode.Parse(File.ReadAllText(layout.Origins))![id]!.AsObject();

    [Fact]
    public void AnOriginWithoutAChannelFollowsStable()
    {
        var (temp, layout, library) = Installed();
        using (temp)
        {
            File.WriteAllText(layout.Origins, """{"io.gizlet.test":{"repo":"github.com/a/b","repository_id":1,"tag":"v1.0.0"}}""");
            var origin = library.Find("io.gizlet.test")!.Origin!;
            Assert.Null(origin.Channel);
            Assert.Equal(ReleaseChannel.Stable, origin.UpdateChannel);
            Assert.Equal(ReleaseChannel.Stable, StoreUpdates.Questions(library.List()).Single().App.Channel);

            // A channel this version does not know follows stable as well, and is kept as written.
            File.WriteAllText(layout.Origins, """{"io.gizlet.test":{"repo":"github.com/a/b","repository_id":1,"tag":"v1.0.0","channel":"beta"}}""");
            Assert.Equal(ReleaseChannel.Stable, library.Find("io.gizlet.test")!.Origin!.UpdateChannel);
            library.Install(new TestPackage { Version = "1.1.0" }.WriteTo(temp.Combine("in")), new AppOrigin("github.com/a/b", 1, "v1.1.0"), NotRunning);
            Assert.Equal("beta", (string?)Entry(layout, "io.gizlet.test")["channel"]);
        }
    }

    [Fact]
    public void TheChannelIsWrittenAndFieldsThisVersionDoesNotKnowAreKept()
    {
        var (temp, layout, library) = Installed();
        using (temp)
        {
            // As a Gizlet OS card or a later Launcher might have written it, with another app's entry too.
            File.WriteAllText(layout.Origins, """
                {
                  "io.gizlet.test": {"repo": "github.com/a/b", "category": "game", "repository_id": 1, "version": "1.0.0", "tag": "v1.0.0", "sha256": "ab12", "pinned": {"since": 3}},
                  "io.gizlet.other": {"repo": "github.com/c/d", "repository_id": 7, "tag": "v2.0.0", "channel": "dev", "category": null, "later": [1, 2]}
                }
                """);

            var app = library.SetChannel("io.gizlet.test", ReleaseChannel.Dev);
            Assert.Equal(ReleaseChannel.Dev, app.Origin!.UpdateChannel);
            Assert.Equal(ReleaseChannel.Dev, library.Find("io.gizlet.test")!.Origin!.UpdateChannel);
            var entry = Entry(layout, "io.gizlet.test");
            Assert.Equal("dev", (string?)entry["channel"]);
            Assert.Equal("game", (string?)entry["category"]);
            Assert.Equal("1.0.0", (string?)entry["version"]);
            Assert.Equal("ab12", (string?)entry["sha256"]);
            Assert.Equal(3, (int?)entry["pinned"]!["since"]);
            var other = Entry(layout, "io.gizlet.other");
            Assert.True(JsonNode.DeepEquals(
                JsonNode.Parse("""{"repo": "github.com/c/d", "repository_id": 7, "tag": "v2.0.0", "channel": "dev", "category": null, "later": [1, 2]}"""), other));

            // An update from the same repository keeps the channel and those fields.
            var updated = library.Install(new TestPackage { Version = "1.1.0-dev.4" }.WriteTo(temp.Combine("in")), new AppOrigin("github.com/a/b", 1, "v1.1.0-dev.4"), NotRunning);
            Assert.Equal(ReleaseChannel.Dev, updated.Origin!.UpdateChannel);
            entry = Entry(layout, "io.gizlet.test");
            Assert.Equal("v1.1.0-dev.4", (string?)entry["tag"]);
            Assert.Equal("dev", (string?)entry["channel"]);
            Assert.Equal("game", (string?)entry["category"]);

            // Switching back names stable; an install naming its channel sets it.
            library.SetChannel("io.gizlet.test", ReleaseChannel.Stable);
            Assert.Equal("stable", (string?)Entry(layout, "io.gizlet.test")["channel"]);
            library.Install(new TestPackage { Version = "1.0.0" }.WriteTo(temp.Combine("in")), new AppOrigin("github.com/a/b", 1, "v1.0.0") { Channel = "dev" }, NotRunning);
            Assert.Equal("dev", (string?)Entry(layout, "io.gizlet.test")["channel"]);

            // A file install forgets the origin, channel included; the other entry stays as it was.
            library.Install(new TestPackage().WriteTo(temp.Combine("in")), null, NotRunning);
            Assert.False(JsonNode.Parse(File.ReadAllText(layout.Origins))!.AsObject().ContainsKey("io.gizlet.test"));
            Assert.True(JsonNode.DeepEquals(other, Entry(layout, "io.gizlet.other")));
            Assert.Equal(GizletError.AppNotInstalled, Assert.Throws<GizletException>(() => library.SetChannel("io.gizlet.test", ReleaseChannel.Dev)).Error);
        }
    }

    [Fact]
    public void AnUpdateKeepsTheChannelChosenWhileItDownloaded()
    {
        var (temp, _, library) = Installed("0.2.3-dev.40", new AppOrigin("github.com/a/b", 1, "v0.2.3-dev.40") { Channel = "dev" });
        using (temp)
        {
            // The dev update is downloading when stable is chosen; the Launcher installs updates without naming a channel.
            var package = new TestPackage { Version = "0.2.3-dev.41" }.WriteTo(temp.Combine("in"));
            library.SetChannel("io.gizlet.test", ReleaseChannel.Stable);
            var app = library.Install(package, new AppOrigin("github.com/a/b", 1, "v0.2.3-dev.41"), NotRunning);
            Assert.Equal("0.2.3-dev.41", app.Manifest.Version);
            Assert.Equal(ReleaseChannel.Stable, app.Origin!.UpdateChannel);
            Assert.Equal(ReleaseChannel.Stable, library.Find("io.gizlet.test")!.Origin!.UpdateChannel);
            // Stable then offers its older release as a downgrade.
            Assert.Equal(StoreOffer.Downgrade, ReleaseChannels.Offer(Gizlet("0.2.2", "0.2.2", "0.2.3-dev.41"), app.Manifest.Version, app.Origin.UpdateChannel));
        }
    }

    [Fact]
    public void TheLauncherBeforeChannelsStillReadsOriginsWithAChannel()
    {
        var (temp, layout, library) = Installed();
        using (temp)
        {
            library.SetChannel("io.gizlet.test", ReleaseChannel.Dev);
            var written = File.ReadAllText(layout.Origins);
            Assert.Contains("\"channel\": \"dev\"", written, StringComparison.Ordinal);
            File.WriteAllText(layout.Origins, written.Replace("\"channel\": \"dev\"", "\"channel\": \"dev\", \"unknown_later\": {\"x\": [true]}", StringComparison.Ordinal));

            // v0.1.14 read origins.json with JsonFile.Read<Dictionary<string, AppOrigin>>, whose
            // options do not disallow unmapped members, so the new fields are skipped.
            Assert.Equal(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip, JsonFile.Options.UnmappedMemberHandling);
            var previous = JsonFile.Read<Dictionary<string, PreviousAppOrigin>>(layout.Origins);
            Assert.NotNull(previous);
            Assert.Equal(new PreviousAppOrigin("github.com/a/b", 1, "v1.0.0"), previous["io.gizlet.test"]);
            Assert.Equal(new PreviousAppOrigin("github.com/a/b", 1, "v1.0.0"),
                JsonSerializer.Deserialize<Dictionary<string, PreviousAppOrigin>>(File.ReadAllText(layout.Origins), JsonFile.Options)!["io.gizlet.test"]);

            // And this version still reads it, the unknown field kept for the next write.
            Assert.Equal(ReleaseChannel.Dev, library.Find("io.gizlet.test")!.Origin!.UpdateChannel);
            library.SetChannel("io.gizlet.test", ReleaseChannel.Stable);
            Assert.True((bool)Entry(layout, "io.gizlet.test")["unknown_later"]!["x"]![0]!);
        }
    }

    static StoreGizlet Gizlet(string? version, string? stable, string? dev, bool withChannels = true) => new()
    {
        Repo = "github.com/a/b",
        Id = "io.gizlet.test",
        Version = version,
        Targets = ["x86_64-pc-windows-msvc"],
        Channels = withChannels
            ? new StoreChannels
            {
                Stable = stable is null ? null : new StoreChannelRelease { Version = stable, Tag = $"v{stable}" },
                Dev = dev is null ? null : new StoreChannelRelease { Version = dev, Tag = $"v{dev}" },
            }
            : null,
    };

    [Theory]
    // Stable 0.2.2 with a newer development release.
    [InlineData("0.2.2", "0.2.2", "0.2.3-dev.41", "stable", "none")]
    [InlineData("0.2.2", "0.2.2", "0.2.3-dev.41", "dev", "update")]
    [InlineData("0.2.3-dev.41", "0.2.2", "0.2.3-dev.41", "dev", "none")]
    [InlineData("0.2.3-dev.40", "0.2.2", "0.2.3-dev.41", "dev", "update")]
    [InlineData("0.2.3-dev.41", "0.2.2", "0.2.3-dev.41", "stable", "downgrade")]
    // A stable release past the installed development release is an update, not a downgrade.
    [InlineData("0.2.3-dev.41", "0.2.3", null, "stable", "update")]
    [InlineData("0.2.3-dev.41", "0.2.3", null, "dev", "update")]
    [InlineData("0.2.2", "0.2.2", null, "dev", "none")]
    // Only development releases: stable keeps what is installed.
    [InlineData("0.1.0-dev.12", null, "0.1.0-dev.12", "stable", "none")]
    [InlineData("0.1.0-dev.11", null, "0.1.0-dev.12", "stable", "none")]
    [InlineData("0.1.0-dev.11", null, "0.1.0-dev.12", "dev", "update")]
    // A stable install newer than the Store's stable release is left alone.
    [InlineData("1.1.0", "1.0.0", null, "stable", "none")]
    public void OffersWhatTheChannelHas(string installed, string? stable, string? dev, string channel, string expected)
    {
        var gizlet = Gizlet(stable ?? dev, stable, dev);
        Assert.Equal(expected, ReleaseChannels.Offer(gizlet, installed, ReleaseChannels.Parse(channel)).ToString().ToLowerInvariant());
    }

    [Fact]
    public void AStoreWithoutChannelsOffersItsOneVersion()
    {
        var gizlet = Gizlet("1.1.0", null, null, withChannels: false);
        Assert.False(gizlet.IsDevOnly());
        Assert.Equal("1.1.0", ReleaseChannels.Offered(gizlet, ReleaseChannel.Stable));
        Assert.Equal(StoreOffer.Update, ReleaseChannels.Offer(gizlet, "1.0.0", ReleaseChannel.Stable));
        Assert.Equal(StoreOffer.Update, ReleaseChannels.Offer(gizlet, "1.0.0", ReleaseChannel.Dev));
        Assert.Equal(StoreOffer.None, ReleaseChannels.Offer(gizlet, "1.1.0", ReleaseChannel.Dev));
    }

    [Fact]
    public void ChannelNames()
    {
        Assert.Equal("stable", ReleaseChannel.Stable.Name());
        Assert.Equal("dev", ReleaseChannel.Dev.Name());
        Assert.Equal(ReleaseChannel.Dev, ReleaseChannels.Parse("dev"));
        Assert.Equal(ReleaseChannel.Stable, ReleaseChannels.Parse("stable"));
        Assert.Equal(ReleaseChannel.Stable, ReleaseChannels.Parse(null));
        Assert.Equal(ReleaseChannel.Stable, ReleaseChannels.Parse("DEV"));
        Assert.Equal(ReleaseChannel.Dev, ReleaseChannels.Of("0.1.0-dev.18"));
        Assert.Equal(ReleaseChannel.Stable, ReleaseChannels.Of("0.1.0+dev-build"));
    }

    [Fact]
    public void NewInstallsTakeTheChosenChannelUnlessThereIsOnlyDev()
    {
        Assert.Equal(ReleaseChannel.Stable, ReleaseChannels.ForInstall(Gizlet("0.2.2", "0.2.2", "0.2.3-dev.41")));
        Assert.Equal(ReleaseChannel.Dev, ReleaseChannels.ForInstall(Gizlet("0.2.2", "0.2.2", "0.2.3-dev.41"), ReleaseChannel.Dev));
        var devOnly = Gizlet("0.1.0-dev.12", null, "0.1.0-dev.12");
        Assert.True(devOnly.IsDevOnly());
        Assert.Equal(ReleaseChannel.Dev, ReleaseChannels.ForInstall(devOnly));
        Assert.Equal(ReleaseChannel.Dev, ReleaseChannels.ForInstall(devOnly, ReleaseChannel.Stable));
    }

    sealed class Server(Func<HttpRequestMessage, string?, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(Uri Uri, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests) Requests.Add((request.RequestUri!, body));
            var response = answer(request, body);
            response.RequestMessage ??= request;
            return response;
        }
    }

    static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    const string DevOnlyCard = """
        {"repo": "github.com/a/b", "id": "io.gizlet.test", "name": "Test", "kind": "app", "version": "0.1.0-dev.12", "tag": "v0.1.0-dev.12",
         "targets": ["x86_64-pc-windows-msvc"], "channels": {"stable": null, "dev": {"version": "0.1.0-dev.12", "tag": "v0.1.0-dev.12", "published_at": "2026-12-05T06:21:29.502Z"}}}
        """;

    [Fact]
    public async Task ListsAskForDevAndDetailsCarryChannels()
    {
        var server = new Server((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/featured" => Json($$"""{"hero": [{{DevOnlyCard}}], "sections": []}"""),
            "/api/v1/gizlets" => Json($$"""{"gizlets": [{{DevOnlyCard}}], "next_cursor": null}"""),
            "/api/v1/gizlets/github.com/a/b" => Json("""
                {"repo": "github.com/a/b", "id": "io.gizlet.test", "name": "Test", "kind": "app", "version": "0.2.2", "targets": ["x86_64-pc-windows-msvc"],
                 "channels": {"stable": {"version": "0.2.2", "tag": "v0.2.2", "published_at": "2026-12-01T00:00:00Z"}, "dev": {"version": "0.2.3-dev.41", "tag": "v0.2.3-dev.41"}}}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(server);
        var store = new StoreClient(http, X64);

        var featured = await store.FeaturedAsync();
        Assert.True(Assert.Single(featured.Hero).IsDevOnly());
        var search = await store.SearchAsync("test");
        Assert.True(Assert.Single(search.Gizlets).IsDevOnly());
        Assert.All(server.Requests, r => Assert.Contains("channel=dev", r.Uri.Query, StringComparison.Ordinal));

        var detail = await store.GizletAsync("github.com/a/b");
        Assert.False(detail.IsDevOnly());
        Assert.Equal("0.2.2", detail.Channels!.Stable!.Version);
        Assert.Equal("v0.2.3-dev.41", detail.Channels.Dev!.Tag);
        Assert.Equal("0.2.2", ReleaseChannels.Offered(detail, ReleaseChannel.Stable));
        Assert.Equal("0.2.3-dev.41", ReleaseChannels.Offered(detail, ReleaseChannel.Dev));
    }

    [Fact]
    public async Task InstallsNameTheirChannel()
    {
        var server = new Server((request, _) => Json("""
            {"repo": "github.com/a/b", "repository_id": 1, "id": "io.gizlet.test", "name": "Test", "kind": "app", "version": "0.2.2", "tag": "v0.2.2",
             "package": {"file": "a.gzl", "target": "x86_64-pc-windows-msvc", "tier": "full", "entry": "bin/test.exe", "size": 1, "sha256": "00", "url": "https://gizlet.io/assets/a.gzl"}}
            """));
        using var http = new HttpClient(server);
        var store = new StoreClient(http, X64);
        var gizlet = Gizlet("0.2.2", "0.2.2", "0.2.3-dev.41");
        await store.InstallAsync(gizlet);
        await store.InstallAsync(gizlet, ReleaseChannel.Stable);
        await store.InstallAsync(gizlet, ReleaseChannel.Dev);
        Assert.Equal(["channel=stable", "channel=stable", "channel=dev"],
            server.Requests.Select(r => r.Uri.Query.TrimStart('?').Split('&').Single(p => p.StartsWith("channel=", StringComparison.Ordinal))));
        Assert.All(server.Requests, r => Assert.Equal("/api/v1/gizlets/github.com/a/b/install", r.Uri.AbsolutePath));
    }

    [Fact]
    public async Task UpdateChecksNameEachInstallsChannelAndReadDowngrades()
    {
        var server = new Server((_, _) => Json("""
            {"gizlets": [
              {"repo": "github.com/a/b", "repository_id": 1, "id": "io.gizlet.test", "installed": "0.2.3-dev.41", "channel": "stable", "status": "update", "downgrade": true,
               "version": "0.2.2", "tag": "v0.2.2",
               "package": {"file": "a.gzl", "target": "x86_64-pc-windows-msvc", "tier": "full", "entry": "bin/test.exe", "size": 1, "sha256": "00", "url": "https://gizlet.io/assets/a.gzl"}},
              {"repo": "github.com/c/d", "repository_id": 2, "id": "io.gizlet.other", "installed": "0.1.0-dev.3", "channel": "stable", "status": "current", "version": "0.1.0-dev.3"},
              {"repo": "github.com/e/f", "repository_id": 3, "id": "io.gizlet.third", "installed": "1.0.0", "channel": "dev", "status": "update",
               "version": "1.1.0-dev.2", "tag": "v1.1.0-dev.2",
               "package": {"file": "c.gzl", "target": "x86_64-pc-windows-msvc", "tier": "full", "entry": "bin/c.exe", "size": 1, "sha256": "00", "url": "https://gizlet.io/assets/c.gzl"}}
            ]}
            """));
        using var http = new HttpClient(server);
        var store = new StoreClient(http, X64);
        var answers = await store.UpdatesAsync([
            (new StoreInstalled("github.com/a/b", 1, "io.gizlet.test", "0.2.3-dev.41", ReleaseChannel.Stable), "x86_64-pc-windows-msvc"),
            (new StoreInstalled("github.com/c/d", 2, "io.gizlet.other", "0.1.0-dev.3"), "x86_64-pc-windows-msvc"),
            (new StoreInstalled("github.com/e/f", 3, "io.gizlet.third", "1.0.0", ReleaseChannel.Dev), "x86_64-pc-windows-msvc"),
        ]);

        var body = JsonNode.Parse(Assert.Single(server.Requests).Body!)!;
        Assert.Equal(["stable", "stable", "dev"], body["installed"]!.AsArray().Select(i => (string?)i!["channel"]));
        Assert.Equal("full", (string?)body["tier"]);

        var downgrade = answers[0];
        Assert.True(downgrade.HasUpdate);
        Assert.True(downgrade.Downgrade);
        Assert.Equal("stable", downgrade.Channel);
        Assert.Equal("0.2.2", downgrade.Version);
        Assert.False(answers[1].HasUpdate);
        Assert.False(answers[1].Downgrade);
        Assert.True(answers[2].HasUpdate);
        Assert.False(answers[2].Downgrade);
        Assert.Equal("dev", answers[2].Channel);
    }

    [Fact]
    public void UpdatesAreOfferedOnlyForTheChannelFollowedNow()
    {
        var (temp, _, library) = Installed("0.2.3-dev.41", new AppOrigin("github.com/a/b", 1, "v0.2.3-dev.41") { Channel = "dev" });
        using (temp)
        {
            // A file install is not asked about.
            library.Install(new TestPackage { Id = "io.gizlet.file" }.WriteTo(temp.Combine("in")), null, NotRunning);
            var question = Assert.Single(StoreUpdates.Questions(library.List()));
            Assert.Equal(new StoreInstalled("github.com/a/b", 1, "io.gizlet.test", "0.2.3-dev.41", ReleaseChannel.Dev), question.App);
            Assert.Equal("x86_64-pc-windows-msvc", question.Target);

            var downgrade = new StoreUpdate
            {
                Repo = "github.com/a/b", Id = "io.gizlet.test", Status = "update", Channel = "stable", Downgrade = true, Version = "0.2.2",
                Package = new StorePackage { Target = "x86_64-pc-windows-msvc", Url = new Uri("https://gizlet.io/assets/a.gzl") },
            };
            // Asked while on dev, answered for stable: stale.
            var app = library.Find("io.gizlet.test");
            Assert.False(StoreUpdates.Applies(downgrade, app, X64));
            Assert.True(StoreUpdates.IsStale(downgrade, app));

            app = library.SetChannel("io.gizlet.test", ReleaseChannel.Stable);
            Assert.True(StoreUpdates.Applies(downgrade, app, X64));
            Assert.False(StoreUpdates.IsStale(downgrade, app));
            // A Store without channels does not echo one.
            Assert.True(StoreUpdates.Applies(downgrade with { Channel = null }, app, X64));
            // Not for this PC, not an update, or for another app.
            Assert.False(StoreUpdates.Applies(downgrade with { Package = downgrade.Package! with { Target = "aarch64-unknown-linux-gnu" } }, app, X64));
            Assert.False(StoreUpdates.Applies(downgrade with { Status = "current" }, app, X64));
            Assert.False(StoreUpdates.Applies(downgrade, library.Find("io.gizlet.file"), X64));
        }
    }

    [Fact]
    public async Task ADevOnlyGizletInstallsFromDevAndFollowsDev()
    {
        using var temp = new TempDirectory();
        var package = new TestPackage { Version = "0.1.0-dev.12" }.Build();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(package));
        var server = new Server((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/gizlets" => Json($$"""{"gizlets": [{{DevOnlyCard}}]}"""),
            "/api/v1/gizlets/github.com/a/b/install" when request.RequestUri.Query.Contains("channel=dev", StringComparison.Ordinal) => Json($$"""
                {"repo": "github.com/a/b", "repository_id": 1, "id": "io.gizlet.test", "name": "Test", "kind": "app", "version": "0.1.0-dev.12", "tag": "v0.1.0-dev.12",
                 "package": {"file": "a.gzl", "target": "x86_64-pc-windows-msvc", "tier": "full", "entry": "bin/test.exe", "size": {{package.Length}}, "sha256": "{{sha256}}",
                             "url": "https://gizlet.io/assets/github.com/a/b/v0.1.0-dev.12/a.gzl"} }
                """),
            "/api/v1/gizlets/github.com/a/b/install" => new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"error": {"code": "not_found", "message": "github.com/a/b has no stable release yet"}}"""),
            },
            "/assets/github.com/a/b/v0.1.0-dev.12/a.gzl" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(package) },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(server);
        var store = new StoreClient(http, X64);
        var layout = new DataLayout(temp.Combine("data"));
        var library = new AppLibrary(layout, X64);

        var gizlet = Assert.Single((await store.SearchAsync("test")).Gizlets);
        // The stable channel has nothing to install.
        Assert.Equal(GizletError.StoreNoPackage, (await Assert.ThrowsAsync<GizletException>(() => store.InstallAsync(gizlet, ReleaseChannel.Stable))).Error);

        // As the Launcher installs: the channel for the install, then the origin naming it.
        var channel = ReleaseChannels.ForInstall(gizlet, ReleaseChannel.Stable);
        Assert.Equal(ReleaseChannel.Dev, channel);
        var install = await store.InstallAsync(gizlet, channel);
        var file = await store.DownloadAsync(install.Package!, temp.Combine("downloads"));
        var app = library.Install(file, new AppOrigin(install.Repo, install.RepositoryId, install.Tag) { Channel = channel.Name() }, NotRunning);

        Assert.Equal("0.1.0-dev.12", app.Manifest.Version);
        Assert.Equal(ReleaseChannel.Dev, library.Find("io.gizlet.test")!.Origin!.UpdateChannel);
        Assert.Equal("dev", (string?)Entry(layout, "io.gizlet.test")["channel"]);
        Assert.Equal(ReleaseChannel.Dev, Assert.Single(StoreUpdates.Questions(library.List())).App.Channel);
    }

    [Fact]
    public async Task DecodesAndRewritesRuntimesAndNullableRepositoryId()
    {
        var server = new Server((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/gizlets/gizlet.io/idy/arcade/install" => Json("""
                {"repo":"gizlet.io/idy/arcade","repository_id":null,"id":"io.gizlet.arcade","name":"Arcade","kind":"app","version":"1.0.0","tag":"v1.0.0",
                 "package":{"file":"arcade.gzl","target":"aarch64-unknown-linux-gnu","tier":"lite","entry":"","size":10,"sha256":"aa","url":"https://gizlet.io/assets/arcade.gzl"},
                 "runtimes":[{"repo":"gizlet.io/idy/retroarch","repository_id":null,"id":"io.gizlet.retroarch","version":"1.2.0","tag":"v1.2.0",
                              "url":"https://gizlet.io/assets/retroarch.gzl","sha256":"bb","size":20,"channel":"dev"}]}
                """),
            "/api/v1/gizlets/gizlet.io/idy/retroarch/install" => Json("""
                {"repo":"gizlet.io/idy/retroarch","repository_id":null,"id":"io.gizlet.retroarch","name":"RetroArch","kind":"runtime","version":"1.2.0","tag":"v1.2.0",
                 "package":{"file":"retroarch.gzl","target":"aarch64-unknown-linux-gnu","tier":"lite","entry":"","size":20,"sha256":"bb","url":"https://gizlet.io/assets/retroarch.gzl"}}
                """),
            "/api/v1/updates" => Json("""
                {"gizlets":[{"repo":"gizlet.io/idy/arcade","repository_id":null,"id":"io.gizlet.arcade","installed":"0.9.0","channel":"stable","status":"update",
                  "version":"1.0.0","tag":"v1.0.0","platform":"arcade",
                  "package":{"file":"arcade.gzl","target":"aarch64-unknown-linux-gnu","tier":"lite","entry":"","size":10,"sha256":"aa","url":"https://gizlet.io/assets/arcade.gzl"},
                  "runtimes":[{"repo":"gizlet.io/idy/retroarch","repository_id":null,"id":"io.gizlet.retroarch","version":"1.2.0","tag":"v1.2.0",
                               "url":"https://gizlet.io/assets/retroarch.gzl","sha256":"bb","size":20,"channel":"stable"}]}]}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(server);
        var mirror = new Sites.GizletSite(new Uri("https://cdn.example.invalid/"), Sites.MirrorTable.Empty, isOverride: true);
        var store = new StoreClient(http, X64, mirror);

        var appInstall = await store.HandheldInstallAsync("gizlet.io/idy/arcade", ReleaseChannel.Stable);
        Assert.Null(appInstall.RepositoryId);
        var rtOffer = Assert.Single(appInstall.Runtimes);
        Assert.Equal("io.gizlet.retroarch", rtOffer.Id);
        Assert.Null(rtOffer.RepositoryId);
        Assert.Equal("https://cdn.example.invalid/assets/retroarch.gzl", rtOffer.Url!.ToString());
        Assert.Equal("dev", rtOffer.Channel);

        var rtInstall = await store.HandheldInstallAsync("gizlet.io/idy/retroarch", ReleaseChannel.Stable);
        Assert.Equal("runtime", rtInstall.Kind);
        Assert.Null(rtInstall.RepositoryId);

        var updates = await store.UpdatesAsync([(new StoreInstalled("gizlet.io/idy/arcade", null, "io.gizlet.arcade", "0.9.0"), "aarch64-unknown-linux-gnu")], "lite");
        var update = Assert.Single(updates);
        Assert.Equal("arcade", update.Platform);
        Assert.Null(update.RepositoryId);
        Assert.Equal("https://cdn.example.invalid/assets/retroarch.gzl", Assert.Single(update.Runtimes).Url!.ToString());
    }
}
