using System.IO.Compression;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Assets;
using Gizlet.Core.Card;
using Gizlet.Core.Lan;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
using Gizlet.Core.Publish;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

public sealed class Schema5AssetSlotsTests : IDisposable
{
    readonly TempDirectory temp = new();
    static readonly WindowsTarget X64 = new(System.Runtime.InteropServices.Architecture.X64);

    public void Dispose() => temp.Dispose();

    static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    static byte[] CreateZip(params (string Name, byte[] Data, uint ExternalAttrs)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            foreach (var (name, data, extAttrs) in entries)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                if (extAttrs != 0) entry.ExternalAttributes = unchecked((int)extAttrs);
                using var s = entry.Open();
                s.Write(data);
            }
        }
        return ms.ToArray();
    }

    static string WriteSchema5Package(
        string folder,
        string id,
        string version,
        string target,
        IReadOnlyList<ManifestAsset> assets,
        string? runner = null,
        string? entry = "app.exe",
        bool includeEntryInZip = true)
    {
        Directory.CreateDirectory(folder);
        var manifest = new JsonObject
        {
            ["schema"] = 5,
            ["kind"] = "app",
            ["id"] = id,
            ["name"] = "Schema5 App",
            ["version"] = version,
            ["target"] = target,
            ["tier"] = target.StartsWith("aarch64-", StringComparison.Ordinal) ? "lite" : "full",
            ["entry"] = entry,
            ["assets"] = new JsonArray(assets.Select(a => (JsonNode)a.ToJsonObject(schema5: true)).ToArray()),
        };
        if (runner is not null) manifest["runner"] = runner;
        var manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString() + "\n");

        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["manifest.json"] = manifestBytes,
        };
        if (includeEntryInZip && entry is not null)
        {
            files[entry] = target.StartsWith("x86_64-", StringComparison.Ordinal)
                ? TestPackage.Pe(WindowsTarget.MachineAmd64)
                : Encoding.UTF8.GetBytes("#!/bin/sh\necho ok\n");
        }
        var checksums = string.Join('\n',
            files.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{Sha(kv.Value)}  {kv.Key}")) + "\n";
        files["CHECKSUMS"] = Encoding.UTF8.GetBytes(checksums);

        var path = Path.Combine(folder, $"{id}-{version}-{target}-full.gzl");
        File.WriteAllBytes(path, CreateZip(files.Select(kv => (kv.Key, kv.Value, 0u)).ToArray()));
        return path;
    }

    static (string Path, long Size, string Sha256) WriteGzla(string folder, string id, string name, string mount, params (string RelPath, byte[] Data)[] payload)
    {
        Directory.CreateDirectory(folder);
        var meta = new JsonObject
        {
            ["schema"] = 1,
            ["id"] = id,
            ["name"] = name,
            ["mount"] = mount,
        };
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["asset.json"] = Encoding.UTF8.GetBytes(meta.ToJsonString() + "\n"),
        };
        foreach (var (rel, data) in payload) files[rel] = data;
        var checksums = string.Join('\n',
            files.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{Sha(kv.Value)}  {kv.Key}")) + "\n";
        files["CHECKSUMS"] = Encoding.UTF8.GetBytes(checksums);

        var bytes = CreateZip(files.Select(kv => (kv.Key, kv.Value, 0u)).ToArray());
        var path = Path.Combine(folder, PackageManifest.AssetFileName(id, name));
        File.WriteAllBytes(path, bytes);
        return (path, bytes.Length, Sha(bytes));
    }

    // --- 1. Schema 5 Manifest & Runner+Entry Local Mount ----------------------------------------

    [Fact]
    public void Schema5ManifestParsesSlotsDetectRulesAndValidatesConstraints()
    {
        var json = """
        {
          "schema": 5,
          "kind": "app",
          "id": "io.gizlet.pm-gta-sa",
          "name": "GTA: San Andreas",
          "version": "0.1.0",
          "target": "aarch64-unknown-linux-gnu",
          "tier": "lite",
          "runner": "github.com/gizlet/runtime-pm",
          "entry": "port.sh",
          "assets": [
            {
              "name": "gamedata",
              "kind": "dir",
              "mount": "",
              "download": false,
              "required": true,
              "title": "Game Data",
              "titles": { "zh-CN": "游戏数据" },
              "detect": [
                {
                  "steam_app_id": 12120,
                  "dirs": ["gtasa", "gtasa_zh"],
                  "files": ["libGTASA.so", "CINFO.BIN"],
                  "checks": [{ "file": "CINFO.BIN", "offset": 0, "equals": ["CINFO", "CINF2"] }]
                }
              ]
            },
            {
              "name": "zh-patch",
              "kind": "dir",
              "mount": "patches/zh",
              "download": true,
              "required": false,
              "title": "Chinese UI",
              "titles": { "zh-CN": "简体中文包" },
              "size": 12345,
              "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            }
          ]
        }
        """;

        var manifest = PackageManifest.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal(5, manifest.Schema);
        Assert.True(manifest.IsSplit);
        Assert.Equal(2, manifest.Assets.Count);
        Assert.Single(manifest.LocalAssets);
        Assert.Single(manifest.OptionalHostedAssets);
        Assert.Empty(manifest.RequiredHostedAssets);

        var local = manifest.Assets[0];
        Assert.Equal("游戏数据", local.TitleIn("zh-CN"));
        Assert.Equal("Game Data", local.TitleIn("en"));
        Assert.False(local.Download);
        Assert.True(local.Required);
        Assert.Equal(12120, local.Detect[0].SteamAppId);
        Assert.Equal(["CINFO", "CINF2"], local.Detect[0].Checks![0].EqualsValues);

        // download=false MUST NOT declare size/sha256.
        var badUnhosted = """
        {
          "schema": 5, "kind": "app", "id": "io.gizlet.bad", "name": "Bad", "version": "1.0.0",
          "target": "x86_64-pc-windows-msvc", "tier": "full", "entry": "app.exe",
          "assets": [{ "name": "data", "mount": "data", "download": false, "size": 100, "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }]
        }
        """;
        Assert.Equal(GizletError.PackageBadManifest, Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(badUnhosted))).Error);

        // Overlapping local-mountable mounts are rejected.
        var overlapping = """
        {
          "schema": 5, "kind": "app", "id": "io.gizlet.overlap", "name": "Overlap", "version": "1.0.0",
          "target": "x86_64-pc-windows-msvc", "tier": "full", "entry": "app.exe",
          "assets": [
            { "name": "a", "mount": "data", "download": false },
            { "name": "b", "mount": "data/sub", "download": false }
          ]
        }
        """;
        Assert.Equal(GizletError.PackageBadManifest, Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(overlapping))).Error);

        // kind="file" requires non-empty mount and download=false.
        var badFile = """
        {
          "schema": 5, "kind": "app", "id": "io.gizlet.badfile", "name": "BadFile", "version": "1.0.0",
          "target": "aarch64-unknown-linux-gnu", "tier": "lite", "runner": "runtime-rag", "entry": "game.gba",
          "assets": [{ "name": "rom", "kind": "file", "mount": "", "download": false }]
        }
        """;
        Assert.Equal(GizletError.PackageBadManifest, Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(badFile))).Error);
    }

    [Fact]
    public void HandheldPackageAllowsRunnerEntryInUnhostedLocalSlotWithoutEntryInCodeZip()
    {
        var romSlot = new ManifestAsset("rom", "rom/game.gba")
        {
            Kind = AssetKind.File,
            Download = false,
            Required = true,
        };
        var pkgPath = WriteSchema5Package(
            temp.Combine("rom-shell"),
            "io.gizlet.s.aria",
            "1.0.0",
            HandheldTarget.Gnu,
            [romSlot],
            runner: "github.com/gizlet/runtime-rag",
            entry: "rom/game.gba",
            includeEntryInZip: false);

        var info = HandheldPackage.ReadWithAssets(pkgPath, assets: [], HandheldTarget.R36);
        Assert.Equal(5, info.Schema);
        Assert.Equal("io.gizlet.s.aria", info.Id);
        Assert.Single(info.Assets);
        Assert.False(info.Assets[0].Download);

        // Sibling companion resolution skips download=false slots without throwing PackageMissingAsset.
        Assert.Empty(HandheldClient.ResolveSiblingCompanions(pkgPath));
    }

    // --- 2. Single-DLC Install/Remove & Hot Update Preservation ---------------------------------

    [Fact]
    public void AppLibraryInstallsRemovesOptionalDlcPreservesOnHotUpdateAndRefusesRequiredRemove()
    {
        var layout = new DataLayout(temp.Combine("data"));
        var library = new AppLibrary(layout, X64);
        var staging = temp.Combine("pkg");
        var id = "io.gizlet.dlc-game";

        var reqPack = WriteGzla(staging, id, "base", "base", ("core.dat", "base-v1"u8.ToArray()));
        var optPack = WriteGzla(staging, id, "hd-pack", "packs/hd", ("tex/hi.png", "hd-v1"u8.ToArray()));
        var opt2Pack = WriteGzla(staging, id, "ost", "packs/ost", ("music/theme.ogg", "ost-v1"u8.ToArray()));

        var reqSlot = new ManifestAsset("base", "base", reqPack.Size, reqPack.Sha256) { Download = true, Required = true };
        var optSlot = new ManifestAsset("hd-pack", "packs/hd", optPack.Size, optPack.Sha256) { Download = true, Required = false, Title = "HD Pack" };
        var opt2Slot = new ManifestAsset("ost", "packs/ost", opt2Pack.Size, opt2Pack.Sha256) { Download = true, Required = false, Title = "OST" };
        var localSlot = new ManifestAsset("mods", "mods") { Download = false, Required = false, Title = "Local Mods" };

        var gzlV1 = WriteSchema5Package(staging, id, "1.0.0", "x86_64-pc-windows-msvc", [reqSlot, optSlot, opt2Slot, localSlot]);
        var origin = new AppOrigin("github.com/gizlet/dlc-game", 42, "v1.0.0");

        // Initial install passes only required hosted pack (optional DLCs omitted, download=false skipped).
        var installed = library.Install(gzlV1, origin, [new AssetInput("base", "base", reqPack.Size, reqPack.Sha256, FilePath: reqPack.Path)], _ => false);
        Assert.Equal(["base"], installed.InstalledHostedAssets().Order().ToList());
        Assert.True(File.Exists(Path.Combine(installed.Directory, "base", "core.dat")));
        Assert.False(File.Exists(Path.Combine(installed.Directory, "packs", "hd", "tex", "hi.png")));
        Assert.Single(installed.Origin!.Assets!);

        // Install optional DLC on demand.
        library.InstallAsset(id, "hd-pack", optPack.Path, _ => false);
        var afterAdd = library.Find(id)!;
        Assert.Equal(["base", "hd-pack"], afterAdd.InstalledHostedAssets().Order().ToList());
        Assert.True(File.Exists(Path.Combine(afterAdd.Directory, "packs", "hd", "tex", "hi.png")));
        Assert.Equal(2, afterAdd.Origin!.Assets!.Count);

        // External bindings & user-assets outside <pkg_dir> survive hot updates.
        var bindingsStore = new AssetBindingsStore(layout.AssetBindings);
        bindingsStore.SetBinding(id, "mods", new AssetBinding { Mode = AssetBindingMode.Manual, Kind = AssetKind.Dir, Path = temp.Combine("my-mods") });

        // Hot update to v1.1.0 reusing base + hd-pack while NOT installing unchecked ost!
        var gzlV2 = WriteSchema5Package(staging, id, "1.1.0", "x86_64-pc-windows-msvc", [reqSlot, optSlot, opt2Slot, localSlot]);
        var updated = library.Install(gzlV2, origin with { Tag = "v1.1.0" }, [
            new AssetInput("base", "base", reqPack.Size, reqPack.Sha256, Reuse: true),
            new AssetInput("hd-pack", "packs/hd", optPack.Size, optPack.Sha256, Reuse: true),
        ], _ => false);
        Assert.Equal("1.1.0", updated.Manifest.Version);
        Assert.Equal(["base", "hd-pack"], updated.InstalledHostedAssets().Order().ToList());
        Assert.False(File.Exists(Path.Combine(updated.Directory, "packs", "ost", "music", "theme.ogg")));
        Assert.True(bindingsStore.ForApp(id).ContainsKey("mods"));

        // Removing required asset is refused with GizletError.AssetRequired.
        var reqErr = Assert.Throws<GizletException>(() => library.RemoveAsset(id, "base", _ => false));
        Assert.Equal(GizletError.AssetRequired, reqErr.Error);

        // Removing optional DLC deletes its files & empty parent dirs via .CHECKSUMS while keeping base app.
        library.RemoveAsset(id, "hd-pack", _ => false);
        var afterRemove = library.Find(id)!;
        Assert.Equal(["base"], afterRemove.InstalledHostedAssets().Order().ToList());
        Assert.False(File.Exists(Path.Combine(afterRemove.Directory, "packs", "hd", "tex", "hi.png")));
        Assert.False(Directory.Exists(Path.Combine(afterRemove.Directory, "packs")));
        Assert.True(File.Exists(Path.Combine(afterRemove.Directory, "base", "core.dat")));
        Assert.Single(afterRemove.Origin!.Assets!);
    }

    // --- 3. CompiledRuleTree: Offset Tables, SHA-256, Aho-Corasick, Anchors & .zip ROMs --------

    [Fact]
    public void CompiledRuleTreeMatchesOffsetTablesSha256AhoCorasickZipRomsAndRejectsMaliciousZips()
    {
        // Build rules matching real Schema 5 patterns: GBA offset 0xAC, NES exact size + sha256, PSP 64K contains.
        var nesBytes = new byte[4096];
        "NES\x1aSUPER-MARIO"u8.CopyTo(nesBytes);
        var nesSha = Sha(nesBytes);

        var gbaBytes = new byte[512];
        "A2CJ"u8.CopyTo(gbaBytes.AsSpan(0xAC));

        var pspBytes = new byte[60_000];
        "ULJM-05066"u8.CopyTo(pspBytes.AsSpan(0xC800));

        var tree = CompiledRuleTree.Compile([
            new RuleSource("io.gizlet.gba-aria", "rom", AssetKind.File, [
                new AssetDetectRule
                {
                    Extensions = [".gba"],
                    Checks = [new AssetCheck { Offset = 0xAC, EqualsValues = ["A2CJ", "A2CE"] }],
                },
            ]),
            new RuleSource("io.gizlet.nes-smb", "rom", AssetKind.File, [
                new AssetDetectRule
                {
                    Extensions = [".nes"],
                    Sha256 = [nesSha],
                    Checks = [new AssetCheck { MinBytes = nesBytes.Length, MaxBytes = nesBytes.Length }],
                },
            ]),
            new RuleSource("io.gizlet.psp-mhp", "rom", AssetKind.File, [
                new AssetDetectRule
                {
                    Extensions = [".iso"],
                    Checks = [new AssetCheck { Contains = "ULJM-05066", HeadBytes = 65536 }],
                },
            ]),
        ]);

        var romsDir = temp.Combine("roms");
        Directory.CreateDirectory(romsDir);
        var nesPath = Path.Combine(romsDir, "SuperMario.NES");
        File.WriteAllBytes(nesPath, nesBytes);
        var pspPath = Path.Combine(romsDir, "MHP.ISO");
        File.WriteAllBytes(pspPath, pspBytes);

        // Single-ROM .zip with uppercase .GBA extension inside!
        var zipPath = Path.Combine(romsDir, "AriaOfSorrow.zip");
        File.WriteAllBytes(zipPath, CreateZip(("AriaOfSorrow.GBA", gbaBytes, 0u)));
        var zipBeforeHash = Sha(File.ReadAllBytes(zipPath));

        var nesHit = Assert.Single(tree.MatchFile(nesPath, TestContext.Current.CancellationToken));
        Assert.Equal("io.gizlet.nes-smb", nesHit.Rule.AppId);
        Assert.Null(nesHit.ZipEntry);

        var pspHit = Assert.Single(tree.MatchFile(pspPath, TestContext.Current.CancellationToken));
        Assert.Equal("io.gizlet.psp-mhp", pspHit.Rule.AppId);

        var zipHit = Assert.Single(tree.MatchFile(zipPath, TestContext.Current.CancellationToken));
        Assert.Equal("io.gizlet.gba-aria", zipHit.Rule.AppId);
        Assert.Equal("AriaOfSorrow.GBA", zipHit.ZipEntry);
        Assert.Equal(zipBeforeHash, Sha(File.ReadAllBytes(zipPath))); // Source .zip untouched!

        // Multi-ROM .zip rejected.
        var multiZip = Path.Combine(romsDir, "multi.zip");
        File.WriteAllBytes(multiZip, CreateZip(("a.gba", gbaBytes, 0u), ("b.gba", gbaBytes, 0u)));
        Assert.Empty(tree.MatchFile(multiZip, TestContext.Current.CancellationToken));

        // Nested .zip rejected.
        var nestedZip = Path.Combine(romsDir, "nested.zip");
        File.WriteAllBytes(nestedZip, CreateZip(("inner.zip", File.ReadAllBytes(zipPath), 0u), ("a.gba", gbaBytes, 0u)));
        Assert.Empty(tree.MatchFile(nestedZip, TestContext.Current.CancellationToken));

        // Symlink inside .zip (Unix mode 0120000 = 0xA000) rejected.
        var symlinkZip = Path.Combine(romsDir, "symlink.zip");
        File.WriteAllBytes(symlinkZip, CreateZip(("link.gba", gbaBytes, 0xA1FF0000u)));
        Assert.Empty(tree.MatchFile(symlinkZip, TestContext.Current.CancellationToken));
    }

    // --- 4. Steam VDF/ACF Parsing & Manual Scanner with Anchors / Symlinks / Sensitive Dirs ----

    [Fact]
    public void SteamLibraryLocatorParsesModernAndLegacyVdfAndAppManifests()
    {
        var steamRoot = temp.Combine("Steam");
        var lib2Root = temp.Combine("SteamLib2");
        Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps", "common", "Undertale"));
        Directory.CreateDirectory(Path.Combine(lib2Root, "steamapps", "common", "Stardew Valley"));

        var vdf = $$"""
        "libraryfolders"
        {
            "0"
            {
                "path"      "{{steamRoot.Replace("\\", "\\\\")}}"
                "apps"
                {
                    "391540"    "123456"
                }
            }
            "1"     "{{lib2Root.Replace("\\", "\\\\")}}"
        }
        """;
        File.WriteAllText(Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"), vdf);

        File.WriteAllText(Path.Combine(steamRoot, "steamapps", "appmanifest_391540.acf"), """
        "AppState"
        {
            "appid"         "391540"
            "installdir"    "Undertale"
        }
        """);
        File.WriteAllText(Path.Combine(lib2Root, "steamapps", "appmanifest_413150.acf"), """
        "AppState"
        {
            "appid"         "413150"
            "installdir"    "Stardew Valley"
        }
        """);

        var discovery = SteamLibraryLocator.Discover([steamRoot]);
        Assert.Equal(2, discovery.CommonRoots.Count);
        Assert.Equal(Path.GetFullPath(Path.Combine(steamRoot, "steamapps", "common", "Undertale")), discovery.AppInstallDirs[391540]);
        Assert.Equal(Path.GetFullPath(Path.Combine(lib2Root, "steamapps", "common", "Stardew Valley")), discovery.AppInstallDirs[413150]);
    }

    [Fact]
    public void PathSafetyBlocksSensitiveDirectoriesAndScannerSkipsForbiddenAndSymlinks()
    {
        Assert.True(PathSafety.IsForbiddenPath("/"));
        Assert.True(PathSafety.IsForbiddenPath(@"C:\"));
        Assert.True(PathSafety.IsForbiddenPath(@"C:\", allowNonSystemDriveRoot: true));
        Assert.False(PathSafety.IsForbiddenPath(@"E:\", allowNonSystemDriveRoot: true));
        Assert.True(PathSafety.IsForbiddenPath(@"E:\", allowNonSystemDriveRoot: false));
        Assert.True(PathSafety.IsForbiddenPath(@"C:\Windows\System32"));
        Assert.True(PathSafety.IsForbiddenPath("/System/Library"));
        Assert.True(PathSafety.IsForbiddenPath("/etc/passwd"));
        Assert.True(PathSafety.IsForbiddenPath("/usr/bin"));
        Assert.True(PathSafety.IsForbiddenPath(@"C:\Users\alice", userProfileOverride: @"C:\Users\alice"));
        Assert.False(PathSafety.IsForbiddenPath(@"C:\Users\alice\Games", userProfileOverride: @"C:\Users\alice"));
        Assert.True(PathSafety.IsForbiddenPath(@"C:\Users\alice\.ssh", userProfileOverride: @"C:\Users\alice"));
        Assert.True(PathSafety.IsForbiddenPath(@"C:\Users\alice\AppData\Roaming\Secret", userProfileOverride: @"C:\Users\alice"));
        Assert.True(PathSafety.IsForbiddenPath("/tmp/work/node_modules/pkg"));
        Assert.True(PathSafety.IsForbiddenPath("/tmp/work/.git/objects"));
        Assert.True(PathSafety.IsForbiddenPath(@"D:\$Recycle.Bin\x"));

        // Create scan root containing: (1) valid game inside depth <= 5, (2) decoy inside node_modules, (3) symlink to external folder.
        var scanRoot = temp.Combine("tf2");
        var validDir = Path.Combine(scanRoot, "ports", "gtasa_zh");
        Directory.CreateDirectory(Path.Combine(validDir, "assets", "Fonts"));
        File.WriteAllText(Path.Combine(validDir, "libGTASA.so"), "elf-data");
        File.WriteAllText(Path.Combine(validDir, "CINFO.BIN"), "cinfo");
        File.WriteAllText(Path.Combine(validDir, "assets", "Fonts", "GTALICENSE-REGULAR.TTF"), "font");

        var forbiddenDir = Path.Combine(scanRoot, "node_modules", "gtasa_decoy");
        Directory.CreateDirectory(Path.Combine(forbiddenDir, "assets", "Fonts"));
        File.WriteAllText(Path.Combine(forbiddenDir, "libGTASA.so"), "elf-data");
        File.WriteAllText(Path.Combine(forbiddenDir, "CINFO.BIN"), "cinfo");
        File.WriteAllText(Path.Combine(forbiddenDir, "assets", "Fonts", "GTALICENSE-REGULAR.TTF"), "font");

        var outside = temp.Combine("outside-secret");
        Directory.CreateDirectory(Path.Combine(outside, "assets", "Fonts"));
        File.WriteAllText(Path.Combine(outside, "libGTASA.so"), "elf-data");
        File.WriteAllText(Path.Combine(outside, "CINFO.BIN"), "cinfo");
        File.WriteAllText(Path.Combine(outside, "assets", "Fonts", "GTALICENSE-REGULAR.TTF"), "font");
        var symlinkPath = Path.Combine(scanRoot, "ports", "linked_gta");
        Directory.CreateSymbolicLink(symlinkPath, outside);

        var catalog = new AssetRulesCatalog
        {
            Schema = AssetRulesCatalog.CurrentSchema,
            Entries = [
                new AssetRuleEntry
                {
                    Id = "io.gizlet.pm-gta-sa",
                    Asset = "gamedata",
                    Kind = AssetKind.Dir,
                    Detect = [new AssetDetectRule
                    {
                        Dirs = ["gtasa_zh", "linked_gta"],
                        Files = ["libGTASA.so", "CINFO.BIN", "assets/Fonts/GTALICENSE-REGULAR.TTF"],
                    }],
                },
            ],
        };

        var layout = new DataLayout(temp.Combine("layout"));
        var indexStore = new AssetIndexStore(layout.AssetIndex);
        var bindingsStore = new AssetBindingsStore(layout.AssetBindings);
        var result = AssetScanner.ScanManual([scanRoot], [], catalog, [], indexStore, bindingsStore, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, result.VolumesScanned);
        Assert.Equal(1, result.MatchesFound);
        var index = indexStore.Read();
        var vol = Assert.Single(index.Volumes.Values);
        var match = Assert.Single(vol.Matches["io.gizlet.pm-gta-sa"]["gamedata"]);
        Assert.Equal(Path.GetFullPath(validDir), match.Path);
    }

    // --- 5. Manual/Unpacked Preservation, RomCache, Launch Env, Safe Unbind & AssetImport -------

    [Fact]
    public void BindingsPreserveManualAndUnpackedRomCachePrunesOldAndUnbindPreservesSourceFiles()
    {
        var layout = new DataLayout(temp.Combine("data"));
        var library = new AppLibrary(layout, X64);
        var indexStore = new AssetIndexStore(layout.AssetIndex);
        var bindingsStore = new AssetBindingsStore(layout.AssetBindings);

        var id = "io.gizlet.combo";
        var dirSlot = new ManifestAsset("game-data", "content") { Kind = AssetKind.Dir, Download = false, Required = true };
        var romSlot = new ManifestAsset("rom", "rom/game.gba")
        {
            Kind = AssetKind.File,
            Download = false,
            Required = true,
            Detect = [new AssetDetectRule { Extensions = [".gba"] }],
        };
        var gzl = WriteSchema5Package(temp.Combine("pkgs"), id, "1.0.0", "x86_64-pc-windows-msvc", [dirSlot, romSlot]);
        var app = library.Install(gzl, origin: null, assets: [], _ => false);

        // Create external source directory & .zip ROM.
        var externalDataDir = temp.Combine("external-game");
        Directory.CreateDirectory(externalDataDir);
        var sentinelFile = Path.Combine(externalDataDir, "precious.pak");
        File.WriteAllText(sentinelFile, "DO NOT DELETE");

        var romZip1 = temp.Combine("game-v1.zip");
        File.WriteAllBytes(romZip1, CreateZip(("mario.gba", "GBA-ROM-V1"u8.ToArray(), 0u)));

        // Bind manually (rejecting forbidden path first).
        Assert.Equal(GizletError.SensitivePathForbidden,
            Assert.Throws<GizletException>(() => AssetMountService.BindManual(app, dirSlot, "/etc", bindingsStore)).Error);

        AssetMountService.BindManual(app, dirSlot, externalDataDir, bindingsStore);
        AssetMountService.BindManual(app, romSlot, romZip1, bindingsStore);

        // Put a different auto candidate in asset-index.json and verify ApplyCachedMatches NEVER overwrites manual!
        var otherDir = temp.Combine("other-auto");
        Directory.CreateDirectory(otherDir);
        indexStore.Update(_ => new AssetIndexFile
        {
            Volumes = new Dictionary<string, AssetVolumeIndex>(StringComparer.Ordinal)
            {
                ["uuid:1111-2222"] = new AssetVolumeIndex
                {
                    Label = "TF2",
                    Root = otherDir,
                    ScannedAt = 100,
                    Matches = new Dictionary<string, Dictionary<string, List<AssetIndexMatch>>>(StringComparer.Ordinal)
                    {
                        [id] = new Dictionary<string, List<AssetIndexMatch>>(StringComparer.Ordinal)
                        {
                            ["game-data"] = [new AssetIndexMatch { Path = otherDir }],
                        },
                    },
                },
            },
        });
        AssetScanner.ApplyCachedMatches(app.Manifest, indexStore.Read(), bindingsStore);
        Assert.Equal(AssetBindingMode.Manual, bindingsStore.ForApp(id)["game-data"].Mode);
        Assert.Equal(Path.GetFullPath(externalDataDir), bindingsStore.ForApp(id)["game-data"].Path);

        // PrepareForLaunch mounts dir & extracts .zip ROM into rom-cache, and injects env vars!
        var envSlots = AssetMountService.PrepareForLaunch(app, layout, bindingsStore, indexStore, DefaultAssetMounter.Instance, TestContext.Current.CancellationToken);
        Assert.Equal(2, envSlots.Count);
        var profileId = new Profiles.ProfileStore(layout).Current("Player").Id;
        var env = AppLaunch.Environment(app, profileId, layout, "en", boundAssets: envSlots);
        Assert.True(env.ContainsKey(AppLaunch.AssetsJsonEnvVar));
        Assert.Equal(Path.Combine(app.Directory, "content"), env["GIZLET_ASSET_GAME_DATA_PATH"]);
        Assert.Equal(Path.Combine(app.Directory, "rom", "game.gba"), env["GIZLET_ASSET_ROM_PATH"]);
        Assert.Equal("DO NOT DELETE", File.ReadAllText(Path.Combine(app.Directory, "content", "precious.pak")));
        Assert.Equal("GBA-ROM-V1", File.ReadAllText(Path.Combine(app.Directory, "rom", "game.gba")));

        // Verify RomCache prunes old cached file when binding changes to a newer .zip (keeping latest 1 per slot).
        var romCacheDir = layout.RomCache(id);
        var firstCachedGba = Assert.Single(Directory.GetFiles(romCacheDir, "*.gba"));
        var romZip2 = temp.Combine("game-v2.zip");
        File.WriteAllBytes(romZip2, CreateZip(("mario.gba", "GBA-ROM-V2"u8.ToArray(), 0u)));
        AssetMountService.BindManual(app, romSlot, romZip2, bindingsStore);
        AssetMountService.PrepareForLaunch(app, layout, bindingsStore, indexStore, DefaultAssetMounter.Instance, TestContext.Current.CancellationToken);
        var secondCachedGba = Assert.Single(Directory.GetFiles(romCacheDir, "*.gba"));
        Assert.NotEqual(firstCachedGba, secondCachedGba);
        Assert.False(File.Exists(firstCachedGba));
        Assert.Equal("GBA-ROM-V2", File.ReadAllText(Path.Combine(app.Directory, "rom", "game.gba")));

        // Verify RomCache.ClearSlot cleanly removes read-only cached ROM files (Windows FileAttributes.ReadOnly).
        RomCache.ClearSlot(layout, id, "rom");
        Assert.False(File.Exists(secondCachedGba));
        AssetMountService.PrepareForLaunch(app, layout, bindingsStore, indexStore, DefaultAssetMounter.Instance, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(secondCachedGba));

        // Unbind & uninstall MUST NEVER touch external source files!
        AssetMountService.Unbind(layout, app, "game-data", bindingsStore, DefaultAssetMounter.Instance);
        Assert.True(File.Exists(sentinelFile));
        Assert.Equal("DO NOT DELETE", File.ReadAllText(sentinelFile));
        Assert.False(Directory.Exists(Path.Combine(app.Directory, "content")));

        // Re-bind and uninstall the whole app; SafeDeleteDirectory must still preserve external source!
        AssetMountService.BindManual(app, dirSlot, externalDataDir, bindingsStore);
        AssetMountService.PrepareForLaunch(app, layout, bindingsStore, indexStore, DefaultAssetMounter.Instance, TestContext.Current.CancellationToken);
        library.Uninstall(id, _ => false);
        Assert.True(File.Exists(sentinelFile));
        Assert.Equal("DO NOT DELETE", File.ReadAllText(sentinelFile));

        // Offline detection when bound file disappears.
        var app2 = library.Install(gzl, origin: null, assets: [], _ => false);
        File.Delete(romZip2);
        var resolved = AssetMountService.ResolveSlots(app2, bindingsStore, indexStore);
        var romResolved = resolved.Single(r => r.Slot.Name == "rom");
        Assert.Equal(AssetSlotStatus.Offline, romResolved.Status);
        Assert.Equal(GizletError.AssetSlotOffline,
            Assert.Throws<GizletException>(() => AssetMountService.PrepareForLaunch(app2, layout, bindingsStore, indexStore, DefaultAssetMounter.Instance)).Error);

        // AssetImport imports a .zip into device/user-assets/<id>/<name>/ as Mode = "unpacked" (preserved on rescan).
        var importZip = temp.Combine("import-dir.zip");
        File.WriteAllBytes(importZip, CreateZip(("levels/map1.bin", "MAP"u8.ToArray(), 0u)));
        var unpackedBinding = AssetImport.ImportArchive(layout, id, dirSlot, importZip, TestContext.Current.CancellationToken);
        Assert.Equal(AssetBindingMode.Unpacked, unpackedBinding.Mode);
        Assert.True(File.Exists(Path.Combine(unpackedBinding.Path, "levels", "map1.bin")));
        bindingsStore.SetBinding(id, dirSlot.Name, unpackedBinding);
        AssetScanner.ApplyCachedMatches(app2.Manifest, indexStore.Read(), bindingsStore);
        Assert.Equal(AssetBindingMode.Unpacked, bindingsStore.ForApp(id)["game-data"].Mode);
    }

    // --- 6. Local asset-rules.json v2 (schema: 2, offline, installed vs external, pruning) ------

    [Fact]
    public void AssetRulesCatalogMissingSchemaDecodesToZeroAndRejectsNonV2OrCorruptFiles()
    {
        // Missing `schema` MUST decode to 0 (NOT 2).
        var missingSchema = JsonSerializer.Deserialize<AssetRulesCatalog>("""{"updated_at":"2026-12-19T00:00:00Z","entries":[]}""", JsonFile.Options)!;
        Assert.Equal(0, missingSchema.Schema);
        Assert.False(missingSchema.IsCurrentSchema);

        // Omitted `source` in schema: 2 defaults to "external" and serializes explicitly.
        var parsedOk = AssetRulesStore.TryParse(
            """{"schema":2,"updated_at":"2026-12-19T00:00:00Z","entries":[{"repo":"gizlet.io/gizlet/foo","id":"io.gizlet.foo","name":"Foo","asset":"rom","kind":"file","mount":"rom/foo.gba","required":true,"download":false,"detect":[{"extensions":[".gba"],"checks":[{"min_bytes":16}]}]}]}"""u8,
            out var parsed);
        Assert.True(parsedOk);
        Assert.Equal(2, parsed.Schema);
        var entry = Assert.Single(parsed.Entries);
        Assert.Equal(AssetRuleSource.External, entry.Source);

        var serialized = JsonNode.Parse(JsonSerializer.Serialize(parsed, JsonFile.Options))!.AsObject();
        Assert.Equal(2, serialized["schema"]!.GetValue<int>());
        Assert.Equal("2026-12-19T00:00:00Z", serialized["updated_at"]!.GetValue<string>());
        Assert.Null(serialized["generated_at"]);
        var entryObj = serialized["entries"]!.AsArray()[0]!.AsObject();
        Assert.Equal("external", entryObj["source"]!.GetValue<string>());
        var checkObj = entryObj["detect"]!.AsArray()[0]!.AsObject()["checks"]!.AsArray()[0]!.AsObject();
        Assert.Null(checkObj["effective_head_bytes"]);

        // Invalid / corrupt / non-v2 payloads return empty catalog from Read() without mutating disk.
        var layout = new DataLayout(temp.Combine("rules-invalid"));
        var store = new AssetRulesStore(layout.AssetRules);
        var metaPath = Path.Combine(layout.Store, AssetRulesStore.LegacyMetaFileName);
        var etagPath = Path.Combine(layout.Store, AssetRulesStore.LegacyEtagFileName);
        Assert.Empty(store.Read().Entries);
        Assert.False(Directory.Exists(layout.Store));

        string[] badPayloads =
        [
            "{not-json",
            "null",
            "[]",
            """{"entries":[{"id":"io.gizlet.a","asset":"rom","detect":[{"extensions":[".gba"]}]}]}""",
            """{"schema":0,"entries":[{"id":"io.gizlet.a","asset":"rom","detect":[{"extensions":[".gba"]}]}]}""",
            """{"schema":1,"entries":[{"id":"io.gizlet.a","asset":"rom","detect":[{"extensions":[".gba"]}]}]}""",
            """{"schema":3,"entries":[{"id":"io.gizlet.a","asset":"rom","detect":[{"extensions":[".gba"]}]}]}""",
            """{"schema":"2","entries":[]}""",
            """{"schema":2,"updated_at":123,"entries":[]}""",
            """{"schema":2,"entries":null}""",
            """{"schema":2,"entries":[null]}""",
            """{"schema":2,"entries":[{"source":"bogus","id":"io.gizlet.a","asset":"rom"}]}""",
            """{"schema":2,"entries":[{"source":null,"id":"io.gizlet.a","asset":"rom"}]}""",
        ];
        Directory.CreateDirectory(layout.Store);
        File.WriteAllText(metaPath, """{"etag":"\"v1\""}""");
        File.WriteAllText(etagPath, "\"v1\"");
        foreach (var bad in badPayloads)
        {
            File.WriteAllText(layout.AssetRules, bad);
            var read = store.Read();
            Assert.Equal(2, read.Schema);
            Assert.Empty(read.Entries);
            Assert.True(File.Exists(metaPath));
            Assert.True(File.Exists(etagPath));
        }

        // SyncLocalRules migrates legacy/corrupt file to schema: 2 and deletes legacy sidecars.
        var migrated = store.SyncLocalRules([], new DateTimeOffset(2026, 12, 19, 1, 2, 3, TimeSpan.Zero));
        Assert.True(migrated.Written);
        Assert.True(migrated.MigratedFromLegacySchema);
        Assert.True(migrated.RemovedLegacyMetadata);
        Assert.False(migrated.WasValidV2Before);
        Assert.Equal("2026-12-19T01:02:03Z", migrated.Catalog.UpdatedAt);
        Assert.Empty(migrated.Catalog.Entries);
        Assert.False(File.Exists(metaPath));
        Assert.False(File.Exists(etagPath));
        Assert.Empty(Directory.GetFiles(layout.Store, "*.tmp"));

        // Second sync with unchanged content is a strict no-op (no write, same updated_at & mtime).
        var sentinelTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(layout.AssetRules, sentinelTime);
        var noop = store.SyncLocalRules([], new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        Assert.False(noop.Written);
        Assert.False(noop.MigratedFromLegacySchema);
        Assert.False(noop.RemovedLegacyMetadata);
        Assert.True(noop.WasValidV2Before);
        Assert.Equal("2026-12-19T01:02:03Z", noop.Catalog.UpdatedAt);
        Assert.Equal(sentinelTime, File.GetLastWriteTimeUtc(layout.AssetRules));

        // Leftover legacy .etag alongside valid schema: 2 is deleted without rewriting asset-rules.json.
        File.WriteAllText(etagPath, "\"stale\"");
        var cleaned = store.SyncLocalRules([], new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero));
        Assert.False(cleaned.Written);
        Assert.True(cleaned.RemovedLegacyMetadata);
        Assert.False(File.Exists(etagPath));
        Assert.Equal(sentinelTime, File.GetLastWriteTimeUtc(layout.AssetRules));
    }

    [Fact]
    public void AssetRulesStoreSyncUpsertRemovePreserveExternalSortDeterministicallyAndOverrideInstalled()
    {
        var layout = new DataLayout(temp.Combine("rules-sync"));
        var store = new AssetRulesStore(layout.AssetRules);

        static InstalledApp MakeApp(string id, string kind, int schema, string? repo, params ManifestAsset[] assets) =>
            new(
                new PackageManifest
                {
                    Schema = schema,
                    Kind = kind,
                    Id = id,
                    Name = $"Name {id}",
                    Names = new Dictionary<string, string>(StringComparer.Ordinal) { ["zh-CN"] = $"中文 {id}", ["en"] = $"EN {id}" },
                    Version = "1.0.0",
                    Target = "x86_64-pc-windows-msvc",
                    Tier = "full",
                    Entry = "app.exe",
                    Assets = assets,
                },
                $"/virtual/{id}",
                repo is null ? null : new AppOrigin(repo, 1, "v1.0.0"));

        var gbaSlot = new ManifestAsset("rom", "rom/game.gba") { Kind = AssetKind.File, Download = false, Required = true, Detect = [new AssetDetectRule { Extensions = [".gba"] }] };
        var noDetectSlot = new ManifestAsset("extra", "extra") { Kind = AssetKind.Dir, Download = false, Required = false, Detect = [] };
        var dirSlot = new ManifestAsset("data", "data") { Kind = AssetKind.Dir, Download = false, Required = true, Detect = [new AssetDetectRule { Files = ["game.pak"] }] };

        // Seed schema: 2 with external entries (including one colliding with (io.gizlet.b, rom) and one omitting `source`).
        Directory.CreateDirectory(layout.Store);
        File.WriteAllText(layout.AssetRules, """
        {
          "schema": 2,
          "updated_at": "2026-12-18T00:00:00Z",
          "entries": [
            {
              "source": "external",
              "repo": "gizlet.io/gizlet/b-ext",
              "id": "io.gizlet.b",
              "name": "B External",
              "asset": "rom",
              "kind": "file",
              "mount": "rom/ext.gb",
              "required": true,
              "download": false,
              "detect": [{ "extensions": [".gb"] }]
            },
            {
              "repo": "gizlet.io/gizlet/z-ext",
              "id": "io.gizlet.z",
              "name": "Z External",
              "asset": "rom",
              "kind": "file",
              "mount": "rom/z.nes",
              "required": true,
              "download": false,
              "detect": [{ "extensions": [".nes"] }]
            }
          ]
        }
        """);

        var appB = MakeApp("io.gizlet.b", "app", 5, "gizlet.io/gizlet/b", gbaSlot, noDetectSlot);
        var svcA = MakeApp("io.gizlet.a", "service", 5, "gizlet.io/gizlet/a", dirSlot);
        var oldSchema4 = MakeApp("io.gizlet.old", "app", 4, "gizlet.io/gizlet/old", gbaSlot);
        var runtimePkg = MakeApp("io.gizlet.rt", "runtime", 5, "gizlet.io/gizlet/rt", gbaSlot);

        var t1 = new DateTimeOffset(2026, 12, 19, 2, 0, 0, TimeSpan.Zero);
        var synced = store.SyncLocalRules([appB, svcA, oldSchema4, runtimePkg], t1);
        Assert.True(synced.Written);
        Assert.False(synced.MigratedFromLegacySchema);

        // Expect exact deterministic order: (id, asset, source) Ordinal. Schema 4, runtime, and empty-detect excluded.
        Assert.Equal(
            [
                ("io.gizlet.a", "data", "installed"),
                ("io.gizlet.b", "rom", "external"),
                ("io.gizlet.b", "rom", "installed"),
                ("io.gizlet.z", "rom", "external"),
            ],
            synced.Catalog.Entries.Select(e => (e.Id, e.Asset, e.Source)).ToArray());

        // Names are serialized in ordinal key order and every entry writes explicit `source`.
        var rawJson = JsonNode.Parse(File.ReadAllText(layout.AssetRules))!.AsObject();
        var rawEntries = rawJson["entries"]!.AsArray();
        Assert.All(rawEntries, node => Assert.True(node!.AsObject().ContainsKey("source")));
        Assert.Equal("external", rawEntries[3]!.AsObject()["source"]!.GetValue<string>());
        Assert.Equal(["en", "zh-CN"], rawEntries[0]!.AsObject()["names"]!.AsObject().Select(kv => kv.Key).ToArray());

        // `installed` MUST override `external` for the same (id, asset) even when sorted `external` first!
        var sources = CompiledRuleTree.CollectSources(synced.Catalog, installedManifests: null);
        var bSource = Assert.Single(sources, s => s.AppId == "io.gizlet.b" && s.SlotName == "rom");
        Assert.Equal([".gba"], bSource.Detect.Single().Extensions);

        // Non-v2 catalogs are ignored by CollectSources.
        var staleCatalog = synced.Catalog with { Schema = 1 };
        Assert.Empty(CompiledRuleTree.CollectSources(staleCatalog, installedManifests: null));

        // Upsert replacing io.gizlet.b with no detect removes its installed entry while keeping external!
        var appBNoDetect = MakeApp("io.gizlet.b", "app", 5, "gizlet.io/gizlet/b", noDetectSlot);
        var updated = store.UpsertInstalledRules(appBNoDetect, now: t1.AddMinutes(1));
        Assert.True(updated.Written);
        Assert.Equal(
            [
                ("io.gizlet.a", "data", "installed"),
                ("io.gizlet.b", "rom", "external"),
                ("io.gizlet.z", "rom", "external"),
            ],
            updated.Catalog.Entries.Select(e => (e.Id, e.Asset, e.Source)).ToArray());

        // Re-upsert with identical content is a no-op.
        var same = store.UpsertInstalledRules(appBNoDetect, now: t1.AddMinutes(2));
        Assert.False(same.Written);

        // RemoveInstalledRules removes only `installed` entries; re-add appB first to verify collision behavior.
        store.UpsertInstalledRules(appB, now: t1.AddMinutes(3));
        var removedB = store.RemoveInstalledRules("io.gizlet.b", now: t1.AddMinutes(4));
        Assert.True(removedB.Written);
        var remainingB = Assert.Single(removedB.Catalog.Entries, e => e.Id == "io.gizlet.b");
        Assert.Equal("external", remainingB.Source);
        Assert.Equal([".gb"], CompiledRuleTree.CollectSources(removedB.Catalog, null).Single(s => s.AppId == "io.gizlet.b").Detect.Single().Extensions);
    }

    [Fact]
    public void AppLibraryInstallUpdateUninstallSyncRulesMigrateLegacyAndPruneStaleIndex()
    {
        var layout = new DataLayout(temp.Combine("lib-rules"));
        var library = new AppLibrary(layout, X64);
        var rulesStore = new AssetRulesStore(layout.AssetRules);
        var indexStore = new AssetIndexStore(layout.AssetIndex);

        var romV1 = new ManifestAsset("rom", "rom/a.gba") { Kind = AssetKind.File, Download = false, Required = true, Detect = [new AssetDetectRule { Extensions = [".gba"] }] };
        var romV2 = new ManifestAsset("rom", "rom/a.gba") { Kind = AssetKind.File, Download = false, Required = true, Detect = [] };
        var romB = new ManifestAsset("rom", "rom/b.gba") { Kind = AssetKind.File, Download = false, Required = true, Detect = [new AssetDetectRule { Extensions = [".gba"] }] };

        var pkgDir = temp.Combine("lib-pkgs");
        var pkgAV1 = WriteSchema5Package(Path.Combine(pkgDir, "a1"), "io.gizlet.a", "1.0.0", "x86_64-pc-windows-msvc", [romV1]);
        var pkgAV2 = WriteSchema5Package(Path.Combine(pkgDir, "a2"), "io.gizlet.a", "2.0.0", "x86_64-pc-windows-msvc", [romV2]);
        var pkgB = WriteSchema5Package(Path.Combine(pkgDir, "b1"), "io.gizlet.b", "1.0.0", "x86_64-pc-windows-msvc", [romB]);

        // Install A -> asset-rules.json created with schema: 2 and A's installed entry.
        library.Install(pkgAV1, new AppOrigin("gizlet.io/gizlet/a", 1, "v1.0.0"), assets: [], _ => false);
        var afterA = rulesStore.Read();
        var entryA = Assert.Single(afterA.Entries);
        Assert.Equal("installed", entryA.Source);
        Assert.Equal("gizlet.io/gizlet/a", entryA.Repo);
        Assert.Equal("io.gizlet.a", entryA.Id);

        // Simulate legacy schema: 1 downgrade on disk + stale sidecars + stale index entry for uninstalled app C.
        var metaPath = Path.Combine(layout.Store, AssetRulesStore.LegacyMetaFileName);
        var etagPath = Path.Combine(layout.Store, AssetRulesStore.LegacyEtagFileName);
        File.WriteAllText(layout.AssetRules, """{"schema":1,"entries":[{"id":"io.gizlet.c","asset":"rom","detect":[{"extensions":[".gba"]}]}]}""");
        File.WriteAllText(metaPath, """{"etag":"\"old\""}""");
        File.WriteAllText(etagPath, "\"old\"");
        indexStore.Update(_ => new AssetIndexFile
        {
            Volumes = new Dictionary<string, AssetVolumeIndex>(StringComparer.Ordinal)
            {
                ["path:/vol"] = new AssetVolumeIndex
                {
                    Label = "VOL",
                    Root = "/vol",
                    ScannedAt = 1,
                    Matches = new Dictionary<string, Dictionary<string, List<AssetIndexMatch>>>(StringComparer.Ordinal)
                    {
                        ["io.gizlet.a"] = new() { ["rom"] = [new AssetIndexMatch { Path = "/vol/a.gba" }] },
                        ["io.gizlet.b"] = new() { ["rom"] = [new AssetIndexMatch { Path = "/vol/b.gba" }] },
                        ["io.gizlet.c"] = new() { ["rom"] = [new AssetIndexMatch { Path = "/vol/c.gba" }] },
                    },
                },
            },
        });

        // Installing B migrates schema: 1 -> 2, retains already-installed A alongside B, removes legacy files, and prunes stale C.
        library.Install(pkgB, new AppOrigin("gizlet.io/gizlet/b", 2, "v1.0.0"), assets: [], _ => false);
        Assert.False(File.Exists(metaPath));
        Assert.False(File.Exists(etagPath));
        Assert.Equal(["io.gizlet.a", "io.gizlet.b"], rulesStore.Read().Entries.Select(e => e.Id).ToArray());
        var idxAfterMigrate = indexStore.Read().Volumes["path:/vol"].Matches;
        Assert.True(idxAfterMigrate.ContainsKey("io.gizlet.a"));
        Assert.True(idxAfterMigrate.ContainsKey("io.gizlet.b"));
        Assert.False(idxAfterMigrate.ContainsKey("io.gizlet.c"));

        // Add an external rule for B; update A to drop its detect rule.
        var withExt = rulesStore.Read();
        withExt.Entries.Add(new AssetRuleEntry
        {
            Source = AssetRuleSource.External,
            Repo = "gizlet.io/gizlet/b",
            Id = "io.gizlet.b",
            Name = "B Game",
            Names = new Dictionary<string, string>(StringComparer.Ordinal) { ["zh-CN"] = "B 游戏" },
            Asset = "rom",
            Kind = AssetKind.File,
            Detect = [new AssetDetectRule { Extensions = [".gba"] }],
        });
        JsonFile.Write(layout.AssetRules, withExt);

        library.Install(pkgAV2, new AppOrigin("gizlet.io/gizlet/a", 1, "v2.0.0"), assets: [], _ => false);
        Assert.DoesNotContain(rulesStore.Read().Entries, e => e.Id == "io.gizlet.a");

        // Uninstall A (no external rule) -> A is pruned from asset-index.json.
        library.Uninstall("io.gizlet.a", _ => false);
        Assert.False(indexStore.Read().Volumes["path:/vol"].Matches.ContainsKey("io.gizlet.a"));

        // Uninstall B (has external rule) -> B's installed entry removed, external kept, asset-index.json entry KEPT.
        library.Uninstall("io.gizlet.b", _ => false);
        var afterUninstallB = Assert.Single(rulesStore.Read().Entries);
        Assert.Equal("io.gizlet.b", afterUninstallB.Id);
        Assert.Equal("external", afterUninstallB.Source);
        Assert.True(indexStore.Read().Volumes["path:/vol"].Matches.ContainsKey("io.gizlet.b"));

        // FindMatchedUninstalled surfaces B with localized name and non-empty repo.
        var matched = AssetScanner.FindMatchedUninstalled(rulesStore.Read(), indexStore.Read(), new HashSet<string>(StringComparer.Ordinal));
        var item = Assert.Single(matched);
        Assert.Equal("io.gizlet.b", item.Id);
        Assert.Equal("gizlet.io/gizlet/b", item.Repo);
        Assert.Equal("B 游戏", item.NameIn("zh-CN"));
        Assert.Equal(1, item.MatchedSlotCount);

        // Installed apps and empty-repo entries are excluded.
        Assert.Empty(AssetScanner.FindMatchedUninstalled(rulesStore.Read(), indexStore.Read(), new HashSet<string>(["io.gizlet.b"], StringComparer.Ordinal)));
        var noRepoCatalog = rulesStore.Read() with { Entries = [afterUninstallB with { Repo = "" }] };
        Assert.Empty(AssetScanner.FindMatchedUninstalled(noRepoCatalog, indexStore.Read(), new HashSet<string>(StringComparer.Ordinal)));
    }

    [Fact]
    public void UserDataVolumeReconcilesAssetRulesInMemoryWithoutWriting()
    {
        var cardRoot = temp.Combine("card-p4");
        var appDir = Path.Combine(cardRoot, "apps", "io.gizlet.oncard");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(Path.Combine(appDir, "manifest.json"), """
        {
          "schema": 5,
          "kind": "app",
          "id": "io.gizlet.oncard",
          "name": "On Card",
          "version": "1.0.0",
          "target": "aarch64-unknown-linux-gnu",
          "tier": "lite",
          "entry": "app.sh",
          "assets": [
            {
              "name": "rom",
              "mount": "rom/card.gba",
              "kind": "file",
              "download": false,
              "required": true,
              "detect": [{ "extensions": [".gba"] }]
            }
          ]
        }
        """);
        var storeDir = Path.Combine(cardRoot, "device", "store");
        Directory.CreateDirectory(storeDir);
        var rulesPath = Path.Combine(storeDir, "asset-rules.json");
        const string originalJson = """{"schema":2,"updated_at":"2026-12-10T00:00:00Z","entries":[{"source":"external","repo":"gizlet.io/gizlet/ext","id":"io.gizlet.ext","name":"Ext","asset":"rom","kind":"file","detect":[{"extensions":[".nes"]}]},{"source":"installed","id":"io.gizlet.ghost","asset":"rom","kind":"file","detect":[{"extensions":[".gba"]}]}]}""";
        File.WriteAllText(rulesPath, originalJson);
        var etagPath = Path.Combine(storeDir, AssetRulesStore.LegacyEtagFileName);
        File.WriteAllText(etagPath, "\"keep-ro\"");

        var snapshot = UserDataVolume.Read(cardRoot, freeBytes: 100, totalBytes: 200);
        Assert.NotNull(snapshot.AssetRules);
        Assert.Equal(2, snapshot.AssetRules!.Schema);
        Assert.Equal(
            [
                ("io.gizlet.ext", "rom", "external"),
                ("io.gizlet.oncard", "rom", "installed"),
            ],
            snapshot.AssetRules.Entries.Select(e => (e.Id, e.Asset, e.Source)).ToArray());

        // Card volume MUST NOT be modified (read-only reconciliation).
        Assert.Equal(originalJson, File.ReadAllText(rulesPath));
        Assert.True(File.Exists(etagPath));
        Assert.False(File.Exists(Path.Combine(storeDir, AssetRulesStore.LockFileName)));

        // Merging into CardInfo enriches installed entry repo from Origins in memory.
        var cardInfo = new CardInfo
        {
            Origins = new Dictionary<string, AppOrigin>(StringComparer.Ordinal)
            {
                ["io.gizlet.oncard"] = new AppOrigin("gizlet.io/gizlet/oncard", 9, "v1.0.0"),
            },
        }.WithUserData(snapshot);
        Assert.Equal("gizlet.io/gizlet/oncard", cardInfo.AssetRules!.Entries.Single(e => e.Id == "io.gizlet.oncard").Repo);

        // Legacy schema: 1 on card is discarded in memory without mutating the card file.
        const string legacyJson = """{"schema":1,"entries":[{"id":"io.gizlet.legacy","asset":"rom","detect":[{"extensions":[".gb"]}]}]}""";
        File.WriteAllText(rulesPath, legacyJson);
        var legacySnap = UserDataVolume.Read(cardRoot, freeBytes: 100, totalBytes: 200);
        Assert.Equal(["io.gizlet.oncard"], legacySnap.AssetRules!.Entries.Select(e => e.Id).ToArray());
        Assert.Equal(legacyJson, File.ReadAllText(rulesPath));
    }

    // --- 7. card-tool v0.6.0 Protocol & Inbox v3 ------------------------------------------------

    [Fact]
    public async Task CardClientRelayMemoryCardAndInboxV3SupportSchema5AssetOps()
    {
        var dlcFile = WriteGzla(temp.Combine("card-dlc"), "io.gizlet.pm-gta-sa", "zh-patch", "patches/zh", ("ui.txt", "cn"u8.ToArray()));
        var reqSlot = new ManifestAsset("base", "base", 1024, new string('1', 64)) { Download = true, Required = true };
        var optSlot = new ManifestAsset("zh-patch", "patches/zh", dlcFile.Size, dlcFile.Sha256) { Download = true, Required = false, Title = "ZH" };
        var localSlot = new ManifestAsset("gamedata", "") { Download = false, Required = true, Title = "Data" };

        var card = new MemoryCard
        {
            Info = MemoryCard.Json("""{"model":"R36S","targets":["aarch64-unknown-linux-gnu"],"tier":"lite","inbox":3}"""),
        };
        card.AddPackage("app", "io.gizlet.pm-gta-sa", "GTA SA", "0.1.0", repo: "github.com/gizlet/pm-gta-sa",
            assets: [reqSlot, optSlot, localSlot], installedAssets: ["base"]);

        var toCard = new Pipe();
        var fromCard = new Pipe();
        var ct = TestContext.Current.CancellationToken;
        var serverTask = card.ServeAsync(
            new StreamReader(toCard.Reader.AsStream(), Encoding.UTF8),
            new StreamWriter(fromCard.Writer.AsStream(), Encoding.UTF8) { AutoFlush = true },
            ct);

        using var client = new CardClient(
            new StreamReader(fromCard.Reader.AsStream(), Encoding.UTF8),
            new StreamWriter(toCard.Writer.AsStream(), Encoding.UTF8) { AutoFlush = true });

        var info = await client.InfoAsync(ct);
        Assert.True(info.SupportsInboxV3);
        var pkg = Assert.Single(info.Packages);
        Assert.Equal(5, pkg.Schema);
        Assert.Equal(["base"], pkg.InstalledAssets);
        Assert.True(info.CanReuseAsset(pkg.Id, reqSlot));
        Assert.False(info.CanReuseAsset(pkg.Id, optSlot)); // Not installed yet!
        Assert.False(info.CanReuseAsset(pkg.Id, localSlot)); // download=false never reusable!

        // asset_add installs optional DLC and updates installed_assets.
        var addRes = await client.AssetAddAsync(new AssetAddRequest(pkg.Id, "zh-patch", "patches/zh", dlcFile.Size, dlcFile.Sha256, Source: dlcFile.Path), cancellationToken: ct);
        Assert.Equal("zh-patch", addRes.Name);
        Assert.False(addRes.Replaced);

        var infoAfterAdd = await client.InfoAsync(ct);
        Assert.Equal(["base", "zh-patch"], Assert.Single(infoAfterAdd.Packages).InstalledAssets);
        Assert.True(infoAfterAdd.CanReuseAsset(pkg.Id, optSlot));

        // asset_remove refuses required slot with code "asset_required".
        var reqErr = await Assert.ThrowsAsync<CardToolException>(() => client.AssetRemoveAsync(pkg.Id, "base", ct));
        Assert.Equal(CardToolException.AssetRequired, reqErr.Code);

        // asset_remove removes optional DLC cleanly.
        var rmRes = await client.AssetRemoveAsync(pkg.Id, "zh-patch", ct);
        Assert.True(rmRes.Removed);
        Assert.Equal(["base"], Assert.Single((await client.InfoAsync(ct)).Packages).InstalledAssets);

        // Inbox v3 plan with asset_add & asset_remove stages cleanly through MemoryCard.
        var plan = new InboxPlan
        {
            Id = "20261216T120000Z-a1b2",
            From = "test",
            Created = "2026-12-16T12:00:00Z",
            Changes = [
                new PlanChange
                {
                    Op = PlanChange.AssetAdd,
                    Id = pkg.Id,
                    AssetName = "zh-patch",
                    AssetMount = "patches/zh",
                    File = "io.gizlet.pm-gta-sa-assets-zh-patch.gzla",
                    Size = dlcFile.Size,
                    Sha256 = dlcFile.Sha256,
                },
                new PlanChange
                {
                    Op = PlanChange.AssetRemove,
                    Id = pkg.Id,
                    AssetName = "zh-patch",
                },
            ],
        };
        Assert.Equal(InboxPlan.AssetOpsSchema, plan.EffectiveSchema);
        var reparsed = InboxPlan.Parse(plan.ToJson());
        Assert.NotNull(reparsed);
        Assert.Equal(0, reparsed.Unreadable);
        Assert.Equal(2, reparsed.Changes.Count);

        await client.StageAsync(new StageRequest(plan, [new StageFile("io.gizlet.pm-gta-sa-assets-zh-patch.gzla", dlcFile.Path, dlcFile.Size, dlcFile.Sha256)], []), cancellationToken: ct);
        Assert.NotNull(card.PlanRead);
        Assert.Equal(InboxPlan.AssetOpsSchema, card.PlanRead!.EffectiveSchema);

        // CardRelay.StageAssetAddBody stages host src and rejects missing src/inbox.
        var relayReq = CardRelay.Parse(
            """{"id":9,"op":"asset_add","app":"io.gizlet.pm-gta-sa","asset":{"name":"zh-patch","mount":"patches/zh","size":10,"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","src":"C:\\dl\\zh.gzla"}}""",
            windowsPaths: true);
        CardRelay.StageAssetAddBody(relayReq.Body, (slot, src, sz, sha) => @"C:\admin\" + slot);
        Assert.Equal(@"C:\admin\asset.gzla", Nodes.Text(relayReq.Body["asset"]?["src"]));

        toCard.Writer.Complete();
        await serverTask;
    }

    // --- 8. Publish Pipeline Schema 5 (download=false zero .gzla + PatchedZip schema: 5) --------

    [Fact]
    public async Task PublishScannerAndPatchedZipSupportSchema5UnhostedSlotsWithoutGzla()
    {
        var projectDir = temp.Combine("pub-proj");
        var distDir = Path.Combine(projectDir, "dist");
        Directory.CreateDirectory(distDir);
        var basePkg = new TestPackage { Schema = 2, Id = "io.gizlet.pm-gta-sa", Version = "0.0.0", Target = HandheldTarget.Gnu, Tier = "lite" };
        var gzlPath = basePkg.WriteTo(distDir);

        var toml = new TomlInspection
        {
            Id = "io.gizlet.pm-gta-sa",
            Name = "GTA SA",
            Version = "0.1.0",
            Assets = [
                new TomlAsset
                {
                    Name = "gamedata",
                    Mount = "",
                    Kind = AssetKind.Dir,
                    Download = false,
                    Required = true,
                    Title = "GTA Data",
                    Titles = new Dictionary<string, string>(StringComparer.Ordinal) { ["zh-CN"] = "游戏数据" },
                    Detect = [new AssetDetectRule { Dirs = ["gtasa"], Files = ["libGTASA.so"] }],
                },
            ],
            Packages = [
                new TomlPackage
                {
                    Target = HandheldTarget.Gnu,
                    Tier = "lite",
                    Platform = HostedPlatforms.GizletOs,
                    Assets = ["gamedata"],
                },
            ],
        };

        var scanner = new ProjectScanner();
        var scan = await scanner.ScanAsync(projectDir, "id = \"io.gizlet.pm-gta-sa\"", toml, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(scan.Complete);
        Assert.Empty(scan.MissingAssets);
        var scannedAsset = Assert.Single(scan.Assets);
        Assert.False(scannedAsset.Download);
        Assert.Equal(0, scannedAsset.UploadSize);
        Assert.Null(scan.Request().Assets); // download=false never sent in OpenBuildRequest.Assets!

        // PatchedZip stamps schema: 5 preserving download=false, title, titles, detect, and hits no-op fast path!
        var manifestAsset = toml.Assets[0].ToManifestAsset();
        var patched = PatchedZip.Open(gzlPath, "0.1.0-dev.1", [manifestAsset]);
        Assert.True(patched.Patched);
        var patchedPath = temp.Combine("patched-s5.gzl");
        File.WriteAllBytes(patchedPath, patched.ReadRange(0, (int)patched.Size));

        var parsed = PackageReader.ReadManifest(patchedPath);
        Assert.Equal(5, parsed.Schema);
        Assert.Equal([manifestAsset], parsed.Assets);

        var noop = PatchedZip.Open(patchedPath, "0.1.0-dev.1", [manifestAsset]);
        Assert.False(noop.Patched);
        Assert.Equal(patched.Sha256, noop.Sha256);
    }

    [Fact]
    public void CompiledRuleTreeRarestAnchorExcludeSubRootAndDepthLimitWork()
    {
        // Two games share a common filename "data.win", plus each has a unique anchor file.
        // Game A also has an "exclude" guard and a "root" subdirectory.
        var tree = CompiledRuleTree.Compile([
            new RuleSource("io.gizlet.game-a", "gamedata", AssetKind.Dir, [
                new AssetDetectRule
                {
                    Files = ["data.win", "unique_a.pak"],
                    Exclude = ["demo.flag"],
                    Root = "subdata",
                },
            ]),
            new RuleSource("io.gizlet.game-b", "gamedata", AssetKind.Dir, [
                new AssetDetectRule
                {
                    Files = ["data.win", "unique_b.pak"],
                },
            ]),
        ]);

        // Rarest anchor selection picks unique_a.pak and unique_b.pak instead of shared data.win!
        Assert.True(tree.DirIndex.AnchorMap.ContainsKey("unique_a.pak"));
        Assert.True(tree.DirIndex.AnchorMap.ContainsKey("unique_b.pak"));
        Assert.False(tree.DirIndex.AnchorMap.ContainsKey("data.win"));

        var scanRoot = temp.Combine("anchor-scan");
        var gameADir = Path.Combine(scanRoot, "my-folder");
        Directory.CreateDirectory(Path.Combine(gameADir, "subdata"));
        File.WriteAllText(Path.Combine(gameADir, "data.win"), "a");
        File.WriteAllText(Path.Combine(gameADir, "unique_a.pak"), "a");

        // Excluded demo directory must NOT match.
        var excludedDir = Path.Combine(scanRoot, "my-demo");
        Directory.CreateDirectory(Path.Combine(excludedDir, "subdata"));
        File.WriteAllText(Path.Combine(excludedDir, "data.win"), "a");
        File.WriteAllText(Path.Combine(excludedDir, "unique_a.pak"), "a");
        File.WriteAllText(Path.Combine(excludedDir, "demo.flag"), "1");

        // Too-deep directory (> MaxScanDepth = 5) must NOT be visited.
        var deepDir = Path.Combine(scanRoot, "d1", "d2", "d3", "d4", "d5", "d6", "game-b");
        Directory.CreateDirectory(deepDir);
        File.WriteAllText(Path.Combine(deepDir, "data.win"), "b");
        File.WriteAllText(Path.Combine(deepDir, "unique_b.pak"), "b");

        var layout = new DataLayout(temp.Combine("anchor-layout"));
        var indexStore = new AssetIndexStore(layout.AssetIndex);
        var bindingsStore = new AssetBindingsStore(layout.AssetBindings);
        var catalog = new AssetRulesCatalog
        {
            Schema = AssetRulesCatalog.CurrentSchema,
            Entries = [
                new AssetRuleEntry
                {
                    Id = "io.gizlet.game-a",
                    Asset = "gamedata",
                    Kind = AssetKind.Dir,
                    Detect = [new AssetDetectRule { Files = ["data.win", "unique_a.pak"], Exclude = ["demo.flag"], Root = "subdata" }],
                },
                new AssetRuleEntry
                {
                    Id = "io.gizlet.game-b",
                    Asset = "gamedata",
                    Kind = AssetKind.Dir,
                    Detect = [new AssetDetectRule { Files = ["data.win", "unique_b.pak"] }],
                },
            ],
        };

        var res = AssetScanner.ScanManual([scanRoot], [], catalog, [], indexStore, bindingsStore, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, res.MatchesFound);
        var vol = Assert.Single(indexStore.Read().Volumes.Values);
        var hit = Assert.Single(vol.Matches["io.gizlet.game-a"]["gamedata"]);
        Assert.Equal(Path.GetFullPath(Path.Combine(gameADir, "subdata")), hit.Path);
        Assert.False(vol.Matches.ContainsKey("io.gizlet.game-b"));
    }

    [Fact]
    public void RomCacheAndRuleTreeRejectZipBombsExceeding64MiB()
    {
        // Build a highly compressible .zip whose single entry decompresses to 65 MiB (tiny on disk, > 64 MiB uncompressed!).
        var zipPath = temp.Combine("bomb.zip");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
        {
            var entry = zip.CreateEntry("huge.gba", CompressionLevel.SmallestSize);
            using var s = entry.Open();
            var zeros = new byte[1 << 20]; // 1 MiB chunk
            for (var i = 0; i < 65; i++) s.Write(zeros);
        }

        // Rule tree refuses to inspect > 64 MiB uncompressed zip entry.
        var tree = CompiledRuleTree.Compile([
            new RuleSource("io.gizlet.bomb", "rom", AssetKind.File, [
                new AssetDetectRule { Extensions = [".gba"], Checks = [new AssetCheck { MinBytes = 1 }] },
            ]),
        ]);
        Assert.Empty(tree.MatchFile(zipPath, TestContext.Current.CancellationToken));

        // RomCache refuses to extract > 64 MiB zip entry with GizletError.PackageTooLarge.
        var layout = new DataLayout(temp.Combine("bomb-layout"));
        var err = Assert.Throws<GizletException>(() =>
            RomCache.PrepareZipEntry(layout, "io.gizlet.bomb", "rom", zipPath, "huge.gba", TestContext.Current.CancellationToken));
        Assert.Equal(GizletError.PackageTooLarge, err.Error);
    }

    // --- 9. Codex Review Regression Tests (PR #66) ---------------------------------------------

    [Fact]
    public async Task CardEditorPreservesPendingSchema3AssetOpsAcrossEditsAndStaging()
    {
        var ct = TestContext.Current.CancellationToken;
        var card = new MemoryCard
        {
            VerifyHostFiles = false,
            Info = new JsonObject
            {
                ["model"] = "R36S",
                ["targets"] = new JsonArray(HandheldTarget.Gnu),
                ["tier"] = "lite",
                ["inbox"] = 3,
            },
        };
        card.AddProfile("p1", "Player");
        var dlcFile = WriteGzla(temp.Combine("s3-dlc"), "io.gizlet.app-a", "zh-patch", "patches/zh", ("zh.pak", "ZH"u8.ToArray()));
        var dlcAsset = new ManifestAsset("zh-patch", "patches/zh", dlcFile.Size, dlcFile.Sha256) { Download = true, Required = false };
        var oldDlcAsset = new ManifestAsset("old-dlc", "patches/old", 123, new string('b', 64)) { Download = true, Required = false };
        card.AddPackage("app", "io.gizlet.app-a", "App A", "1.0.0", bytes: 500_000, assets: [dlcAsset, oldDlcAsset], installedAssets: ["old-dlc"]);
        card.AddPackage("app", "io.gizlet.app-b", "App B", "1.0.0", bytes: 400_000);

        var dlcInboxName = PackageManifest.AssetFileName("io.gizlet.app-a", "zh-patch");
        card.Inbox[dlcInboxName] = dlcFile.Size;
        card.InboxSha[dlcInboxName] = dlcFile.Sha256;
        card.Plan = new JsonObject
        {
            ["schema"] = 3,
            ["id"] = "20261216T000000Z-abcd",
            ["from"] = "Handheld",
            ["created"] = "2026-12-16T00:00:00Z",
            ["changes"] = new JsonArray(
                new JsonObject
                {
                    ["op"] = PlanChange.AssetAdd,
                    ["id"] = "io.gizlet.app-a",
                    ["name"] = "zh-patch",
                    ["mount"] = "patches/zh",
                    ["file"] = dlcInboxName,
                    ["size"] = dlcFile.Size,
                    ["sha256"] = dlcFile.Sha256,
                },
                new JsonObject
                {
                    ["op"] = PlanChange.AssetRemove,
                    ["id"] = "io.gizlet.app-a",
                    ["name"] = "old-dlc",
                }),
        };

        var toCard = new Pipe();
        var fromCard = new Pipe();
        var serverTask = card.ServeAsync(new StreamReader(toCard.Reader.AsStream()), new StreamWriter(fromCard.Writer.AsStream()) { AutoFlush = true }, ct);
        using var client = new CardClient(new StreamReader(fromCard.Reader.AsStream()), new StreamWriter(toCard.Writer.AsStream()) { AutoFlush = true });
        var info = await client.InfoAsync(ct);

        Assert.False(info.PlanUnreadable);
        var features = new HashSet<string>(StringComparer.Ordinal) { BootInfo.CardInstall };
        var editor = CardEditor.For(info, features);
        Assert.False(editor.Blocked);
        Assert.False(editor.NeedsInboxUpgrade);
        Assert.False(editor.InboxChanged);
        Assert.False(editor.Changed);
        Assert.Equal(2, editor.AssetOps.Count);
        Assert.Equal(2, editor.Summary.OnCard);
        Assert.Equal(0, editor.Summary.TakenOff);
        Assert.Equal(2, editor.WritingChanges.Count);

        // Uninstalling app-a temporarily supersedes its pending asset ops; Undo restores them cleanly.
        editor.Uninstall("io.gizlet.app-a");
        Assert.Empty(editor.AssetOps);
        Assert.Equal(2, editor.Summary.TakenOff);
        editor.Undo("io.gizlet.app-a");
        Assert.Equal(2, editor.AssetOps.Count);
        Assert.Equal(0, editor.Summary.TakenOff);
        Assert.False(editor.InboxChanged);

        // Adding a service edit (goes through inbox) MUST preserve both asset_add and asset_remove and keep dlcInboxName in inbox.
        var svcFile = new TestPackage { Schema = 2, Kind = "service", Id = "io.gizlet.svc-one", Version = "1.0.0", Target = HandheldTarget.Gnu, Tier = "lite" }.WriteTo(temp.Combine("s3-svc"));
        var svcInfo = HandheldPackage.Read(svcFile, HandheldTarget.R36);
        var svcChange = new PlanChange
        {
            Op = PlanChange.Install,
            File = svcInfo.File,
            Id = svcInfo.Id,
            Version = svcInfo.Version,
            Kind = svcInfo.Kind,
            Size = svcInfo.Size,
            Sha256 = svcInfo.Sha256,
        };
        editor.Install(new InstallSource(svcChange, svcFile, svcInfo.UnpackedBytes, svcInfo.Name));
        Assert.True(editor.InboxChanged);

        // Rebase after an unrelated card refresh must also preserve pending Schema 3 asset ops.
        var rebased = CardEditor.Rebase(editor, info, features);
        Assert.Equal(2, rebased.AssetOps.Count);
        Assert.Equal(3, rebased.WritingChanges.Count);

        var writingPlan = rebased.WritingPlan("Test", DateTimeOffset.UtcNow);
        Assert.NotNull(writingPlan);
        Assert.Equal(InboxPlan.AssetOpsSchema, writingPlan.EffectiveSchema);
        var stage = rebased.Stage(writingPlan);
        var keptDlc = Assert.Single(stage.Files, f => f.Name == dlcInboxName);
        Assert.Null(keptDlc.Source);
        Assert.Equal(dlcFile.Size, keptDlc.Size);
        Assert.Equal(dlcFile.Sha256, keptDlc.Sha256);

        await CardWrite.RunAsync(client, rebased, "Test", cancellationToken: ct);
        var after = await client.InfoAsync(ct);
        Assert.NotNull(after.Plan);
        Assert.Equal(InboxPlan.AssetOpsSchema, after.Plan.EffectiveSchema);
        Assert.Equal(3, after.Plan.Changes.Count);
        Assert.Contains(after.Plan.Changes, c => c.Op == PlanChange.Install && c.Id == "io.gizlet.svc-one");
        Assert.Contains(after.Plan.Changes, c => c.Op == PlanChange.AssetAdd && c.Id == "io.gizlet.app-a" && c.AssetName == "zh-patch");
        Assert.Contains(after.Plan.Changes, c => c.Op == PlanChange.AssetRemove && c.Id == "io.gizlet.app-a" && c.AssetName == "old-dlc");
        Assert.True(card.Inbox.ContainsKey(dlcInboxName));

        toCard.Writer.Complete();
        await serverTask;
    }

    [Fact]
    public void RemoveAssetAndInstallAssetRejectParentJunctionsWithoutDeletingExternalFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "io.gizlet.junction-guard";
        var packDir = temp.Combine("jg-packs");
        var dlcV1 = WriteGzla(packDir, id, "hd", "packs/hd", ("sub/precious.dat", "V1"u8.ToArray()));
        var dlcV2 = WriteGzla(temp.Combine("jg-packs-v2"), id, "hd", "packs/hd", ("other.dat", "V2"u8.ToArray()));
        var slotV1 = new ManifestAsset("hd", "packs/hd", dlcV1.Size, dlcV1.Sha256) { Download = true, Required = false };
        var slotV2 = new ManifestAsset("hd", "packs/hd", dlcV2.Size, dlcV2.Sha256) { Download = true, Required = false };

        var gzl = WriteSchema5Package(packDir, id, "1.0.0", "x86_64-pc-windows-msvc", [slotV1]);
        var layout = new DataLayout(temp.Combine("jg-layout"));
        var library = new AppLibrary(layout, X64);
        var app = library.Install(gzl, origin: null, assets: [new AssetInput("hd", "packs/hd", dlcV1.Size, dlcV1.Sha256, dlcV1.Path)], _ => false);

        // Move packs/hd/sub to an external folder and replace it with a symlink/junction.
        var externalDir = temp.Combine("external-precious");
        Directory.CreateDirectory(externalDir);
        var externalFile = Path.Combine(externalDir, "precious.dat");
        File.WriteAllText(externalFile, "DO NOT DELETE");
        var subDir = Path.Combine(app.Directory, "packs", "hd", "sub");
        Directory.Delete(subDir, recursive: true);
        CreateDirLinkOrJunction(subDir, externalDir);

        // 1) RemoveAsset MUST detect the parent symlink/junction and never delete externalFile.
        var removeErr = Assert.Throws<GizletException>(() => PackageReader.RemoveAsset(app.Directory, app.Manifest, "hd", ct));
        Assert.Equal(GizletError.PackageLink, removeErr.Error);
        Assert.True(File.Exists(externalFile));
        Assert.Equal("DO NOT DELETE", File.ReadAllText(externalFile));

        // 2) InstallAsset stale-file pruning MUST also detect the parent symlink/junction and never delete externalFile.
        var manifestV2 = app.Manifest with { Assets = [slotV2] };
        var installErr = Assert.Throws<GizletException>(() => PackageReader.InstallAsset(app.Directory, manifestV2, slotV2, dlcV2.Path, ct));
        Assert.Equal(GizletError.PackageLink, installErr.Error);
        Assert.True(File.Exists(externalFile));
        Assert.Equal("DO NOT DELETE", File.ReadAllText(externalFile));
    }

    [Fact]
    public void ExplicitAncestorDirectoriesDoNotCollideWithLocalMountsWhileFilesStillDo()
    {
        var ct = TestContext.Current.CancellationToken;
        var localFileSlot = new ManifestAsset("rom", "rom/game.gba", 0, "") { Kind = AssetKind.File, Download = false, Required = true };
        var localDirSlot = new ManifestAsset("extra", "rom/extra", 0, "") { Kind = AssetKind.Dir, Download = false, Required = false };

        static string BuildCustomSchema5Gzl(
            string path,
            string target,
            IReadOnlyList<ManifestAsset> assets,
            IReadOnlyList<string> explicitDirs,
            params (string RelPath, byte[] Data)[] extraFiles)
        {
            var manifest = new JsonObject
            {
                ["schema"] = 5,
                ["kind"] = "app",
                ["id"] = "io.gizlet.ancestor-test",
                ["name"] = "Ancestor Test",
                ["version"] = "1.0.0",
                ["target"] = target,
                ["tier"] = target.StartsWith("aarch64-", StringComparison.Ordinal) ? "lite" : "full",
                ["entry"] = target.StartsWith("x86_64-", StringComparison.Ordinal) ? "app.exe" : "app.sh",
                ["assets"] = new JsonArray(assets.Select(a => (JsonNode)a.ToJsonObject(schema5: true)).ToArray()),
            };
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["manifest.json"] = Encoding.UTF8.GetBytes(manifest.ToJsonString() + "\n"),
                [target.StartsWith("x86_64-", StringComparison.Ordinal) ? "app.exe" : "app.sh"] = target.StartsWith("x86_64-", StringComparison.Ordinal)
                    ? TestPackage.Pe(WindowsTarget.MachineAmd64)
                    : Encoding.UTF8.GetBytes("#!/bin/sh\necho ok\n"),
            };
            foreach (var (rel, data) in extraFiles) files[rel] = data;
            var checksums = string.Join('\n',
                files.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{Sha(kv.Value)}  {kv.Key}")) + "\n";
            files["CHECKSUMS"] = Encoding.UTF8.GetBytes(checksums);

            var entries = new List<(string Name, byte[] Data, uint ExternalAttrs)>();
            foreach (var dir in explicitDirs) entries.Add((dir.EndsWith('/') ? dir : dir + "/", [], 0x41ED0000u));
            foreach (var kv in files) entries.Add((kv.Key, kv.Value, 0u));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, CreateZip(entries.ToArray()));
            return path;
        }

        // Valid: explicit `rom/` directory + `rom/readme.txt` alongside local file mount `rom/game.gba` and dir mount `rom/extra`.
        var validWin = BuildCustomSchema5Gzl(
            temp.Combine("anc/valid-win.gzl"),
            "x86_64-pc-windows-msvc",
            [localFileSlot, localDirSlot],
            ["rom/"],
            ("rom/readme.txt", "hi"u8.ToArray()));
        var unpacked = PackageReader.Unpack(validWin, temp.Combine("anc/stage-win"), X64, assets: [], cancellationToken: ct);
        Assert.Equal(5, unpacked.Manifest.Schema);

        var validHandheld = BuildCustomSchema5Gzl(
            temp.Combine("anc/valid-hh.gzl"),
            HandheldTarget.Gnu,
            [localFileSlot, localDirSlot],
            ["rom/"],
            ("rom/readme.txt", "hi"u8.ToArray()));
        var hhInfo = HandheldPackage.ReadWithAssets(validHandheld, assets: [], HandheldTarget.R36, cancellationToken: ct);
        Assert.Equal(5, hhInfo.Schema);

        // Invalid 1: regular file at `rom` obstructs ancestor of `rom/game.gba`.
        var fileAtAncestorWin = BuildCustomSchema5Gzl(
            temp.Combine("anc/bad-anc-win.gzl"),
            "x86_64-pc-windows-msvc",
            [localFileSlot],
            [],
            ("rom", "blocks dir"u8.ToArray()));
        Assert.Equal(GizletError.PackageBadAsset,
            Assert.Throws<GizletException>(() => PackageReader.Unpack(fileAtAncestorWin, temp.Combine("anc/stage-bad1"), X64, assets: [], cancellationToken: ct)).Error);

        var fileAtAncestorHh = BuildCustomSchema5Gzl(
            temp.Combine("anc/bad-anc-hh.gzl"),
            HandheldTarget.Gnu,
            [localFileSlot],
            [],
            ("rom", "blocks dir"u8.ToArray()));
        Assert.Equal(GizletError.PackageBadAsset,
            Assert.Throws<GizletException>(() => HandheldPackage.ReadWithAssets(fileAtAncestorHh, assets: [], HandheldTarget.R36, cancellationToken: ct)).Error);

        // Invalid 2: regular file directly at local file mount `rom/game.gba`.
        var fileAtMountWin = BuildCustomSchema5Gzl(
            temp.Combine("anc/bad-eq-win.gzl"),
            "x86_64-pc-windows-msvc",
            [localFileSlot],
            ["rom/"],
            ("rom/game.gba", "collides"u8.ToArray()));
        Assert.Equal(GizletError.PackageBadAsset,
            Assert.Throws<GizletException>(() => PackageReader.Unpack(fileAtMountWin, temp.Combine("anc/stage-bad2"), X64, assets: [], cancellationToken: ct)).Error);

        // Invalid 3: explicit directory directly at local dir mount `rom/extra/`.
        var dirAtMountHh = BuildCustomSchema5Gzl(
            temp.Combine("anc/bad-dir-hh.gzl"),
            HandheldTarget.Gnu,
            [localDirSlot],
            ["rom/", "rom/extra/"]);
        Assert.Equal(GizletError.PackageBadAsset,
            Assert.Throws<GizletException>(() => HandheldPackage.ReadWithAssets(dirAtMountHh, assets: [], HandheldTarget.R36, cancellationToken: ct)).Error);
    }

    [Fact]
    public void UnbindingAutoIndexedAssetPersistsUnboundStateAndSuppressesAutoFallback()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "io.gizlet.unbind-auto";
        var modsSlot = new ManifestAsset("mods", "mods", 0, "")
        {
            Kind = AssetKind.Dir,
            Download = false,
            Required = false,
            Detect = [new AssetDetectRule { Dirs = ["my-auto-mods"], Files = ["mod.ini"] }],
        };
        var gzl = WriteSchema5Package(temp.Combine("ua-pkg"), id, "1.0.0", "x86_64-pc-windows-msvc", [modsSlot]);
        var layout = new DataLayout(temp.Combine("ua-layout"));
        var library = new AppLibrary(layout, X64);
        var app = library.Install(gzl, origin: null, assets: [], _ => false);

        var scanRoot = temp.Combine("ua-disk");
        var modsDir = Path.Combine(scanRoot, "my-auto-mods");
        Directory.CreateDirectory(modsDir);
        var sentinel = Path.Combine(modsDir, "mod.ini");
        File.WriteAllText(sentinel, "enabled=1");

        var indexStore = new AssetIndexStore(layout.AssetIndex);
        var bindingsStore = new AssetBindingsStore(layout.AssetBindings);
        var catalog = new AssetRulesCatalog
        {
            Schema = AssetRulesCatalog.CurrentSchema,
            Entries = [
                new AssetRuleEntry
                {
                    Id = id,
                    Asset = "mods",
                    Kind = AssetKind.Dir,
                    Detect = [new AssetDetectRule { Dirs = ["my-auto-mods"], Files = ["mod.ini"] }],
                },
            ],
        };

        // Case 1: Index-only match (no entry in asset-bindings.json yet) resolves as Auto.
        AssetScanner.ScanManual([scanRoot], [], catalog, installedManifests: [], indexStore, bindingsStore, cancellationToken: ct);
        Assert.Empty(bindingsStore.ForApp(id));
        var before = Assert.Single(AssetMountService.ResolveSlots(app, bindingsStore, indexStore));
        Assert.Equal(AssetSlotStatus.Auto, before.Status);
        Assert.NotNull(before.Binding);

        // Unbinding an auto-discovered slot persists Mode="unbound" and immediately resolves as Missing!
        AssetMountService.Unbind(layout, app, "mods", bindingsStore, DefaultAssetMounter.Instance);
        Assert.Equal(AssetBindingMode.Unbound, bindingsStore.ForApp(id)["mods"].Mode);
        var afterUnbind = Assert.Single(AssetMountService.ResolveSlots(app, bindingsStore, indexStore));
        Assert.Equal(AssetSlotStatus.Missing, afterUnbind.Status);
        Assert.Null(afterUnbind.Binding);

        // ApplyCachedMatches and full ScanManual MUST NOT re-bind an explicitly unbound slot.
        AssetScanner.ApplyCachedMatches(app.Manifest, indexStore.Read(), bindingsStore);
        AssetScanner.ScanManual([scanRoot], [], catalog, installedManifests: [app.Manifest], indexStore, bindingsStore, cancellationToken: ct);
        var afterApply = Assert.Single(AssetMountService.ResolveSlots(app, bindingsStore, indexStore));
        Assert.Equal(AssetSlotStatus.Missing, afterApply.Status);
        Assert.Null(afterApply.Binding);

        // Launching the app MUST NOT mount the unbound optional slot or export it in env.
        var env = AssetMountService.PrepareForLaunch(app, layout, bindingsStore, indexStore, DefaultAssetMounter.Instance, ct);
        Assert.Empty(env);
        Assert.False(Directory.Exists(Path.Combine(app.Directory, "mods")));
        Assert.Equal("enabled=1", File.ReadAllText(sentinel));

        // Explicit manual re-bind cleanly clears Unbound and resolves as Manual.
        AssetMountService.BindManual(app, modsSlot, modsDir, bindingsStore);
        var afterRebind = Assert.Single(AssetMountService.ResolveSlots(app, bindingsStore, indexStore));
        Assert.Equal(AssetSlotStatus.Manual, afterRebind.Status);
        Assert.Equal(Path.GetFullPath(modsDir), afterRebind.EffectivePath);
    }

    [Fact]
    public void Schema5ManifestAndHandheldRejectHostedFileAssetSlot()
    {
        var hostedFileJson = $$"""
        {
          "schema": 5,
          "kind": "app",
          "id": "io.gizlet.bad-file-dlc",
          "name": "Bad File DLC",
          "version": "1.0.0",
          "target": "x86_64-pc-windows-msvc",
          "tier": "full",
          "entry": "app.exe",
          "assets": [
            {
              "name": "rom",
              "kind": "file",
              "mount": "rom/game.gba",
              "download": true,
              "size": 128,
              "sha256": "{{new string('a', 64)}}"
            }
          ]
        }
        """;
        var err = Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(hostedFileJson)));
        Assert.Equal(GizletError.PackageBadManifest, err.Error);

        // HandheldPackage.Read also rejects kind="file" with download=true.
        var badSlot = new ManifestAsset("rom", "rom/game.gba", 128, new string('a', 64))
        {
            Kind = AssetKind.File,
            Download = true,
            Required = true,
        };
        var hhGzl = WriteSchema5Package(temp.Combine("bad-file-hh"), "io.gizlet.bad-file-dlc", "1.0.0", HandheldTarget.Gnu, [badSlot], entry: "app.sh");
        var hhErr = Assert.Throws<GizletException>(() => HandheldPackage.Read(hhGzl, HandheldTarget.R36, TestContext.Current.CancellationToken));
        Assert.Equal(GizletError.PackageBadManifest, hhErr.Error);
    }

    [Fact]
    public async Task InstallHostedDlcPreservesActiveBindingAndMountWhenAppRunningOrInstallFails()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "io.gizlet.dlc-tx";
        var dlc = WriteGzla(temp.Combine("tx-dlc"), id, "hd", "packs/hd", ("hosted.pak", "HOSTED"u8.ToArray()));
        var hdSlot = new ManifestAsset("hd", "packs/hd", dlc.Size, dlc.Sha256)
        {
            Kind = AssetKind.Dir,
            Download = true,
            Required = false,
        };
        var gzl = WriteSchema5Package(temp.Combine("tx-pkg"), id, "1.0.0", "x86_64-pc-windows-msvc", [hdSlot]);
        var layout = new DataLayout(temp.Combine("tx-layout"));
        var library = new AppLibrary(layout, X64);
        var app = library.Install(gzl, origin: null, assets: [], _ => false);

        var localDir = temp.Combine("tx-local-hd");
        Directory.CreateDirectory(localDir);
        var localSentinel = Path.Combine(localDir, "local.pak");
        File.WriteAllText(localSentinel, "LOCAL");

        var indexStore = new AssetIndexStore(layout.AssetIndex);
        var bindingsStore = new AssetBindingsStore(layout.AssetBindings);
        var coordinator = new AppAssetCoordinator();
        AssetMountService.BindManual(app, hdSlot, localDir, bindingsStore);
        AssetMountService.PrepareForLaunch(app, layout, bindingsStore, indexStore, DefaultAssetMounter.Instance, ct);
        Assert.Equal("LOCAL", File.ReadAllText(Path.Combine(app.Directory, "packs", "hd", "local.pak")));

        // 1) App is running: InstallHostedDlcAsync MUST fail with AppRunning BEFORE detaching mount or modifying bindings.
        var installCalled = false;
        var runErr = await Assert.ThrowsAsync<GizletException>(() => coordinator.InstallHostedDlcAsync(
            app,
            "hd",
            layout,
            bindingsStore,
            DefaultAssetMounter.Instance,
            isProcessRunning: _ => true,
            installAsset: _ => installCalled = true,
            ct));
        Assert.Equal(GizletError.AppRunning, runErr.Error);
        Assert.False(installCalled);
        Assert.Equal("LOCAL", File.ReadAllText(Path.Combine(app.Directory, "packs", "hd", "local.pak")));
        Assert.Equal(AssetBindingMode.Manual, bindingsStore.ForApp(id)["hd"].Mode);

        // 2) App is NOT running, but InstallAsset fails (e.g. corrupt .gzla): mount & local binding MUST be restored.
        var failErr = await Assert.ThrowsAsync<GizletException>(() => coordinator.InstallHostedDlcAsync(
            app,
            "hd",
            layout,
            bindingsStore,
            DefaultAssetMounter.Instance,
            isProcessRunning: _ => false,
            installAsset: _ => throw new GizletException(GizletError.PackageBadAsset, "corrupt"),
            ct));
        Assert.Equal(GizletError.PackageBadAsset, failErr.Error);
        Assert.Equal("LOCAL", File.ReadAllText(Path.Combine(app.Directory, "packs", "hd", "local.pak")));
        Assert.Equal(AssetBindingMode.Manual, bindingsStore.ForApp(id)["hd"].Mode);

        // 3) App is NOT running and InstallAsset succeeds: hosted DLC replaces local mount & clears binding, preserving source disk files.
        await coordinator.InstallHostedDlcAsync(
            app,
            "hd",
            layout,
            bindingsStore,
            DefaultAssetMounter.Instance,
            isProcessRunning: _ => false,
            installAsset: token => library.InstallAsset(id, "hd", dlc.Path, _ => false, token),
            ct);
        Assert.Equal("HOSTED", File.ReadAllText(Path.Combine(app.Directory, "packs", "hd", "hosted.pak")));
        Assert.False(bindingsStore.ForApp(id).ContainsKey("hd"));
        Assert.Equal(AssetSlotStatus.Hosted, Assert.Single(AssetMountService.ResolveSlots(app, bindingsStore, indexStore)).Status);
        Assert.Equal("LOCAL", File.ReadAllText(localSentinel));
    }

    [Fact]
    public async Task PrepareAndStartAsyncRunsOffCallingThreadSuppressesDoubleLaunchAndSerializesWithMutations()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "io.gizlet.async-launch";
        var dirSlot = new ManifestAsset("gamedata", "content", 0, "") { Kind = AssetKind.Dir, Download = false, Required = true };
        var gzl = WriteSchema5Package(temp.Combine("al-pkg"), id, "1.0.0", "x86_64-pc-windows-msvc", [dirSlot]);
        var layout = new DataLayout(temp.Combine("al-layout"));
        var library = new AppLibrary(layout, X64);
        var app = library.Install(gzl, origin: null, assets: [], _ => false);

        var dataDir = temp.Combine("al-data");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "data.pak"), "DATA");

        var indexStore = new AssetIndexStore(layout.AssetIndex);
        var bindingsStore = new AssetBindingsStore(layout.AssetBindings);
        var coordinator = new AppAssetCoordinator();
        AssetMountService.BindManual(app, dirSlot, dataDir, bindingsStore);

        var enteredMount = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mounter = new BlockingAssetMounter(DefaultAssetMounter.Instance, enteredMount, allowFinish);

        var processRunning = false;
        var startCount = 0;
        IReadOnlyList<BoundAssetEnv>? capturedEnv = null;

        // Invoke PrepareAndStartAsync from a dedicated caller thread so thread separation is verified deterministically.
        var callerThreadId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launch1TaskSource = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callerThread = new Thread(() =>
        {
            callerThreadId.SetResult(Environment.CurrentManagedThreadId);
            launch1TaskSource.SetResult(coordinator.PrepareAndStartAsync(
                app,
                layout,
                bindingsStore,
                indexStore,
                mounter,
                isProcessRunning: _ => Volatile.Read(ref processRunning),
                startProcess: env =>
                {
                    Interlocked.Increment(ref startCount);
                    capturedEnv = env;
                    Volatile.Write(ref processRunning, true);
                },
                cancellationToken: ct));
        });
        callerThread.Start();

        var callerTid = await callerThreadId.Task;
        var launch1 = await launch1TaskSource.Task;
        var mountTid = await enteredMount.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.NotEqual(callerTid, mountTid);
        Assert.True(coordinator.IsLaunching(id));
        Assert.True(coordinator.AnyLaunching);

        // Concurrent double-launch MUST return false immediately without starting a second copy.
        var secondLaunch = await coordinator.PrepareAndStartAsync(
            app,
            layout,
            bindingsStore,
            indexStore,
            DefaultAssetMounter.Instance,
            isProcessRunning: _ => Volatile.Read(ref processRunning),
            startProcess: _ => Interlocked.Increment(ref startCount),
            cancellationToken: ct);
        Assert.False(secondLaunch);

        // Quick sync mutation while launch holds gate MUST fail immediately with AppRunning.
        var syncErr = Assert.Throws<GizletException>(() => coordinator.TryRunExclusive(id, () => { }));
        Assert.Equal(GizletError.AppRunning, syncErr.Error);

        // Concurrent DLC mutation queues behind launch gate, then sees processRunning == true and fails without unmounting!
        var dlcTask = coordinator.InstallHostedDlcAsync(
            app,
            "gamedata",
            layout,
            bindingsStore,
            DefaultAssetMounter.Instance,
            isProcessRunning: _ => Volatile.Read(ref processRunning),
            installAsset: _ => throw new InvalidOperationException("must not run while app is running"),
            ct);
        Assert.False(dlcTask.IsCompleted);

        allowFinish.SetResult();
        Assert.True(await launch1);
        Assert.Equal(1, startCount);
        Assert.NotNull(capturedEnv);
        Assert.Single(capturedEnv!);
        Assert.False(coordinator.IsLaunching(id));
        Assert.False(coordinator.AnyLaunching);

        var dlcErr = await Assert.ThrowsAsync<GizletException>(() => dlcTask);
        Assert.Equal(GizletError.AppRunning, dlcErr.Error);
        Assert.Equal("DATA", File.ReadAllText(Path.Combine(app.Directory, "content", "data.pak")));
        Assert.Equal(AssetBindingMode.Manual, bindingsStore.ForApp(id)["gamedata"].Mode);
        callerThread.Join(TimeSpan.FromSeconds(5));
    }

    sealed class BlockingAssetMounter(IAssetMounter inner, TaskCompletionSource<int> enteredMount, TaskCompletionSource allowFinish) : IAssetMounter
    {
        public void MountDirectory(string mountPath, string sourceDirectory)
        {
            enteredMount.TrySetResult(Environment.CurrentManagedThreadId);
            allowFinish.Task.GetAwaiter().GetResult();
            inner.MountDirectory(mountPath, sourceDirectory);
        }

        public void MountFile(string mountPath, string sourceFile, out bool isCopy) =>
            inner.MountFile(mountPath, sourceFile, out isCopy);

        public void UnmountDirectory(string mountPath) => inner.UnmountDirectory(mountPath);

        public void UnmountFile(string mountPath, bool wasCopy) => inner.UnmountFile(mountPath, wasCopy);
    }

    [Fact]
    public async Task InstallAssetStagesAndRollsBackCleanlySoRestoreMountsSucceeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "io.gizlet.stage-rollback";

        // Build a .gzla whose 2nd payload file fails CHECKSUMS verification during staging.
        var badDir = temp.Combine("rb-bad");
        Directory.CreateDirectory(badDir);
        var badMeta = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schema"] = 1,
            ["id"] = id,
            ["name"] = "hd",
            ["mount"] = "packs/hd",
        }.ToJsonString() + "\n");
        var f1 = "FILE-ONE"u8.ToArray();
        var f2 = "FILE-TWO"u8.ToArray();
        var badSums = Encoding.UTF8.GetBytes(
            $"{Sha(badMeta)}  asset.json\n{Sha(f1)}  a_first.pak\n{new string('0', 64)}  b_second.pak\n");
        var badGzlaPath = Path.Combine(badDir, $"{id}-assets-hd.gzla");
        File.WriteAllBytes(badGzlaPath, CreateZip(
            ("asset.json", badMeta, 0u),
            ("CHECKSUMS", badSums, 0u),
            ("a_first.pak", f1, 0u),
            ("b_second.pak", f2, 0u)));
        var badGzlaBytes = File.ReadAllBytes(badGzlaPath);
        var badSlot = new ManifestAsset("hd", "packs/hd", badGzlaBytes.Length, Sha(badGzlaBytes))
        {
            Kind = AssetKind.Dir,
            Download = true,
            Required = false,
        };

        var gzl = WriteSchema5Package(badDir, id, "1.0.0", "x86_64-pc-windows-msvc", [badSlot]);
        var layout = new DataLayout(temp.Combine("rb-layout"));
        var library = new AppLibrary(layout, X64);
        var app = library.Install(gzl, origin: null, assets: [], _ => false);

        var localDir = temp.Combine("rb-local");
        Directory.CreateDirectory(localDir);
        File.WriteAllText(Path.Combine(localDir, "local.pak"), "LOCAL");

        var indexStore = new AssetIndexStore(layout.AssetIndex);
        var bindingsStore = new AssetBindingsStore(layout.AssetBindings);
        var coordinator = new AppAssetCoordinator();
        AssetMountService.BindManual(app, badSlot, localDir, bindingsStore);
        AssetMountService.PrepareForLaunch(app, layout, bindingsStore, indexStore, DefaultAssetMounter.Instance, ct);

        // 1) Failure on 2nd payload file checksum during Phase 1 staging: zero live files created & local mount restored cleanly!
        var stageErr = await Assert.ThrowsAsync<GizletException>(() => coordinator.InstallHostedDlcAsync(
            app,
            "hd",
            layout,
            bindingsStore,
            DefaultAssetMounter.Instance,
            isProcessRunning: _ => false,
            installAsset: token => PackageReader.InstallAsset(app.Directory, app.Manifest, badSlot, badGzlaPath, token),
            ct));
        Assert.Equal(GizletError.PackageChecksums, stageErr.Error);
        Assert.False(File.Exists(Path.Combine(app.Directory, "packs", "hd", "a_first.pak")));
        Assert.Equal("LOCAL", File.ReadAllText(Path.Combine(app.Directory, "packs", "hd", "local.pak")));
        Assert.Equal(AssetBindingMode.Manual, bindingsStore.ForApp(id)["hd"].Mode);
        Assert.Empty(Directory.GetDirectories(Path.Combine(app.Directory, ".gizlet"), "staging-*"));

        // 2) Valid .gzla with 2 files where Phase 2 commit fails on 2nd file move: 1st committed file & newly created dirs roll back so RestoreMounts succeeds!
        var goodGzla = WriteGzla(temp.Combine("rb-good"), id, "hd", "packs/hd",
            ("a_first.pak", "GOOD-ONE"u8.ToArray()),
            ("b_second.pak", "GOOD-TWO"u8.ToArray()));
        var goodSlot = new ManifestAsset("hd", "packs/hd", goodGzla.Size, goodGzla.Sha256)
        {
            Kind = AssetKind.Dir,
            Download = true,
            Required = false,
        };
        var manifestGood = app.Manifest with { Assets = [goodSlot] };

        var moveErr = await Assert.ThrowsAsync<IOException>(() => coordinator.InstallHostedDlcAsync(
            app,
            "hd",
            layout,
            bindingsStore,
            DefaultAssetMounter.Instance,
            isProcessRunning: _ => false,
            installAsset: token => PackageReader.InstallAssetCore(
                app.Directory,
                manifestGood,
                goodSlot,
                goodGzla.Path,
                beforeCommitMove: mounted =>
                {
                    if (mounted.EndsWith("b_second.pak", StringComparison.Ordinal))
                        throw new IOException("simulated mid-commit failure");
                },
                token),
            ct));
        Assert.Contains("simulated mid-commit failure", moveErr.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(app.Directory, "packs", "hd", "a_first.pak")));
        Assert.Equal("LOCAL", File.ReadAllText(Path.Combine(app.Directory, "packs", "hd", "local.pak")));
        Assert.Equal(AssetBindingMode.Manual, bindingsStore.ForApp(id)["hd"].Mode);
        Assert.Empty(Directory.GetDirectories(Path.Combine(app.Directory, ".gizlet"), "staging-*"));
    }

    [Fact]
    public void PrepareForLaunchRollsBackEarlierMountsWhenLaterSlotFails()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = "io.gizlet.launch-rollback";
        var slot1 = new ManifestAsset("data1", "mount1", 0, "") { Kind = AssetKind.Dir, Download = false, Required = true };
        var slot2 = new ManifestAsset("data2", "mount2", 0, "") { Kind = AssetKind.Dir, Download = false, Required = true };
        var gzl = WriteSchema5Package(temp.Combine("lrb-pkg"), id, "1.0.0", "x86_64-pc-windows-msvc", [slot1, slot2]);
        var layout = new DataLayout(temp.Combine("lrb-layout"));
        var library = new AppLibrary(layout, X64);
        var app = library.Install(gzl, origin: null, assets: [], _ => false);

        var dir1 = temp.Combine("lrb-dir1");
        var dir2 = temp.Combine("lrb-dir2");
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);
        File.WriteAllText(Path.Combine(dir1, "one.pak"), "ONE");
        File.WriteAllText(Path.Combine(dir2, "two.pak"), "TWO");

        var indexStore = new AssetIndexStore(layout.AssetIndex);
        var bindingsStore = new AssetBindingsStore(layout.AssetBindings);
        AssetMountService.BindManual(app, slot1, dir1, bindingsStore);
        AssetMountService.BindManual(app, slot2, dir2, bindingsStore);

        var failOnSecond = new FailingSecondMountMounter(DefaultAssetMounter.Instance, failSuffix: "mount2");
        var err = Assert.Throws<IOException>(() =>
            AssetMountService.PrepareForLaunch(app, layout, bindingsStore, indexStore, failOnSecond, ct));
        Assert.Contains("simulated mount2 failure", err.Message, StringComparison.Ordinal);

        // Slot 1's mount MUST have been rolled back so zero orphan mount or tracking file remains!
        Assert.False(Directory.Exists(Path.Combine(app.Directory, "mount1")));
        Assert.False(Directory.Exists(Path.Combine(app.Directory, "mount2")));
        Assert.False(File.Exists(Path.Combine(app.Directory, ".gizlet", "local-mounts.json")));
        // Source files untouched!
        Assert.Equal("ONE", File.ReadAllText(Path.Combine(dir1, "one.pak")));
        Assert.Equal("TWO", File.ReadAllText(Path.Combine(dir2, "two.pak")));
    }

    sealed class FailingSecondMountMounter(IAssetMounter inner, string failSuffix) : IAssetMounter
    {
        public void MountDirectory(string mountPath, string sourceDirectory)
        {
            if (mountPath.EndsWith(failSuffix, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"simulated {failSuffix} failure");
            inner.MountDirectory(mountPath, sourceDirectory);
        }

        public void MountFile(string mountPath, string sourceFile, out bool isCopy) =>
            inner.MountFile(mountPath, sourceFile, out isCopy);

        public void UnmountDirectory(string mountPath) => inner.UnmountDirectory(mountPath);

        public void UnmountFile(string mountPath, bool wasCopy) => inner.UnmountFile(mountPath, wasCopy);
    }

    [Fact]
    public void CompiledRuleTreeEvaluatesDirectZipRulesBeforeTransparentRomInspection()
    {
        var ct = TestContext.Current.CancellationToken;
        var arcadeZip = temp.Combine("mslug.zip");
        File.WriteAllBytes(arcadeZip, CreateZip(
            ("201-p1.p1", "PROG"u8.ToArray(), 0u),
            ("201-c1.c1", "CHAR"u8.ToArray(), 0u)));

        var zipSlotRule = new AssetDetectRule
        {
            Extensions = [".zip"],
            Checks = [new AssetCheck { ZipEntries = ["201-p1.p1", "201-c1.c1"] }],
        };
        var tree = CompiledRuleTree.Compile([
            new RuleSource("io.gizlet.fbneo-mslug", "romset", AssetKind.File, [zipSlotRule]),
        ]);

        var matches = tree.MatchFile(arcadeZip, ct);
        var hit = Assert.Single(matches);
        Assert.Equal("io.gizlet.fbneo-mslug", hit.Rule.AppId);
        Assert.Equal("romset", hit.Rule.SlotName);
        Assert.Equal(arcadeZip, hit.MatchedPath);
        Assert.Null(hit.ZipEntry); // Matched the .zip archive directly, not an extracted inner file!

        // BindManual on a .zip-targeted slot also binds the .zip file directly (ZipEntry == null).
        var slot = new ManifestAsset("romset", "roms/mslug.zip", 0, "")
        {
            Kind = AssetKind.File,
            Download = false,
            Required = true,
            Detect = [zipSlotRule],
        };
        var gzl = WriteSchema5Package(temp.Combine("zip-slot-pkg"), "io.gizlet.fbneo-mslug", "1.0.0", "x86_64-pc-windows-msvc", [slot]);
        var layout = new DataLayout(temp.Combine("zip-slot-layout"));
        var app = new AppLibrary(layout, X64).Install(gzl, origin: null, assets: [], _ => false);
        var bindingsStore = new AssetBindingsStore(layout.AssetBindings);
        var binding = AssetMountService.BindManual(app, slot, arcadeZip, bindingsStore);
        Assert.Null(binding.ZipEntry);
        Assert.Equal(Path.GetFullPath(arcadeZip), binding.Path);
    }

    [Fact]
    public void PackageManifestAcceptsValidGenericRomDescriptorAndRejectsInvalidOnes()
    {
        const string validJson = """
            {
              "schema": 5,
              "kind": "app",
              "runtime": 1,
              "id": "io.gizlet.platform.nes",
              "name": "NES ROM Runner",
              "version": "0.1.0",
              "platform": "nes",
              "target": "aarch64-unknown-linux-gnu",
              "tier": "lite",
              "runner": "github.com/gizlet/runtime-rag",
              "args": ["--core", "nestopia"],
              "entry": "rom/game.nes",
              "assets": [{
                "name": "rom",
                "mount": "rom/game.nes",
                "kind": "file",
                "download": false,
                "required": true,
                "generic": true,
                "detect": [{
                  "extensions": [".nes", ".unf"],
                  "dirs": ["nes", "fc"],
                  "exclude": ["bios.nes", "bios/disksys.nes"]
                }]
              }]
            }
            """;
        var manifest = PackageManifest.Parse(Encoding.UTF8.GetBytes(validJson));
        var slot = Assert.Single(manifest.Assets);
        Assert.True(slot.Generic);
        Assert.True(slot.NeedsSchema5);
        Assert.Equal(["nes", "fc"], slot.Detect[0].Dirs);
        Assert.Equal(["bios.nes", "bios/disksys.nes"], slot.Detect[0].Exclude);
        Assert.True(slot.ToJsonObject(schema5: true)["generic"]?.GetValue<bool>());

        // Non-generic file slot still rejects dirs/exclude.
        var badNonGeneric = validJson.Replace("\"generic\": true,", "\"generic\": false,");
        Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(badNonGeneric)));

        // Native platform rejected for generic descriptor.
        var badNative = validJson.Replace("\"platform\": \"nes\"", "\"platform\": \"native\"");
        Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(badNative)));

        // sha256 rejected on generic descriptor.
        var badSha = validJson.Replace("\"exclude\": [\"bios.nes\", \"bios/disksys.nes\"]", "\"sha256\": [\"" + new string('a', 64) + "\"]");
        Assert.Throws<GizletException>(() => PackageManifest.Parse(Encoding.UTF8.GetBytes(badSha)));

        // Publish Console ResolvedBuildAsset preserves generic = true through ToManifestAsset().
        var resolved = new ResolvedBuildAsset
        {
            Name = "rom",
            Mount = "rom/game.nes",
            Kind = AssetKind.File,
            Download = false,
            Required = true,
            Generic = true,
            Detect = [.. slot.Detect],
        };
        var converted = resolved.ToManifestAsset();
        Assert.True(converted.Generic);
        Assert.True(converted.NeedsSchema5);
        Assert.Equal(["nes", "fc"], converted.Detect[0].Dirs);
        Assert.Equal(["bios.nes", "bios/disksys.nes"], converted.Detect[0].Exclude);
        Assert.True(converted.ToJsonObject(schema5: true)["generic"]?.GetValue<bool>());

        // CollectSources skips generic platform descriptors so single-slot desktop scanning does not
        // auto-bind them, while CompiledRuleTree itself honors dirs/exclude on file & zip rules.
        Assert.Empty(CompiledRuleTree.CollectSources(catalog: null, installedManifests: [manifest]));

        var tree = CompiledRuleTree.Compile([new RuleSource(manifest.Id, slot.Name, slot.Kind, slot.Detect)]);
        var nesDir = temp.Combine("roms", "nes");
        var otherDir = temp.Combine("roms", "snes");
        var biosSubDir = Path.Combine(nesDir, "bios");
        Directory.CreateDirectory(biosSubDir);
        Directory.CreateDirectory(otherDir);

        var okRom = Path.Combine(nesDir, "mario.nes");
        var excludedBase = Path.Combine(nesDir, "bios.nes");
        var excludedSub = Path.Combine(biosSubDir, "disksys.nes");
        var wrongDirRom = Path.Combine(otherDir, "mario.nes");
        var okZip = Path.Combine(nesDir, "zelda.zip");
        var excludedZip = Path.Combine(nesDir, "bios-pack.zip");
        var romBytes = Encoding.ASCII.GetBytes("NES\u001aPAYLOAD");
        File.WriteAllBytes(okRom, romBytes);
        File.WriteAllBytes(excludedBase, romBytes);
        File.WriteAllBytes(excludedSub, romBytes);
        File.WriteAllBytes(wrongDirRom, romBytes);
        File.WriteAllBytes(okZip, CreateZip(("zelda.nes", romBytes, 0u)));
        File.WriteAllBytes(excludedZip, CreateZip(("bios.nes", romBytes, 0u)));

        Assert.Single(tree.MatchFile(okRom));
        Assert.Single(tree.MatchFile(okZip));
        Assert.Empty(tree.MatchFile(excludedBase));
        Assert.Empty(tree.MatchFile(excludedSub));
        Assert.Empty(tree.MatchFile(wrongDirRom));
        Assert.Empty(tree.MatchFile(excludedZip));
    }

    static void CreateDirLinkOrJunction(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is UnauthorizedAccessException or IOException)
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            proc?.WaitForExit();
            if (!Directory.Exists(linkPath)) throw;
        }
    }
}
