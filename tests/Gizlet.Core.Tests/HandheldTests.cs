using System.Net;
using System.Text;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
using Gizlet.Core.Profiles;
using Gizlet.Core.Signing;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

/// <summary>Handheld packages: checked as the handheld checks them, cached for favorites, fetched from the Store.</summary>
public class HandheldTests
{
    static TestPackage Handheld(string id = "io.gizlet.live", string target = HandheldTarget.Gnu) => new()
    {
        Id = id,
        Version = "0.9.1",
        Target = target,
        Entry = "bin/live",
        Machine = 0,
    };

    static HandheldPackageInfo Read(TestPackage package, HandheldTarget? target = null, Func<string, string>? manifest = null)
    {
        var bytes = manifest is null ? package.Build() : Rebuild(package, manifest);
        return HandheldPackage.Read(new MemoryStream(bytes), target ?? HandheldTarget.R36, TestContext.Current.CancellationToken);
    }

    static byte[] Rebuild(TestPackage package, Func<string, string> change)
    {
        package.Files["manifest.json"] = Encoding.UTF8.GetBytes(change(package.Manifest()));
        return package.Build();
    }

    [Fact]
    public void AcceptsAPackageTheHandheldRuns()
    {
        var info = Read(Handheld(), manifest: m => m.Replace("\"tier\":\"full\"", "\"tier\":\"lite\"", StringComparison.Ordinal));
        Assert.Equal("io.gizlet.live", info.Id);
        Assert.Equal("app", info.Kind);
        Assert.Equal("测试", info.NameIn("zh-CN"));
        Assert.Equal("io.gizlet.live-0.9.1-aarch64-unknown-linux-gnu-lite.gzl", info.File);
        Assert.Equal(64, info.Sha256.Length);
        Assert.True(info.UnpackedBytes > 0);
        var musl = Read(Handheld(target: HandheldTarget.Musl), manifest: m => m.Replace("\"tier\":\"full\"", "\"tier\":\"lite\"", StringComparison.Ordinal));
        Assert.Equal(HandheldTarget.Musl, musl.Target);
        var service = Read(new TestPackage { Id = "io.gizlet.share", Kind = "service", Target = HandheldTarget.Gnu, Entry = "bin/share", Machine = 0 },
            manifest: m => m.Replace("\"tier\":\"full\"", "\"tier\":\"lite\"", StringComparison.Ordinal));
        Assert.Equal("service", service.Kind);
        Assert.Empty(service.Capabilities);
        // The capabilities a service declares, for its confirmation on a system that runs it without root.
        var network = Read(new TestPackage { Id = "io.gizlet.split", Kind = "service", Target = HandheldTarget.Gnu, Entry = "bin/split", Machine = 0 },
            manifest: m => m.Replace("\"tier\":\"full\"", "\"tier\":\"lite\",\"capabilities\":[\"CAP_NET_ADMIN\",\"CAP_NET_RAW\"]", StringComparison.Ordinal));
        Assert.Equal(["CAP_NET_ADMIN", "CAP_NET_RAW"], network.Capabilities);
        // App permissions declared by installers and custom launchers.
        var installer = Read(new TestPackage
        {
            Id = "io.gizlet.installer-nes",
            Kind = "app",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = "bin/installer",
            Machine = 0,
            Permissions = ["apps.read", "apps.launch", "assets.scan", "store.install"],
        });
        Assert.Equal(["apps.read", "apps.launch", "assets.scan", "store.install"], installer.Permissions);
    }

