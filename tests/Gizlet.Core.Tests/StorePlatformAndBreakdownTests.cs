using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Card;
using Gizlet.Core.Packages;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

/// <summary>Games platform filtering, defensive runtime hiding, and TF card runtime write-size breakdowns.</summary>
public class StorePlatformAndBreakdownTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void ForegroundAppsDefaultToNativePlatformWhileServicesAndRuntimesStayNull()
    {
        var legacyGame = new StoreGizlet { Kind = "app", Category = "game", Platform = null };
        var blankGame = new StoreGizlet { Kind = "app", Category = "game", Platform = "  " };
        var portGame = new StoreGizlet { Kind = "app", Category = "game", Platform = "Port" };
        var portMasterGame = new StoreGizlet { Kind = "app", Category = "game", Platform = "portmaster" };
        var nesGame = new StoreGizlet { Kind = "app", Category = "game", Platform = "NES" };
        var app = new StoreGizlet { Kind = "app", Category = "app", Platform = null };
        var portApp = new StoreGizlet { Kind = "app", Category = "app", Platform = "port" };
        var nesApp = new StoreGizlet { Kind = "app", Category = "app", Platform = "NES" };
        var service = new StoreGizlet { Kind = "service", Category = "game", Platform = "portmaster" };
        var runtime = new StoreGizlet { Kind = "runtime", Category = "game", Platform = "portmaster" };

        Assert.Equal("native", legacyGame.EffectiveGamePlatform);
        Assert.False(legacyGame.HasNonNativePlatform);
        Assert.Equal("native", blankGame.EffectiveGamePlatform);
        Assert.Equal("port", portGame.EffectiveGamePlatform);
        Assert.True(portGame.HasNonNativePlatform);
        Assert.Equal("portmaster", portMasterGame.EffectiveGamePlatform);
        Assert.True(portMasterGame.HasNonNativePlatform);
        Assert.Equal("nes", nesGame.EffectiveGamePlatform);
        Assert.True(nesGame.HasNonNativePlatform);
        Assert.Equal("native", app.EffectiveGamePlatform);
        Assert.False(app.HasNonNativePlatform);
        Assert.Equal("port", portApp.EffectiveGamePlatform);
        Assert.True(portApp.HasNonNativePlatform);
        Assert.Equal("nes", nesApp.EffectiveGamePlatform);
        Assert.True(nesApp.HasNonNativePlatform);
        Assert.Null(service.EffectiveGamePlatform);
        Assert.Null(runtime.EffectiveGamePlatform);
        Assert.True(runtime.IsRuntime);
        Assert.True(StoreGamePlatforms.IsKnown("port"));
        Assert.True(StoreGamePlatforms.IsKnown(" PORT "));
        Assert.True(StoreGamePlatforms.IsKnown("portmaster"));
        Assert.True(StoreGamePlatforms.IsKnown("dc"));
        Assert.True(StoreGamePlatforms.IsKnown("naomi"));
        Assert.True(StoreGamePlatforms.IsKnown("atomiswave"));
    }

    [Fact]
    public void FilterablePlatformsExcludePortMasterWhileKeepingLegacyDecoding()
    {
        Assert.Equal(
            [
                "native",
                "port",
                "portmaster",
                "nes",
                "snes",
                "gb",
                "gba",
                "pce",
                "wswan",
                "psp",
                "dc",
                "naomi",
                "atomiswave",
            ],
            StoreGamePlatforms.All);
        Assert.Equal(
            [
                "native",
                "port",
                "nes",
                "snes",
                "gb",
                "gba",
                "pce",
                "wswan",
                "psp",
                "dc",
                "naomi",
                "atomiswave",
            ],
            StoreGamePlatforms.Filterable);
        Assert.DoesNotContain(StoreGamePlatforms.PortMaster, StoreGamePlatforms.Filterable);
        Assert.Equal(StoreGamePlatforms.Port, StoreGamePlatforms.Filterable[1]);
        Assert.Equal(StoreGamePlatforms.Nes, StoreGamePlatforms.Filterable[2]);
        Assert.Equal(StoreGamePlatforms.Port, StoreGamePlatforms.All[1]);
        Assert.Equal(StoreGamePlatforms.PortMaster, StoreGamePlatforms.All[2]);
        Assert.Equal("port", StoreGamePlatforms.Normalize(" PORT "));
        Assert.Equal("portmaster", StoreGamePlatforms.Normalize("PortMaster"));
        Assert.True(StoreGamePlatforms.IsKnown(StoreGamePlatforms.PortMaster));
    }

    [Fact]
    public async Task StoreGizletDecodesInstallerSubcategoryAndPermissionsIncludingAssetsScanAndStoreInstall()
    {
        Assert.Equal(
            [
                "apps.read",
                "apps.launch",
                "status.read",
                "system.open",
                "device.control",
                "fs.external",
                "saves.manage",
                "packages.manage",
                "assets.scan",
                "store.install",
            ],
            StorePermissions.All);
        Assert.True(StorePermissions.IsKnown("assets.scan"));
        Assert.True(StorePermissions.IsKnown(" STORE.INSTALL "));
        Assert.True(StoreSubcategories.IsKnown("installer"));
        Assert.True(StoreSubcategories.IsKnown(" INSTALLER "));

        var handler = new Server(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/gizlets/github.com/gizlet/installer-nes" => Json("""
                {
                  "repo":"github.com/gizlet/installer-nes",
                  "id":"io.gizlet.installer-nes",
                  "name":"NES Installer",
                  "kind":"app",
                  "category":"app",
                  "platform":"native",
                  "tags":["installer","Installer"],
                  "permissions":["apps.read","apps.launch","assets.scan","store.install","ASSETS.SCAN"],
                  "version":"1.0.0"
                }
                """),
            "/api/v1/gizlets/github.com/gizlet/legacy-pm" => Json("""
                {
                  "repo":"github.com/gizlet/legacy-pm",
                  "id":"io.gizlet.legacy-pm",
                  "name":"Legacy PM",
                  "kind":"app",
                  "category":"game",
                  "platform":"portmaster",
                  "tags":null,
                  "permissions":null,
                  "version":"1.0.0"
                }
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var store = new StoreClient(new HttpClient(handler), new WindowsTarget(Architecture.X64));

        var installer = await store.GizletAsync("github.com/gizlet/installer-nes", Ct);
        Assert.True(installer.IsInstaller);
        Assert.False(installer.IsLauncher);
        Assert.Equal(["installer"], installer.EffectiveSubcategories);
        Assert.Equal(["apps.read", "apps.launch", "assets.scan", "store.install"], installer.EffectivePermissions);

        var legacyPm = await store.GizletAsync("github.com/gizlet/legacy-pm", Ct);
        Assert.Equal(StoreGamePlatforms.PortMaster, legacyPm.EffectiveGamePlatform);
        Assert.True(legacyPm.HasNonNativePlatform);
        Assert.False(legacyPm.IsInstaller);
        Assert.Empty(legacyPm.EffectiveSubcategories);
        Assert.Empty(legacyPm.EffectivePermissions);

        // Explicit subcategories field works alongside tags, while services/runtimes suppress app permissions.
        var explicitSub = new StoreGizlet
        {
            Kind = "app",
            Category = "app",
            Subcategories = ["installer"],
            Tags = ["utility", "installer"],
            Permissions = ["assets.scan", "store.install"],
        };
        Assert.True(explicitSub.IsInstaller);
        Assert.Equal(["installer", "utility"], explicitSub.EffectiveSubcategories);
        Assert.Equal(["assets.scan", "store.install"], explicitSub.EffectivePermissions);

        var service = new StoreGizlet
        {
            Kind = "service",
            Tags = ["network"],
            Permissions = ["assets.scan"],
        };
        Assert.False(service.IsInstaller);
        Assert.Equal(["network"], service.EffectiveSubcategories);
        Assert.Empty(service.EffectivePermissions);

        var runtime = new StoreGizlet
        {
            Kind = "runtime",
            Tags = ["installer"],
            Permissions = ["store.install"],
        };
        Assert.False(runtime.IsInstaller);
        Assert.Empty(runtime.EffectiveSubcategories);
        Assert.Empty(runtime.EffectivePermissions);
    }

    [Fact]
    public void PackageManifestParsesInstallerPermissions()
    {
        var manifest = PackageManifest.Parse("""
            {
              "schema": 2,
              "kind": "app",
              "id": "io.gizlet.installer-port",
              "name": "Port Installer",
              "version": "1.0.0",
              "runtime": 1,
              "target": "aarch64-unknown-linux-gnu",
              "tier": "lite",
              "entry": "bin/installer",
              "permissions": ["apps.read", "apps.launch", "assets.scan", "store.install"]
            }
            """u8);
        Assert.Equal(["apps.read", "apps.launch", "assets.scan", "store.install"], manifest.Permissions);
    }

    [Fact]
    public async Task BrowseAndFeaturedHideRuntimesAndPassPlatformQuery()
    {
        var handler = new Server(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/featured" => Json("""
                {
                  "hero":[
                    {"repo":"github.com/gizlet/runtime-frt","id":"io.gizlet.runtime-frt","name":"FRT","kind":"runtime"},
                    {"repo":"github.com/gizlet/overeaten","id":"io.gizlet.overeaten","name":"Overeaten","kind":"app","category":"game"}
                  ],
                  "sections":[
                    {"id":"games","title":"Games","gizlets":[
                      {"repo":"github.com/gizlet/runtime-ra","id":"io.gizlet.runtime-ra","name":"RA","kind":"runtime"},
                      {"repo":"github.com/gizlet/micromages","id":"io.gizlet.micromages","name":"Micro Mages","kind":"app","category":"game","platform":"nes"}
                    ]}
                  ]
                }
                """),
            "/api/v1/gizlets" => Json("""
                {
                  "gizlets":[
                    {"repo":"github.com/gizlet/runtime-ra","id":"io.gizlet.runtime-ra","name":"RA","kind":"runtime"},
                    {"repo":"github.com/gizlet/micromages","id":"io.gizlet.micromages","name":"Micro Mages","kind":"app","category":"game","platform":"nes"}
                  ]
                }
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var store = new StoreClient(new HttpClient(handler), new WindowsTarget(Architecture.X64));

        var featured = await store.FeaturedAsync(Ct);
        Assert.Equal(["Overeaten"], featured.Hero.Select(g => g.Name));
        Assert.Equal(["Micro Mages"], featured.Sections.Single().Gizlets.Select(g => g.Name));

        var browse = await store.BrowseAsync(category: "game", platform: "NES", cancellationToken: Ct);
        Assert.Equal(["Micro Mages"], browse.Gizlets.Select(g => g.Name));
        Assert.Contains("category=game", handler.Requests.Last().Query, StringComparison.Ordinal);
        Assert.Contains("platform=nes", handler.Requests.Last().Query, StringComparison.Ordinal);

        _ = await store.BrowseAsync(category: "game", platform: "Port", cancellationToken: Ct);
        Assert.Contains("category=game", handler.Requests.Last().Query, StringComparison.Ordinal);
        Assert.Contains("platform=port", handler.Requests.Last().Query, StringComparison.Ordinal);

        var browseApps = await store.BrowseAsync(category: "app", platform: "NES", cancellationToken: Ct);
        Assert.Contains("category=app", handler.Requests.Last().Query, StringComparison.Ordinal);
        Assert.Contains("platform=nes", handler.Requests.Last().Query, StringComparison.Ordinal);
        Assert.Single(browseApps.Gizlets);

        var scanned = await store.BrowseAsync(mark: "scanned", cancellationToken: Ct);
        Assert.Equal(["Micro Mages"], scanned.Gizlets.Select(g => g.Name));
        Assert.Contains("mark=scanned", handler.Requests.Last().Query, StringComparison.Ordinal);
        Assert.DoesNotContain("sort=", handler.Requests.Last().Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DiscoverUsesDefaultListAndShelvesWithoutCallingFeatured()
    {
        var handler = new Server(request =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/v1/gizlets")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            var q = request.RequestUri.Query;
            if (q.Contains("hero=1", StringComparison.Ordinal))
            {
                if (q.Contains("cursor=p2", StringComparison.Ordinal))
                {
                    return Json("""
                        {
                          "gizlets":[
                            {"repo":"github.com/gizlet/hero-two","id":"io.gizlet.hero-two","name":"Hero Two","kind":"app","category":"app","hero":true}
                          ]
                        }
                        """);
                }
                return Json("""
                    {
                      "gizlets":[
                        {"repo":"github.com/gizlet/runtime-frt","id":"io.gizlet.runtime-frt","name":"FRT","kind":"runtime","hero":true},
                        {"repo":"github.com/gizlet/overeaten","id":"io.gizlet.overeaten","name":"Overeaten","kind":"app","category":"game","hero":true}
                      ],
                      "next_cursor":"p2"
                    }
                    """);
            }
            if (!q.Contains("category=", StringComparison.Ordinal))
            {
                return Json("""
                    {
                      "gizlets":[
                        {"repo":"github.com/gizlet/runtime-frt","id":"io.gizlet.runtime-frt","name":"FRT","kind":"runtime"},
                        {"repo":"github.com/gizlet/fallback-top","id":"io.gizlet.fallback-top","name":"Fallback Top","kind":"app","category":"game"}
                      ]
                    }
                    """);
            }
            if (q.Contains("category=game", StringComparison.Ordinal))
            {
                return Json("""
                    {
                      "gizlets":[
                        {"repo":"github.com/gizlet/micromages","id":"io.gizlet.micromages","name":"Micro Mages","kind":"app","category":"game","platform":"nes"}
                      ]
                    }
                    """);
            }
            return Json("""
                {
                  "gizlets":[
                    {"repo":"github.com/gizlet/browser","id":"io.gizlet.browser","name":"Browser","kind":"app","category":"app"}
                  ]
                }
                """);
        });
        var store = new StoreClient(new HttpClient(handler), new WindowsTarget(Architecture.X64));

        var discover = await store.DiscoverAsync(Ct);
        Assert.Equal(["Overeaten", "Hero Two"], discover.Hero.Select(g => g.Name));
        Assert.True(discover.Hero[0].Hero);
        Assert.Equal(["games", "apps"], discover.Sections.Select(s => s.Id));
        Assert.Equal(["Micro Mages"], discover.Sections[0].Gizlets.Select(g => g.Name));
        Assert.Equal(["Browser"], discover.Sections[1].Gizlets.Select(g => g.Name));
        Assert.Equal(5, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("/api/v1/gizlets", r.AbsolutePath));
        Assert.All(handler.Requests, r => Assert.DoesNotContain("mark=", r.Query, StringComparison.Ordinal));
        Assert.All(handler.Requests, r => Assert.DoesNotContain("sort=", r.Query, StringComparison.Ordinal));
        var heroReqs = handler.Requests.Where(r => r.Query.Contains("hero=1", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, heroReqs.Count);
        Assert.All(heroReqs, r => Assert.Contains("limit=100", r.Query, StringComparison.Ordinal));
        Assert.Contains("cursor=p2", heroReqs[1].Query, StringComparison.Ordinal);
        var lead = Assert.Single(handler.Requests, r => !r.Query.Contains("category=", StringComparison.Ordinal) && !r.Query.Contains("hero=", StringComparison.Ordinal));
        Assert.Contains("limit=48", lead.Query, StringComparison.Ordinal);
        Assert.Contains("channel=dev", lead.Query, StringComparison.Ordinal);
        Assert.Contains("hosted=1", lead.Query, StringComparison.Ordinal);

        // Curated hero keeps all deduplicated non-runtime slides with no 3-item cap.
        var curated = StoreClient.BuildDiscover(
            [
                new StoreGizlet { Repo = "github.com/a/h1", Name = "H1", Kind = "app", Category = "game", Hero = true },
                new StoreGizlet { Repo = "github.com/a/rt", Name = "RT", Kind = "runtime", Hero = true },
                new StoreGizlet { Repo = "github.com/a/h2", Name = "H2", Kind = "app", Category = "app", Hero = true },
                new StoreGizlet { Repo = "github.com/a/h3", Name = "H3", Kind = "app", Category = "game", Hero = true },
                new StoreGizlet { Repo = "github.com/a/h4", Name = "H4", Kind = "app", Category = "app", Hero = true },
                new StoreGizlet { Repo = "github.com/a/H2", Name = "H2 dup", Kind = "app", Category = "app", Hero = true },
            ],
            [new StoreGizlet { Repo = "github.com/a/f1", Name = "F1", Kind = "app", Category = "game" }],
            [],
            []);
        Assert.Equal(["H1", "H2", "H3", "H4"], curated.Hero.Select(g => g.Name));

        // When no hero items are marked, Discover caps fallback hero slides at 3 from featured (or games + apps).
        var featuredFallback = StoreClient.BuildDiscover(
            [],
            [
                new StoreGizlet { Repo = "github.com/a/f1", Name = "F1", Kind = "app", Category = "game" },
                new StoreGizlet { Repo = "github.com/a/f2", Name = "F2", Kind = "app", Category = "app" },
                new StoreGizlet { Repo = "github.com/a/f3", Name = "F3", Kind = "app", Category = "game" },
                new StoreGizlet { Repo = "github.com/a/f4", Name = "F4", Kind = "app", Category = "app" },
                new StoreGizlet { Repo = "github.com/a/f5", Name = "F5", Kind = "app", Category = "game" },
            ],
            [],
            []);
        Assert.Equal(["F1", "F2", "F3"], featuredFallback.Hero.Select(g => g.Name));

        var fallback = StoreClient.BuildDiscover(
            [],
            [
                new StoreGizlet { Repo = "github.com/a/g1", Name = "G1", Kind = "app", Category = "game" },
                new StoreGizlet { Repo = "github.com/a/g2", Name = "G2", Kind = "app", Category = "game" },
            ],
            [
                new StoreGizlet { Repo = "github.com/a/g1", Name = "G1 dup", Kind = "app", Category = "app" },
                new StoreGizlet { Repo = "github.com/a/a1", Name = "A1", Kind = "app", Category = "app" },
                new StoreGizlet { Repo = "github.com/a/a2", Name = "A2", Kind = "app", Category = "app" },
            ]);
        Assert.Equal(["G1", "G2", "A1"], fallback.Hero.Select(g => g.Name));
    }

    [Fact]
    public async Task DiscoverFollowsEveryHeroPageAndStopsOnRepeatedCursor()
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var handler = new Server(request =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            if (q["hero"] != "1") return Json("""{"gizlets":[],"next_cursor":"unused"}""");
            Assert.True(visited.Add(q["cursor"] ?? ""), "Repeated hero cursor");
            var page = q["cursor"] switch
            {
                null => 0,
                "last+/=&" => 10,
                var cursor => int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture),
            };
            if (page == 10)
            {
                return Json("""
                    {"gizlets":[
                      {"repo":"github.com/dev/ITEM-0","id":"dev.item-0","name":"Duplicate","hero":true},
                      {"repo":"github.com/dev/other","id":"dev.other","name":"Other","hero":false,"awesome":true},
                      {"repo":"github.com/dev/legacy","id":"dev.legacy","name":"Legacy"},
                      {"repo":"gizlet.io/dev/last","id":"dev.last","name":"Last","kind":"service","hero":true}
                    ],"next_cursor":"9"}
                    """);
            }
            var items = Enumerable.Range(100 * page, 100).Select(n => new
            {
                repo = $"github.com/dev/item-{n}", id = $"dev.item-{n}", name = $"Item {n}", hero = true, awesome = false,
            });
            var next = page == 9 ? "last+/=&" : (page + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Json(System.Text.Json.JsonSerializer.Serialize(new { gizlets = items, next_cursor = next }));
        });
        var store = new StoreClient(new HttpClient(handler), new WindowsTarget(Architecture.X64));
        var discover = await store.DiscoverAsync(Ct);
        Assert.Equal(Enumerable.Range(0, 1000).Select(n => $"Item {n}").Append("Last"), discover.Hero.Select(g => g.Name));
        Assert.Equal(14, handler.Requests.Count); // Eleven hero pages plus three single-page lists.
        Assert.All(handler.Requests, uri =>
        {
            Assert.DoesNotContain("mark=", uri.Query, StringComparison.Ordinal);
            Assert.DoesNotContain("sort=", uri.Query, StringComparison.Ordinal);
            Assert.Contains("channel=dev", uri.Query, StringComparison.Ordinal);
            Assert.Contains("hosted=1", uri.Query, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoverKeepsLoadedHeroesOrFallsBackOnlyWhenEmpty(bool partial)
    {
        var handler = new Server(request =>
        {
            var q = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            if (q["category"] is not null) return Json("""{"gizlets":[]}""");
            if (q["hero"] is null) return Json("""
                {"gizlets":[{"repo":"github.com/a/top1","name":"One"},{"repo":"github.com/a/top2","name":"Two"},
                            {"repo":"github.com/a/top3","name":"Three"},{"repo":"github.com/a/top4","name":"Four"}]}
                """);
            if (q["cursor"] is null) return Json("""
                {"gizlets":[{"repo":"github.com/a/legacy","name":"Legacy"},{"repo":"github.com/a/rt","kind":"runtime","hero":true}],"next_cursor":"second"}
                """);
            if (!partial) return Json("""{"gizlets":[]}""");
            if (q["cursor"] == "second") return Json("""
                {"gizlets":[{"repo":"github.com/a/pick","name":"Pick","hero":true}],"next_cursor":"failed"}
                """);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var store = new StoreClient(new HttpClient(handler), new WindowsTarget(Architecture.X64));
        var discover = await store.DiscoverAsync(Ct);
        string[] expected = partial ? ["Pick"] : ["One", "Two", "Three"];
        Assert.Equal(expected, discover.Hero.Select(g => g.Name));
        Assert.Equal(partial ? 6 : 5, handler.Requests.Count);
    }

    [Fact]
    public async Task DiscoverPropagatesCancellationDuringHeroPagination()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var handler = new Server(request =>
        {
            if (request.RequestUri!.Query.Contains("cursor=next", StringComparison.Ordinal)) cancel.Cancel();
            return Json("""{"gizlets":[],"next_cursor":"next"}""");
        });
        var store = new StoreClient(new HttpClient(handler), new WindowsTarget(Architecture.X64));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.DiscoverAsync(cancel.Token));
        Assert.Contains(handler.Requests, uri => uri.Query.Contains("cursor=next", StringComparison.Ordinal));
    }

    [Fact]
    public void DetailCollectsDistinctRuntimeDependenciesFromPackages()
    {
        var gizlet = new StoreGizlet
        {
            Repo = "github.com/gizlet/pm-game",
            Kind = "app",
            Category = "game",
            Platform = "portmaster",
            Packages =
            [
                new StorePackage
                {
                    File = "a.gzl",
                    Target = "aarch64-unknown-linux-gnu",
                    Tier = "lite",
                    Runner = "github.com/gizlet/runtime-pm",
                    Runtimes = ["github.com/gizlet/runtime-frt", "github.com/gizlet/runtime-pm"],
                },
            ],
        };
        Assert.Equal(["github.com/gizlet/runtime-pm", "github.com/gizlet/runtime-frt"], gizlet.RuntimeDependencies);
    }

    [Fact]
    public void WriteSizeBreakdownDeduplicatesSharedRuntimesAndSkipsInstalledOrStaged()
    {
        using var temp = new TempDirectory();
        var cache = new HandheldCache(new DataLayout(temp.Combine("data")));

        CachedPackage WriteCached(string id, string repo, string kind, string version, params string[] deps)
        {
            var pkg = new TestPackage
            {
                Schema = kind == "runtime" ? 3 : 2,
                Id = id,
                Version = version,
                Kind = kind,
                Entry = kind == "runtime" ? null : "run.sh",
                Rootfs = kind == "runtime" ? "rootfs.squashfs" : null,
                Target = HandheldTarget.Gnu,
                Tier = "lite",
                Machine = 0,
            };
            var part = cache.Download(id);
            var bytes = pkg.Build();
            File.WriteAllBytes(part, bytes);
            return cache.Add(part, new CachedPackage
            {
                Id = id,
                Version = version,
                Kind = kind,
                Size = bytes.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                Repo = repo,
                Channel = "stable",
                File = PlanChange.PackageFile(id, version, HandheldTarget.Gnu, "lite"),
                Target = HandheldTarget.Gnu,
                Tier = "lite",
                UnpackedBytes = bytes.Length * 2,
                Name = id,
                RuntimeDeps = [.. deps],
            });
        }

        var runtime = WriteCached("io.gizlet.runtime-ra", "github.com/gizlet/runtime-ra", "runtime", "1.0.0");
        var game1 = WriteCached("io.gizlet.game1", "github.com/gizlet/game1", "app", "1.0.0", "github.com/gizlet/runtime-ra");
        var game2 = WriteCached("io.gizlet.game2", "github.com/gizlet/game2", "app", "1.0.0", "io.gizlet.runtime-ra");

        // Fresh card: shared runtime counted once across both games.
        var combined = RuntimeResolver.ComputeBreakdown([game1, game2], cache, HandheldTarget.R36);
        Assert.Equal(game1.Size + game2.Size, combined.AppBytes);
        Assert.Equal(runtime.Size, combined.RuntimeBytes);
        Assert.Equal(1, combined.RuntimeCount);
        Assert.Equal(0, combined.UnknownRuntimeCount);
        Assert.Equal(game1.Size + game2.Size + runtime.Size, combined.TotalBytes);

        // Runtime already installed on card: runtime bytes drop to 0.
        var onCard = RuntimeResolver.ComputeBreakdown(
            [game1],
            cache,
            HandheldTarget.R36,
            onCard: (spec, _) => string.Equals(spec, "github.com/gizlet/runtime-ra", StringComparison.OrdinalIgnoreCase)
                || string.Equals(spec, "io.gizlet.runtime-ra", StringComparison.OrdinalIgnoreCase)
                ? []
                : null);
        Assert.Equal(game1.Size, onCard.AppBytes);
        Assert.Equal(0, onCard.RuntimeBytes);
        Assert.Equal(0, onCard.RuntimeCount);
        Assert.False(onCard.HasMissingRuntimes);

        // Runtime already staged on editor: runtime bytes drop to 0, while ComputeStagedBreakdown reports it.
        var editor = new CardEditor(new CardInfo { FreeBytes = 500_000_000 });
        editor.Install(game1.Source(favorite: true, "en"), [runtime.Source(favorite: false, "en")]);
        var marginal = RuntimeResolver.ComputeBreakdown(
            [game2],
            cache,
            HandheldTarget.R36,
            staged: (spec, min) => editor.Installs.FirstOrDefault(i => i.MatchesRuntime(spec, min)));
        Assert.Equal(0, marginal.RuntimeBytes);
        Assert.Equal(0, marginal.RuntimeCount);

        var staged = RuntimeResolver.ComputeStagedBreakdown(editor);
        Assert.Equal(game1.Size, staged.AppBytes);
        Assert.Equal(runtime.Size, staged.RuntimeBytes);
        Assert.Equal(1, staged.RuntimeCount);

        // Order-independence when game A accepts cached v1.0.0 and game B requires uncached v2.0.0.
        var gameNeedsUncachedV2 = game2 with
        {
            Runtimes = [new StoreRuntimePackage { Id = "io.gizlet.runtime-ra", Repo = "github.com/gizlet/runtime-ra", Version = "2.0.0", Size = 9_000_000 }],
        };
        var ab = RuntimeResolver.ComputeBreakdown([game1, gameNeedsUncachedV2], cache, HandheldTarget.R36);
        var ba = RuntimeResolver.ComputeBreakdown([gameNeedsUncachedV2, game1], cache, HandheldTarget.R36);
        Assert.Equal(9_000_000, ab.RuntimeBytes);
        Assert.Equal(1, ab.RuntimeCount);
        Assert.Equal(ab, ba);

        // If v1.0.0 is staged but another game requires cached v2.0.0, v2.0.0 must still count as missing size.
        var runtimeV2 = WriteCached("io.gizlet.runtime-ra", "github.com/gizlet/runtime-ra", "runtime", "2.0.0");
        var gameNeedsV2 = game2 with
        {
            Runtimes = [new StoreRuntimePackage { Id = "io.gizlet.runtime-ra", Repo = "github.com/gizlet/runtime-ra", Version = "2.0.0", Size = runtimeV2.Size }],
        };
        var upgradeBreakdown = RuntimeResolver.ComputeBreakdown(
            [gameNeedsV2],
            cache,
            HandheldTarget.R36,
            staged: (spec, min) => editor.Installs.FirstOrDefault(i => i.MatchesRuntime(spec, min)));
        Assert.Equal(runtimeV2.Size, upgradeBreakdown.RuntimeBytes);
        Assert.Equal(1, upgradeBreakdown.RuntimeCount);

        // Uncached runtime with known offer size vs unknown offer size.
        var uncachedKnown = game1 with
        {
            RuntimeDeps = ["github.com/gizlet/runtime-missing-known", "github.com/gizlet/runtime-missing-unknown"],
            Runtimes =
            [
                new StoreRuntimePackage { Id = "io.gizlet.mk", Repo = "github.com/gizlet/runtime-missing-known", Version = "1.0.0", Size = 4_000_000 },
            ],
        };
        var uncachedBreakdown = RuntimeResolver.ComputeBreakdown([uncachedKnown], cache, HandheldTarget.R36);
        Assert.Equal(4_000_000, uncachedBreakdown.RuntimeBytes);
        Assert.Equal(1, uncachedBreakdown.RuntimeCount);
        Assert.Equal(1, uncachedBreakdown.UnknownRuntimeCount);
        Assert.True(uncachedBreakdown.HasMissingRuntimes);
    }

    [Fact]
    public async Task PlatformCatalogSyncsWithETagPersistsAndFiltersRequiresLocalAssets()
    {
        var builtIn = StorePlatformCatalog.BuiltIn;
        Assert.Equal(36, builtIn.Platforms.Count);
        Assert.Equal("nes", builtIn.CanonicalId("FC"));
        Assert.Equal("psx", builtIn.CanonicalId("PS1"));
        Assert.Equal("md", builtIn.CanonicalId("MegaDrive"));
        Assert.False(builtIn.Resolve("portmaster")!.Enabled);
        Assert.DoesNotContain(builtIn.Filterable, p => p.Id == "portmaster");

        var call = 0;
        string? seenIfNoneMatch = null;
        var handler = new Server(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/platforms")
            {
                call++;
                if (request.Headers.TryGetValues("If-None-Match", out var vals))
                {
                    seenIfNoneMatch = vals.FirstOrDefault();
                }
                if (call == 1)
                {
                    var resp = Json("""
                        {
                          "platforms": [
                            {"id":"native","name":"Gizlet","names":{"zh-CN":"原生"},"color":"#16a2a0","aliases":[],"folder_hints":[],"sort_order":10,"enabled":true,"system":true},
                            {"id":"coleco","name":"ColecoVision","names":{"zh-CN":"科莱科"},"color":"#336699","aliases":["colecovision"],"folder_hints":["coleco"],"sort_order":410,"enabled":true,"system":false}
                          ]
                        }
                        """);
                    resp.Headers.TryAddWithoutValidation("ETag", "W/\"plat-v1\"");
                    return resp;
                }
                if (call == 2)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (request.RequestUri.AbsolutePath == "/api/v1/gizlets")
            {
                return Json("""
                    {
                      "gizlets": [
                        {"repo":"github.com/gizlet/self-port","id":"io.gizlet.self-port","name":"Self Port","kind":"app","category":"game","platform":"port","hero":true,"requires_local_assets":false},
                        {"repo":"github.com/gizlet/rom-shell","id":"io.gizlet.rom-shell","name":"ROM Shell","kind":"app","category":"game","platform":"nes","hero":true,"requires_local_assets":true},
                        {"repo":"github.com/gizlet/nes-homebrew","id":"io.gizlet.nes-hb","name":"Micro Mages","kind":"app","category":"game","platform":"nes","requires_local_assets":false}
                      ]
                    }
                    """);
            }
            if (request.RequestUri.AbsolutePath == "/api/v1/featured")
            {
                return Json("""
                    {
                      "hero": [
                        {"repo":"github.com/gizlet/self-port","id":"io.gizlet.self-port","name":"Self Port","kind":"app","category":"game","platform":"port","requires_local_assets":false},
                        {"repo":"github.com/gizlet/rom-shell","id":"io.gizlet.rom-shell","name":"ROM Shell","kind":"app","category":"game","platform":"nes","requires_local_assets":true}
                      ],
                      "sections": [
                        {
                          "id": "games",
                          "title": "Games",
                          "gizlets": [
                            {"repo":"github.com/gizlet/nes-homebrew","id":"io.gizlet.nes-hb","name":"Micro Mages","kind":"app","category":"game","platform":"nes","requires_local_assets":false},
                            {"repo":"github.com/gizlet/rom-shell","id":"io.gizlet.rom-shell","name":"ROM Shell","kind":"app","category":"game","platform":"nes","requires_local_assets":true}
                          ]
                        }
                      ]
                    }
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var store = new StoreClient(new HttpClient(handler), new WindowsTarget(Architecture.X64));
        var tempRoot = Path.Combine(Path.GetTempPath(), $"gizlet-win-plat-{Guid.NewGuid():N}");
        try
        {
            var layout = new DataLayout(tempRoot);
            var first = await store.PlatformsAsync(cancellationToken: Ct);
            Assert.Equal(StorePlatformSyncOutcome.Updated, first.Outcome);
            Assert.NotNull(first.Catalog);
            Assert.Equal("W/\"plat-v1\"", first.Catalog!.Etag);
            Assert.Equal("科莱科", first.Catalog.DisplayName("colecovision", "zh-CN"));
            Assert.Equal("ColecoVision", first.Catalog.DisplayName("coleco", "en"));

            first.Catalog.Save(layout);
            var reloaded = StorePlatformCatalog.Load(layout);
            Assert.Equal("W/\"plat-v1\"", reloaded.Etag);
            Assert.Equal("coleco", reloaded.CanonicalId("colecovision"));

            var second = await store.PlatformsAsync(reloaded.Etag, Ct);
            Assert.Equal(StorePlatformSyncOutcome.NotModified, second.Outcome);
            Assert.Equal("W/\"plat-v1\"", seenIfNoneMatch);

            var third = await store.PlatformsAsync(reloaded.Etag, Ct);
            Assert.Equal(StorePlatformSyncOutcome.Unsupported, third.Outcome);

            var browsed = await store.BrowseAsync(category: "game", cancellationToken: Ct);
            Assert.Equal(["github.com/gizlet/self-port", "github.com/gizlet/nes-homebrew"], browsed.Gizlets.Select(g => g.Repo).ToList());

            var searched = await store.SearchAsync("game", cancellationToken: Ct);
            Assert.Equal(["github.com/gizlet/self-port", "github.com/gizlet/nes-homebrew"], searched.Gizlets.Select(g => g.Repo).ToList());

            var featured = await store.FeaturedAsync(Ct);
            Assert.Equal(["github.com/gizlet/self-port"], featured.Hero.Select(g => g.Repo).ToList());
            Assert.Equal(["github.com/gizlet/nes-homebrew"], featured.Sections[0].Gizlets.Select(g => g.Repo).ToList());

            var discover = await store.DiscoverAsync(Ct);
            Assert.Equal(["github.com/gizlet/self-port"], discover.Hero.Select(g => g.Repo).ToList());
            Assert.Equal(["github.com/gizlet/self-port", "github.com/gizlet/nes-homebrew"], discover.Sections[0].Gizlets.Select(g => g.Repo).ToList());
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.RequestUri!);
            var response = answer(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
