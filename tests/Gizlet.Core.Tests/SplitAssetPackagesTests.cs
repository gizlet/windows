using System.IO.Compression;
using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Card;
using Gizlet.Core.Lan;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
using Gizlet.Core.Publish;
using Gizlet.Core.Sites;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

public sealed class SplitAssetPackagesTests : IDisposable
{
    readonly TempDirectory temp = new();
    static readonly WindowsTarget X64 = new(System.Runtime.InteropServices.Architecture.X64);

    public void Dispose() => temp.Dispose();

    static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    static string ShaFile(string path) => Sha(File.ReadAllBytes(path));

    // --- 1. Manifest Schema 4 & AssetPackMeta Schema 1 ------------------------------------------

    [Fact]
    public void Schema4ManifestSupportsRunnerAndForbidsRuntimeKind()
    {
        var asset = new ManifestAsset("roms", "roms", 1024, new string('a', 64));
        var runnerPkg = new TestPackage
        {
            Schema = 4,
            Kind = "app",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Runner = "retroarch-nes",
            Entry = "roms/game.nes",
            Assets = [asset],
        };
        var manifest = PackageManifest.Parse(Encoding.UTF8.GetBytes(runnerPkg.Manifest()));
        Assert.Equal(4, manifest.Schema);
        Assert.True(manifest.IsSplit);
        Assert.True(manifest.HasRunner);
        Assert.Single(manifest.Assets);

        // Runtime packages are strictly forbidden on Schema 4.
        var runtimePkg = new TestPackage
        {
            Schema = 4,
            Kind = "runtime",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Rootfs = "rootfs.squashfs",
            Entry = null,
            Assets = [asset],
        };
        Assert.Equal(GizletError.PackageBadManifest, Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(runtimePkg.Manifest()))).Error);

        // Non-split schema < 4 cannot declare assets.
        var badSchema3 = new TestPackage { Schema = 3, Assets = [asset] };
        Assert.Equal(GizletError.PackageBadManifest, Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(badSchema3.Manifest()))).Error);

        // Schema 4 requires 1..8 unique assets.
        var emptyAssets = new TestPackage { Schema = 4, Assets = [] };
        Assert.Equal(GizletError.PackageBadManifest, Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(emptyAssets.Manifest()))).Error);

        var dupAssets = new TestPackage { Schema = 4, Assets = [asset, asset] };
        Assert.Equal(GizletError.PackageBadManifest, Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(dupAssets.Manifest()))).Error);
    }

    [Fact]
    public void AssetPackMetaStrictValidationForbidsVersionTargetTierAndDefaultsMount()
    {
        var okNoMount = AssetPackMeta.Parse("""{"schema":1,"id":"io.gizlet.demo","name":"data"}"""u8);
        Assert.Equal(1, okNoMount.Schema);
        Assert.Equal("io.gizlet.demo", okNoMount.Id);
        Assert.Equal("data", okNoMount.Name);
        Assert.Equal("", okNoMount.Mount);

        var okWithMount = AssetPackMeta.Parse("""{"schema":1,"id":"io.gizlet.demo","name":"hd_pack","mount":"assets/hd"}"""u8);
        Assert.Equal("assets/hd", okWithMount.Mount);

        foreach (var forbidden in new[]
        {
            """{"schema":1,"id":"io.gizlet.demo","name":"data","version":"1.0.0"}""",
            """{"schema":1,"id":"io.gizlet.demo","name":"data","target":"x86_64-pc-windows-msvc"}""",
            """{"schema":1,"id":"io.gizlet.demo","name":"data","tier":"full"}""",
            """{"schema":1,"id":"io.gizlet.demo","name":"data","mount":".gizlet/sub"}""",
            """{"schema":2,"id":"io.gizlet.demo","name":"data"}""",
            """{"schema":1,"id":"io.gizlet.demo","name":"BAD_UPPER"}""",
        })
        {
            Assert.Equal(GizletError.PackageBadAsset, Assert.Throws<GizletException>(() => AssetPackMeta.Parse(Encoding.UTF8.GetBytes(forbidden))).Error);
        }
    }

    // --- 2. PackageReader & AppLibrary (Unpack, Collisions, Reuse, Cross-Repo, Fallback) --------

    [Fact]
    public void UnpackMountsNestedAssetsAndWritesPerAssetChecksumsOutsideMount()
    {
        var dir = temp.Combine("packs");
        var baseAsset = new TestAssetPack { Id = "io.gizlet.rpg", Name = "base", Mount = "assets" };
        baseAsset.Files["music.ogg"] = "music-bytes"u8.ToArray();
        var (basePath, baseDecl) = baseAsset.WriteTo(dir);

        var hdAsset = new TestAssetPack { Id = "io.gizlet.rpg", Name = "hd", Mount = "assets/hd" };
        hdAsset.Files["hero.png"] = "hd-hero"u8.ToArray();
        var (hdPath, hdDecl) = hdAsset.WriteTo(dir);

        var rootAsset = new TestAssetPack { Id = "io.gizlet.rpg", Name = "rootdata", OmitMount = true };
        rootAsset.Files["readme.txt"] = "hello-root"u8.ToArray();
        var (rootPath, rootDecl) = rootAsset.WriteTo(dir);

        var code = new TestPackage { Schema = 4, Id = "io.gizlet.rpg", Version = "1.0.0", Assets = [baseDecl, hdDecl, rootDecl] };
        var codePath = code.WriteTo(dir);

        var dest = temp.Combine("out");
        var unpacked = PackageReader.Unpack(codePath, dest, X64, [
            new AssetInput(baseDecl.Name, baseDecl.Mount, baseDecl.Size, baseDecl.Sha256, FilePath: basePath),
            new AssetInput(hdDecl.Name, hdDecl.Mount, hdDecl.Size, hdDecl.Sha256, FilePath: hdPath),
            new AssetInput(rootDecl.Name, rootDecl.Mount, rootDecl.Size, rootDecl.Sha256, FilePath: rootPath),
        ]);

        Assert.Equal(4, unpacked.Manifest.Schema);
        Assert.Equal("music-bytes", File.ReadAllText(Path.Combine(dest, "assets", "music.ogg")));
        Assert.Equal("hd-hero", File.ReadAllText(Path.Combine(dest, "assets", "hd", "hero.png")));
        Assert.Equal("hello-root", File.ReadAllText(Path.Combine(dest, "readme.txt")));

        // asset.json and CHECKSUMS must NEVER be written into mount directories.
        Assert.False(File.Exists(Path.Combine(dest, "assets", "asset.json")));
        Assert.False(File.Exists(Path.Combine(dest, "assets", "CHECKSUMS")));
        Assert.False(File.Exists(Path.Combine(dest, "asset.json")));

        // Per-asset CHECKSUMS live exclusively under .gizlet/assets/<name>.CHECKSUMS.
        Assert.True(File.Exists(Path.Combine(dest, ".gizlet", "assets", "base.CHECKSUMS")));
        Assert.True(File.Exists(Path.Combine(dest, ".gizlet", "assets", "hd.CHECKSUMS")));
        Assert.True(File.Exists(Path.Combine(dest, ".gizlet", "assets", "rootdata.CHECKSUMS")));
    }

    [Fact]
    public void UnpackRejectsCollisionsFileVsDirAncestorsAndForbiddenAssetEntries()
    {
        var dir = temp.Combine("collide");

        // Case-insensitive file collision between code .gzl and mounted .gzla.
        var asset1 = new TestAssetPack { Id = "io.gizlet.c1", Name = "data", Mount = "Data" };
        asset1.Files["File.txt"] = "from-asset"u8.ToArray();
        var (a1Path, a1Decl) = asset1.WriteTo(dir);
        var code1 = new TestPackage { Schema = 4, Id = "io.gizlet.c1", Assets = [a1Decl] };
        code1.Files["data/file.txt"] = "from-code"u8.ToArray();
        var c1Path = code1.WriteTo(dir);
        Assert.Equal(GizletError.PackageDuplicatePath, Assert.Throws<GizletException>(() =>
            PackageReader.Unpack(c1Path, temp.Combine("out1"), X64, [new AssetInput(a1Decl.Name, a1Decl.Mount, a1Decl.Size, a1Decl.Sha256, FilePath: a1Path)])).Error);

        // File-vs-directory ancestor collision: code has file "assets", asset mounts at "assets" -> "assets/x.bin".
        var asset2 = new TestAssetPack { Id = "io.gizlet.c2", Name = "data", Mount = "assets" };
        asset2.Files["x.bin"] = "data"u8.ToArray();
        var (a2Path, a2Decl) = asset2.WriteTo(dir);
        var code2 = new TestPackage { Schema = 4, Id = "io.gizlet.c2", Assets = [a2Decl] };
        code2.Files["assets"] = "file-blocking-dir"u8.ToArray();
        var c2Path = code2.WriteTo(dir);
        Assert.Equal(GizletError.PackageDuplicatePath, Assert.Throws<GizletException>(() =>
            PackageReader.Unpack(c2Path, temp.Combine("out2"), X64, [new AssetInput(a2Decl.Name, a2Decl.Mount, a2Decl.Size, a2Decl.Sha256, FilePath: a2Path)])).Error);

        // Asset pack containing manifest.json or .gizlet/ is forbidden.
        var badAsset = new TestAssetPack { Id = "io.gizlet.c3", Name = "bad", Mount = "assets" };
        badAsset.Files["manifest.json"] = "{}"u8.ToArray();
        var (badPath, badDecl) = badAsset.WriteTo(dir);
        var code3 = new TestPackage { Schema = 4, Id = "io.gizlet.c3", Assets = [badDecl] };
        var c3Path = code3.WriteTo(dir);
        Assert.Equal(GizletError.PackageBadAsset, Assert.Throws<GizletException>(() =>
            PackageReader.Unpack(c3Path, temp.Combine("out3"), X64, [new AssetInput(badDecl.Name, badDecl.Mount, badDecl.Size, badDecl.Sha256, FilePath: badPath)])).Error);

        var gizletAsset = new TestAssetPack { Id = "io.gizlet.c4", Name = "bad2", Mount = "" };
        gizletAsset.Files[".gizlet/evil"] = "x"u8.ToArray();
        var (gPath, gDecl) = gizletAsset.WriteTo(dir);
        var code4 = new TestPackage { Schema = 4, Id = "io.gizlet.c4", Assets = [gDecl] };
        var c4Path = code4.WriteTo(dir);
        Assert.Equal(GizletError.PackageBadAsset, Assert.Throws<GizletException>(() =>
            PackageReader.Unpack(c4Path, temp.Combine("out4"), X64, [new AssetInput(gDecl.Name, gDecl.Mount, gDecl.Size, gDecl.Sha256, FilePath: gPath)])).Error);
    }

    [Fact]
    public void LibrarySupportsSideloadZeroCopyReuseCrossRepoAndTamperFallback()
    {
        var layout = new DataLayout(temp.Combine("prefix"));
        var library = new AppLibrary(layout, X64);
        var pkgDir = temp.Combine("sideload");

        var asset = new TestAssetPack { Id = "io.gizlet.quest", Name = "world", Mount = "assets" };
        asset.Files["map.dat"] = RandomNumberGenerator.GetBytes(16_384);
        var (assetPath, assetDecl) = asset.WriteTo(pkgDir);

        var v1 = new TestPackage { Schema = 4, Id = "io.gizlet.quest", Version = "1.0.0", Assets = [assetDecl] };
        var v1Path = v1.WriteTo(pkgDir);

        // 1. Local sideload automatically discovers sibling <id>-assets-<name>.gzla.
        var sideloaded = library.Install(v1Path, origin: null, _ => false);
        Assert.Equal("1.0.0", sideloaded.Manifest.Version);
        Assert.Null(sideloaded.Origin);
        Assert.True(library.CanReuseAsset("io.gizlet.quest", assetDecl));

        // 2. Store install from Repo A persists assets in origins.json and reuses via hard-link hook.
        var v2 = new TestPackage { Schema = 4, Id = "io.gizlet.quest", Version = "1.1.0", Assets = [assetDecl] };
        var v2Path = v2.WriteTo(temp.Combine("store-v2")); // separate dir (no sibling .gzla!)
        var hardLinkCalls = 0;
        FileLinks.TryLinkOverride = (src, dst) =>
        {
            hardLinkCalls++;
            File.Copy(src, dst, overwrite: false);
            return true;
        };
        try
        {
            var installedV2 = library.Install(
                v2Path,
                new AppOrigin("github.com/owner-a/quest", 10, "v1.1.0"),
                [new AssetInput(assetDecl.Name, assetDecl.Mount, assetDecl.Size, assetDecl.Sha256, FilePath: null, Reuse: true)],
                _ => false);
            Assert.Equal("1.1.0", installedV2.Manifest.Version);
            Assert.Equal(1, hardLinkCalls);
            Assert.NotNull(installedV2.Origin?.Assets);
            Assert.Single(installedV2.Origin!.Assets!);
            Assert.Equal(assetDecl, installedV2.Origin!.Assets![0]);

            // 3. Cross-repo same-ID replacement (同 ID 替换) ALSO reuses identical assets, even when hardlink falls back to copy!
            FileLinks.TryLinkOverride = (_, _) => false; // force copy fallback
            var v3 = new TestPackage { Schema = 4, Id = "io.gizlet.quest", Version = "2.0.0", Assets = [assetDecl] };
            var v3Path = v3.WriteTo(temp.Combine("store-v3"));
            var installedV3 = library.Install(
                v3Path,
                new AppOrigin("github.com/owner-b/quest-fork", 20, "v2.0.0"),
                [new AssetInput(assetDecl.Name, assetDecl.Mount, assetDecl.Size, assetDecl.Sha256, FilePath: null, Reuse: true)],
                _ => false);
            Assert.Equal("2.0.0", installedV3.Manifest.Version);
            Assert.Equal("github.com/owner-b/quest-fork", installedV3.Origin?.Repo);
            Assert.Equal(asset.Files["map.dat"], File.ReadAllBytes(Path.Combine(installedV3.Directory, "assets", "map.dat")));
        }
        finally
        {
            FileLinks.TryLinkOverride = null;
        }

        // 4. Tampering with an installed asset file (or adding an extra file under mount) invalidates reuse.
        var installedDir = layout.App("io.gizlet.quest");
        File.WriteAllText(Path.Combine(installedDir, "assets", "extra-injected.txt"), "intruder");
        Assert.False(library.CanReuseAsset("io.gizlet.quest", assetDecl));

        var v4 = new TestPackage { Schema = 4, Id = "io.gizlet.quest", Version = "2.1.0", Assets = [assetDecl] };
        var v4Path = v4.WriteTo(temp.Combine("store-v4"));
        Assert.Equal(GizletError.AssetReuseInvalid, Assert.Throws<GizletException>(() => library.Install(
            v4Path,
            new AppOrigin("github.com/owner-b/quest-fork", 20, "v2.1.0"),
            [new AssetInput(assetDecl.Name, assetDecl.Mount, assetDecl.Size, assetDecl.Sha256, FilePath: null, Reuse: true)],
            _ => false)).Error);

        // Seamless fallback: installing with the downloaded .gzla succeeds cleanly and removes the stray file.
        var recovered = library.Install(
            v4Path,
            new AppOrigin("github.com/owner-b/quest-fork", 20, "v2.1.0"),
            [new AssetInput(assetDecl.Name, assetDecl.Mount, assetDecl.Size, assetDecl.Sha256, FilePath: assetPath, Reuse: false)],
            _ => false);
        Assert.Equal("2.1.0", recovered.Manifest.Version);
        Assert.False(File.Exists(Path.Combine(recovered.Directory, "assets", "extra-injected.txt")));
        Assert.True(library.CanReuseAsset("io.gizlet.quest", assetDecl));
    }

    // --- 3. Store API (split=1, split:true, mirror URL rewrite, 409 launcher_upgrade_required) ---

    [Fact]
    public async Task StoreClientSendsSplitParamRewritesAssetUrlsAndHandlesUpgradeRequired()
    {
        var seenRequests = new List<(string Method, string Url, string? Body)>();
        var assetBytes = "fake-gzla-content"u8.ToArray();
        var assetSha = Sha(assetBytes);
        var handler = new StubHandler(async (req, ct) =>
        {
            var body = req.Content is null ? null : await req.Content.ReadAsStringAsync(ct);
            seenRequests.Add((req.Method.Method, req.RequestUri!.ToString(), body));
            var path = req.RequestUri.AbsolutePath;
            if (path.EndsWith("/v1/featured", StringComparison.Ordinal))
                return JsonResponse("""{"hero":[],"sections":[]}""");
            if (path.EndsWith("/v1/gizlets", StringComparison.Ordinal))
                return JsonResponse("""{"gizlets":[],"next_cursor":null}""");
            if (path.EndsWith("/upgrade-me/install", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent("""{"error":{"code":"launcher_upgrade_required","message":"Upgrade Launcher"}}""", Encoding.UTF8, "application/json") };
            if (path.EndsWith("/install", StringComparison.Ordinal))
            {
                return JsonResponse($$"""
                {
                  "repo": "github.com/gizlet/split",
                  "repository_id": 7,
                  "id": "io.gizlet.split",
                  "name": "Split",
                  "kind": "app",
                  "version": "1.0.0",
                  "tag": "v1.0.0",
                  "package": {
                    "file": "io.gizlet.split-1.0.0-x86_64-pc-windows-msvc-full.gzl",
                    "target": "x86_64-pc-windows-msvc",
                    "tier": "full",
                    "size": 100,
                    "sha256": "{{new string('1', 64)}}",
                    "url": "https://gizlet.io/assets/releases/code.gzl",
                    "assets": [
                      {
                        "name": "data",
                        "file": "io.gizlet.split-assets-data.gzla",
                        "mount": "assets",
                        "size": {{assetBytes.Length}},
                        "sha256": "{{assetSha}}",
                        "url": "https://gizlet.io/assets/releases/io.gizlet.split-assets-data.gzla"
                      }
                    ]
                  }
                }
                """);
            }
            if (path.EndsWith("/v1/updates", StringComparison.Ordinal))
                return JsonResponse("""{"gizlets":[{"repo":"github.com/gizlet/split","id":"io.gizlet.split","status":"launcher_upgrade_required"}]}""");
            if (path.EndsWith("/io.gizlet.split-assets-data.gzla", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(assetBytes) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var mirrorSite = new GizletSite(new Uri("https://cn.gizlet.example"), MirrorTable.Empty, isOverride: false);
        var client = new StoreClient(new HttpClient(handler), X64, mirrorSite);
        var ct = TestContext.Current.CancellationToken;

        await client.FeaturedAsync(ct);
        await client.BrowseAsync(cancellationToken: ct);
        var install = await client.InstallAsync(new StoreGizlet { Repo = "github.com/gizlet/split", Id = "io.gizlet.split", Targets = ["x86_64-pc-windows-msvc"] }, ReleaseChannel.Stable, ct);
        await client.HandheldInstallAsync("github.com/gizlet/split", ReleaseChannel.Stable, ct);
        var updates = await client.UpdatesAsync([(new StoreInstalled("github.com/gizlet/split", 7, "io.gizlet.split", "0.9.0"), "x86_64-pc-windows-msvc")], ct);

        Assert.Contains(seenRequests, r => r.Url.Contains("/v1/featured?") && r.Url.Contains("split=1"));
        Assert.Contains(seenRequests, r => r.Url.Contains("/v1/gizlets?") && r.Url.Contains("split=1"));
        Assert.Contains(seenRequests, r => r.Url.Contains("/install?") && r.Url.Contains("split=1"));
        Assert.Contains(seenRequests, r => r.Url.Contains("/v1/updates") && r.Body is not null && JsonNode.Parse(r.Body)?["split"]?.GetValue<bool>() == true);
        Assert.True(Assert.Single(updates).IsUpgradeRequired);

        // Both code URL and asset URL must be rewritten to the mirror origin.
        Assert.Equal("https://cn.gizlet.example/assets/releases/code.gzl", install.Package!.Url!.ToString());
        var asset = Assert.Single(install.Package.Assets);
        Assert.Equal("https://cn.gizlet.example/assets/releases/io.gizlet.split-assets-data.gzla", asset.Url!.ToString());

        // Verified asset download succeeds and matches bytes.
        var downloaded = await client.DownloadAssetAsync(asset, temp.Combine("dl"), cancellationToken: ct);
        Assert.Equal(assetBytes, File.ReadAllBytes(downloaded));

        // 409 launcher_upgrade_required maps specifically to StoreLauncherUpgradeRequired.
        var err = await Assert.ThrowsAsync<GizletException>(() => client.InstallAsync(
            new StoreGizlet { Repo = "github.com/gizlet/upgrade-me", Id = "io.gizlet.up", Targets = ["x86_64-pc-windows-msvc"] },
            ReleaseChannel.Stable, ct));
        Assert.Equal(GizletError.StoreLauncherUpgradeRequired, err.Error);
    }

    // --- 4. UAC Boundary (CardRelay + CardMode staging), InboxPlan v2, CardEditor, Handheld -----

    [Fact]
    public void CardRelayValidatesInstallAssetsAndStagesOnlyHostSrcEntries()
    {
        var sha = new string('b', 64);
        var validLine = $$"""
        {
          "id": 42,
          "op": "install",
          "app": "io.gizlet.split",
          "src": "C:\\Users\\idy\\code.gzl",
          "size": 1000,
          "sha256": "{{sha}}",
          "origin": {"repo":"github.com/gizlet/split","repository_id":1,"channel":"stable"},
          "favorite": true,
          "assets": [
            {"name":"hostpack","mount":"assets","size":500,"sha256":"{{sha}}","src":"C:\\Users\\idy\\host.gzla","extra_ignored":"drop-me"},
            {"name":"reused","mount":"assets/hd","size":600,"sha256":"{{sha}}","reuse":true},
            {"name":"frombox","mount":"","size":700,"sha256":"{{sha}}","inbox":"io.gizlet.split-assets-frombox.gzla"}
          ]
        }
        """;
        var parsed = CardRelay.Parse(validLine, windowsPaths: true);
        var assets = parsed.Body["assets"]!.AsArray();
        Assert.Equal(3, assets.Count);
        Assert.Null(assets[0]!["extra_ignored"]);

        // StageInstallBody must impersonate-copy main .gzl + hostpack .gzla ONLY, passing reuse and inbox untouched!
        var stagedCalls = new List<(string Slot, string Src, long Size)>();
        var body = (JsonObject)parsed.Body.DeepClone();
        CardRelay.StageInstallBody(body, (slot, src, size, _) =>
        {
            stagedCalls.Add((slot, src, size));
            return $@"C:\ProgramData\Gizlet\admin\{slot}";
        });
        Assert.Equal(2, stagedCalls.Count);
        Assert.Equal(("package.gzl", @"C:\Users\idy\code.gzl", 1000), stagedCalls[0]);
        Assert.Equal(("asset-0.gzla", @"C:\Users\idy\host.gzla", 500), stagedCalls[1]);
        Assert.Equal(@"C:\ProgramData\Gizlet\admin\package.gzl", Nodes.Text(body["src"]));
        Assert.Equal(@"C:\ProgramData\Gizlet\admin\asset-0.gzla", Nodes.Text(body["assets"]![0]!["src"]));
        Assert.True(Nodes.Bool(body["assets"]![1]!["reuse"]));
        Assert.Null(body["assets"]![1]!["src"]);
        Assert.Equal("io.gizlet.split-assets-frombox.gzla", Nodes.Text(body["assets"]![2]!["inbox"]));

        // Reject mutually exclusive src + inbox, missing all three, bad inbox extension, bad host path.
        foreach (var badAsset in new[]
        {
            $$"""{"name":"a","size":10,"sha256":"{{sha}}","src":"C:\\a.gzla","inbox":"a.gzla"}""",
            $$"""{"name":"a","size":10,"sha256":"{{sha}}"}""",
            $$"""{"name":"a","size":10,"sha256":"{{sha}}","inbox":"not-a-gzla.gzl"}""",
            $$"""{"name":"a","size":10,"sha256":"{{sha}}","src":"\\\\server\\share\\evil.gzla"}""",
            $$"""{"name":"a","mount":"../escape","size":10,"sha256":"{{sha}}","reuse":true}""",
        })
        {
            var bad = $$"""{"id":1,"op":"install","app":"io.gizlet.split","src":"C:\\code.gzl","size":100,"sha256":"{{sha}}","origin":null,"assets":[{{badAsset}}]}""";
            Assert.Throws<FormatException>(() => CardRelay.Parse(bad, windowsPaths: true));
        }
    }

    [Fact]
    public void InboxPlanEmitsSchema1Or2AndGatesOnDeviceInboxVersion()
    {
        var sha = new string('c', 64);
        var plainChange = new PlanChange
        {
            Op = PlanChange.Install,
            Id = "io.gizlet.svc",
            Kind = "service",
            File = "io.gizlet.svc-1.0.0-aarch64-unknown-linux-gnu-lite.gzl",
            Version = "1.0.0",
            Size = 500,
            Sha256 = sha,
        };
        var planV1 = new InboxPlan { Id = "20261216T000000Z-1111", Changes = [plainChange] };
        Assert.Equal(1, planV1.EffectiveSchema);
        Assert.Equal(1, Nodes.Number(planV1.ToJson()["schema"]));

        var splitAsset = new InboxAsset("data", "assets", 2000, sha, File: "io.gizlet.svc-assets-data.gzla", Reuse: false);
        var reusedAsset = new InboxAsset("audio", "audio", 3000, sha, File: null, Reuse: true);
        var splitChange = plainChange with { Assets = [splitAsset, reusedAsset] };
        var planV2 = new InboxPlan { Id = "20261216T000000Z-2222", Changes = [splitChange] };
        Assert.Equal(2, planV2.EffectiveSchema);
        var jsonV2 = planV2.ToJson();
        Assert.Equal(2, Nodes.Number(jsonV2["schema"]));
        var reparsed = InboxPlan.Parse(jsonV2);
        Assert.NotNull(reparsed);
        Assert.Equal(0, reparsed!.Unreadable);
        Assert.True(splitChange.SameAs(Assert.Single(reparsed.Changes)));

        // Schema 1 plan declaring assets is rejected as unreadable.
        var invalidV1 = (JsonObject)jsonV2.DeepClone();
        invalidV1["schema"] = 1;
        Assert.Equal(1, InboxPlan.Parse(invalidV1)!.Unreadable);

        // CardEditor gates split inbox staging on Device.Inbox >= 2.
        var oldCard = new CardInfo { FreeBytes = 100_000_000, Device = new DeviceInfo { Inbox = 1 } };
        var oldEditor = new CardEditor(oldCard);
        var src = new InstallSource(splitChange, temp.Combine("svc.gzl"), 4000, "Svc")
        {
            Assets =
            [
                new InstallAsset("data", "assets", 2000, sha, Source: temp.Combine("data.gzla"), UnpackedBytes: 2500),
                new InstallAsset("audio", "audio", 3000, sha, Source: null, Reuse: true),
            ],
        };
        oldEditor.Install(src);
        Assert.True(oldEditor.NeedsInboxUpgrade);
        Assert.Equal(GizletError.CardInboxUpgradeRequired, Assert.Throws<GizletException>(() => oldEditor.Stage(oldEditor.Plan("test", DateTimeOffset.UtcNow))).Error);

        // On OS with inbox >= 2, Stage emits plan schema 2 and includes non-reused .gzla in files[] (omitting reuse-only).
        var newCard = new CardInfo { FreeBytes = 100_000_000, Device = new DeviceInfo { Inbox = 2 } };
        var newEditor = new CardEditor(newCard);
        newEditor.Install(src);
        Assert.False(newEditor.NeedsInboxUpgrade);
        var stage = newEditor.Stage(newEditor.Plan("test", DateTimeOffset.UtcNow));
        Assert.Equal(2, stage.Plan!.EffectiveSchema);
        Assert.Equal(2, stage.Files.Count);
        Assert.Contains(stage.Files, f => f.Name == plainChange.File);
        Assert.Contains(stage.Files, f => f.Name == splitAsset.File && f.Source == temp.Combine("data.gzla"));
        Assert.DoesNotContain(stage.Files, f => f.Name.Contains("audio", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CardWriteRecoversFromReuseInvalidAndPersistsAssetsInOrigins()
    {
        var card = new MemoryCard { VerifyHostFiles = false };
        var sha = new string('d', 64);
        var assetDecl = new ManifestAsset("data", "assets", 4096, sha);
        card.AddPackage("app", "io.gizlet.game", "Game", "1.0.0", repo: "github.com/gizlet/game", repositoryId: 5, bytes: 10_000, assets: [assetDecl]);
        card.ReuseFails.Add("io.gizlet.game");

        var toServer = new Pipe();
        var toClient = new Pipe();
        var ct = TestContext.Current.CancellationToken;
        var serveTask = card.ServeAsync(new StreamReader(toServer.Reader.AsStream()), new StreamWriter(toClient.Writer.AsStream()) { AutoFlush = true }, ct);
        using var client = new CardClient(new StreamReader(toClient.Reader.AsStream()), new StreamWriter(toServer.Writer.AsStream()) { AutoFlush = true });

        await client.OpenAsync(ct);
        var info = await client.InfoAsync(ct);
        Assert.True(info.CanReuseAsset("io.gizlet.game", assetDecl));

        var editor = new CardEditor(info);
        var change = new PlanChange
        {
            Op = PlanChange.Install,
            Id = "io.gizlet.game",
            Kind = "app",
            File = PlanChange.PackageFile("io.gizlet.game", "1.1.0", HandheldTarget.Gnu, "lite"),
            Version = "1.1.0",
            Size = 512,
            Sha256 = sha,
            Repo = "github.com/gizlet/game",
            RepositoryId = 5,
            Channel = "stable",
            Assets = [new InboxAsset("data", "assets", 4096, sha, File: null, Reuse: true)],
        };
        var hostCode = temp.Combine("io.gizlet.game-1.1.0-aarch64-unknown-linux-gnu-lite.gzl");
        var hostAsset = temp.Combine("io.gizlet.game-assets-data.gzla");
        var source = new InstallSource(change, hostCode, 1024, "Game")
        {
            Assets = [new InstallAsset("data", "assets", 4096, sha, Source: null, Reuse: true)],
        };
        editor.Install(source);

        var recoveredCount = 0;
        var made = await CardWrite.RunAsync(client, editor, "test", starting: null, progress: null, state: null,
            recoverReuse: (failedInstall, err, _) =>
            {
                Assert.Equal(CardToolException.ReuseInvalid, err.Code);
                recoveredCount++;
                return Task.FromResult<InstallSource?>(failedInstall with
                {
                    Assets = [new InstallAsset("data", "assets", 4096, sha, Source: hostAsset, Reuse: false)],
                });
            },
            cancellationToken: ct);

        Assert.Equal(1, recoveredCount);
        Assert.Equal("1.1.0", Assert.Single(made).Version);
        var after = await client.InfoAsync(ct);
        Assert.Single(after.OriginFor("io.gizlet.game")!.Assets!);

        await toServer.Writer.CompleteAsync();
        await serveTask;
    }

    [Fact]
    public void HandheldPackageSchema4AllowsRunnerEntryInsideAssetAndHandheldCachePrunesAssets()
    {
        var dir = temp.Combine("hh-split");
        var romPack = new TestAssetPack { Id = "io.gizlet.nes", Name = "roms", Mount = "roms" };
        romPack.Files["mario.nes"] = "NES\x1a-rom-bytes"u8.ToArray();
        var (romPath, romDecl) = romPack.WriteTo(dir);

        var code = new TestPackage
        {
            Schema = 4,
            Id = "io.gizlet.nes",
            Version = "1.0.0",
            Kind = "app",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Runner = "retroarch-nes",
            Entry = "roms/mario.nes",
            Assets = [romDecl],
        };
        // Remove roms/mario.nes from code .gzl by setting Entry in manifest while keeping Files clean:
        var codeBytes = BuildSplitCodeWithoutEntry(code);
        var codePath = Path.Combine(dir, "io.gizlet.nes-1.0.0-aarch64-unknown-linux-gnu-lite.gzl");
        File.WriteAllBytes(codePath, codeBytes);

        // Reading code alone succeeds for schema 4 runner apps (entry may live in .gzla).
        var solo = HandheldPackage.Read(codePath, HandheldTarget.R36);
        Assert.True(solo.IsSplit);

        // ReadWithAssets finds sibling .gzla and validates entry inside mounted roms/.
        var full = HandheldPackage.ReadWithAssets(codePath, assets: null, HandheldTarget.R36, resolveSiblingAssets: true);
        Assert.True(full.UnpackedBytes > solo.UnpackedBytes);

        // Content-addressed HandheldCache stores .gzla under .assets/<sha256>.gzla and prunes unreferenced ones.
        var cache = new HandheldCache(new DataLayout(temp.Combine("hh-cache")));
        var stagedAsset = temp.Combine("dl-rom.gzla");
        File.Copy(romPath, stagedAsset);
        var cachedAssetPath = cache.AddAsset(stagedAsset, romDecl.Sha256, romDecl.Size);
        Assert.Equal(cachedAssetPath, cache.FindAsset(romDecl.Sha256, romDecl.Size));

        var stagedCode = temp.Combine("dl-code.gzl");
        File.Copy(codePath, stagedCode);
        var added = cache.Add(stagedCode, new CachedPackage
        {
            Id = full.Id,
            Version = full.Version,
            Kind = full.Kind,
            Size = full.Size,
            Sha256 = full.Sha256,
            Repo = "github.com/gizlet/nes",
            Channel = "stable",
            File = full.File,
            Target = full.Target,
            Tier = full.Tier,
            UnpackedBytes = full.UnpackedBytes,
            Name = full.Name,
            Assets = [new CachedAsset { Name = romDecl.Name, Mount = romDecl.Mount, File = PackageManifest.AssetFileName(full.Id, romDecl.Name), Size = romDecl.Size, Sha256 = romDecl.Sha256, UnpackedBytes = full.AssetUnpackedBytes[romDecl.Name] }],
            Downloaded = DateTimeOffset.UtcNow,
        });
        Assert.Single(added.Assets!);
        Assert.Equal(cachedAssetPath, cache.Find(full.Id)!.Assets![0].Path);

        // Pruning drops unreferenced .gzla blobs unless marked InUse.
        cache.Prune([]);
        Assert.Null(cache.FindAsset(romDecl.Sha256, romDecl.Size));
    }

    static byte[] BuildSplitCodeWithoutEntry(TestPackage pkg)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["manifest.json"] = Encoding.UTF8.GetBytes(pkg.Manifest()),
            ["icon.png"] = [0x89, (byte)'P', (byte)'N', (byte)'G'],
        };
        var checksums = new StringBuilder();
        foreach (var (path, data) in files)
            checksums.Append(Sha(data)).Append("  ").Append(path).Append('\n');
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, data) in files)
            {
                using var s = zip.CreateEntry(path).Open();
                s.Write(data);
            }
            using var cs = zip.CreateEntry("CHECKSUMS").Open();
            cs.Write(Encoding.UTF8.GetBytes(checksums.ToString()));
        }
        return output.ToArray();
    }

    // --- 5. Publish Core (PatchedZip, PublishClient, ProjectScanner, BuildUploader) -------------

    [Fact]
    public void PatchedZipReadsAssetMetaAndStampsSchema4ResolvedAssetsWithNoOpFastPath()
    {
        var dir = temp.Combine("patch");
        var pack = new TestAssetPack { Id = "io.gizlet.patch", Name = "art", OmitMount = true };
        pack.Files["sprite.png"] = "png"u8.ToArray();
        var (assetPath, assetDecl) = pack.WriteTo(dir);

        var meta = PatchedZip.ReadAssetMeta(assetPath);
        Assert.Equal("io.gizlet.patch", meta.Id);
        Assert.Equal("art", meta.Name);
        Assert.Equal("", meta.Mount);

        // Patching a Schema 2 .gzl with resolvedAssets stamps schema=4, kind="app", version, assets, and CHECKSUMS.
        var code = new TestPackage { Schema = 2, Id = "io.gizlet.patch", Version = "0.0.0" };
        var codePath = code.WriteTo(dir);
        var patched = PatchedZip.Open(codePath, "1.2.3-dev.4", [assetDecl]);
        Assert.True(patched.Patched);

        var patchedBytes = patched.ReadRange(0, (int)patched.Size);
        Assert.Equal(patched.Sha256, Sha(patchedBytes));
        var patchedFile = temp.Combine("patched.gzl");
        File.WriteAllBytes(patchedFile, patchedBytes);

        // Verify the patched archive unpacks cleanly with PackageReader!
        var unpacked = PackageReader.Unpack(patchedFile, temp.Combine("unpacked"), X64,
            [new AssetInput(assetDecl.Name, assetDecl.Mount, assetDecl.Size, assetDecl.Sha256, FilePath: assetPath)]);
        Assert.Equal(4, unpacked.Manifest.Schema);
        Assert.Equal("1.2.3-dev.4", unpacked.Manifest.Version);
        Assert.Equal([assetDecl], unpacked.Manifest.Assets);

        // Re-opening the already-matching patched file hits the zero-copy no-op fast path!
        var noop = PatchedZip.Open(patchedFile, "1.2.3-dev.4", [assetDecl]);
        Assert.False(noop.Patched);
        Assert.Equal(patched.Sha256, noop.Sha256);
    }

    [Fact]
    public async Task ProjectScannerAndBuildUploaderAutoReusePatchSubsetAndRetryMissingAssetBlobs()
    {
        var projectDir = temp.Combine("proj");
        var distDir = Path.Combine(projectDir, "dist");
        Directory.CreateDirectory(distDir);

        var sharedAsset = new TestAssetPack { Id = "io.gizlet.pub", Name = "shared", Mount = "assets" };
        sharedAsset.Files["a.bin"] = "shared-v2"u8.ToArray();
        var (sharedPath, sharedDecl) = sharedAsset.WriteTo(distDir);

        var freshAsset = new TestAssetPack { Id = "io.gizlet.pub", Name = "extra", Mount = "extra" };
        freshAsset.Files["b.bin"] = "fresh-extra"u8.ToArray();
        var (_, freshDecl) = freshAsset.WriteTo(distDir);

        var winPkg = new TestPackage { Schema = 2, Id = "io.gizlet.pub", Version = "0.0.0", Target = "x86_64-pc-windows-msvc", Tier = "full" };
        winPkg.WriteTo(distDir);
        var hhPkg = new TestPackage { Schema = 2, Id = "io.gizlet.pub", Version = "0.0.0", Target = HandheldTarget.Gnu, Tier = "lite", Entry = "bin/main" };
        hhPkg.Files["bin/main"] = [0x7F, (byte)'E', (byte)'L', (byte)'F'];
        hhPkg.WriteTo(distDir);

        var toml = new TomlInspection
        {
            Id = "io.gizlet.pub",
            Name = "Pub",
            Version = "1.0.0",
            Assets =
            [
                new TomlAsset { Name = "shared", Mount = "assets", File = "io.gizlet.pub-assets-shared.gzla" },
                new TomlAsset { Name = "extra", Mount = "extra", File = "io.gizlet.pub-assets-extra.gzla" },
            ],
            Packages =
            [
                new TomlPackage { Target = "x86_64-pc-windows-msvc", Tier = "full", Platform = HostedPlatforms.Windows, Assets = ["shared", "extra"] },
                new TomlPackage { Target = HandheldTarget.Gnu, Tier = "lite", Platform = HostedPlatforms.GizletOs, Assets = ["shared"] },
            ],
        };

        var prevSharedSha = new string('e', 64);
        var reusable = new List<ReusableAssetItem>
        {
            new() { Name = "shared", Mount = "assets", File = "io.gizlet.pub-assets-shared.gzla", Size = 999, Sha256 = prevSharedSha },
            // Mount mismatch for "extra" -> must NOT auto-reuse!
            new() { Name = "extra", Mount = "wrong-mount", File = "io.gizlet.pub-assets-extra.gzla", Size = 888, Sha256 = new string('f', 64) },
        };

        var ct = TestContext.Current.CancellationToken;
        var scanner = new ProjectScanner();
        var scan = await scanner.ScanAsync(projectDir, "id = \"io.gizlet.pub\"\nversion = \"1.0.0\"\n", toml,
            progress: null, reusableArt: null, reusableAssets: reusable, assetReuseChoices: null, cancellationToken: ct);

        Assert.True(scan.Complete);
        Assert.Equal(2, scan.Assets.Count);
        var scannedShared = scan.Assets.Single(a => a.Name == "shared");
        var scannedExtra = scan.Assets.Single(a => a.Name == "extra");
        Assert.True(scannedShared.Reused);
        Assert.True(scannedShared.HasLocal);
        Assert.Equal(0, scannedShared.UploadSize);
        Assert.False(scannedExtra.Reused);
        Assert.False(scannedExtra.CanReuse);
        Assert.Equal(freshDecl.Size, scannedExtra.UploadSize);

        // Toggling reuse off changes Fingerprint, Bytes, and Stage 1 OpenBuildRequest.
        var toggled = scan.WithAssetReuse("shared", false);
        Assert.NotEqual(scan.Fingerprint, toggled.Fingerprint);
        Assert.Equal(scan.Bytes + sharedDecl.Size, toggled.Bytes);
        Assert.Equal(sharedDecl.Sha256, toggled.Request().Assets!.Single(a => a.Name == "shared").Sha256);

        // Run BuildUploader with default scan (shared=reused, extra=fresh local) and verify:
        // 1. OpenBuild receives assets: [reused shared, file extra].
        // 2. RegisterPackages receives patched packages where Windows has [shared, extra] and Handheld has ONLY [shared]!
        // 3. Stage 3 uploads extra .gzla + both patched .gzl, and 409 incomplete retries extra .gzla cleanly!
        var uploadedBlobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var submitAttempts = 0;
        var seenOpenAssets = new List<JsonObject>();
        var registeredPackages = new Dictionary<string, string>(StringComparer.Ordinal);
        var handler = new StubHandler(async (req, token) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path.EndsWith("/builds", StringComparison.Ordinal))
            {
                var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(token))!.AsObject();
                foreach (var a in body["assets"]!.AsArray().OfType<JsonObject>()) seenOpenAssets.Add((JsonObject)a.DeepClone());
                return JsonResponse($$"""
                {
                  "build": 3,
                  "version": "1.0.0-dev.3",
                  "tag": "v1.0.0-dev.3",
                  "status": "reserved",
                  "part_size": 16777216,
                  "upload_token": "tok-3",
                  "resolved_assets": [
                    {"name":"shared","mount":"assets","file":"io.gizlet.pub-assets-shared.gzla","size":999,"sha256":"{{prevSharedSha}}","reused":true},
                    {"name":"extra","mount":"extra","file":"io.gizlet.pub-assets-extra.gzla","size":{{freshDecl.Size}},"sha256":"{{freshDecl.Sha256}}","reused":false}
                  ],
                  "missing_art": [],
                  "missing_assets": [{"sha256":"{{freshDecl.Sha256}}","size":{{freshDecl.Size}},"parts":1}]
                }
                """, HttpStatusCode.Created);
            }
            if (req.Method == HttpMethod.Put && path.EndsWith("/builds/3/packages", StringComparison.Ordinal))
            {
                var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(token))!.AsObject();
                var missing = new JsonArray { new JsonObject { ["sha256"] = freshDecl.Sha256, ["size"] = freshDecl.Size, ["parts"] = 1 } };
                foreach (var p in body["packages"]!.AsArray().OfType<JsonObject>())
                {
                    var sha = p["sha256"]!.GetValue<string>();
                    registeredPackages[p["target"]!.GetValue<string>()] = sha;
                    missing.Add(new JsonObject { ["sha256"] = sha, ["size"] = p["size"]!.GetValue<long>(), ["parts"] = 1 });
                }
                return JsonResponse(new JsonObject { ["build"] = 3, ["status"] = "uploading", ["part_size"] = 16777216, ["missing"] = missing }.ToJsonString());
            }
            if (req.Method == HttpMethod.Put && path.Contains("/builds/3/blobs/", StringComparison.Ordinal))
            {
                var segs = path.Split('/');
                var sha = segs[^2];
                uploadedBlobs[sha] = await req.Content!.ReadAsByteArrayAsync(token);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            if (req.Method == HttpMethod.Post && path.EndsWith("/builds/3/submit", StringComparison.Ordinal))
            {
                submitAttempts++;
                if (submitAttempts == 1)
                {
                    return JsonResponse($$$"""{"error":{"code":"incomplete","message":"missing blob","missing":["{{{freshDecl.Sha256}}}"]}}""", HttpStatusCode.Conflict);
                }
                return JsonResponse("""{"build":3,"tag":"v1.0.0-dev.3","version":"1.0.0-dev.3","status":"checking"}""", HttpStatusCode.Accepted);
            }
            if (req.Method == HttpMethod.Get && path.EndsWith("/manage", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "kind": "hosted",
                  "can_manage": true,
                  "repo": "gizlet.io/idy/pub",
                  "owner": "idy",
                  "slug": "pub",
                  "id": "io.gizlet.pub",
                  "name": "Pub",
                  "version": "1.0.0",
                  "next_build": 4,
                  "latest_reusable_assets": [],
                  "builds": [{"build":3,"tag":"v1.0.0-dev.3","version":"1.0.0-dev.3","channel":"dev","status":"ready","role":"latest","has_assets":true}]
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new PublishClient(new HttpClient(handler), GizletSite.OfficialDefault, "acct-token");
        var uploader = new BuildUploader(client, RepoKey.Hosted("idy", "pub"))
        {
            Delay = (_, _) => Task.CompletedTask,
            PollEvery = TimeSpan.Zero,
        };
        var result = await uploader.RunAsync(scan, cancellationToken: ct);
        Assert.Equal("ready", result.Build.Status);
        Assert.True(result.Build.HasAssets);
        Assert.Equal(2, submitAttempts);
        Assert.Contains(seenOpenAssets, a => a["name"]!.GetValue<string>() == "shared" && a["reuse"]!.GetValue<bool>());
        Assert.Contains(seenOpenAssets, a => a["name"]!.GetValue<string>() == "extra" && a["sha256"]!.GetValue<string>() == freshDecl.Sha256);
        Assert.True(uploadedBlobs.ContainsKey(freshDecl.Sha256));
        Assert.False(uploadedBlobs.ContainsKey(sharedDecl.Sha256));

        // Verify per-package resolved_assets subset was stamped into each uploaded .gzl!
        var winManifest = ReadManifestFromBytes(uploadedBlobs[registeredPackages["x86_64-pc-windows-msvc"]]);
        Assert.Equal(4, winManifest.Schema);
        Assert.Equal(["shared", "extra"], winManifest.Assets.Select(a => a.Name));
        Assert.Equal(prevSharedSha, winManifest.Assets[0].Sha256);

        var hhManifest = ReadManifestFromBytes(uploadedBlobs[registeredPackages[HandheldTarget.Gnu]]);
        Assert.Equal(4, hhManifest.Schema);
        Assert.Equal(["shared"], hhManifest.Assets.Select(a => a.Name));
    }

    [Fact]
    public void WindowsReusePreservesPackagedEmptyDirectoriesAndRejectsMissingOrExtraDirs()
    {
        var layout = new DataLayout(temp.Combine("data-empty-dirs"));
        var library = new AppLibrary(layout, X64);
        var packDir = temp.Combine("packs-empty-dirs");

        var assetPack = new TestAssetPack { Id = "io.gizlet.dirs", Name = "data", Mount = "assets" };
        assetPack.Directories.Add("empty/nested/");
        assetPack.Files["pack.bin"] = [1, 2, 3];
        var (assetPath, assetDecl) = assetPack.WriteTo(packDir);

        var v1 = new TestPackage
        {
            Schema = 4,
            Id = "io.gizlet.dirs",
            Version = "1.0.0",
            Assets = [assetDecl],
        };
        var v1Path = v1.WriteTo(packDir);
        var installed1 = library.Install(v1Path, origin: null, isRunning: _ => false);
        Assert.True(Directory.Exists(Path.Combine(installed1.Directory, "assets", "empty", "nested")));
        Assert.True(library.CanReuseAsset("io.gizlet.dirs", assetDecl));

        // Reuse into v2 must recreate the explicit empty directory.
        var v2 = new TestPackage
        {
            Schema = 4,
            Id = "io.gizlet.dirs",
            Version = "2.0.0",
            Assets = [assetDecl],
        };
        var v2Path = v2.WriteTo(temp.Combine("v2-empty-dirs"));
        var installed2 = library.Install(v2Path, origin: null,
            assets: [new AssetInput(assetDecl.Name, assetDecl.Mount, assetDecl.Size, assetDecl.Sha256, FilePath: null, Reuse: true)],
            isRunning: _ => false);
        Assert.True(Directory.Exists(Path.Combine(installed2.Directory, "assets", "empty", "nested")));

        // Creating an unexpected extra empty directory under mount invalidates reuse.
        var rogueDir = Path.Combine(installed2.Directory, "assets", "rogue");
        Directory.CreateDirectory(rogueDir);
        Assert.False(library.CanReuseAsset("io.gizlet.dirs", assetDecl));
        Directory.Delete(rogueDir);
        Assert.True(library.CanReuseAsset("io.gizlet.dirs", assetDecl));

        // Removing the packaged empty directory invalidates reuse (triggers fallback).
        Directory.Delete(Path.Combine(installed2.Directory, "assets", "empty", "nested"));
        Assert.False(library.CanReuseAsset("io.gizlet.dirs", assetDecl));
        var err = Assert.Throws<GizletException>(() => library.Install(v2Path, origin: null,
            assets: [new AssetInput(assetDecl.Name, assetDecl.Mount, assetDecl.Size, assetDecl.Sha256, FilePath: null, Reuse: true)],
            isRunning: _ => false));
        Assert.Equal(GizletError.AssetReuseInvalid, err.Error);
    }

    [Fact]
    public void CardEditorSpaceDoesNotCreditReusedAssetsAsFreed()
    {
        const long mb = 1L << 20;
        var sha = new string('a', 64);
        var asset = new ManifestAsset("data", "assets", 200 * mb, sha);
        var card = new CardInfo
        {
            FreeBytes = 100 * mb,
            Packages =
            [
                new CardPackage
                {
                    Id = "io.gizlet.big",
                    Name = "Big",
                    Version = "1.0.0",
                    Kind = "app",
                    Bytes = 510 * mb,
                    Assets = [asset],
                },
            ],
            Device = new DeviceInfo { Inbox = 2 },
        };

        var editor = new CardEditor(card);
        var bigChange = new PlanChange
        {
            Op = PlanChange.Install,
            Id = "io.gizlet.big",
            Kind = "app",
            File = PlanChange.PackageFile("io.gizlet.big", "1.1.0", HandheldTarget.Gnu, "lite"),
            Version = "1.1.0",
            Size = 5 * mb,
            Sha256 = sha,
            Assets = [new InboxAsset("data", "assets", 200 * mb, sha, File: "io.gizlet.big-assets-data.gzla", Reuse: false)],
        };
        var bigSource = new InstallSource(bigChange, temp.Combine("big.gzl"), 510 * mb, "Big")
        {
            Assets = [new InstallAsset("data", "assets", 200 * mb, sha, Source: temp.Combine("data.gzla"), UnpackedBytes: 500 * mb)],
        }.WithCardReuse(card);
        Assert.Equal(500 * mb, bigSource.ReusedBytes);
        Assert.Equal(10 * mb, bigSource.NewUnpackedBytes);

        // Updating Big alone fits easily on 100 MB free because peak temp is only 10 MB.
        editor.Install(bigSource);
        Assert.True(editor.Space().Fits);

        // Adding a 90 MB second app must NOT fit: reused 500 MB stayed allocated, so only 100 MB remained (100 - 90 < 16 MB Margin).
        var secondChange = new PlanChange
        {
            Op = PlanChange.Install,
            Id = "io.gizlet.second",
            Kind = "app",
            File = PlanChange.PackageFile("io.gizlet.second", "1.0.0", HandheldTarget.Gnu, "lite"),
            Version = "1.0.0",
            Size = 40 * mb,
            Sha256 = sha,
        };
        editor.Install(new InstallSource(secondChange, temp.Combine("second.gzl"), 90 * mb, "Second"));
        var check = editor.Space();
        Assert.False(check.Fits);
        Assert.Equal(6 * mb, check.Missing);

        // Direct Store update with unknown reused unpacked size (UnpackedBytes = 0) conservatively credits 0 freed.
        var directEditor = new CardEditor(card);
        var directSource = new InstallSource(
            bigChange with { Assets = [new InboxAsset("data", "assets", 200 * mb, sha, File: null, Reuse: true)] },
            temp.Combine("big.gzl"), 10 * mb, "Big")
        {
            Assets = [new InstallAsset("data", "assets", 200 * mb, sha, Source: null, Reuse: true, UnpackedBytes: 0)],
        };
        directEditor.Install(directSource);
        directEditor.Install(new InstallSource(secondChange, temp.Combine("second.gzl"), 80 * mb, "Second"));
        var directCheck = directEditor.Space();
        Assert.False(directCheck.Fits);
        Assert.Equal(6 * mb, directCheck.Missing);
    }

    [Fact]
    public async Task HandheldClientResolvesAndUploadsSplitCompanionsUnderCanonicalNames()
    {
        var ct = TestContext.Current.CancellationToken;
        var layout = new DataLayout(temp.Combine("lan-cache-data"));
        var cache = new HandheldCache(layout);
        var packDir = temp.Combine("lan-packs");

        var assetPack = new TestAssetPack { Id = "io.gizlet.wifi", Name = "data", Mount = "assets" };
        assetPack.Files["level.bin"] = [10, 20, 30, 40];
        var (assetPath, assetDecl) = assetPack.WriteTo(packDir);
        var gzl = new TestPackage
        {
            Schema = 4,
            Id = "io.gizlet.wifi",
            Version = "1.0.0",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = "bin/game",
            Assets = [assetDecl],
        };
        gzl.Files["bin/game"] = [0x7F, (byte)'E', (byte)'L', (byte)'F'];
        var gzlPath = gzl.WriteTo(packDir);

        // Local sibling resolution returns canonical <id>-assets-<name>.gzla name.
        var siblings = HandheldClient.ResolveSiblingCompanions(gzlPath);
        var sibling = Assert.Single(siblings);
        Assert.Equal("io.gizlet.wifi-assets-data.gzla", sibling.RemoteName);
        Assert.Equal(assetPath, sibling.LocalPath);

        // Cached handheld package stores .gzla by content hash; CompanionsFor maps it back to canonical remote name.
        var assetCopy = temp.Combine("dl-data.gzla");
        File.Copy(assetPath, assetCopy);
        cache.AddAsset(assetCopy, assetDecl.Sha256, assetDecl.Size);
        var gzlCopy = temp.Combine("dl-code.gzl");
        File.Copy(gzlPath, gzlCopy);
        var gzlBytes = File.ReadAllBytes(gzlCopy);
        var gzlSha = Convert.ToHexStringLower(SHA256.HashData(gzlBytes));
        var cached = cache.Add(gzlCopy, new CachedPackage
        {
            Id = "io.gizlet.wifi",
            Version = "1.0.0",
            Kind = "app",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            File = PlanChange.PackageFile("io.gizlet.wifi", "1.0.0", HandheldTarget.Gnu, "lite"),
            Size = gzlBytes.Length,
            Sha256 = gzlSha,
            UnpackedBytes = gzlBytes.Length + assetDecl.Size,
            Repo = "github.com/gizlet/wifi",
            Channel = "stable",
            Assets =
            [
                new CachedAsset
                {
                    Name = assetDecl.Name,
                    Mount = assetDecl.Mount,
                    File = "io.gizlet.wifi-assets-data.gzla",
                    Size = assetDecl.Size,
                    Sha256 = assetDecl.Sha256,
                    UnpackedBytes = assetDecl.Size,
                },
            ],
        });
        var cachedCompanions = HandheldClient.CompanionsFor(cached);
        var cachedCompanion = Assert.Single(cachedCompanions);
        Assert.EndsWith($"{assetDecl.Sha256}.gzla", cachedCompanion.LocalPath, StringComparison.Ordinal);
        Assert.Equal("io.gizlet.wifi-assets-data.gzla", cachedCompanion.RemoteName);

        // Upload over FakeHandheld verifies companion lands in same remoteDir under canonical filename and is deleted afterwards.
        var uploadedPaths = new List<string>();
        var deletedPaths = new List<string>();
        var uploadSeq = 0;
        var uploadSizes = new Dictionary<string, long>(StringComparer.Ordinal);
        using var handheld = new FakeHandheld(asked =>
        {
            switch (asked.Method.Method, asked.Path)
            {
                case ("POST", "/api/uploads"):
                    var id = $"u{++uploadSeq}";
                    var remote = (string)asked.Json!["path"]!;
                    uploadedPaths.Add(remote);
                    uploadSizes[id] = (long)asked.Json["size"]!;
                    return FakeHandheld.Json($$"""{"id":"{{id}}","path":"{{remote}}","offset":0}""");
                case ("PUT", var p) when p.StartsWith("/api/uploads/", StringComparison.Ordinal):
                    var uid = p["/api/uploads/".Length..];
                    return FakeHandheld.Json($$"""{"offset":{{uploadSizes[uid]}},"done":true}""");
                case ("POST", "/api/install"):
                    return FakeHandheld.Json("""{"id":"io.gizlet.wifi","name":"Wifi","version":"1.0.0","kind":"app","updated":false,"origin_recorded":true}""");
                case ("POST", "/api/delete"):
                    if (asked.Json?["paths"] is JsonArray arr)
                        deletedPaths.AddRange(arr.Select(n => n!.GetValue<string>()));
                    return FakeHandheld.Json("""{"deleted":1}""");
                default:
                    return FakeHandheld.Json("""{"code":"not_found","message":"nope"}""", HttpStatusCode.NotFound);
            }
        });
        using var client = handheld.Client();
        client.Token = "tok";
        var origin = new HandheldOrigin("github.com/gizlet/wifi", 1, "1.0.0", "v1.0.0", gzlSha, ReleaseChannel.Stable, Assets: [assetDecl]);
        var installed = await client.InstallStoreFileAsync(cached.Path, "/data/device/remote-uploads", "/data/device", "io.gizlet.wifi", origin, cachedCompanions, cancellationToken: ct);
        Assert.Equal("io.gizlet.wifi", installed.Id);
        Assert.Equal(2, uploadedPaths.Count);
        Assert.EndsWith("/io.gizlet.wifi-assets-data.gzla", uploadedPaths[0], StringComparison.Ordinal);
        Assert.Equal(Path.GetDirectoryName(uploadedPaths[0]), Path.GetDirectoryName(uploadedPaths[1]));
        Assert.Single(deletedPaths, p => p == uploadedPaths[0]);

        // Also test local InstallFileAsync with resolved sibling companions, and missing sibling detection.
        uploadedPaths.Clear();
        deletedPaths.Clear();
        var localInstalled = await client.InstallFileAsync(gzlPath, "/data/device/remote-uploads", siblings, cancellationToken: ct);
        Assert.Equal("io.gizlet.wifi", localInstalled.Id);
        Assert.Equal(2, uploadedPaths.Count);
        Assert.EndsWith("/io.gizlet.wifi-assets-data.gzla", uploadedPaths[0], StringComparison.Ordinal);
        Assert.Single(deletedPaths, p => p == uploadedPaths[0]);

        File.Delete(assetPath);
        Assert.Equal(GizletError.PackageMissingAsset, Assert.Throws<GizletException>(() => HandheldClient.ResolveSiblingCompanions(gzlPath)).Error);
    }

    [Fact]
    public void WindowsMetadataEncodingHandlesReservedAssetNames()
    {
        var layout = new DataLayout(temp.Combine("data-reserved-assets"));
        var library = new AppLibrary(layout, X64);
        var packDir = temp.Combine("packs-reserved-assets");

        var auxPack = new TestAssetPack { Id = "io.gizlet.res", Name = "aux", Mount = "assets/a" };
        auxPack.Files["a.bin"] = [1, 2, 3];
        var (_, auxDecl) = auxPack.WriteTo(packDir);

        var conPack = new TestAssetPack { Id = "io.gizlet.res", Name = "con.data", Mount = "assets/c" };
        conPack.Files["c.bin"] = [4, 5, 6];
        var (_, conDecl) = conPack.WriteTo(packDir);

        var v1 = new TestPackage
        {
            Schema = 4,
            Id = "io.gizlet.res",
            Version = "1.0.0",
            Assets = [auxDecl, conDecl],
        };
        var installed1 = library.Install(v1.WriteTo(packDir), origin: null, isRunning: _ => false);
        var metaDir = Path.Combine(installed1.Directory, ".gizlet", "assets");
        Assert.True(File.Exists(Path.Combine(metaDir, "~aux.CHECKSUMS")));
        Assert.True(File.Exists(Path.Combine(metaDir, "~aux.DIRS")));
        Assert.True(File.Exists(Path.Combine(metaDir, "~con.data.CHECKSUMS")));
        Assert.True(File.Exists(Path.Combine(metaDir, "~con.data.DIRS")));
        Assert.True(library.CanReuseAsset("io.gizlet.res", auxDecl));
        Assert.True(library.CanReuseAsset("io.gizlet.res", conDecl));

        // Reuse both reserved-named assets into v2.
        var v2 = new TestPackage
        {
            Schema = 4,
            Id = "io.gizlet.res",
            Version = "2.0.0",
            Assets = [auxDecl, conDecl],
        };
        var installed2 = library.Install(v2.WriteTo(temp.Combine("v2-reserved")), origin: null,
            assets:
            [
                new AssetInput(auxDecl.Name, auxDecl.Mount, auxDecl.Size, auxDecl.Sha256, Reuse: true),
                new AssetInput(conDecl.Name, conDecl.Mount, conDecl.Size, conDecl.Sha256, Reuse: true),
            ],
            isRunning: _ => false);
        Assert.Equal("2.0.0", installed2.Manifest.Version);
        Assert.True(File.Exists(Path.Combine(installed2.Directory, "assets", "a", "a.bin")));
        Assert.True(File.Exists(Path.Combine(installed2.Directory, "assets", "c", "c.bin")));
    }

    [Fact]
    public void HandheldCacheReplacesCorruptedEqualLengthAssetBlob()
    {
        var layout = new DataLayout(temp.Combine("cache-corrupt-data"));
        var cache = new HandheldCache(layout);
        var goodBytes = Encoding.UTF8.GetBytes("verified-gzla-content-1234567890");
        var goodSha = Sha(goodBytes);

        // Plant a corrupted equal-length file at the content-addressed path.
        Directory.CreateDirectory(cache.AssetsRoot);
        var cachedPath = cache.AssetPath(goodSha);
        var badBytes = Encoding.UTF8.GetBytes("corrupt!-gzla-content-1234567890");
        Assert.Equal(goodBytes.Length, badBytes.Length);
        File.WriteAllBytes(cachedPath, badBytes);

        // FindAsset must reject and remove the equal-length corrupted file.
        Assert.Null(cache.FindAsset(goodSha, goodBytes.Length));
        Assert.False(File.Exists(cachedPath));

        // Plant corrupted equal-length file again and call AddAsset with a freshly verified download.
        File.WriteAllBytes(cachedPath, badBytes);
        var fresh = temp.Combine("fresh.gzla");
        File.WriteAllBytes(fresh, goodBytes);
        var stored = cache.AddAsset(fresh, goodSha, goodBytes.Length);
        Assert.Equal(cachedPath, stored);
        Assert.Equal(goodBytes, File.ReadAllBytes(stored));
        Assert.Equal(cachedPath, cache.FindAsset(goodSha, goodBytes.Length));
    }

    [Fact]
    public void HandheldSiblingResolutionAcceptsLinuxReservedEntryNames()
    {
        var dir = temp.Combine("linux-aux-entry");
        // Non-split Linux package with entry "bin/aux" (Windows device name) must be accepted without error.
        var plain = new TestPackage
        {
            Schema = 2,
            Id = "io.gizlet.linuxplain",
            Version = "1.0.0",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = "bin/aux",
        };
        plain.Files["bin/aux"] = [0x7F, (byte)'E', (byte)'L', (byte)'F'];
        Assert.Empty(HandheldClient.ResolveSiblingCompanions(plain.WriteTo(dir)));

        // Split Schema 4 Linux package with entry "bin/aux" must still resolve its sibling .gzla.
        var pack = new TestAssetPack { Id = "io.gizlet.linuxsplit", Name = "data", Mount = "assets" };
        pack.Files["d.bin"] = [9, 8, 7];
        var (assetPath, assetDecl) = pack.WriteTo(dir);
        var split = new TestPackage
        {
            Schema = 4,
            Id = "io.gizlet.linuxsplit",
            Version = "1.0.0",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = "bin/aux",
            Assets = [assetDecl],
        };
        split.Files["bin/aux"] = [0x7F, (byte)'E', (byte)'L', (byte)'F'];
        var companion = Assert.Single(HandheldClient.ResolveSiblingCompanions(split.WriteTo(dir)));
        Assert.Equal("io.gizlet.linuxsplit-assets-data.gzla", companion.RemoteName);
        Assert.Equal(assetPath, companion.LocalPath);
    }

    static PackageManifest ReadManifestFromBytes(byte[] zipBytes)
    {
        using var ms = new MemoryStream(zipBytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        using var entry = zip.GetEntry("manifest.json")!.Open();
        using var copy = new MemoryStream();
        entry.CopyTo(copy);
        return PackageManifest.Parse(copy.ToArray());
    }

    static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