    [Fact]
    public void RefusesWhatTheHandheldRefuses()
    {
        GizletError Error(TestPackage package, HandheldTarget? target = null, Func<string, string>? manifest = null) =>
            Assert.Throws<GizletException>(() => Read(package, target, manifest)).Error;

        // A full-tier package on a lite handheld; fine on a full one.
        Assert.Equal(GizletError.HandheldNeedsFull, Error(Handheld()));
        Assert.Equal("full", Read(Handheld(), new HandheldTarget([HandheldTarget.Gnu], "full")).Tier);
        Assert.Equal(GizletError.HandheldWrongTarget, Error(Handheld(target: "x86_64-pc-windows-msvc"), manifest: Lite));
        Assert.Equal(GizletError.HandheldBadId, Error(Handheld(id: "Not.Valid"), manifest: Lite));
        var bad = Handheld();
        bad.WrongChecksums["bin/live"] = new string('0', 64);
        Assert.Equal(GizletError.PackageChecksums, Error(bad, manifest: Lite));
        var unlisted = Handheld();
        unlisted.Unlisted.Add("icon.png");
        Assert.Equal(GizletError.PackageChecksums, Error(unlisted, manifest: Lite));
        var link = Handheld();
        link.Files["lib/libx.so"] = [1];
        link.UnixModes["lib/libx.so"] = 0xA1FF;
        Assert.Equal(GizletError.PackageLink, Error(link, manifest: Lite));
        Assert.Equal(GizletError.PackageNoEntry, Error(Handheld(), manifest: m => Lite(m).Replace("bin/live", "bin/missing", StringComparison.Ordinal)));
        var noSums = Handheld();
        noSums.OmitChecksums = true;
        Assert.Equal(GizletError.PackageChecksums, Error(noSums, manifest: Lite));
        Assert.Equal(GizletError.PackageBadManifest, Error(Handheld(), manifest: m => Lite(m).Replace("\"schema\":2", "\"schema\":4", StringComparison.Ordinal)));
        Assert.Equal(GizletError.PackageUnreadable, Assert.Throws<GizletException>(() => HandheldPackage.Read(new MemoryStream([1, 2, 3]), HandheldTarget.R36, TestContext.Current.CancellationToken)).Error);
    }

    static string Lite(string manifest) => manifest.Replace("\"tier\":\"full\"", "\"tier\":\"lite\"", StringComparison.Ordinal);

    [Fact]
    public void ACardWithoutInfoIsALiteR36()
    {
        Assert.Equal(HandheldTarget.R36.Targets, HandheldTarget.Of(null).Targets);
        var full = HandheldTarget.Of(new DeviceInfo { Targets = ["aarch64-unknown-linux-gnu"], Tier = "full" });
        Assert.True(full.RunsTier("full"));
        Assert.False(full.Runs(HandheldTarget.Musl));
        Assert.False(HandheldTarget.R36.RunsTier("full"));
        Assert.True(HandheldTarget.ForHandhelds(["x86_64-pc-windows-msvc", "aarch64-unknown-linux-musl"]));
        Assert.False(HandheldTarget.ForHandhelds(["x86_64-pc-windows-msvc", "wasm32-unknown-unknown"]));
    }

    static CachedPackage Cached(string id, string version) => new()
    {
        Id = id,
        Version = version,
        Kind = "app",
        Size = 3,
        Sha256 = new string('b', 64),
        Repo = "github.com/gizlet/live",
        RepositoryId = 9,
        Channel = "stable",
        File = PlanChange.PackageFile(id, version, HandheldTarget.Gnu, "lite"),
        Target = HandheldTarget.Gnu,
        Tier = "lite",
        Name = "Live",
    };

