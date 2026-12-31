using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Packages;
using Gizlet.Core.Sites;

namespace Gizlet.Core.Store;

/// <summary>The Gizlet Store API (<c>&lt;site&gt;/api/v1</c>), asked for packages this machine runs.</summary>
public sealed class StoreClient
{
    public static readonly Uri DefaultApi = new("https://gizlet.io/api/");

    readonly HttpClient http;
    readonly WindowsTarget target;
    readonly GizletSite site;
    readonly Uri api;

    public StoreClient(HttpClient http, WindowsTarget target, GizletSite site)
    {
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        this.target = target;
        this.site = site ?? throw new ArgumentNullException(nameof(site));
        api = site.ApiUri;
    }

    public StoreClient(HttpClient http, WindowsTarget target, Uri? api = null)
    {
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        this.target = target;
        if (api is null)
        {
            site = GizletSite.OfficialDefault;
            this.api = DefaultApi;
        }
        else
        {
            site = new GizletSite(new Uri(GizletSite.FormatOrigin(api)), MirrorTable.Empty, isOverride: false);
            this.api = api;
        }
    }

    /// <summary>Desktops run packages of either tier; the Store falls back to lite when there is no full one.</summary>
    public const string Tier = "full";

    /// <summary>Default idle timeout per HTTP header or body chunk read during verified downloads.</summary>
    public static readonly TimeSpan DefaultDownloadReadTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Maximum idle wait for HTTP headers or any body chunk read during <see cref="DownloadAsync"/> /
    /// <see cref="DownloadAssetAsync"/> / <see cref="DownloadPackageBytesAsync"/> / <see cref="DownloadAssetBytesAsync"/>.
    /// Prevents <see cref="HttpCompletionOption.ResponseHeadersRead"/> streams from hanging indefinitely when a connection stalls.
    /// </summary>
    public TimeSpan DownloadReadTimeout { get; set; } = DefaultDownloadReadTimeout;

    public WindowsTarget Target => target;
    public GizletSite Site => site;

    /// <summary>
    /// Lists ask for the dev channel, so gizlets with only development releases are shown too; every
    /// card then carries its <see cref="StoreGizlet.Channels"/>. <c>hosted=1</c> asks for hosted
    /// gizlets (<c>gizlet.io/…</c>) as well, and <c>split=2</c> advertises Schema 5 asset slot
    /// support (optional DLCs, local slots, and declarative detect rules).
    /// </summary>
    const string ListChannel = "channel=dev&hosted=1&split=2";

