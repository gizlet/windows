using System.Net;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Packages;
using Gizlet.Core.Publish;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

/// <summary>The publish console's own logic: gizlet.toml's hosted line, scanning, uploading, signing in and its settings.</summary>
public class PublishTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly RepoKey Key = RepoKey.Parse("gizlet.io/idy/rocket-snail");
    static Task NoWait(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    // --- gizlet.toml ---------------------------------------------------------------------------------

    [Fact]
    public void HostedGoesAfterTheLastTopLevelLineBeforeTheFirstTable()
    {
        const string toml = """
            id = "io.gizlet.rocket-snail"
            name = "Rocket Snail"
            version = "0.1.0"

            # Packages, one per platform.
            [[packages]]
            target = "aarch64-unknown-linux-gnu"

            """;
        Assert.Equal("""
            id = "io.gizlet.rocket-snail"
            name = "Rocket Snail"
            version = "0.1.0"
            hosted = "gizlet.io/idy/rocket-snail"

            # Packages, one per platform.
            [[packages]]
            target = "aarch64-unknown-linux-gnu"

            """, GizletToml.WithHosted(toml, Key));
    }

    [Fact]
    public void AnExistingTopLevelHostedLineIsReplacedAndItsCommentKept()
    {
        const string toml = "id = \"x.y\"\nhosted = \"gizlet.io/idy/old\" # mine\n[store]\nhosted = \"not top level\"\n";
        Assert.Equal("id = \"x.y\"\nhosted = \"gizlet.io/idy/rocket-snail\" # mine\n[store]\nhosted = \"not top level\"\n", GizletToml.WithHosted(toml, Key));
        var same = "id = \"x.y\"\nhosted = \"gizlet.io/idy/rocket-snail\"\n";
        Assert.Same(same, GizletToml.WithHosted(same, Key));
    }

    [Fact]
    public void BracketsInStringsAndMultiLineValuesAreNotTables()
    {
        const string toml = "id = \"x.y\"\ndescription = \"\"\"\n[not a table]\n\"\"\"\nliteral = '''\n[nor this]'''\nfiles = [\n  \"a\",\n  [\"b\"],\n]\nname = \"[x]\" # [y]\n\n[[packages]]\n";
        var result = GizletToml.WithHosted(toml, Key);
        Assert.Equal(toml.Replace("# [y]\n\n[[packages]]", "# [y]\nhosted = \"gizlet.io/idy/rocket-snail\"\n\n[[packages]]", StringComparison.Ordinal), result);
    }

    [Fact]
    public void WithoutATableHostedIsAppendedAndLineEndingsAreKept()
    {
        Assert.Equal("id = \"x.y\"\r\nhosted = \"gizlet.io/idy/rocket-snail\"\r\n", GizletToml.WithHosted("id = \"x.y\"\r\n", Key));
        Assert.Equal("id = \"x.y\"\nhosted = \"gizlet.io/idy/rocket-snail\"\n", GizletToml.WithHosted("id = \"x.y\"", Key));
        Assert.Equal("id = \"x.y\"\r\nhosted = \"gizlet.io/idy/rocket-snail\"\r\n[store]\r\n", GizletToml.WithHosted("id = \"x.y\"\r\n[store]\r\n", Key));
    }

    [Fact]
    public void WritingHostedKeepsTheBomAndSaysWhetherItChanged()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("gizlet.toml");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("id = \"x.y\"\n[[packages]]\n")]);
        Assert.True(GizletToml.WriteHosted(temp.Path, Key));
        Assert.False(GizletToml.WriteHosted(temp.Path, Key));
        var bytes = File.ReadAllBytes(path);
        Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]);
        Assert.Equal("id = \"x.y\"\nhosted = \"gizlet.io/idy/rocket-snail\"\n[[packages]]\n", Encoding.UTF8.GetString(bytes[3..]));
        Assert.Equal("id = \"x.y\"\nhosted = \"gizlet.io/idy/rocket-snail\"\n[[packages]]\n", GizletToml.Read(temp.Path).TrimStart('\uFEFF'));
        Assert.Single(Directory.GetFiles(temp.Path));
        Assert.Throws<FileNotFoundException>(() => GizletToml.Read(temp.Combine("nowhere")));
    }

    [Fact]
    public void ReadsAndWritesHostedInChineseDirectoryPaths()
    {
        using var temp = new TempDirectory();
        var folder = temp.Combine("质子项目", "裂隙猎人");
        Directory.CreateDirectory(folder);
        var missing = Assert.Throws<FileNotFoundException>(() => GizletToml.Read(folder));
        Assert.Contains("裂隙猎人", missing.Message, StringComparison.Ordinal);

        var path = Path.Combine(folder, GizletToml.FileName);
        File.WriteAllText(path, "id = \"io.gizlet.rift-hunter\"\nname = \"裂隙猎人\"\n", new UTF8Encoding(false));
        Assert.Contains("裂隙猎人", GizletToml.Read(folder), StringComparison.Ordinal);
        Assert.True(GizletToml.WriteHosted(folder, Key));
        Assert.Equal("id = \"io.gizlet.rift-hunter\"\nname = \"裂隙猎人\"\nhosted = \"gizlet.io/idy/rocket-snail\"\n", GizletToml.Read(folder));
    }

    // --- Scanning ------------------------------------------------------------------------------------

    static readonly TomlInspection Toml = new()
    {
        Id = "io.gizlet.rocket-snail",
        Name = "Rocket Snail",
        Files = ["store/icon.png", "store/about.en.md"],
        Packages =
        [
            new TomlPackage { Target = "aarch64-unknown-linux-gnu", Tier = "lite", Platform = "gizlet-os" },
            new TomlPackage { Target = "x86_64-pc-windows-msvc", Tier = "full", Platform = "windows" },
            new TomlPackage { Target = "wasm32-unknown-emscripten", Tier = "full", Platform = "web" },
        ],
    };

    static string Package(string folder, string target, string tier, DateTime written, string id = "io.gizlet.rocket-snail", string? name = null)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name ?? $"{target}-{tier}-{Guid.NewGuid():N}.gzl");
        File.WriteAllBytes(path, new TestPackage { Id = id, Target = target, Tier = tier }.Build());
        File.SetLastWriteTimeUtc(path, written);
        return path;
    }

    static TempDirectory Project()
    {
        var temp = new TempDirectory();
        Directory.CreateDirectory(temp.Combine("store"));
        File.WriteAllText(temp.Combine("gizlet.toml"), "id = \"io.gizlet.rocket-snail\"\n");
        File.WriteAllBytes(temp.Combine("store", "icon.png"), [1, 2, 3]);
        File.WriteAllText(temp.Combine("store", "about.en.md"), "# Rocket Snail");
        return temp;
    }

    [Fact]
    public async Task ScanningFindsTheNewestPackageForEachEntryInDist()
    {
        using var temp = Project();
        var t0 = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        Package(temp.Combine("dist"), "aarch64-unknown-linux-gnu", "lite", t0);
        var newest = Package(temp.Combine("dist", "os"), "aarch64-unknown-linux-gnu", "lite", t0.AddHours(1));
        var windows = Package(temp.Combine("dist"), "x86_64-pc-windows-msvc", "full", t0, name: "whatever-name.GZL");
        Package(temp.Combine("dist"), "x86_64-pc-windows-msvc", "full", t0.AddDays(1), id: "io.gizlet.other");
        Package(temp.Combine("dist"), "aarch64-apple-darwin", "full", t0);
        File.WriteAllText(temp.Combine("dist", "broken.gzl"), "not a zip");
        // A manifest with a schema that is not a number is skipped too, not the end of the scan.
        var odd = new TestPackage { Id = "io.gizlet.rocket-snail", Target = "wasm32-unknown-emscripten" };
        odd.Files["manifest.json"] = Encoding.UTF8.GetBytes("""{"schema":"bad","kind":"app","id":"io.gizlet.rocket-snail","name":"R","version":"1.0.0","target":"wasm32-unknown-emscripten","tier":"full","entry":"bin/test.exe"}""");
        File.WriteAllBytes(temp.Combine("dist", "odd.gzl"), odd.Build());
        // Packages in the project folder are not looked at while there is a dist folder.
        Package(temp.Path, "wasm32-unknown-emscripten", "full", t0);

        var progress = new List<double>();
        var scan = await new ProjectScanner().ScanAsync(temp.Path, "id = \"io.gizlet.rocket-snail\"\n", Toml, new Callback<double>(progress.Add), cancellationToken: Ct);

        Assert.Equal(temp.Combine("dist"), scan.PackageFolder);
        Assert.Equal(["store/icon.png", "store/about.en.md"], scan.Files.Select(f => f.Path));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData([1, 2, 3])), scan.Files[0].Sha256);
        Assert.Equal(3, scan.Files[0].Size);
        Assert.Equal([newest, windows], scan.Packages.Select(p => p.FullPath));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(newest))), scan.Packages[0].Sha256);
        Assert.Equal("web", scan.MissingPackages.Single().Platform);
        Assert.Empty(scan.MissingFiles);
        Assert.False(scan.Complete);
        // Another gizlet's package, one that is not a package and one whose manifest is wrong; the macOS one is simply not asked for.
        Assert.Equal(3, scan.Skipped.Count);
        Assert.Equal(1, progress[^1]);
        var (found, missing) = scan.Platform("web");
        Assert.Empty(found);
        Assert.Single(missing);
        Assert.Equal(scan.Bytes, scan.Files.Sum(f => f.Size) + scan.Packages.Sum(p => p.Size));
    }

    [Fact]
    public async Task WithoutDistThePackagesAreInTheProjectFolder()
    {
        using var temp = Project();
        var t0 = DateTime.UtcNow.AddMinutes(-5);
        Package(temp.Path, "aarch64-unknown-linux-gnu", "lite", t0);
        Package(temp.Path, "x86_64-pc-windows-msvc", "full", t0);
        Package(temp.Path, "wasm32-unknown-emscripten", "full", t0);
        // Not below it.
        Package(temp.Combine("target"), "wasm32-unknown-emscripten", "full", t0.AddMinutes(1));
        File.Delete(temp.Combine("store", "about.en.md"));

        var scan = await new ProjectScanner().ScanAsync(temp.Path, "x", Toml with { Files = [.. Toml.Files, "../outside.png", "/etc/passwd"] }, cancellationToken: Ct);
        Assert.Equal(Path.GetFullPath(temp.Path), scan.PackageFolder);
        Assert.Equal(3, scan.Packages.Count);
        Assert.All(scan.Packages, p => Assert.Equal(Path.GetFullPath(temp.Path), Path.GetDirectoryName(p.FullPath)));
        Assert.Equal(["store/about.en.md", "../outside.png", "/etc/passwd"], scan.MissingFiles);
        Assert.False(scan.Complete);

        // A missing local store art path present in latest_art is reused cleanly instead of marked missing.
        var reusedScan = await new ProjectScanner().ScanAsync(temp.Path, "x", Toml, reusableArt: new HashSet<string>(["store/about.en.md"], StringComparer.Ordinal), cancellationToken: Ct);
        Assert.True(reusedScan.Complete);
        Assert.Equal(["store/about.en.md"], reusedScan.ReusedFiles);
        Assert.Contains(reusedScan.Request().Art, a => a.Path == "store/about.en.md" && a.Reuse == true);
    }

    [Fact]
    public async Task TheFingerprintChangesWithWhatABuildWouldHold()
    {
        using var temp = Project();
        var t0 = DateTime.UtcNow.AddMinutes(-5);
        foreach (var p in Toml.Packages) Package(temp.Combine("dist"), p.Target, p.Tier, t0, name: $"{p.Target}.gzl");
        var scanner = new ProjectScanner();
        var first = await scanner.ScanAsync(temp.Path, "toml", Toml, cancellationToken: Ct);
        var again = await scanner.ScanAsync(temp.Path, "toml", Toml, cancellationToken: Ct);
        Assert.True(first.Complete);
        Assert.Equal(first.Fingerprint, again.Fingerprint);
        Assert.NotEqual(first.Fingerprint, (await scanner.ScanAsync(temp.Path, "toml changed", Toml, cancellationToken: Ct)).Fingerprint);
        File.WriteAllBytes(temp.Combine("store", "icon.png"), [4, 5, 6, 7]);
        var changed = await scanner.ScanAsync(temp.Path, "toml", Toml, cancellationToken: Ct);
        Assert.NotEqual(first.Fingerprint, changed.Fingerprint);
        var request = changed.Request();
        Assert.Equal("toml", request.GizletToml);
        Assert.Equal(BuildArt.File("store/icon.png", 4, Convert.ToHexStringLower(SHA256.HashData([4, 5, 6, 7]))), request.Art[0]);
        Assert.Equal(2, request.Art.Count);
    }

    [Fact]
    public void AManifestIsReadFromAPackageOfAnyTarget()
    {
        using var temp = new TempDirectory();
        var path = Package(temp.Path, "wasm32-unknown-emscripten", "full", DateTime.UtcNow);
        var manifest = PackageReader.ReadManifest(path);
        Assert.Equal(("io.gizlet.rocket-snail", "wasm32-unknown-emscripten", "full"), (manifest.Id, manifest.Target, manifest.Tier));
        File.WriteAllText(temp.Combine("bad.gzl"), "nope");
        Assert.Equal(GizletError.PackageUnreadable, Assert.Throws<GizletException>(() => PackageReader.ReadManifest(temp.Combine("bad.gzl"))).Error);
        foreach (var field in new[] { "\"schema\":\"2\"", "\"runtime\":\"1\"", "\"runtime\":[1]" })
        {
            var wrong = new TestPackage();
            wrong.Files["manifest.json"] = Encoding.UTF8.GetBytes($$"""{{{field}},"kind":"app","id":"io.gizlet.test","name":"T","version":"1.0.0","target":"x86_64-pc-windows-msvc","tier":"full","entry":"bin/test.exe"}""");
            File.WriteAllBytes(temp.Combine("wrong.gzl"), wrong.Build());
            Assert.Equal(GizletError.PackageBadManifest, Assert.Throws<GizletException>(() => PackageReader.ReadManifest(temp.Combine("wrong.gzl"))).Error);
        }
        var none = new TestPackage();
        none.Files["manifest.json"] = new byte[PackageReader.MaxManifestBytes + 10];
        File.WriteAllBytes(temp.Combine("big.gzl"), none.Build());
        Assert.Equal(GizletError.PackageBadManifest, Assert.Throws<GizletException>(() => PackageReader.ReadManifest(temp.Combine("big.gzl"))).Error);
    }

    [Fact]
    public async Task HandheldPackageNamesAndMalformedCentralDirectoryAreHandledByScan()
    {
        using var temp = Project();
        var t0 = DateTime.UtcNow.AddMinutes(-5);
        // A handheld package with names Windows forbids (reserved device name + case-distinct paths).
        var handheld = new TestPackage { Id = "io.gizlet.rocket-snail", Target = "aarch64-unknown-linux-gnu", Tier = "lite" };
        handheld.Files["assets/con.txt"] = "ok"u8.ToArray();
        handheld.Files["assets/Level.dat"] = "upper"u8.ToArray();
        handheld.Files["assets/level.dat"] = "lower"u8.ToArray();
        var handheldPath = temp.Combine("dist", "handheld.gzl");
        Directory.CreateDirectory(temp.Combine("dist"));
        File.WriteAllBytes(handheldPath, handheld.Build());
        File.SetLastWriteTimeUtc(handheldPath, t0);
        Package(temp.Combine("dist"), "x86_64-pc-windows-msvc", "full", t0);
        Package(temp.Combine("dist"), "wasm32-unknown-emscripten", "full", t0);

        // A valid zip wrapper whose central directory header is corrupted so Archive.Entries throws InvalidDataException.
        var damaged = new TestPackage { Id = "io.gizlet.rocket-snail", Target = "aarch64-apple-darwin", Tier = "full" }.Build();
        var cdIndex = damaged.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x50, 0x4b, 0x01, 0x02]);
        Assert.True(cdIndex > 0);
        damaged[cdIndex] = 0x00;
        var damagedPath = temp.Combine("dist", "damaged-cd.gzl");
        File.WriteAllBytes(damagedPath, damaged);
        Assert.Equal(GizletError.PackageUnreadable, Assert.Throws<GizletException>(() => PackageReader.ReadManifest(damagedPath)).Error);

        var scan = await new ProjectScanner().ScanAsync(temp.Path, "id = \"io.gizlet.rocket-snail\"\n", Toml, cancellationToken: Ct);
        Assert.True(scan.Complete);
        Assert.Equal(3, scan.Packages.Count);
        Assert.Contains(damagedPath, scan.Skipped);
    }

    // --- Uploading -----------------------------------------------------------------------------------

    static async Task<ProjectScan> CompleteScan(TempDirectory temp)
    {
        var t0 = DateTime.UtcNow.AddMinutes(-5);
        foreach (var p in Toml.Packages) Package(temp.Combine("dist"), p.Target, p.Tier, t0);
        return await new ProjectScanner().ScanAsync(temp.Path, "toml", Toml, cancellationToken: Ct);
    }

    static string Builds(int build, string status, string? error = null) =>
        PublishServer.State($$"""[{"build":{{build}},"tag":"v0.2.0-dev.{{build}}","version":"0.2.0-dev.{{build}}","channel":"dev","status":"{{status}}","role":"pending","promotable":false,"platforms":[],"error":{{(error is null ? "null" : $"\"{error}\"")}}}]""");

    [Fact]
    public async Task UploadPreviewIsBoundToTheScannedProjectAndRequiresChangedCompletePackages()
    {
        using var temp = Project();
        var state = new HostedState { Repo = Key.ToString(), Id = Toml.Id, Version = "0.1.3", NextBuild = 8 };
        var toml = Toml with { Version = "0.1.4", Hosted = state.Repo };
        var missing = await new ProjectScanner().ScanAsync(temp.Path, "toml", toml, cancellationToken: Ct);
        Assert.False(new UploadPreview(1, state, missing, null).Ready);
        var scan = (await CompleteScan(temp)) with { Toml = toml };
        var list = new HostedSelection();
        var projects = new[] { new HostedSummary { Repo = Key.ToString() }, new HostedSummary { Repo = PublishServer.GhKey.ToString() } };
        list.Load(projects);
        list.Select(PublishServer.GhKey);
        list.Apply(list.Ask(Key), state);
        var ready = new UploadPreview(list.Session, state, scan, null);
        Assert.True(ready.Ready);
        Assert.True(list.CanUpload(Key, ready));
        Assert.False(list.CanUpload(PublishServer.GhKey, ready));
        list.Apply(list.Ask(Key), state with { CanManage = false });
        Assert.False(list.CanUpload(Key, ready));
        list.Reset();
        list.Load(projects);
        list.Apply(list.Ask(Key), state);
        Assert.False(list.CanUpload(Key, ready));
        Assert.Equal("v0.1.4-dev.8", ready.EstimatedTag);
        Assert.False((ready with { Project = state with { CanManage = false } }).Ready);
        Assert.False((ready with { Project = state with { Id = "io.gizlet.other" } }).Ready);
        Assert.False((ready with { Project = state with { Repo = PublishServer.GhKey.ToString() } }).Ready);
        Assert.False((ready with { Scan = scan with { MissingFiles = ["store/cover.png"] } }).Ready);
        Assert.False((ready with { Scan = scan with { Packages = [] } }).Ready);
        Assert.False((ready with { Uploaded = new UploadedBuild(7, scan.Fingerprint) }).Ready);
        var settings = new PublishSettingsStore(temp.Combine("publish.json"));
        settings.UpdateProject(Key, p => p with { Folder = scan.Folder, Uploaded = new UploadedBuild(8, scan.Fingerprint, "0.1.4", "v0.1.4-dev.8") });
        settings.UpdateProject(PublishServer.GhKey, p => p with { Folder = temp.Combine("github") });
        var saved = settings.Read();
        Assert.Equal(scan.Folder, saved.Project(Key)!.Folder);
        Assert.Equal("v0.1.4-dev.8", saved.Project(Key)!.Uploaded!.Tag);
        Assert.Null(saved.Project(PublishServer.GhKey)!.Uploaded);
    }

    [Fact]
    public async Task ValidationWaitsForTheUploadedTagEvenWhenStableSharesItsNumber()
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var polls = 0;
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") => PublishServer.Json("""{"build":9,"version":"0.2.0-dev.9","tag":"v0.2.0-dev.9","upload_token":"upload"}"""),
            ("PUT", PublishServer.H + "/builds/9/packages") => PublishServer.Json("""{"build":9,"missing":[]}"""),
            ("POST", PublishServer.H + "/builds/9/submit") => PublishServer.Json("""{"build":9,"status":"checking"}"""),
            ("GET", PublishServer.H + "/manage") => PublishServer.Json(PublishServer.State($$"""
                [{"build":9,"tag":"v0.2.0","channel":"stable","status":"ready"},
                 {"build":9,"tag":"v0.2.0-dev.9","channel":"dev","status":"{{(++polls == 1 ? "checking" : "failed")}}","error":"bad entry"}]
                """)),
            _ => throw new InvalidOperationException(asked.Path),
        });
        var result = await new BuildUploader(server.Client(), Key) { Delay = NoWait }.RunAsync(scan, cancellationToken: Ct);
        Assert.Equal(2, polls);
        Assert.Equal(("v0.2.0-dev.9", "failed", "bad entry"), (result.Build.Tag, result.Build.Status, result.Build.ErrorText));
        Assert.Equal("v0.1.0", result.State.EffectiveStableTag);
    }

    [Fact]
    public async Task UploadsOnlyTheMissingPatchedBlobsInPartsThenSubmitsAndWaitsForTheChecks()
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var windows = scan.Packages.Single(p => p.Platform == "windows");
        var web = scan.Packages.Single(p => p.Platform == "web");
        var icon = scan.Files.Single(f => f.Path == "store/icon.png");
        var patchedWindows = PatchedZip.Open(windows.FullPath, "0.2.0-dev.9");
        var patchedWeb = PatchedZip.Open(web.FullPath, "0.2.0-dev.9");
        const int partSize = 100;
        var parts = (int)((patchedWindows.Size + partSize - 1) / partSize);
        var polls = 0;
        var received = new Dictionary<string, SortedDictionary<int, byte[]>>();
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") => PublishServer.Json($$"""
                {"build":9,"version":"0.2.0-dev.9","tag":"v0.2.0-dev.9","status":"reserved","part_size":{{partSize}},"upload_token":"gzu_b9","missing_art":[]}
                """, HttpStatusCode.Created),
            ("PUT", PublishServer.H + "/builds/9/packages") => PublishServer.Json($$"""
                {"build":9,"status":"uploading","part_size":{{partSize}},
                 "missing":[{"sha256":"{{patchedWindows.Sha256}}","size":{{patchedWindows.Size}},"parts":{{parts}}},{"sha256":"{{icon.Sha256}}","size":{{icon.Size}},"parts":1}]}
                """),
            ("PUT", var path) when path.StartsWith(PublishServer.H + "/builds/9/blobs/", StringComparison.Ordinal) => Part(asked, received),
            ("POST", PublishServer.H + "/builds/9/submit") => PublishServer.Json("""{"build":9,"tag":"v0.2.0-dev.9","version":"0.2.0-dev.9","status":"checking"}""", HttpStatusCode.Accepted),
            ("GET", PublishServer.H + "/manage") => PublishServer.Json(++polls < 3 ? Builds(9, "checking") : Builds(9, "ready")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var stages = new List<UploadProgress>();
        int? opened = null, submitted = null;
        var uploader = new BuildUploader(server.Client(), Key) { Delay = NoWait, Opened = b => opened = b.Build, Submitted = b => submitted = b.Build };
        var result = await uploader.RunAsync(scan, new Callback<UploadProgress>(stages.Add), Ct);

        Assert.Equal((9, "ready"), (result.Build.Build, result.Build.Status));
        Assert.Equal((9, 9), (opened, submitted));
        var uploadedWindowsBytes = received[patchedWindows.Sha256].Values.SelectMany(b => b).ToArray();
        Assert.Equal(patchedWindows.Sha256, Convert.ToHexStringLower(SHA256.HashData(uploadedWindowsBytes)));
        var uploadedOut = temp.Combine("uploaded-windows.gzl");
        await File.WriteAllBytesAsync(uploadedOut, uploadedWindowsBytes, Ct);
        Assert.Equal("0.2.0-dev.9", PackageReader.ReadManifest(uploadedOut).Version);
        Assert.Equal(Enumerable.Range(1, parts), received[patchedWindows.Sha256].Keys);
        Assert.Equal([1, 2, 3], received[icon.Sha256].Values.Single());
        Assert.False(received.ContainsKey(patchedWeb.Sha256));
        Assert.All(received[patchedWindows.Sha256].Values.SkipLast(1), part => Assert.Equal(partSize, part.Length));
        Assert.Equal(3, polls);
        // Step 2, 3, 4 all authenticated with the per-build upload_token.
        Assert.All(server.Requests.Where(r => r.Path.Contains("/builds/9/", StringComparison.Ordinal)), r => Assert.Equal("Bearer gzu_b9", r.Authorization));
        var last = stages.Last();
        Assert.Equal(UploadStage.Checking, last.Stage);
        Assert.Equal(patchedWindows.Size + icon.Size, last.Total);
        Assert.Equal(last.Total, last.Sent);
        Assert.Equal((patchedWindows.Size, patchedWindows.Size), last.Platforms["windows"]);
        Assert.Equal((0, 0), last.Platforms["web"]);
        Assert.Equal(1, UploadProgress.PlatformFraction(last.Platforms["gizlet-os"]));
        Assert.Contains(stages, s => s.Stage == UploadStage.Uploading && s.Sent > 0 && s.Sent < s.Total);
        Assert.Equal([UploadStage.Opening, UploadStage.Patching, UploadStage.Uploading, UploadStage.Submitting, UploadStage.Checking], stages.Select(s => s.Stage).Distinct());
    }

    static HttpResponseMessage Part(PublishServer.Asked asked, Dictionary<string, SortedDictionary<int, byte[]>> received)
    {
        var segments = asked.Path.Split('/');
        var sha = segments[^2];
        var part = int.Parse(segments[^1], System.Globalization.CultureInfo.InvariantCulture);
        lock (received)
        {
            if (!received.TryGetValue(sha, out var parts)) received[sha] = parts = [];
            parts[part] = asked.Body;
        }
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task AFailedPartIsSentAgainAndAnInterruptedUploadGoesOnByItself()
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var windows = scan.Packages.Single(p => p.Platform == "windows");
        var patchedWindows = PatchedZip.Open(windows.FullPath, "0.2.0-dev.4");
        var failures = 5;
        var received = new Dictionary<string, SortedDictionary<int, byte[]>>();
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") => PublishServer.Json("""{"build":4,"version":"0.2.0-dev.4","tag":"v0.2.0-dev.4","status":"reserved","part_size":16777216,"upload_token":"gzu_b4","missing_art":[]}""", HttpStatusCode.Created),
            ("PUT", PublishServer.H + "/builds/4/packages") => PublishServer.Json($$"""{"build":4,"status":"uploading","part_size":16777216,"missing":[{"sha256":"{{patchedWindows.Sha256}}","size":{{patchedWindows.Size}},"parts":1}]}"""),
            ("PUT", var p) when p.Contains("/blobs/", StringComparison.Ordinal) && failures-- > 0 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            ("PUT", var p) when p.Contains("/blobs/", StringComparison.Ordinal) => Part(asked, received),
            ("POST", PublishServer.H + "/builds/4/submit") => PublishServer.Json("""{"build":4,"tag":"v0.2.0-dev.4","status":"checking"}""", HttpStatusCode.Accepted),
            ("GET", _) => PublishServer.Json(Builds(4, "failed", "entry bin/rocket-snail.exe is not a Windows executable")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var waits = new List<TimeSpan>();
        var stages = new List<UploadProgress>();
        var uploader = new BuildUploader(server.Client(), Key)
        {
            Delay = (wait, _) => { waits.Add(wait); return Task.CompletedTask; },
            RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)],
            ResumeEvery = TimeSpan.FromSeconds(20),
        };
        var result = await uploader.RunAsync(scan, new Callback<UploadProgress>(stages.Add), Ct);

        Assert.Equal(("failed", "entry bin/rocket-snail.exe is not a Windows executable"), (result.Build.Status, result.Build.ErrorText));
        Assert.Equal(patchedWindows.Sha256, Convert.ToHexStringLower(SHA256.HashData(received[patchedWindows.Sha256][1])));
        // Two quick retries, then interrupted, waiting 20 seconds between tries until the site answers.
        Assert.Equal([1, 2, 20, 20, 20], waits.Take(5).Select(w => w.TotalSeconds));
        var interrupted = stages.Where(s => s.Stage == UploadStage.Interrupted).ToList();
        Assert.Equal(3, interrupted.Count);
        Assert.Equal(503, interrupted[0].Interruption!.Status);
        Assert.Equal(UploadStage.Checking, stages.Last().Stage);
        Assert.Equal(patchedWindows.Size, stages.Last().Sent);
    }

    [Fact]
    public async Task AnInterruptedUploadSwitchesToTheActiveMirror()
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var windows = scan.Packages.Single(p => p.Platform == "windows");
        var patchedWindows = PatchedZip.Open(windows.FullPath, "0.2.0-dev.4");
        var down = true;
        var failedServer = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") => PublishServer.Json("""{"build":4,"version":"0.2.0-dev.4","tag":"v0.2.0-dev.4","status":"reserved","part_size":16777216,"upload_token":"gzu_b4","missing_art":[]}""", HttpStatusCode.Created),
            ("PUT", PublishServer.H + "/builds/4/packages") => PublishServer.Json($$"""{"build":4,"status":"uploading","part_size":16777216,"missing":[{"sha256":"{{patchedWindows.Sha256}}","size":{{patchedWindows.Size}},"parts":1}]}"""),
            ("PUT", _) when down => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        });
        var workingCalls = 0;
        var workingServer = new PublishServer(asked =>
        {
            Interlocked.Increment(ref workingCalls);
            return (asked.Method.Method, asked.Path) switch
            {
                ("PUT", _) => new HttpResponseMessage(HttpStatusCode.Created),
                ("POST", PublishServer.H + "/builds/4/submit") => PublishServer.Json("""{"build":4,"tag":"v0.2.0-dev.4","status":"checking"}""", HttpStatusCode.Accepted),
                ("GET", PublishServer.H + "/manage") => PublishServer.Json(Builds(4, "ready")),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        var active = failedServer.Client();
        BuildUploader? uploader = null;
        uploader = new BuildUploader(() => active, Key)
        {
            Delay = (_, _) => Task.CompletedTask,
            RetryDelays = [TimeSpan.FromMilliseconds(1)],
            ResumeEvery = TimeSpan.FromMinutes(1),
        };
        var result = await uploader.RunAsync(scan, new Callback<UploadProgress>(p =>
        {
            if (p.Stage == UploadStage.Interrupted)
            {
                active = workingServer.Client();
                uploader!.ResumeNow();
            }
        }), Ct);
        Assert.Equal("ready", result.Build.Status);
        Assert.True(workingCalls >= 3);
    }

    [Fact]
    public async Task ResumeNowCutsTheWaitShort()
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var windows = scan.Packages.Single(p => p.Platform == "windows");
        var patchedWindows = PatchedZip.Open(windows.FullPath, "0.2.0-dev.4");
        var offline = true;
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") => PublishServer.Json("""{"build":4,"version":"0.2.0-dev.4","tag":"v0.2.0-dev.4","status":"reserved","part_size":16777216,"upload_token":"gzu_b4","missing_art":[]}""", HttpStatusCode.Created),
            ("PUT", PublishServer.H + "/builds/4/packages") => PublishServer.Json($$"""{"build":4,"status":"uploading","part_size":16777216,"missing":[{"sha256":"{{patchedWindows.Sha256}}","size":{{patchedWindows.Size}},"parts":1}]}"""),
            ("PUT", _) when offline => throw new HttpRequestException("offline"),
            ("PUT", _) => new HttpResponseMessage(HttpStatusCode.Created),
            ("POST", _) => PublishServer.Json("""{"build":4,"tag":"v0.2.0-dev.4","status":"checking"}""", HttpStatusCode.Accepted),
            _ => PublishServer.Json(Builds(4, "ready")),
        });
        BuildUploader? uploader = null;
        uploader = new BuildUploader(server.Client(), Key)
        {
            RetryDelays = [],
            ResumeEvery = TimeSpan.FromHours(1),
            Delay = (wait, token) => wait == TimeSpan.FromHours(1) ? Task.Delay(Timeout.InfiniteTimeSpan, token) : Task.CompletedTask,
        };
        var run = uploader.RunAsync(scan, new Callback<UploadProgress>(p =>
        {
            if (p.Stage != UploadStage.Interrupted) return;
            offline = false;
            _ = Task.Run(uploader!.ResumeNow, Ct);
        }), Ct);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal("ready", result.Build.Status);
    }

    [Fact]
    public async Task AnIncompleteSubmitSendsTheMissingBlobsAgain()
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var web = scan.Packages.Single(p => p.Platform == "web");
        var patchedWeb = PatchedZip.Open(web.FullPath, "0.2.0-dev.5");
        var submits = 0;
        var puts = 0;
        HttpResponseMessage Put()
        {
            puts++;
            return new HttpResponseMessage(HttpStatusCode.Created);
        }
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") => PublishServer.Json("""{"build":5,"version":"0.2.0-dev.5","tag":"v0.2.0-dev.5","status":"reserved","part_size":16777216,"upload_token":"gzu_b5","missing_art":[]}""", HttpStatusCode.Created),
            ("PUT", PublishServer.H + "/builds/5/packages") => PublishServer.Json($$"""{"build":5,"status":"uploading","part_size":16777216,"missing":[{"sha256":"{{patchedWeb.Sha256}}","size":{{patchedWeb.Size}},"parts":1}]}"""),
            ("PUT", _) => Put(),
            ("POST", PublishServer.H + "/builds/5/submit") when submits++ == 0 => PublishServer.Error(HttpStatusCode.Conflict, "incomplete", $$""","missing":[{"sha256":"{{patchedWeb.Sha256}}","size":{{patchedWeb.Size}},"parts":1}]"""),
            ("POST", _) => PublishServer.Json("""{"build":5,"tag":"v0.2.0-dev.5","status":"checking"}""", HttpStatusCode.Accepted),
            _ => PublishServer.Json(Builds(5, "ready")),
        });
        var result = await new BuildUploader(server.Client(), Key) { Delay = NoWait }.RunAsync(scan, cancellationToken: Ct);
        Assert.Equal("ready", result.Build.Status);
        Assert.Equal(2, puts);
        Assert.Equal(2, submits);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, "id_mismatch")]
    [InlineData(HttpStatusCode.TooManyRequests, "too_many_builds")]
    [InlineData(HttpStatusCode.Gone, "build_expired")]
    public async Task ErrorsThatTryingAgainCannotFixEndTheUpload(HttpStatusCode status, string code)
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") when code != "build_expired" => PublishServer.Error(status, code),
            ("POST", PublishServer.H + "/builds") => PublishServer.Json("""{"build":5,"version":"0.2.0-dev.5","tag":"v0.2.0-dev.5","status":"reserved","part_size":16777216,"upload_token":"gzu_b5","missing_art":[]}""", HttpStatusCode.Created),
            ("PUT", PublishServer.H + "/builds/5/packages") => PublishServer.Json("""{"build":5,"status":"uploading","part_size":16777216,"missing":[]}"""),
            _ => PublishServer.Error(status, code),
        });
        var error = await Assert.ThrowsAsync<PublishException>(() => new BuildUploader(server.Client(), Key) { Delay = NoWait }.RunAsync(scan, cancellationToken: Ct));
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public async Task QueuedWorkersNeverMaskAPermanentUploadError()
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var windows = scan.Packages.Single(p => p.Platform == "windows");
        var patchedWindows = PatchedZip.Open(windows.FullPath, "0.2.0-dev.10");
        const int partSize = 64;
        var parts = (int)((patchedWindows.Size + partSize - 1) / partSize);
        Assert.True(parts > 4, $"expected > 4 parts to queue workers, got {parts}");
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") => PublishServer.Json($$"""{"build":10,"version":"0.2.0-dev.10","tag":"v0.2.0-dev.10","status":"reserved","part_size":{{partSize}},"upload_token":"gzu_b10","missing_art":[]}""", HttpStatusCode.Created),
            ("PUT", PublishServer.H + "/builds/10/packages") => PublishServer.Json($$"""{"build":10,"status":"uploading","part_size":{{partSize}},"missing":[{"sha256":"{{patchedWindows.Sha256}}","size":{{patchedWindows.Size}},"parts":{{parts}}}]}"""),
            ("PUT", var p) when p.EndsWith("/2", StringComparison.Ordinal) => PublishServer.Error(HttpStatusCode.Gone, "build_expired"),
            ("PUT", _) => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var error = await Assert.ThrowsAsync<PublishException>(() => new BuildUploader(server.Client(), Key) { Delay = NoWait, MaxConcurrency = 3 }.RunAsync(scan, cancellationToken: Ct));
        Assert.Equal(PublishErrors.BuildExpired, error.Code);
    }

    [Fact]
    public async Task AnOpenThatNeverReachedTheServerIsSentAgain()
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var opens = 0;
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") when ++opens == 1 => throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused"),
            ("POST", PublishServer.H + "/builds") when opens == 2 => PublishServer.Error(HttpStatusCode.TooManyRequests, "rate_limited"),
            ("POST", PublishServer.H + "/builds") => PublishServer.Json("""{"build":6,"version":"0.2.0-dev.6","tag":"v0.2.0-dev.6","status":"reserved","part_size":16777216,"upload_token":"gzu_b6","missing_art":[]}""", HttpStatusCode.Created),
            ("PUT", PublishServer.H + "/builds/6/packages") => PublishServer.Json("""{"build":6,"status":"uploading","part_size":16777216,"missing":[]}"""),
            ("POST", _) => PublishServer.Json("""{"build":6,"tag":"v0.2.0-dev.6","status":"checking"}""", HttpStatusCode.Accepted),
            _ => PublishServer.Json(Builds(6, "ready")),
        });
        var result = await new BuildUploader(server.Client(), Key) { Delay = NoWait }.RunAsync(scan, cancellationToken: Ct);
        Assert.Equal((6, "ready"), (result.Build.Build, result.Build.Status));
        Assert.Equal(3, opens);
    }

    public static TheoryData<string> LostOpens => ["bad_gateway", "response_ended", "timeout"];

    /// <summary>The server may have opened a build whose answer never came: it is not opened again, so no build is made twice.</summary>
    [Theory]
    [MemberData(nameof(LostOpens))]
    public async Task AnOpenWhoseAnswerWasLostIsNotSentAgain(string how)
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path, how) switch
        {
            ("POST", PublishServer.H + "/builds", "bad_gateway") => new HttpResponseMessage(HttpStatusCode.BadGateway),
            ("POST", PublishServer.H + "/builds", "response_ended") => throw new HttpRequestException(HttpRequestError.ResponseEnded, "the response ended prematurely"),
            ("POST", PublishServer.H + "/builds", _) => throw new HttpRequestException("timed out"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var stages = new List<UploadProgress>();
        var error = await Assert.ThrowsAsync<PublishException>(() =>
            new BuildUploader(server.Client(), Key) { Delay = NoWait }.RunAsync(scan, new Callback<UploadProgress>(stages.Add), Ct));
        Assert.True(error.Transient);
        Assert.False(error.Unsent);
        Assert.Single(server.Requests);
        Assert.DoesNotContain(stages, s => s.Stage == UploadStage.Interrupted);
    }

    [Fact]
    public async Task AFileChangedDuringTheUploadStopsIt()
    {
        using var temp = Project();
        var scan = await CompleteScan(temp);
        var windows = scan.Packages.Single(p => p.Platform == "windows");
        var server = new PublishServer(asked => (asked.Method.Method, asked.Path) switch
        {
            ("POST", PublishServer.H + "/builds") => PublishServer.Json("""{"build":5,"version":"0.2.0-dev.5","tag":"v0.2.0-dev.5","status":"reserved","part_size":16777216,"upload_token":"gzu_b5","missing_art":[]}""", HttpStatusCode.Created),
            _ => new HttpResponseMessage(HttpStatusCode.Created),
        });
        File.AppendAllText(windows.FullPath, "rebuilt");
        var error = await Assert.ThrowsAsync<PublishException>(() => new BuildUploader(server.Client(), Key) { Delay = NoWait }.RunAsync(scan, cancellationToken: Ct));
        Assert.Equal(PublishErrors.SourceChanged, error.Code);
        Assert.DoesNotContain(server.Requests, r => r.Method == HttpMethod.Put);
    }

    [Fact]
    public async Task WaitingForACheckGivesUpAfterItsTimeout()
    {
        var server = new PublishServer(_ => PublishServer.Json(PublishServer.State("""[{"build":9,"tag":"v0.2.0-dev.9","version":"0.2.0-dev.9","channel":"dev","status":"checking","role":"pending"}]""")));
        var error = await Assert.ThrowsAsync<PublishException>(() => HostedPolling.WaitAsync(server.Client(), Key,
            s => s.Builds.FirstOrDefault(b => b.Build == 9), NoWait, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(9), cancellationToken: Ct));
        Assert.Equal(PublishErrors.CheckTimeout, error.Code);
        Assert.Equal(4, server.Requests.Count);
    }

    // --- Signing in ----------------------------------------------------------------------------------

    [Fact]
    public async Task SigningInPollsAtTheIntervalAndSlowsDownWhenAsked()
    {
        var tokens = new Queue<HttpResponseMessage>([
            PublishServer.Json("""{"error":"authorization_pending"}""", HttpStatusCode.BadRequest),
            PublishServer.Json("""{"error":"slow_down"}""", HttpStatusCode.BadRequest),
            new HttpResponseMessage(HttpStatusCode.BadGateway),
            PublishServer.Json("""{"error":"authorization_pending"}""", HttpStatusCode.BadRequest),
            PublishServer.Json("""{"access_token":"tok"}"""),
        ]);
        var server = new PublishServer(asked => asked.Path == "/api/v1/auth/device/code"
            ? PublishServer.Json("""{"device_code":"dc","user_code":"WDJB-MJHT","verification_uri":"https://gizlet.io/device","verification_uri_complete":"https://gizlet.io/device?user_code=WDJB-MJHT","expires_in":900,"interval":5}""")
            : tokens.Dequeue());
        var waits = new List<double>();
        DeviceAuthorization? shown = null;
        var token = await DeviceSignIn.RunAsync(server.Client(null), a => shown = a, (wait, _) => { waits.Add(wait.TotalSeconds); return Task.CompletedTask; }, Ct);
        Assert.Equal("tok", token);
        Assert.Equal("WDJB-MJHT", shown!.UserCode);
        Assert.Equal([5, 5, 10, 10, 10], waits);
    }

    [Theory]
    [InlineData("access_denied")]
    [InlineData("expired_token")]
    public async Task SigningInEndsWhenRefusedOrExpired(string code)
    {
        var server = new PublishServer(asked => asked.Path == "/api/v1/auth/device/code"
            ? PublishServer.Json("""{"device_code":"dc","user_code":"A-B","expires_in":900,"interval":1}""")
            : PublishServer.Json($$"""{"error":"{{code}}"}""", HttpStatusCode.BadRequest));
        var error = await Assert.ThrowsAsync<PublishException>(() => DeviceSignIn.RunAsync(server.Client(null), _ => { }, NoWait, Ct));
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public async Task ACodeThatRunsOutWhilePendingExpires()
    {
        var server = new PublishServer(asked => asked.Path == "/api/v1/auth/device/code"
            ? PublishServer.Json("""{"device_code":"dc","user_code":"A-B","expires_in":10,"interval":5}""")
            : PublishServer.Json("""{"error":"authorization_pending"}""", HttpStatusCode.BadRequest));
        var error = await Assert.ThrowsAsync<PublishException>(() => DeviceSignIn.RunAsync(server.Client(null), _ => { }, NoWait, Ct));
        Assert.Equal(PublishErrors.ExpiredToken, error.Code);
        Assert.Equal(3, server.Requests.Count);
    }

    // --- The token and the settings ------------------------------------------------------------------

    sealed class XorProtector : ISecretProtector
    {
        public byte[] Protect(byte[] secret) => [0x47, .. secret.Select(b => (byte)(b ^ 0x5A))];

        public byte[] Unprotect(byte[] protectedSecret) =>
            protectedSecret is [0x47, .. var rest] ? rest.Select(b => (byte)(b ^ 0x5A)).ToArray() : throw new CryptographicException("not ours");
    }

    [Fact]
    public void TheTokenIsKeptEncryptedAndForgottenOnSignOut()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        var store = new AccountTokenStore(layout.AccountToken, new XorProtector());
        Assert.Null(store.Read());
        store.Write("gizlet-token-123");
        Assert.Equal("gizlet-token-123", store.Read());
        Assert.DoesNotContain("gizlet-token-123", Encoding.UTF8.GetString(File.ReadAllBytes(layout.AccountToken)), StringComparison.Ordinal);
        Assert.StartsWith(layout.Device, layout.AccountToken, StringComparison.Ordinal);
        File.WriteAllBytes(layout.AccountToken, [1, 2, 3]);
        Assert.Null(store.Read());
        store.Delete();
        Assert.False(File.Exists(layout.AccountToken));
        store.Delete();
    }

    [Fact]
    public void EachHostedGizletRemembersItsProjectFolder()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        Assert.Equal(Path.Combine(layout.Device, "settings", "publish.json"), layout.PublishSettings);
        Directory.CreateDirectory(layout.Settings);
        File.WriteAllText(layout.PublishSettings, """
            {"later": 1, "projects": {"gizlet.io/idy/old": {"folder": "C:\\old", "dismissed": ["v0.1.0-dev.3"], "pinned": true}, "github.com/a/b": {"folder": "x"}}}
            """);
        var store = new PublishSettingsStore(layout.PublishSettings);
        var read = store.Read();
        Assert.Equal("C:\\old", read.Project(RepoKey.Parse("gizlet.io/idy/old"))!.Folder);
        Assert.Equal("x", read.Project(RepoKey.Parse("github.com/a/b"))!.Folder);

        store.UpdateProject(Key, p => p with { Folder = temp.Combine("rocket-snail"), Uploaded = new UploadedBuild(4, "abc", "0.2.0") });
        store.Update(s => s with { Selected = Key.ToString() });
        var again = store.Read();
        Assert.Equal(Key.ToString(), again.Selected);
        Assert.Equal(new UploadedBuild(4, "abc", "0.2.0"), again.Project(Key)!.Uploaded);
        Assert.Equal(["v0.1.0-dev.3"], again.Project(RepoKey.Parse("gizlet.io/idy/old"))!.Dismissed);
        var text = File.ReadAllText(layout.PublishSettings);
        Assert.Contains("\"later\": 1", text, StringComparison.Ordinal);
        Assert.Contains("\"pinned\": true", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSameFilesMakeANewBuildOnceTheVersionChanges()
    {
        var uploaded = new UploadedBuild(4, "abc", "0.2.0");
        Assert.True(uploaded.Same("abc", "0.2.0"));
        // New version… or a stable release: the same files are a new build.
        Assert.False(uploaded.Same("abc", "0.3.0"));
        Assert.False(uploaded.Same("abd", "0.2.0"));
        // A record without its version never blocks an upload.
        Assert.False(new UploadedBuild(4, "abc").Same("abc", "0.2.0"));
    }

    // --- Versions ------------------------------------------------------------------------------------

    [Fact]
    public void TheNextVersionOnlyGoesUp()
    {
        Assert.True(HostedVersion.TryParse("0.2.0", out var next));
        Assert.Equal("0.3.0", next.NextMinor.ToString());
        Assert.Equal("1.0.0", next.NextMajor.ToString());
        Assert.Equal("0.2.1", next.NextPatch.ToString());
        Assert.True(HostedVersion.TryParse(" 0.10.0 ", out var custom));
        Assert.True(custom > next);
        Assert.True(HostedVersion.TryParse("0.1.9", out var lower));
        Assert.True(lower < next);
        Assert.False(next > new HostedVersion(0, 2, 0));
        Assert.True(next >= new HostedVersion(0, 2, 0));
        foreach (var bad in new[] { "", "1", "1.2", "1.2.3.4", "01.2.3", "1.2.3-dev.1", "v1.2.3", "a.b.c" })
        {
            Assert.False(HostedVersion.TryParse(bad, out _), bad);
        }
    }
}