    [Fact]
    public void KeepsTheNewestPackageOfEachFavorite()
    {
        using var temp = new TempDirectory();
        var cache = new HandheldCache(new DataLayout(temp.Path));
        Assert.Null(cache.Find("io.gizlet.live"));
        var first = cache.Download("io.gizlet.live");
        File.WriteAllBytes(first, [1, 2, 3]);
        cache.Add(first, Cached("io.gizlet.live", "0.9.0"));
        var second = cache.Download("io.gizlet.live");
        File.WriteAllBytes(second, [4, 5, 6]);
        var added = cache.Add(second, Cached("io.gizlet.live", "0.9.1") with { Capabilities = ["CAP_NET_ADMIN"] });
        var found = cache.Find("io.gizlet.live")!;
        Assert.Equal("0.9.1", found.Version);
        Assert.Equal(["CAP_NET_ADMIN"], found.Capabilities ?? []);
        Assert.Equal(added.Path, found.Path);
        Assert.Equal(Path.Combine(temp.Path, "device", "store", "handheld", "io.gizlet.live", found.File), found.Path);
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(found.Path)!).Length);
        var change = found.Change(favorite: true);
        Assert.True(change.Valid);
        Assert.True(change.Favorite);
        Assert.Equal("stable", change.Channel);
        // A sidecar whose package is gone or cut short is not a cached package.
        File.WriteAllBytes(found.Path, [1]);
        Assert.Null(cache.Find("io.gizlet.live"));
        File.WriteAllBytes(found.Path, [1, 2, 3]);

        var other = cache.Download("io.gizlet.other");
        File.WriteAllBytes(other, [7, 8, 9]);
        cache.Add(other, Cached("io.gizlet.other", "1.0.0"));
        // Cached by an older version, which did not record them: not known.
        Assert.Null(cache.Find("io.gizlet.other")!.Capabilities);
        Assert.Equal(2, cache.List().Count);
        cache.Prune(["io.gizlet.other"]);
        Assert.Equal(["io.gizlet.other"], cache.List().Select(p => p.Id));
        cache.Remove("io.gizlet.other");
        Assert.Empty(cache.List());
    }

    [Fact]
    public void KeepsPackagesAPendingChangeStillReads()
    {
        using var temp = new TempDirectory();
        var cache = new HandheldCache(new DataLayout(temp.Path));
        var first = cache.Download("io.gizlet.live");
        File.WriteAllBytes(first, [1, 2, 3]);
        var chosen = cache.Add(first, Cached("io.gizlet.live", "0.9.0"));
        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(chosen.Path) };
        cache.InUse = pending.Contains;
        // A newer one arrives while 0.9.0 waits to be written: both stay, the newer is found.
        var second = cache.Download("io.gizlet.live");
        File.WriteAllBytes(second, [4, 5, 6]);
        cache.Add(second, Cached("io.gizlet.live", "0.9.1"));
        Assert.True(File.Exists(chosen.Path));
        Assert.True(File.Exists(chosen.Path + ".json"));
        Assert.Equal("0.9.1", cache.Find("io.gizlet.live")!.Version);
        // Unstarred meanwhile: only what is not in use goes.
        cache.Remove("io.gizlet.live");
        Assert.True(File.Exists(chosen.Path));
        Assert.Equal(["0.9.0"], cache.List().Select(p => p.Version));
        // Written: the next refresh removes it.
        pending.Clear();
        cache.Prune([]);
        Assert.Empty(cache.List());
        Assert.False(File.Exists(chosen.Path));
    }

    [Fact]
    public void AReleasePublishedAgainNeverOverwritesAFileInUse()
    {
        using var temp = new TempDirectory();
        var cache = new HandheldCache(new DataLayout(temp.Path));
        var first = cache.Download("io.gizlet.live");
        File.WriteAllBytes(first, [1, 2, 3]);
        var chosen = cache.Add(first, Cached("io.gizlet.live", "0.9.1"));
        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(chosen.Path) };
        cache.InUse = pending.Contains;
        // 0.9.1 published again under the same name, while a pending change reads the first one.
        var again = cache.Download("io.gizlet.live");
        File.WriteAllBytes(again, [4, 5, 6]);
        var added = cache.Add(again, Cached("io.gizlet.live", "0.9.1") with { Sha256 = new string('c', 64) });
        Assert.NotEqual(chosen.Path, added.Path);
        Assert.Equal(chosen.File, added.File);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(chosen.Path));
        Assert.Equal(new string('b', 64), System.Text.Json.JsonDocument.Parse(File.ReadAllText(chosen.Path + ".json")).RootElement.GetProperty("sha256").GetString());
        var found = cache.Find("io.gizlet.live")!;
        Assert.Equal(added.Path, found.Path);
        Assert.Equal(new string('c', 64), found.Sha256);
        Assert.Equal([4, 5, 6], File.ReadAllBytes(found.Path));
        // Its install change names the release's file, as the card's inbox takes it.
        Assert.Equal(chosen.File, found.Change(favorite: true).File);
        cache.Tidy("io.gizlet.live");
        Assert.True(File.Exists(chosen.Path));
        // Written or undone: the next refresh removes the older file, and a third publication takes the name again.
        pending.Clear();
        cache.Tidy("io.gizlet.live");
        Assert.False(File.Exists(chosen.Path));
        Assert.Equal(found.Path, cache.Find("io.gizlet.live")!.Path);
        var third = cache.Download("io.gizlet.live");
        File.WriteAllBytes(third, [7, 8, 9]);
        var latest = cache.Add(third, Cached("io.gizlet.live", "0.9.1") with { Sha256 = new string('d', 64) });
        Assert.Equal(chosen.Path, latest.Path);
        Assert.Equal(new string('d', 64), cache.Find("io.gizlet.live")!.Sha256);
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(latest.Path)!).Length);
    }

    [Fact]
    public void AServiceIsConfirmedForTheExactPackageReadFromItsFile()
    {
        using var temp = new TempDirectory();
        var cache = new HandheldCache(new DataLayout(temp.Path));
        static string Lite(string manifest) => manifest.Replace("\"tier\":\"full\"", "\"tier\":\"lite\"", StringComparison.Ordinal);
        CachedPackage Add(byte[] bytes)
        {
            var file = cache.Download("io.gizlet.share");
            File.WriteAllBytes(file, bytes);
            var read = HandheldPackage.Read(file, HandheldTarget.R36, TestContext.Current.CancellationToken);
            // Recorded as an app either way, as when the gizlet was chosen.
            return cache.Add(file, Cached("io.gizlet.share", "0.9.1") with { Size = bytes.Length, Sha256 = read.Sha256 });
        }
        var consent = new ServiceConsent();
        var app = Add(Rebuild(Handheld("io.gizlet.share"), Lite));
        Assert.Empty(consent.Unconfirmed([app], p => p.Path, HandheldTarget.R36, TestContext.Current.CancellationToken));
        var appSha = app.Sha256;
        // A refresh turns the chosen app into a service, in the same file name: what was recorded does not count.
        var service = Add(Rebuild(new TestPackage { Id = "io.gizlet.share", Kind = "service", Version = "0.9.1", Target = HandheldTarget.Gnu, Entry = "bin/share", Machine = 0 }, Lite));
        Assert.Equal(app.Path, service.Path);
        Assert.False(cache.Find("io.gizlet.share")!.IsService);
        var (item, package) = Assert.Single(consent.Unconfirmed([service], p => p.Path, HandheldTarget.R36, TestContext.Current.CancellationToken));
        Assert.Same(service, item);
        Assert.Equal("service", package.Kind);
        // Confirmed for the exact package: the app's confirmation, or none, is not this one's.
        consent.Confirm(appSha);
        Assert.Single(consent.Unconfirmed([service], p => p.Path, HandheldTarget.R36, TestContext.Current.CancellationToken));
        consent.Confirm(package.Sha256);
        Assert.Empty(consent.Unconfirmed([service], p => p.Path, HandheldTarget.R36, TestContext.Current.CancellationToken));
        // A package that cannot be read stops the write.
        File.WriteAllBytes(service.Path, [1, 2, 3]);
        Assert.Throws<GizletException>(() => consent.Unconfirmed([service], p => p.Path, HandheldTarget.R36, TestContext.Current.CancellationToken));
    }

    sealed class Server(Func<Uri, HttpResponseMessage?> answer) : HttpMessageHandler
    {
        public List<Uri> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!);
            var response = answer(request.RequestUri!) ?? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task FetchesTheGnuPackageElseTheStaticOne()
    {
        var server = new Server(uri => uri.Query.Contains("aarch64-unknown-linux-musl", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"repo":"github.com/gizlet/share","repository_id":5,"id":"io.gizlet.share","kind":"service","version":"1.0.3","tag":"v1.0.3","package":{"file":"share.gzl","target":"aarch64-unknown-linux-musl","tier":"lite","size":3,"sha256":"aa","url":"https://gizlet.io/assets/x/share.gzl"}}"""),
            }
            : null);
        var store = new StoreClient(new HttpClient(server), Packages.WindowsTarget.Current);
        var install = await store.HandheldInstallAsync("github.com/gizlet/share", ReleaseChannel.Dev, TestContext.Current.CancellationToken);
        Assert.Equal("service", install.Kind);
        Assert.Equal(2, server.Asked.Count);
        Assert.Contains("target=aarch64-unknown-linux-gnu&tier=lite&channel=dev", server.Asked[0].Query, StringComparison.Ordinal);
        var none = new StoreClient(new HttpClient(new Server(_ => null)), Packages.WindowsTarget.Current);
        Assert.Equal(GizletError.StoreNoPackage, (await Assert.ThrowsAsync<GizletException>(() => none.HandheldInstallAsync("github.com/gizlet/x", ReleaseChannel.Stable, TestContext.Current.CancellationToken))).Error);
    }

    [Fact]
    public async Task WindowsTestInstallPicksTheRequestedTagAndBestCompatiblePackage()
    {
        const string repo = "gizlet.io/idy/sample";
        const string tag = "v0.1.1-dev.5";
        var server = new Server(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"repo":"gizlet.io/idy/sample","tag":"v0.1.1-dev.5","status":"ready","packages":[
                {"file":"lite.gzl","target":"x86_64-pc-windows-msvc","tier":"lite","size":5,"sha256":"aa","url":"https://gizlet.io/assets/lite.gzl"},
                {"file":"arm.gzl","target":"aarch64-pc-windows-msvc","tier":"full","size":7,"sha256":"bb","url":"https://gizlet.io/assets/arm.gzl"},
                {"file":"full.gzl","target":"x86_64-pc-windows-msvc","tier":"full","size":8,"sha256":"cc","url":"https://gizlet.io/assets/full.gzl"}]}
                """),
        });
        var store = new StoreClient(new HttpClient(server), new Packages.WindowsTarget(System.Runtime.InteropServices.Architecture.X64));
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal("full.gzl", (await store.WindowsReleaseAsync(repo, tag, ct)).File);
        Assert.EndsWith($"/{repo}/releases/{tag}", Assert.Single(server.Asked).AbsolutePath, StringComparison.Ordinal);
        await Assert.ThrowsAsync<GizletException>(() => store.WindowsReleaseAsync(repo, "v0.1.1", ct));
        await Assert.ThrowsAsync<GizletException>(() => store.WindowsReleaseAsync("github.com/idy/sample", tag, ct));
    }

    [Fact]
    public async Task FetchesAChosenReleaseOfAHostedGizlet()
    {
        const string install = """{"repo":"gizlet.io/idy/recettear-rust","repository_id":1000000000042,"id":"io.gizlet.recettear","kind":"app","version":"0.1.1-dev.5","tag":"v0.1.1-dev.5","package":{"file":"r-5.gzl","target":"aarch64-unknown-linux-gnu","tier":"lite","size":3,"sha256":"aa","url":"https://gizlet.io/assets/gizlet.io/idy/recettear-rust/v0.1.1-dev.5/r-5.gzl"}}""";
        const string release = """
            {"repo":"gizlet.io/idy/recettear-rust","tag":"v0.1.0-dev.4","version":"0.1.0-dev.4","status":"ready","packages":[
            {"file":"r-4-web.zip","target":"wasm32-unknown-emscripten","tier":"full","size":9,"sha256":"ff","url":"https://gizlet.io/assets/gizlet.io/idy/recettear-rust/v0.1.0-dev.4/r-4-web.zip"},
            {"file":"r-4-musl.gzl","target":"aarch64-unknown-linux-musl","tier":"lite","size":5,"sha256":"cc","url":"https://gizlet.io/assets/gizlet.io/idy/recettear-rust/v0.1.0-dev.4/r-4-musl.gzl"},
            {"file":"r-4-full.gzl","target":"aarch64-unknown-linux-gnu","tier":"full","size":7,"sha256":"dd","url":"https://gizlet.io/assets/gizlet.io/idy/recettear-rust/v0.1.0-dev.4/r-4-full.gzl"},
            {"file":"r-4.gzl","target":"aarch64-unknown-linux-gnu","tier":"lite","size":4,"sha256":"bb","url":"https://gizlet.io/assets/gizlet.io/idy/recettear-rust/v0.1.0-dev.4/r-4.gzl"}]}
            """;
        // Anything else is not found, as a release the Store no longer keeps.
        var server = new Server(uri => uri.AbsolutePath.EndsWith("/install", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(install) }
            : uri.AbsolutePath.EndsWith("/releases/v0.1.0-dev.4", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(release) }
            : null);
        var store = new StoreClient(new HttpClient(server), Packages.WindowsTarget.Current);
        var ct = TestContext.Current.CancellationToken;

        // The newest on its channel: what the channel installs, nothing more asked.
        var newest = await store.HandheldReleaseAsync("gizlet.io/idy/recettear-rust", "v0.1.1-dev.5", ReleaseChannel.Dev, ct);
        Assert.Equal("r-5.gzl", newest.Package!.File);
        Assert.Single(server.Asked);

        // The spare build: its own release's lite gnu package, with the gizlet's id and repository id.
        var spare = await store.HandheldReleaseAsync("gizlet.io/idy/recettear-rust", "v0.1.0-dev.4", ReleaseChannel.Dev, ct);
        Assert.Equal(("v0.1.0-dev.4", "0.1.0-dev.4"), (spare.Tag, spare.Version));
        Assert.Equal(("io.gizlet.recettear", 1000000000042L), (spare.Id, spare.RepositoryId));
        Assert.Equal(("r-4.gzl", 4L, "bb"), (spare.Package!.File, spare.Package.Size!.Value, spare.Package.Sha256));
        Assert.EndsWith("/v1/gizlets/gizlet.io/idy/recettear-rust/releases/v0.1.0-dev.4", server.Asked[^1].AbsolutePath, StringComparison.Ordinal);

        // A release the Store no longer keeps.
        Assert.Equal(GizletError.StoreNoPackage, (await Assert.ThrowsAsync<GizletException>(() =>
            store.HandheldReleaseAsync("gizlet.io/idy/recettear-rust", "v0.0.9-dev.1", ReleaseChannel.Dev, ct))).Error);

        // Neither channel has a handheld package now (the newest releases dropped it), but the chosen release
        // still has one: the gizlet's Store entry says what it is, its repository id unknown.
        var dropped = new Server(uri => uri.AbsolutePath.EndsWith("/install", StringComparison.Ordinal) ? null
            : uri.AbsolutePath.EndsWith("/releases/v0.1.0-dev.4", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(release) }
            : uri.AbsolutePath.EndsWith("/v1/gizlets/gizlet.io/idy/recettear-rust", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"repo":"gizlet.io/idy/recettear-rust","id":"io.gizlet.recettear","name":"Recettear","kind":"app"}""") }
            : null);
        var older = await new StoreClient(new HttpClient(dropped), Packages.WindowsTarget.Current)
            .HandheldReleaseAsync("gizlet.io/idy/recettear-rust", "v0.1.0-dev.4", ReleaseChannel.Dev, ct);
        Assert.Equal(("io.gizlet.recettear", "app", (long?)null), (older.Id, older.Kind, older.RepositoryId));
        Assert.Equal(("v0.1.0-dev.4", "r-4.gzl"), (older.Tag, older.Package!.File));
        // Both channels and both targets were asked before the release.
        Assert.Equal(4, dropped.Asked.Count(u => u.AbsolutePath.EndsWith("/install", StringComparison.Ordinal)));
    }

    [Fact]
    public void PicksTheHandheldPackageOfARelease()
    {
        static StorePackage Package(string target, string tier, bool complete = true) => new()
        {
            File = $"{target}-{tier}.gzl", Target = target, Tier = tier,
            Size = complete ? 1 : null, Sha256 = complete ? "aa" : null, Url = complete ? new Uri("https://gizlet.io/assets/x.gzl") : null,
        };
        Assert.Equal("aarch64-unknown-linux-gnu-lite.gzl", StoreClient.HandheldPackageOf(
            [Package("aarch64-unknown-linux-musl", "lite"), Package("aarch64-unknown-linux-gnu", "full"), Package("aarch64-unknown-linux-gnu", "lite")])!.File);
        Assert.Equal("aarch64-unknown-linux-musl-lite.gzl", StoreClient.HandheldPackageOf(
            [Package("aarch64-unknown-linux-gnu", "lite", complete: false), Package("aarch64-unknown-linux-musl", "lite")])!.File);
        Assert.Null(StoreClient.HandheldPackageOf([Package("x86_64-pc-windows-msvc", "lite"), Package("aarch64-unknown-linux-gnu", "full")]));
        Assert.Null(StoreClient.HandheldPackageOf([]));
    }

    [Fact]
    public async Task ListsTheWholeCatalogue()
    {
        var server = new Server(uri => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"gizlets":[{"repo":"github.com/gizlet/a","id":"io.gizlet.a","kind":"app","targets":["aarch64-unknown-linux-gnu"]},{"repo":"github.com/gizlet/s","id":"io.gizlet.s","kind":"service","targets":["aarch64-unknown-linux-gnu"]}]}"""),
        });
        var store = new StoreClient(new HttpClient(server), Packages.WindowsTarget.Current);
        var found = await store.SearchAsync("", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, found.Gizlets.Count);
        Assert.DoesNotContain("kind=", server.Asked[0].Query, StringComparison.Ordinal);
        Assert.False(store.Runs(found.Gizlets[0]));
    }

    [Fact]
    public void StoreFavoritesStayWithTheirProfile()
    {
        using var temp = new TempDirectory();
        var store = new ProfileStore(new DataLayout(temp.Path));
        var a = store.Current("A");
        var b = store.Create("B");
        var favorite = new FavoriteGizlet { Repo = "github.com/gizlet/live", Name = "Gizlet Live", Handheld = true };
        store.SaveSettings(a.Id, store.Settings(a.Id) with
        {
            Favorites = ["io.gizlet.live"],
            StoreFavorites = new Dictionary<string, FavoriteGizlet> { ["io.gizlet.live"] = favorite, ["io.gizlet.unstarred"] = favorite },
        });
        var settings = store.Settings(a.Id);
        Assert.Equal(["io.gizlet.live"], settings.StoreFavorites.Keys);
        Assert.Empty(store.Settings(b.Id).StoreFavorites);
        Assert.Equal(["io.gizlet.live"], store.AllStoreFavorites().Keys);
    }

    [Fact]
    public void ReadsAReleasesSystemUpdate()
    {
        var files = OsImages.OtaFiles(Fixtures.Bytes("os-v0.4.4-manifest.json"));
        Assert.Equal(["runtime/gizlet-runtime-1.sqfs", "launcher/gizlet-launcher-0.4.4.gizlet"], files.Select(f => f.Path));
        Assert.Equal(63995904, files[0].Bytes);
        Assert.Empty(OsImages.OtaFiles(Fixtures.Bytes("os-v9.9.9-manifest.json")));
        Assert.Throws<GizletException>(() => OsImages.OtaFiles(Encoding.UTF8.GetBytes("""{"ota":{"runtime":{"path":"../x","sha256":"00","bytes":1},"launcher":{}}}""")));
    }

    [Fact]
    public async Task DownloadsASystemUpdateWithItsImage()
    {
        using var temp = new TempDirectory();
        var runtime = new byte[63995904 / 4096];
        // The v0.4.4 fixture names real sizes and hashes; a stub with the wrong bytes is refused.
        var server = new Server(uri => uri.AbsolutePath switch
        {
            "/assets/releases/v0.4.4/runtime/gizlet-runtime-1.sqfs" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(runtime) },
            _ => null,
        });
        var images = new OsImages(new HttpClient(server), SshPublicKey.Parse(OsImages.ReleaseKey), temp.Path, new Uri("https://gizlet.io/api/"));
        var release = new OsRelease("v0.4.4", new Uri("https://gizlet.io/assets/releases/v0.4.4/x.img.gz"), new Uri("https://gizlet.io/assets/releases/v0.4.4/SHA256SUMS"))
        {
            Manifest = Fixtures.Bytes("os-v0.4.4-manifest.json"),
            Signature = Fixtures.Text("os-v0.4.4-manifest.json.sig"),
        };
        await Assert.ThrowsAsync<GizletException>(() => images.DownloadSystemAsync(release, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null(images.CachedSystem(OsImages.R36S, "v0.4.4"));
        Assert.Null(await images.DownloadSystemAsync(release with { Manifest = null }, cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<GizletException>(() => images.DownloadSystemAsync(release with { Signature = Fixtures.Text("os-v9.9.9-manifest.json.sig") }, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ReadsSchemaThreeRuntimesAndApps()
    {
        var runtime = new TestPackage
        {
            Schema = 3,
            Kind = "runtime",
            Id = "io.gizlet.retroarch",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = null,
            Rootfs = "rootfs.squashfs",
            Runtimes = ["io.gizlet.sdl2"],
            Machine = 0,
        };
        var rtInfo = HandheldPackage.Read(new MemoryStream(runtime.Build()), HandheldTarget.R36, TestContext.Current.CancellationToken);
        Assert.True(rtInfo.IsRuntime);
        Assert.Equal("rootfs.squashfs", rtInfo.Rootfs);
        Assert.Equal(["io.gizlet.sdl2"], rtInfo.RuntimeDependencies);

        var runnerApp = new TestPackage
        {
            Schema = 3,
            Kind = "app",
            Id = "io.gizlet.arcade",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = null,
            Runner = "github.com/gizlet/retroarch",
            Runtimes = ["io.gizlet.sdl2", "github.com/gizlet/retroarch"],
            Payload = "game.squashfs",
            Args = ["--fast"],
            MountNames = ["romdata"],
            Platform = "arcade",
            Machine = 0,
        };
        var appInfo = HandheldPackage.Read(new MemoryStream(runnerApp.Build()), HandheldTarget.R36, TestContext.Current.CancellationToken);
        Assert.Equal("game.squashfs", appInfo.Payload);
        Assert.Equal(["github.com/gizlet/retroarch", "io.gizlet.sdl2"], appInfo.RuntimeDependencies);
        Assert.Equal(["romdata"], appInfo.MountNames);
        Assert.Equal("arcade", appInfo.Platform);

        // Refuses missing rootfs or payload files in the zip.
        var builtMissing = Rebuild(runtime, m => m.Replace("rootfs.squashfs", "missing.squashfs", StringComparison.Ordinal));
        Assert.Equal(GizletError.PackageNoEntry,
            Assert.Throws<GizletException>(() => HandheldPackage.Read(new MemoryStream(builtMissing), HandheldTarget.R36, TestContext.Current.CancellationToken)).Error);

        var badManifest = Rebuild(runtime, m => m.Replace("\"rootfs\":\"rootfs.squashfs\",", "", StringComparison.Ordinal));
        Assert.Equal(GizletError.PackageBadManifest,
            Assert.Throws<GizletException>(() => HandheldPackage.Read(new MemoryStream(badManifest), HandheldTarget.R36, TestContext.Current.CancellationToken)).Error);
    }

    [Fact]
    public void PruneKeepingRuntimesRetainsReferencedTransitiveRuntimesAndDropsOrphans()
    {
        using var temp = new TempDirectory();
        var cache = new HandheldCache(new DataLayout(temp.Path));

        void Put(CachedPackage pkg)
        {
            var part = cache.Download(pkg.Id);
            File.WriteAllBytes(part, [1, 2, 3]);
            cache.Add(part, pkg);
        }

        Put(Cached("io.gizlet.app", "1.0.0") with
        {
            RepositoryId = null,
            RuntimeDeps = ["github.com/gizlet/retroarch"],
            Runtimes = [new StoreRuntimePackage { Id = "io.gizlet.retroarch", Repo = "github.com/gizlet/retroarch", Version = "1.0.0" }],
        });
        Put(Cached("io.gizlet.retroarch", "1.0.0") with
        {
            Kind = "runtime",
            Repo = "github.com/gizlet/retroarch",
            RepositoryId = null,
            RuntimeDeps = ["io.gizlet.sdl2"],
        });
        Put(Cached("io.gizlet.sdl2", "2.0.0") with { Kind = "runtime", Repo = "github.com/gizlet/sdl2", RepositoryId = null });
        Put(Cached("io.gizlet.orphan-rt", "1.0.0") with { Kind = "runtime", Repo = "github.com/gizlet/orphan", RepositoryId = null });

        cache.PruneKeepingRuntimes(["io.gizlet.app"]);
        Assert.Equal(["io.gizlet.app", "io.gizlet.retroarch", "io.gizlet.sdl2"],
            cache.List().Select(p => p.Id).Order(StringComparer.Ordinal));

        cache.PruneKeepingRuntimes([]);
        Assert.Empty(cache.List());
    }
}