    /// <summary>
    /// Fetches DB-configured runtime platforms (<c>GET /v1/platforms</c>) with conditional <c>If-None-Match</c>.
    /// </summary>
    public async Task<StorePlatformSyncResult> PlatformsAsync(string? ifNoneMatch = null, CancellationToken cancellationToken = default)
    {
        var requestUri = new Uri(api, "v1/platforms");
        EnsureAllowed(requestUri);
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        if (!string.IsNullOrWhiteSpace(ifNoneMatch))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch.Trim());
        }
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new GizletException(GizletError.StoreUnavailable, e.Message, e);
        }
        using (response)
        {
            EnsureAllowed(response.RequestMessage?.RequestUri);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return new(StorePlatformSyncOutcome.NotModified);
            }
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                return new(StorePlatformSyncOutcome.Unsupported);
            }
            await EnsureSuccess(response).ConfigureAwait(false);
            var payload = await response.Content.ReadFromJsonAsync<PlatformsAnswer>(JsonFile.Options, cancellationToken).ConfigureAwait(false);
            if (payload is null || payload.Platforms.Count == 0)
            {
                return new(StorePlatformSyncOutcome.Unsupported);
            }
            var etag = response.Headers.ETag?.ToString();
            if (string.IsNullOrWhiteSpace(etag) && response.Headers.TryGetValues("ETag", out var vals))
            {
                etag = vals.FirstOrDefault();
            }
            return new(StorePlatformSyncOutcome.Updated, StorePlatformCatalog.Normalize(payload.Platforms, etag));
        }
    }

    static bool IsStoreVisible(StoreGizlet gizlet) => !gizlet.IsRuntime && !gizlet.RequiresLocalAssets;

    /// <summary>
    /// The whole catalogue, apps, games and services alike, not only what this PC runs: the Store
    /// page marks those without a package for this PC Handheld (<see cref="Runs"/>), and any can be
    /// starred to write it to a handheld's card.
    /// </summary>
    public async Task<StoreFeatured> FeaturedAsync(CancellationToken cancellationToken = default)
    {
        var featured = await GetAsync<StoreFeatured>($"v1/featured?{ListChannel}", cancellationToken).ConfigureAwait(false);
        return featured with
        {
            Hero = featured.Hero.Where(IsStoreVisible).Select(Rewrite).ToList(),
            Sections = featured.Sections
                .Select(s => s with { Gizlets = s.Gizlets.Where(IsStoreVisible).Select(Rewrite).ToList() })
                .Where(s => s.Gizlets.Count > 0)
                .ToList(),
        };
    }

    /// <summary>
    /// Loads the Discover page from curated <c>hero=1</c> gizlets (falling back to Store-listed
    /// gizlets when none are marked hero) plus the top Games and Apps shelves, all in the Store's
    /// unified <c>default</c> order without calling <c>/v1/featured</c>.
    /// </summary>
    public async Task<StoreFeatured> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        async Task<IReadOnlyList<StoreGizlet>> LoadHeroAsync()
        {
            List<StoreGizlet> all = [];
            string? cursor = null;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                StoreSearch batch;
                try
                {
                    batch = await BrowseAsync(cursor: cursor, limit: 100, hero: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is GizletException or JsonException or IOException or OperationCanceledException)
                {
                    // Keep any earlier pages on a network error, timeout or unreadable response.
                    cancellationToken.ThrowIfCancellationRequested();
                    break;
                }
                // Older sites may ignore the hero filter and return the whole catalogue.
                all.AddRange(batch.Gizlets.Where(g => g.Hero));
                if (batch.NextCursor is not { Length: > 0 } next || !visited.Add(next)) break;
                cursor = next;
            }
            return all;
        }

        var heroTask = LoadHeroAsync();
        var featuredTask = BrowseAsync(limit: 48, cancellationToken: cancellationToken);
        var gamesTask = BrowseAsync(category: "game", limit: 12, cancellationToken: cancellationToken);
        var appsTask = BrowseAsync(category: "app", limit: 12, cancellationToken: cancellationToken);
        await Task.WhenAll(heroTask, featuredTask, gamesTask, appsTask).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return BuildDiscover(heroTask.Result, featuredTask.Result.Gizlets, gamesTask.Result.Gizlets, appsTask.Result.Gizlets);
    }

    /// <summary>
    /// Composes the Discover hero and sections from listed gizlets plus <c>game</c> and <c>app</c> shelves.
    /// </summary>
    public static StoreFeatured BuildDiscover(IReadOnlyList<StoreGizlet> featured, IReadOnlyList<StoreGizlet> games, IReadOnlyList<StoreGizlet> apps) =>
        BuildDiscover([], featured, games, apps);

    /// <summary>
    /// Composes the Discover hero and sections, keeping every curated <paramref name="explicitHero"/>
    /// slide (no 3-item cap) and falling back to the top 3 <paramref name="featured"/> (or <c>game</c>
    /// + <c>app</c>) items when no hero gizlets are marked.
    /// </summary>
    public static StoreFeatured BuildDiscover(
        IReadOnlyList<StoreGizlet> explicitHero,
        IReadOnlyList<StoreGizlet> featured,
        IReadOnlyList<StoreGizlet> games,
        IReadOnlyList<StoreGizlet> apps)
    {
        ArgumentNullException.ThrowIfNull(explicitHero);
        ArgumentNullException.ThrowIfNull(featured);
        ArgumentNullException.ThrowIfNull(games);
        ArgumentNullException.ThrowIfNull(apps);
        var cleanGames = games.Where(IsStoreVisible).ToList();
        var cleanApps = apps.Where(IsStoreVisible).ToList();

        List<StoreGizlet> hero = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in explicitHero.Where(IsStoreVisible))
        {
            if (seen.Add(item.Repo)) hero.Add(item);
        }
        if (hero.Count == 0)
        {
            var fallbackSource = featured.Any(IsStoreVisible)
                ? featured.Where(IsStoreVisible)
                : cleanGames.Concat(cleanApps);
            hero.AddRange(fallbackSource.Where(item => seen.Add(item.Repo)).Take(3));
        }

        var sections = new List<StoreSection>();
        if (cleanGames.Count > 0)
        {
            sections.Add(new StoreSection
            {
                Id = "games",
                Title = "Games",
                Titles = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["zh-CN"] = "游戏",
                    ["zh-TW"] = "遊戲",
                    ["ja"] = "ゲーム",
                },
                Gizlets = cleanGames.Take(12).ToList(),
            });
        }
        if (cleanApps.Count > 0)
        {
            sections.Add(new StoreSection
            {
                Id = "apps",
                Title = "Apps & tools",
                Titles = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["zh-CN"] = "应用",
                    ["zh-TW"] = "應用",
                    ["ja"] = "アプリ",
                },
                Gizlets = cleanApps.Take(12).ToList(),
            });
        }
        return new StoreFeatured { Hero = hero, Sections = sections };
    }

    public async Task<StoreSearch> SearchAsync(string query, string? cursor = null, int limit = 24, CancellationToken cancellationToken = default)
    {
        var path = $"v1/gizlets?q={Uri.EscapeDataString(query.Trim())}&limit={limit}&{ListChannel}";
        if (cursor is not null) path += $"&cursor={Uri.EscapeDataString(cursor)}";
        var search = await GetAsync<StoreSearch>(path, cancellationToken).ConfigureAwait(false);
        return search with { Gizlets = search.Gizlets.Where(IsStoreVisible).Select(Rewrite).ToList() };
    }

    /// <summary>
    /// Browses listed Store gizlets (optionally filtered by <paramref name="category"/>, game
    /// <paramref name="platform"/>, <paramref name="mark"/> such as <c>scanned</c>, or <paramref name="hero"/>)
    /// in the Store's unified <c>default</c> order, hiding shared runtime and local-asset entries defensively.
    /// </summary>
    public async Task<StoreSearch> BrowseAsync(string? category = null, string? platform = null, string? cursor = null, int limit = 48, string? mark = null, bool? hero = null, CancellationToken cancellationToken = default)
    {
        var parts = new List<string> { $"limit={limit}", ListChannel };
        if (category is { Length: > 0 }) parts.Add($"category={Uri.EscapeDataString(category)}");
        if (StoreGamePlatforms.Normalize(platform) is { } normalizedPlatform) parts.Add($"platform={Uri.EscapeDataString(normalizedPlatform)}");
        if (mark is { Length: > 0 }) parts.Add($"mark={Uri.EscapeDataString(mark)}");
        if (hero is { } h) parts.Add(h ? "hero=1" : "hero=0");
        if (cursor is not null) parts.Add($"cursor={Uri.EscapeDataString(cursor)}");
        var search = await GetAsync<StoreSearch>($"v1/gizlets?{string.Join('&', parts)}", cancellationToken).ConfigureAwait(false);
        return search with { Gizlets = search.Gizlets.Where(IsStoreVisible).Select(Rewrite).ToList() };
    }

    public async Task<StoreGizlet> GizletAsync(string repo, CancellationToken cancellationToken = default) =>
        Rewrite(await GetAsync<StoreGizlet>($"v1/gizlets/{RepoPath(repo)}?split=2", cancellationToken).ConfigureAwait(false));

    /// <summary>Whether the gizlet has a package for this machine. Services never run on a PC.</summary>
    public bool Runs(StoreGizlet gizlet) => gizlet.Kind == "app" && gizlet.Targets.Any(target.Runs);

    /// <summary>
    /// The handheld package of a gizlet on <paramref name="channel"/>, for an R36 card: the
    /// <c>aarch64-unknown-linux-gnu</c> one, else the static <c>-musl</c> one, of the lite tier. Apps
    /// and services alike.
    /// </summary>
    public async Task<StoreInstall> HandheldInstallAsync(string repo, ReleaseChannel channel, CancellationToken cancellationToken = default)
    {
        GizletException? missing = null;
        foreach (var triple in new[] { "aarch64-unknown-linux-gnu", "aarch64-unknown-linux-musl" })
        {
            try
            {
                var install = await GetAsync<StoreInstall>(
                    $"v1/gizlets/{RepoPath(repo)}/install?target={triple}&tier=lite&channel={channel.Name()}&split=2", cancellationToken).ConfigureAwait(false);
                if (install.Package is not { Url: not null, Sha256: not null, Size: not null } package) throw new GizletException(GizletError.StoreNotReady, repo);
                if (install.Kind is not ("app" or "service" or "runtime")) throw new GizletException(GizletError.PackageBadManifest, install.Kind);
                return install with
                {
                    Package = Rewrite(package),
                    Runtimes = install.Runtimes.Select(Rewrite).ToList(),
                };
            }
            catch (GizletException e) when (e.Error == GizletError.StoreNoPackage)
            {
                missing = e;
            }
        }
        throw missing ?? new GizletException(GizletError.StoreNoPackage, repo);
    }

    /// <summary>
    /// The handheld package of one release of a gizlet, <paramref name="tag"/>, which need not be the newest on
    /// <paramref name="channel"/> (a spare development build, the previous stable release): the release's own
    /// packages give the file, and what a channel installs says what the gizlet is (its id and GitHub's
    /// repository id). With no handheld package on either channel now, the gizlet's Store entry says it, with
    /// the repository id unknown (null). A release the Store no longer keeps, or that has no handheld package, is
    /// <see cref="GizletError.StoreNoPackage"/>.
    /// </summary>
    public async Task<StoreInstall> HandheldReleaseAsync(string repo, string tag, ReleaseChannel channel, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        StoreInstall? identity = null;
        foreach (var asked in new[] { channel, channel == ReleaseChannel.Dev ? ReleaseChannel.Stable : ReleaseChannel.Dev })
        {
            try
            {
                identity = await HandheldInstallAsync(repo, asked, cancellationToken).ConfigureAwait(false);
                if (identity.Tag == tag) return identity;
                break;
            }
            catch (GizletException e) when (e.Error is GizletError.StoreNoPackage or GizletError.StoreNotReady)
            {
            }
        }
        var release = await GetAsync<StoreRelease>($"v1/gizlets/{RepoPath(repo)}/releases/{Uri.EscapeDataString(tag)}?split=2", cancellationToken).ConfigureAwait(false);
        if (release.Status != "ready") throw new GizletException(GizletError.StoreNotReady, $"{repo} {tag}");
        var package = HandheldPackageOf(release.Packages) ?? throw new GizletException(GizletError.StoreNoPackage, $"{repo} {tag}");
        if (identity is null)
        {
            var gizlet = await GizletAsync(repo, cancellationToken).ConfigureAwait(false);
            if (gizlet.Kind is not ("app" or "service" or "runtime")) throw new GizletException(GizletError.PackageBadManifest, gizlet.Kind);
            identity = new StoreInstall { Repo = gizlet.Repo.Length > 0 ? gizlet.Repo : repo, Id = gizlet.Id, Name = gizlet.Name, Kind = gizlet.Kind };
        }
        return identity with
        {
            Tag = release.Tag.Length > 0 ? release.Tag : tag,
            Version = release.Version,
            Package = Rewrite(package),
            Runtimes = release.Runtimes.Select(Rewrite).ToList(),
        };
    }

    /// <summary>
    /// The package an R36 card takes among a release's: the lite <c>aarch64-unknown-linux-gnu</c> one, else the
    /// lite static <c>-musl</c> one, with its size, SHA-256 and address known; null when there is none.
    /// </summary>
    public static StorePackage? HandheldPackageOf(IEnumerable<StorePackage> packages)
    {
        ArgumentNullException.ThrowIfNull(packages);
        var complete = packages.Where(p => p.Tier == "lite" && p is { Url: not null, Sha256: not null, Size: not null }).ToList();
        return complete.FirstOrDefault(p => p.Target == "aarch64-unknown-linux-gnu") ?? complete.FirstOrDefault(p => p.Target == "aarch64-unknown-linux-musl");
    }

    /// <summary>
    /// The package to install from <paramref name="channel"/>: the best target the gizlet has for
    /// this machine. A channel with nothing to install answers 404 (<see cref="GizletError.StoreNoPackage"/>).
    /// </summary>
    public async Task<StoreInstall> InstallAsync(StoreGizlet gizlet, ReleaseChannel channel = ReleaseChannel.Stable, CancellationToken cancellationToken = default)
    {
        var triple = target.Triples.FirstOrDefault(gizlet.Targets.Contains)
            ?? throw new GizletException(GizletError.StoreNoPackage, gizlet.Repo);
        return await InstallForTargetAsync(gizlet.Repo, triple, channel, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Fetches the Store install offer for <paramref name="repo"/> and exact <paramref name="triple"/>.</summary>
    public async Task<StoreInstall> InstallForTargetAsync(string repo, string triple, ReleaseChannel channel = ReleaseChannel.Stable, CancellationToken cancellationToken = default)
    {
        var install = await GetAsync<StoreInstall>(
            $"v1/gizlets/{RepoPath(repo)}/install?target={Uri.EscapeDataString(triple)}&tier={Tier}&channel={channel.Name()}&split=2", cancellationToken).ConfigureAwait(false);
        if (install.Package is not { Url: not null, Sha256: not null, Size: not null } package) throw new GizletException(GizletError.StoreNotReady, repo);
        if (install.Kind != "app") throw new GizletException(GizletError.PackageService, install.Id);
        return install with { Package = Rewrite(package) };
    }

    /// <summary>The Windows package of the exact release chosen in My Gizlets, including an older build.</summary>
    public async Task<StorePackage> WindowsReleaseAsync(string repo, string tag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tag);
        var release = await GetAsync<StoreRelease>($"v1/gizlets/{RepoPath(repo)}/releases/{Uri.EscapeDataString(tag)}?split=2", cancellationToken).ConfigureAwait(false);
        if (release.Status != "ready" || release.Tag != tag || release.Repo.Length > 0 && release.Repo != repo)
        {
            throw new GizletException(GizletError.StoreNotReady, $"{repo} {tag}");
        }
        foreach (var triple in target.Triples)
        {
            var package = release.Packages.Where(p => p.Target == triple && p.Tier is Tier or "lite"
                    && p is { Url: not null, Size: not null, Sha256: not null })
                .OrderByDescending(p => p.Tier == Tier).FirstOrDefault();
            if (package is not null) return Rewrite(package);
        }
        throw new GizletException(GizletError.StoreNoPackage, $"{repo} {tag}");
    }

    /// <summary>
    /// Update status for Store installs, per target they were installed for, each on its own
    /// channel. On stable, an installed development release gets the stable release as an update,
    /// marked <see cref="StoreUpdate.Downgrade"/> when that is older, and stays current while there is none.
    /// </summary>
    public async Task<IReadOnlyList<StoreUpdate>> UpdatesAsync(IEnumerable<(StoreInstalled App, string Target)> installed, CancellationToken cancellationToken = default) =>
        await UpdatesAsync(installed, Tier, cancellationToken).ConfigureAwait(false);

    /// <summary>The same, for a device of <paramref name="tier"/>, such as a handheld's card.</summary>
    public async Task<IReadOnlyList<StoreUpdate>> UpdatesAsync(IEnumerable<(StoreInstalled App, string Target)> installed, string tier, CancellationToken cancellationToken = default)
    {
        var requestUri = new Uri(api, "v1/updates");
        EnsureAllowed(requestUri);
        var results = new List<StoreUpdate>();
        foreach (var group in installed.GroupBy(i => i.Target))
        {
            foreach (var chunk in group.Select(i => i.App).Chunk(200))
            {
                var body = new
                {
                    target = group.Key,
                    tier,
                    split = 2,
                    installed = chunk.Select(a => new { repo = a.Repo, repository_id = a.RepositoryId, id = a.Id, version = a.Version, channel = a.Channel.Name() }),
                };
                using var response = await http.PostAsJsonAsync(requestUri, body, JsonFile.Options, cancellationToken).ConfigureAwait(false);
                EnsureAllowed(response.RequestMessage?.RequestUri);
                await EnsureSuccess(response).ConfigureAwait(false);
                var answer = await response.Content.ReadFromJsonAsync<UpdatesAnswer>(JsonFile.Options, cancellationToken).ConfigureAwait(false);
                if (answer?.Gizlets is { } gizlets)
                {
                    results.AddRange(gizlets.Select(update => update with
                    {
                        Package = update.Package is { } package ? Rewrite(package) : null,
                        Runtimes = update.Runtimes.Select(Rewrite).ToList(),
                    }));
                }
            }
        }
        return results;
    }

    /// <summary>
    /// Downloads a package into <paramref name="directory"/>, checking its size and SHA-256 as the
    /// Store gave them. Returns the file's path; a mismatch leaves nothing behind.
    /// </summary>
    public Task<string> DownloadAsync(StorePackage package, string directory, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (package is not { Url: { } rawUrl, Sha256: { } sha256, Size: { } size })
            throw new GizletException(GizletError.StoreNotReady, package.File);
        return DownloadVerifiedAsync(rawUrl, size, sha256, PackageReader.MaxPackageBytes, ".gzl", directory,
            progress is null ? null : received => progress.Report((double)received / Math.Max(size, 1)),
            cancellationToken);
    }

    /// <summary>
    /// Downloads a shared <c>.gzla</c> asset pack into <paramref name="directory"/>, verifying its
    /// exact size and SHA-256. Returns the file's path; a mismatch leaves nothing behind.
    /// </summary>
    public Task<string> DownloadAssetAsync(StoreAsset asset, string directory, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.Url is not { } rawUrl || string.IsNullOrEmpty(asset.Sha256) || asset.Size <= 0)
            throw new GizletException(GizletError.StoreNotReady, asset.File.Length > 0 ? asset.File : asset.Name);
        return DownloadVerifiedAsync(rawUrl, asset.Size, asset.Sha256, PackageManifest.MaxAssetPackBytes, ".gzla", directory,
            progress is null ? null : received => progress.Report((double)received / Math.Max(asset.Size, 1)),
            cancellationToken);
    }

    /// <summary>
    /// Downloads a package with byte-delta progress reporting so callers downloading a Schema 4 code
    /// <c>.gzl</c> plus missing <c>.gzla</c> asset packs can report unified progress across all files.
    /// </summary>
    public Task<string> DownloadPackageBytesAsync(StorePackage package, string directory, Action<long>? onBytes, CancellationToken cancellationToken = default)
    {
        if (package is not { Url: { } rawUrl, Sha256: { } sha256, Size: { } size })
            throw new GizletException(GizletError.StoreNotReady, package.File);
        long previous = 0;
        return DownloadVerifiedAsync(rawUrl, size, sha256, PackageReader.MaxPackageBytes, ".gzl", directory,
            onBytes is null ? null : received =>
            {
                var delta = received - previous;
                previous = received;
                if (delta > 0) onBytes(delta);
            },
            cancellationToken);
    }

    /// <summary>Downloads a shared <c>.gzla</c> asset pack with byte-delta progress reporting.</summary>
    public Task<string> DownloadAssetBytesAsync(StoreAsset asset, string directory, Action<long>? onBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (asset.Url is not { } rawUrl || string.IsNullOrEmpty(asset.Sha256) || asset.Size <= 0)
            throw new GizletException(GizletError.StoreNotReady, asset.File.Length > 0 ? asset.File : asset.Name);
        long previous = 0;
        return DownloadVerifiedAsync(rawUrl, asset.Size, asset.Sha256, PackageManifest.MaxAssetPackBytes, ".gzla", directory,
            onBytes is null ? null : received =>
            {
                var delta = received - previous;
                previous = received;
                if (delta > 0) onBytes(delta);
            },
            cancellationToken);
    }

    async Task<string> DownloadVerifiedAsync(
        Uri rawUrl,
        long size,
        string sha256,
        long maxBytes,
        string extension,
        string directory,
        Action<long>? onReceived,
        CancellationToken cancellationToken)
    {
        if (size <= 0) throw new GizletException(GizletError.PackageDownloadMismatch, $"{size} bytes");
        if (size > maxBytes) throw new GizletException(GizletError.PackageTooLarge, $"{size} bytes");
        var url = site.AssetUri(rawUrl);
        EnsureAllowed(url);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}{extension}");
        var readTimeout = DownloadReadTimeout;
        var enforceIdleTimeout = readTimeout > TimeSpan.Zero && readTimeout != Timeout.InfiniteTimeSpan;
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void ArmIdleTimeout()
        {
            if (enforceIdleTimeout) idleCts.CancelAfter(readTimeout);
        }
        void DisarmIdleTimeout()
        {
            if (enforceIdleTimeout) idleCts.CancelAfter(Timeout.InfiniteTimeSpan);
        }
        try
        {
            HttpResponseMessage response;
            try
            {
                ArmIdleTimeout();
                response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, idleCts.Token).ConfigureAwait(false);
                DisarmIdleTimeout();
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                throw new GizletException(GizletError.DownloadTimedOut, url.AbsolutePath, e);
            }
            catch (HttpRequestException e)
            {
                throw new GizletException(GizletError.StoreUnavailable, e.Message, e);
            }

            using (response)
            {
                EnsureAllowed(response.RequestMessage?.RequestUri);
                await EnsureSuccess(response).ConfigureAwait(false);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                Stream input;
                try
                {
                    ArmIdleTimeout();
                    input = await response.Content.ReadAsStreamAsync(idleCts.Token).ConfigureAwait(false);
                    DisarmIdleTimeout();
                }
                catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new GizletException(GizletError.DownloadTimedOut, url.AbsolutePath, e);
                }
                catch (Exception e) when (e is HttpRequestException or IOException)
                {
                    throw new GizletException(GizletError.StoreUnavailable, e.Message, e);
                }

                await using (input)
                await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                {
                    var buffer = new byte[1 << 16];
                    long received = 0;
                    while (true)
                    {
                        int read;
                        try
                        {
                            ArmIdleTimeout();
                            read = await input.ReadAsync(buffer, idleCts.Token).ConfigureAwait(false);
                            DisarmIdleTimeout();
                        }
                        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
                        {
                            throw new GizletException(GizletError.DownloadTimedOut, url.AbsolutePath, e);
                        }
                        catch (Exception e) when (e is HttpRequestException or IOException)
                        {
                            throw new GizletException(GizletError.StoreUnavailable, e.Message, e);
                        }
                        if (read <= 0) break;
                        received += read;
                        if (received > size) throw new GizletException(GizletError.PackageDownloadMismatch, $"more than {size} bytes");
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        onReceived?.Invoke(received);
                    }
                    if (received != size) throw new GizletException(GizletError.PackageDownloadMismatch, $"{received} of {size} bytes");
                }
                if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new GizletException(GizletError.PackageDownloadMismatch, "SHA-256");
                }
            }
            return path;
        }
        catch
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
            }
            throw;
        }
    }

    StoreGizlet Rewrite(StoreGizlet gizlet) => gizlet with
    {
        IconUrl = RewriteAllowed(gizlet.IconUrl),
        CoverUrl = RewriteAllowed(gizlet.CoverUrl),
        Screenshots = gizlet.Screenshots.Select(RewriteAllowed).OfType<Uri>().ToList(),
        VideoUrl = RewriteAllowed(gizlet.VideoUrl),
        Videos = gizlet.Videos.Count == 0
            ? gizlet.Videos
            : gizlet.Videos
                .Select(v => v with { Url = RewriteAllowed(v.Url) })
                .Where(v => v.Url is not null)
                .ToList(),
        AboutUrls = gizlet.AboutUrls
            .Select(pair => (pair.Key, Url: RewriteAllowed(pair.Value)))
            .Where(pair => pair.Url is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Url!, StringComparer.Ordinal),
        Packages = gizlet.Packages.Count == 0
            ? gizlet.Packages
            : gizlet.Packages.Select(Rewrite).ToList(),
    };

    StorePackage Rewrite(StorePackage package) => package with
    {
        Url = package.Url is { } url ? site.AssetUri(url) : null,
        Assets = package.Assets.Count == 0
            ? package.Assets
            : package.Assets.Select(Rewrite).ToList(),
    };

    StoreAsset Rewrite(StoreAsset asset) => asset.Url is { } url
        ? asset with { Url = site.AssetUri(url) }
        : asset;

    StoreRuntimePackage Rewrite(StoreRuntimePackage runtime) => runtime.Url is { } url
        ? runtime with { Url = site.AssetUri(url) }
        : runtime;

    Uri? RewriteAllowed(Uri? url)
    {
        if (url is null) return null;
        var rewritten = site.AssetUri(url);
        return site.AllowsScheme(rewritten) ? rewritten : null;
    }

    void EnsureAllowed(Uri? url)
    {
        if (url is not null && !site.AllowsScheme(url))
        {
            throw new GizletException(GizletError.StoreUnavailable, $"HTTPS required: {url}");
        }
    }

    /// <summary><c>github.com/owner/repo</c> or <c>gizlet.io/owner/slug</c>, checked, as an API path.</summary>
    internal static string RepoPath(string repo) => RepoKey.Parse(repo).ApiPath;

    async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        var requestUri = new Uri(api, path);
        EnsureAllowed(requestUri);
        var readTimeout = DownloadReadTimeout;
        var enforceTimeout = readTimeout > TimeSpan.Zero && readTimeout != Timeout.InfiniteTimeSpan;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (enforceTimeout) timeoutCts.CancelAfter(readTimeout);
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(requestUri, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GizletException(GizletError.DownloadTimedOut, path, e);
        }
        catch (HttpRequestException e)
        {
            throw new GizletException(GizletError.StoreUnavailable, e.Message, e);
        }
        using (response)
        {
            EnsureAllowed(response.RequestMessage?.RequestUri);
            await EnsureSuccess(response).ConfigureAwait(false);
            try
            {
                return await response.Content.ReadFromJsonAsync<T>(JsonFile.Options, timeoutCts.Token).ConfigureAwait(false)
                    ?? throw new GizletException(GizletError.StoreUnavailable, $"empty answer for {path}");
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                throw new GizletException(GizletError.DownloadTimedOut, path, e);
            }
            catch (Exception e) when (e is HttpRequestException or IOException)
            {
                throw new GizletException(GizletError.StoreUnavailable, e.Message, e);
            }
        }
    }

    static async Task EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict && IsErrorCode(body, "launcher_upgrade_required"))
            throw new GizletException(GizletError.StoreLauncherUpgradeRequired, body);
        throw response.StatusCode switch
        {
            HttpStatusCode.NotFound => new GizletException(GizletError.StoreNoPackage, body),
            HttpStatusCode.Conflict => new GizletException(GizletError.StoreNotReady, body),
            _ => new GizletException(GizletError.StoreUnavailable, $"{(int)response.StatusCode}: {body}"),
        };
    }

    static bool IsErrorCode(string body, string expected)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        try
        {
            return string.Equals(JsonNode.Parse(body)?["error"]?["code"]?.GetValue<string>(), expected, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    sealed record UpdatesAnswer
    {
        public List<StoreUpdate> Gizlets { get; init; } = [];
    }

    sealed record PlatformsAnswer
    {
        public List<StorePlatform> Platforms { get; init; } = [];
    }
}
