using System.Diagnostics;
using System.Reflection;
using Gizlet.Core;
using Gizlet.Core.Flash;
using Gizlet.Core.Input;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
using Gizlet.Core.Card;
using Gizlet.Core.Profiles;
using Gizlet.Core.Sites;
using Gizlet.Core.Store;
using Microsoft.UI.Dispatching;

namespace Gizlet.Launcher.Services;

/// <summary>Everything the pages share. Created once, on the UI thread.</summary>
sealed class Launcher : IDisposable
{
    /// <summary>Whether this build was made by scripts/package.ps1 (<c>-p:GizletPackaged=true</c>), not a development build.</summary>
    public static bool Packaged { get; } =
        typeof(Launcher).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(a => a.Key == "GizletPackaged" && a.Value == "true");

    public static bool AllowsUnsignedUpdates { get; } =
        typeof(Launcher).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(a => a.Key == "GizletUnsignedUpdates" && a.Value == "true");

    /// <summary>The SHA-256 of the flash helper shipped with this build (<c>-p:GizletHelperSha256</c>), if packaged.</summary>
    public static string? HelperSha256 { get; } =
        typeof(Launcher).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "GizletHelperSha256")?.Value is { Length: > 0 } sha ? sha : null;

    readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool started;
    int activeLibraryOps;

    /// <summary>Whether a local/Store package install, uninstall, or channel update is modifying the library.</summary>
    public bool LibraryBusy => Volatile.Read(ref activeLibraryOps) > 0;

    /// <summary>Whether the data folder is currently being migrated or switched.</summary>
    public bool DataFolderMigrating { get; set; }

    public Launcher()
    {
        Layout = DataLayout.Default;
        Directory.CreateDirectory(Layout.Device);
        Http = new HttpClient(new MirrorIpHandler(
            new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            },
            mirrors: () => Sites?.Current.Mirrors ?? MirrorTable.Empty,
            directIpHandlerFactory: logicalHost => new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = MirrorIpHandler.CreateCertificateValidationCallback(logicalHost),
                },
            }))
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"GizletLauncher/{Version} (Windows; {Target.Preferred})");
        Library = new AppLibrary(Layout, Target);
        Library.Clean();
        Profiles = new ProfileStore(Layout);
        Sites = new SiteManager(Layout, Http, watchNetwork: true);
        Store = new StoreClient(Http, Target, Sites.Current);
        StorePlatformCatalog.LoadIntoCurrent(Layout);
        LocalAssets = new LocalAssetsService(this);
        Runner = new AppRunner(this);
        _ = Task.Run(Runner.Rediscover);
        AppUpdates = new AppUpdates(this);
        Flash = new FlashSession(this);
        Handhelds = new Handhelds(this);
        Updates = new LauncherUpdates(this);
        Publishing = new Publishing(this);
        Lan = new LanHandhelds(this);
        VirtualLan = new VirtualLanService(this);
        Sites.SiteChanged += (_, _) => OnUiThread(OnSiteChanged);
        Sites.StateChanged += (_, _) => OnUiThread(OnSiteStateChanged);
        Profile = Profiles.Current(S.DefaultProfileName);
        Settings = Profiles.Settings(Profile.Id);
        Input = Profiles.Input(Profile.Id);
        S.Use(Settings.Language);
    }

    public static SemVersion Version { get; } = SemVersion.TryParse(
        typeof(Launcher).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0], out var v)
        ? v.Value : new SemVersion(0, 0, 0);

    public WindowsTarget Target { get; } = WindowsTarget.Current;
    /// <summary>The installer to update with: this build's own architecture (an x64 build on Arm64 stays x64).</summary>
    public static string Architecture => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";
    public DataLayout Layout { get; }
    public HttpClient Http { get; }
    public AppLibrary Library { get; }
    public ProfileStore Profiles { get; }
    public SiteManager Sites { get; }
    public GizletSite Site => Sites.Current;
    public StoreClient Store { get; private set; }
    public Task Ready => ready.Task;
    readonly Lock downloadsGate = new();
    readonly Dictionary<string, StoreDownload> downloads = new(StringComparer.Ordinal);
    static readonly TimeSpan DownloadNotifyInterval = TimeSpan.FromMilliseconds(100);
    public IReadOnlyList<StoreDownload> StoreDownloads
    {
        get
        {
            lock (downloadsGate) return [.. downloads.Values];
        }
    }
    public event EventHandler? StoreDownloadsChanged;
    public event EventHandler? SiteChanged;
    public event EventHandler? SiteStateChanged;
    public event EventHandler? PlatformsChanged;

    internal sealed class StoreDownload(string repo, string name)
    {
        public string Repo { get; } = repo;
        public string Name { get; } = name;
        /// <summary>Its key: the repository for an install, <c>handheld:&lt;id&gt;</c> for a handheld package.</summary>
        public string Key { get; init; } = repo;
        public bool Handheld { get; init; }
        public StoreDownloadTracker Tracker { get; } = new();
        public StoreDownloadSnapshot Snapshot => Tracker.Snapshot();
        public StoreDownloadStage Stage => Tracker.Stage;
        public double? Fraction => Snapshot.Transfer.Fraction;
        public bool Installing => Stage == StoreDownloadStage.Installing;
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Cancelling => Cancellation.IsCancellationRequested || Stage == StoreDownloadStage.Cancelling;
        internal long LastNotifiedTicks;
    }
    public AppRunner Runner { get; }
    public LocalAssetsService LocalAssets { get; }
    public AppUpdates AppUpdates { get; }
    public FlashSession Flash { get; }
    /// <summary>Favorites' handheld packages, kept on this PC for TF cards.</summary>
    public Handhelds Handhelds { get; }
    public LauncherUpdates Updates { get; }

    /// <summary>The publish console: the gizlet.io sign-in, hosted gizlets and the upload running.</summary>
    public Publishing Publishing { get; }

    /// <summary>The account's handhelds on this PC's networks, opened over Wi-Fi.</summary>
    public LanHandhelds Lan { get; }

    /// <summary>The account's Virtual LANs from gizlet.io, and this PC hosting its own through the gizlet-lan daemon.</summary>
    public VirtualLanService VirtualLan { get; }

    public Profile Profile { get; private set; }
    public ProfileSettings Settings { get; private set; }

    /// <summary>The current profile's keyboard and controller mapping for the apps it opens.</summary>
    public InputMapping Input { get; private set; }

    /// <summary>The profile, its language or appearance changed: pages build themselves again.</summary>
    public event EventHandler? ProfileChanged;

    /// <summary>Apps were installed, updated, removed, started or stopped.</summary>
    public event EventHandler? AppsChanged;

    public void RaiseAppsChanged() => AppsChanged?.Invoke(this, EventArgs.Empty);

    public void SwitchProfile(string id)
    {
        if (Runner.AnyRunning) throw new InvalidOperationException(S.CloseAppsFirst);
        Profiles.Switch(id);
        ReloadProfile();
    }

    public void ReloadProfile()
    {
        Profile = Profiles.Current(S.DefaultProfileName);
        Settings = Profiles.Settings(Profile.Id);
        Input = Profiles.Input(Profile.Id);
        S.Use(Settings.Language);
        ProfileChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Changes the mapping and saves it; the file goes when the mapping is back to the defaults.</summary>
    public void ChangeInput(Action<InputMapping> change)
    {
        var next = Input.Clone();
        change(next);
        if (next.Equals(Input)) return;
        Profiles.SaveInput(Profile.Id, next);
        Input = next;
    }

    public void ChangeSettings(Func<ProfileSettings, ProfileSettings> change, bool rebuild)
    {
        Settings = change(Profiles.Settings(Profile.Id));
        Profiles.SaveSettings(Profile.Id, Settings);
        S.Use(Settings.Language);
        if (rebuild) ProfileChanged?.Invoke(this, EventArgs.Empty);
        else AppsChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsFavorite(string id) => Settings.Favorites.Contains(id);

    /// <summary>Publish the order only after a successful write. Membership and downloads stay as they are.</summary>
    public void SaveFavoriteOrder(string profileId, IEnumerable<string> draft)
    {
        if (profileId != Profile.Id) throw new GizletException(GizletError.ProfileNotFound, profileId);
        var installed = Library.List().Select(app => app.Id).ToHashSet(StringComparer.Ordinal);
        Settings = Profiles.SaveFavoriteOrder(profileId, draft, installed);
        RaiseAppsChanged();
    }

    /// <summary>Stars or unstars an installed app; a Store install's handheld package follows.</summary>
    public void ToggleFavorite(string id)
    {
        var on = !IsFavorite(id);
        // A Store install starred here is kept with its repository and name, as one starred in the Store,
        // so it stays a favorite with its handheld package once uninstalled from this PC.
        var app = Library.Find(id);
        FavoriteGizlet? stored = on && app?.Origin is { } installed ? new FavoriteGizlet
        {
            Repo = installed.Repo,
            Name = app.Manifest.Name,
            Names = new Dictionary<string, string>(app.Manifest.Names),
            Kind = app.Manifest.Kind == "service" ? "service" : "app",
            Color = app.Manifest.Color,
            Handheld = true,
            Channel = installed.UpdateChannel == Core.Store.ReleaseChannel.Dev ? "dev" : "stable",
        } : null;
        ChangeSettings(s => s with
        {
            Favorites = on ? [.. s.Favorites, id] : s.Favorites.Where(f => f != id).ToList(),
            StoreFavorites = !on ? s.StoreFavorites.Where(pair => pair.Key != id).ToDictionary(StringComparer.Ordinal)
                : stored is null || s.StoreFavorites.ContainsKey(id) ? s.StoreFavorites
                : new Dictionary<string, FavoriteGizlet>(s.StoreFavorites, StringComparer.Ordinal) { [id] = stored },
        }, rebuild: false);
        if (on && Library.Find(id)?.Origin is { } origin) _ = Handhelds.FetchAsync(id, origin.Repo, Library.Find(id)!.Manifest.Name);
        else if (!on) Handhelds.Forget(id);
    }

    /// <summary>
    /// Stars or unstars a gizlet from the Store, installed on this PC or not: it is kept with its
    /// repository, name and icon, and its handheld package is downloaded for TF cards.
    /// </summary>
    public void ToggleFavorite(StoreGizlet gizlet)
    {
        var id = gizlet.Id;
        if (!Core.Packages.PackageManifest.IsValidId(id)) return;
        var on = !IsFavorite(id);
        var favorite = new FavoriteGizlet
        {
            Repo = gizlet.Repo,
            Name = gizlet.Name,
            Names = new Dictionary<string, string>(gizlet.Names),
            Kind = gizlet.Kind == "service" ? "service" : "app",
            Category = gizlet.Category,
            Color = gizlet.Color,
            IconUrl = gizlet.IconUrl,
            Handheld = Core.Card.HandheldTarget.ForHandhelds(gizlet.Targets),
            FullOnly = gizlet.Tiers.Count > 0 && gizlet.Tiers.All(t => t == "full"),
            Channel = gizlet.IsDevOnly() ? "dev" : "stable",
        };
        ChangeSettings(s => s with
        {
            Favorites = on ? [.. s.Favorites.Where(f => f != id), id] : s.Favorites.Where(f => f != id).ToList(),
            StoreFavorites = on
                ? new Dictionary<string, FavoriteGizlet>(s.StoreFavorites, StringComparer.Ordinal) { [id] = favorite }
                : s.StoreFavorites.Where(pair => pair.Key != id).ToDictionary(StringComparer.Ordinal),
        }, rebuild: false);
        if (on && favorite.Handheld) _ = Handhelds.FetchAsync(id, gizlet.Repo, gizlet.NameIn(S.Language));
        else if (!on) Handhelds.Forget(id);
    }

    /// <summary>
    /// Every profile's favorites that may have a handheld package, by app ID: Store favorites, and
    /// favorites installed on this PC from the Store.
    /// </summary>
    public IReadOnlyDictionary<string, (string Repo, string Name)> CardFavorites()
    {
        var found = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var profile in Profiles.List())
        {
            var settings = Profiles.Settings(profile.Id);
            foreach (var id in settings.Favorites)
            {
                if (found.ContainsKey(id)) continue;
                if (settings.StoreFavorites.TryGetValue(id, out var favorite))
                {
                    if (favorite.Handheld) found[id] = (favorite.Repo, favorite.NameIn(S.Language));
                }
                else if (Library.Find(id) is { Origin: { } origin } app)
                {
                    found[id] = (origin.Repo, app.Manifest.NameIn(S.Language));
                }
            }
        }
        return found;
    }

    /// <summary>Installs a package file from the Store or from disk, then tells the pages.</summary>
    public Task<InstalledApp> InstallAsync(string packagePath, AppOrigin? origin, CancellationToken cancellationToken = default) =>
        InstallAsync(packagePath, origin, assets: null, cancellationToken);

    /// <summary>Installs a package file with explicit Schema 4/5 companion assets, then tells the pages.</summary>
    public async Task<InstalledApp> InstallAsync(string packagePath, AppOrigin? origin, IReadOnlyList<AssetInput>? assets, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref activeLibraryOps);
        try
        {
            var app = await Task.Run(() => Library.Install(packagePath, origin, assets, Runner.IsRunning, cancellationToken), cancellationToken);
            // Zero disk traversal: only consults existing asset-index.json cache to auto-bind ready slots.
            LocalAssets.ApplyCachedMatchesOnInstall(app);
            LocalAssets.NotifyChanged();
            AppUpdates.Forget(app.Id);
            RaiseAppsChanged();
            return app;
        }
        finally
        {
            Interlocked.Decrement(ref activeLibraryOps);
        }
    }

    public async Task StartAsync()
    {
        try
        {
            await Sites.InitializeAsync();
        }
        catch (Exception e)
        {
            App.Log(e);
        }
        finally
        {
            SyncSiteClientsIfNeeded();
            started = true;
            ready.TrySetResult();
        }
        Updates.Start();
        _ = SyncPlatformsAsync();
        _ = SyncLocalAssetsRulesAsync();
        _ = CheckAppUpdatesAsync();
        _ = Handhelds.RefreshAsync();
        _ = Lan.StartAsync();
    }

    public void SetSiteRegion(string? region) => Sites.SetRegion(region);

    public void SetSiteMirror(string? mirror) => Sites.SetMirror(mirror);

    public async Task RefreshSiteAsync()
    {
        try
        {
            await Sites.RefreshAsync(forceMirrors: true, forceLocation: true);
        }
        catch (Exception e)
        {
            App.Log(e);
        }
    }

    async Task SyncPlatformsAsync()
    {
        try
        {
            var result = await Store.PlatformsAsync(StorePlatformCatalog.Current.Etag).ConfigureAwait(false);
            if (result.Outcome == StorePlatformSyncOutcome.Updated && result.Catalog is { } fresh)
            {
                StorePlatformCatalog.SetCurrent(fresh);
                fresh.Save(Layout);
                OnUiThread(() => PlatformsChanged?.Invoke(this, EventArgs.Empty));
            }
        }
        catch (Exception e)
        {
            App.Log(e);
        }
    }

    async Task SyncLocalAssetsRulesAsync()
    {
        try
        {
            await Task.Run(() => _ = LocalAssets.SyncRules());
        }
        catch (Exception e)
        {
            App.Log(e);
        }
    }

    public async Task CheckAppUpdatesAsync()
    {
        try
        {
            await AppUpdates.CheckAsync();
        }
        catch (Exception e)
        {
            App.Log(e);
        }
    }

    void SyncSiteClientsIfNeeded()
    {
        if (!string.Equals(Store.Site.OriginText, Sites.Current.OriginText, StringComparison.Ordinal))
        {
            OnSiteChanged();
        }
        else if (!string.Equals(Store.Site.Mirrors.Text, Sites.Current.Mirrors.Text, StringComparison.Ordinal))
        {
            Store = new StoreClient(Http, Target, Sites.Current);
        }
    }

    void OnSiteStateChanged()
    {
        var current = Sites.Current;
        if (string.Equals(Store.Site.OriginText, current.OriginText, StringComparison.Ordinal)
            && !string.Equals(Store.Site.Mirrors.Text, current.Mirrors.Text, StringComparison.Ordinal))
        {
            Store = new StoreClient(Http, Target, current);
        }
        SiteStateChanged?.Invoke(this, EventArgs.Empty);
    }

    void OnSiteChanged()
    {
        var current = Sites.Current;
        if (string.Equals(Store.Site.OriginText, current.OriginText, StringComparison.Ordinal))
        {
            if (!string.Equals(Store.Site.Mirrors.Text, current.Mirrors.Text, StringComparison.Ordinal))
            {
                Store = new StoreClient(Http, Target, current);
            }
            return;
        }
        Store = new StoreClient(Http, Target, current);
        AppUpdates.Reset();
        Updates.ResetForSiteChange();
        Flash.ResetForSiteChange();
        SiteChanged?.Invoke(this, EventArgs.Empty);
        RaiseAppsChanged();
        if (started)
        {
            _ = SyncPlatformsAsync();
            _ = CheckAppUpdatesAsync();
        }
    }

    void OnUiThread(Action action)
    {
        if (dispatcher.HasThreadAccess) action();
        else dispatcher.TryEnqueue(() => action());
    }

    public void Dispose()
    {
        // An open card: the helper sees the pipe close and gizlet-card marks the filesystem valid again.
        Flash.Card?.Dispose();
        Flash.Card = null;
        VirtualLan.Dispose();
        Lan.Dispose();
        Sites.Dispose();
    }

    public void CancelStoreDownload(string key)
    {
        StoreDownload? task;
        lock (downloadsGate)
        {
            if (!downloads.TryGetValue(key, out task) || task.Installing || task.Cancelling) return;
        }
        task.Tracker.MarkCancelling();
        task.Cancellation.Cancel();
        OnUiThread(() => StoreDownloadsChanged?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>
    /// Installs the gizlet from <paramref name="channel"/>. A new install follows that channel; a
    /// gizlet with only development releases is installed from, and follows, dev. An update of a
    /// Store install keeps the channel the app follows when it is installed, which may have changed
    /// during the download (see <see cref="AppLibrary.Install"/>).
    /// </summary>
    public async Task<InstalledApp> InstallFromStoreAsync(StoreGizlet gizlet, ReleaseChannel channel)
    {
        channel = ReleaseChannels.ForInstall(gizlet, channel);
        AppUpdates.Remember(gizlet);
        var app = await StoreDownloadAsync(gizlet.Repo, gizlet.NameIn(S.Language), async (store, token) =>
        {
            var install = await store.InstallAsync(gizlet, channel, token);
            var update = Library.Find(install.Id)?.Origin is { } existing && existing.SameSource(install.Repo, install.RepositoryId);
            return (install.Id, install.Package!, new AppOrigin(install.Repo, install.RepositoryId, install.Tag) { Channel = update ? null : channel.Name() });
        });
        CheckAgainIfChannelMoved(app, channel);
        return app;
    }

    /// <summary>
    /// Installs an update the Store offered for <paramref name="channel"/>. <paramref name="origin"/>
    /// names no channel, so the app keeps the one it follows when the update is installed.
    /// </summary>
    public async Task<InstalledApp> InstallFromStoreAsync(StorePackage package, AppOrigin origin, string name, ReleaseChannel channel)
    {
        var existingId = Library.List().FirstOrDefault(a => a.Origin?.SameSource(origin.Repo, origin.RepositoryId) == true)?.Id;
        var app = await StoreDownloadAsync(origin.Repo, name, (_, _) => Task.FromResult((existingId, package, origin with { Channel = null })));
        CheckAgainIfChannelMoved(app, channel);
        return app;
    }

    /// <summary>The channel changed while the package downloaded: what is installed now may not be what it offers.</summary>
    void CheckAgainIfChannelMoved(InstalledApp app, ReleaseChannel installedFrom)
    {
        if (app.Origin is { } origin && origin.UpdateChannel != installedFrom) _ = CheckAppAsync(app.Id);
    }

    async Task CheckAppAsync(string id)
    {
        try
        {
            await AppUpdates.CheckAsync(id);
        }
        catch (Exception e)
        {
            App.Log(e);
        }
    }

    async Task<InstalledApp> StoreDownloadAsync(string repo, string name,
        Func<StoreClient, CancellationToken, Task<(string? AppId, StorePackage Package, AppOrigin Origin)>> request)
    {
        var store = Store;
        var task = new StoreDownload(repo, name);
        if (!TrackDownload(task)) throw new OperationCanceledException();
        task.Tracker.BeginPreparing();
        NotifyDownloadChanged(task, immediate: true);
        var token = task.Cancellation.Token;
        var downloadedFiles = new List<string>();
        try
        {
            var (appId, package, origin) = await request(store, token);
            void OnBytes(long delta)
            {
                if (task.Installing || task.Cancelling) return;
                task.Tracker.AdvanceBytes(delta);
                NotifyDownloadChanged(task);
            }

            if (!package.IsSplit)
            {
                task.Tracker.BeginDownloading(package.Size is > 0 ? package.Size : null, itemCount: 1);
                NotifyDownloadChanged(task, immediate: true);
                var file = await store.DownloadPackageBytesAsync(package, Layout.Downloads, OnBytes, token);
                downloadedFiles.Add(file);
                token.ThrowIfCancellationRequested();
                task.Tracker.BeginInstalling();
                NotifyDownloadChanged(task, immediate: true);
                return await InstallAsync(file, origin);
            }

            // Schema 4/5 split package: only download required hosted assets + already-installed optional DLCs
            // (never download unhosted download=false slots or unchecked optional DLCs), reusing unchanged ones.
            List<StoreAsset> SelectHostedAssets(string? knownId)
            {
                var installedOptional = !string.IsNullOrEmpty(knownId) && Library.Find(knownId) is { } existingApp
                    ? existingApp.InstalledHostedAssets()
                    : null;
                return package.Assets
                    .Where(a => a.Download && (a.Required || (installedOptional?.Contains(a.Name) == true)))
                    .ToList();
            }

            var selectedAssets = SelectHostedAssets(appId);
            var reusable = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(appId) && selectedAssets.Count > 0)
            {
                await Task.Run(() =>
                {
                    foreach (var asset in selectedAssets)
                    {
                        if (Library.CanReuseAsset(appId, asset.ToManifestAsset(), token))
                            reusable.Add(asset.Name);
                    }
                }, token);
            }

            var codeSize = package.Size ?? 0;
            var toDownloadAssets = selectedAssets.Where(a => !reusable.Contains(a.Name)).ToList();
            var totalBytes = codeSize + toDownloadAssets.Sum(a => a.Size);
            var totalItems = 1 + toDownloadAssets.Count;
            task.Tracker.BeginDownloading(totalBytes > 0 ? totalBytes : null, totalItems, package.File);
            NotifyDownloadChanged(task, immediate: true);

            var codeFile = await store.DownloadPackageBytesAsync(package, Layout.Downloads, OnBytes, token);
            downloadedFiles.Add(codeFile);

            // If appId wasn't known beforehand (e.g. cross-repo same-ID or build preview), inspect code .gzl now.
            if (string.IsNullOrEmpty(appId))
            {
                var manifestId = await Task.Run(() => PackageReader.ReadManifest(codeFile).Id, token);
                selectedAssets = SelectHostedAssets(manifestId);
                await Task.Run(() =>
                {
                    foreach (var asset in selectedAssets)
                    {
                        if (Library.CanReuseAsset(manifestId, asset.ToManifestAsset(), token))
                            reusable.Add(asset.Name);
                    }
                }, token);
                toDownloadAssets = selectedAssets.Where(a => !reusable.Contains(a.Name)).ToList();
                totalBytes = codeSize + toDownloadAssets.Sum(a => a.Size);
                totalItems = 1 + toDownloadAssets.Count;
                task.Tracker.SetTotalBytes(totalBytes > 0 ? totalBytes : null);
                NotifyDownloadChanged(task, immediate: true);
            }

            var downloadedAssets = new Dictionary<string, string>(StringComparer.Ordinal);
            var itemIndex = 1;
            foreach (var asset in selectedAssets)
            {
                if (reusable.Contains(asset.Name)) continue;
                itemIndex++;
                task.Tracker.BeginItem(itemIndex, asset.TitleIn(S.Language), totalItems);
                NotifyDownloadChanged(task, immediate: true);
                var assetFile = await store.DownloadAssetBytesAsync(asset, Layout.Downloads, OnBytes, token);
                downloadedFiles.Add(assetFile);
                downloadedAssets[asset.Name] = assetFile;
            }

            List<AssetInput> BuildAssetInputs() => selectedAssets.Select(a =>
                downloadedAssets.TryGetValue(a.Name, out var path)
                    ? new AssetInput(a.Name, a.Mount, a.Size, a.Sha256, FilePath: path, Reuse: false)
                    : new AssetInput(a.Name, a.Mount, a.Size, a.Sha256, FilePath: null, Reuse: true)).ToList();

            token.ThrowIfCancellationRequested();
            task.Tracker.BeginInstalling();
            NotifyDownloadChanged(task, immediate: true);
            try
            {
                return await InstallAsync(codeFile, origin, BuildAssetInputs());
            }
            catch (GizletException e) when (e.Error == GizletError.AssetReuseInvalid && reusable.Count > 0)
            {
                // Seamless fallback: if an installed asset changed or failed verification, download the missing .gzla(s) and retry once.
                var fallbackAssets = selectedAssets.Where(a => !downloadedAssets.ContainsKey(a.Name)).ToList();
                var fallbackTotal = fallbackAssets.Sum(a => a.Size);
                task.Tracker.BeginDownloading(fallbackTotal > 0 ? fallbackTotal : null, fallbackAssets.Count, fallbackAssets.FirstOrDefault()?.TitleIn(S.Language));
                NotifyDownloadChanged(task, immediate: true);
                var fbIndex = 0;
                foreach (var asset in fallbackAssets)
                {
                    fbIndex++;
                    task.Tracker.BeginItem(fbIndex, asset.TitleIn(S.Language), fallbackAssets.Count);
                    NotifyDownloadChanged(task, immediate: true);
                    var assetFile = await store.DownloadAssetBytesAsync(asset, Layout.Downloads, OnBytes, token);
                    downloadedFiles.Add(assetFile);
                    downloadedAssets[asset.Name] = assetFile;
                }
                token.ThrowIfCancellationRequested();
                task.Tracker.BeginInstalling();
                NotifyDownloadChanged(task, immediate: true);
                return await InstallAsync(codeFile, origin, BuildAssetInputs());
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            foreach (var f in downloadedFiles)
            {
                try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            UntrackDownload(task);
            task.Cancellation.Dispose();
        }
    }

    /// <summary>
    /// Sets a Store install's update channel for every profile. What is installed stays until an
    /// update from that channel is installed; check with <see cref="AppUpdates.CheckAsync(string, CancellationToken)"/>.
    /// </summary>
    public async Task SetChannelAsync(string id, ReleaseChannel channel)
    {
        Interlocked.Increment(ref activeLibraryOps);
        try
        {
            await Task.Run(() => Library.SetChannel(id, channel));
            AppUpdates.Forget(id);
            RaiseAppsChanged();
        }
        finally
        {
            Interlocked.Decrement(ref activeLibraryOps);
        }
    }

    public async Task UninstallAsync(string id)
    {
        Interlocked.Increment(ref activeLibraryOps);
        try
        {
            await Task.Run(() =>
            {
                if (Library.Find(id) is { } existing) LocalAssetsService.UnmountForApp(existing.Directory);
                Library.Uninstall(id, Runner.IsRunning);
                Core.Assets.RomCache.ClearApp(Layout, id);
            });
            LocalAssets.NotifyChanged();
            AppUpdates.Forget(id);
            RaiseAppsChanged();
        }
        finally
        {
            Interlocked.Decrement(ref activeLibraryOps);
        }
    }

    /// <summary>Adds a download to Settings → Store; false when one with its key is running.</summary>
    internal bool TrackDownload(StoreDownload download)
    {
        lock (downloadsGate)
        {
            if (!downloads.TryAdd(download.Key, download)) return false;
        }
        OnUiThread(() => StoreDownloadsChanged?.Invoke(this, EventArgs.Empty));
        return true;
    }

    internal StoreDownload? FindDownload(string key)
    {
        lock (downloadsGate) return downloads.TryGetValue(key, out var current) ? current : null;
    }

    /// <summary>
    /// Broadcasts progress for <paramref name="download"/>, throttling high-frequency byte updates to
    /// at most once every 100 ms while dispatching stage transitions immediately.
    /// </summary>
    internal void NotifyDownloadChanged(StoreDownload download, bool immediate = false)
    {
        lock (downloadsGate)
        {
            if (!downloads.TryGetValue(download.Key, out var current) || current != download) return;
        }
        var now = Stopwatch.GetTimestamp();
        if (!immediate)
        {
            var last = Volatile.Read(ref download.LastNotifiedTicks);
            if (last != 0 && Stopwatch.GetElapsedTime(last, now) < DownloadNotifyInterval) return;
        }
        Volatile.Write(ref download.LastNotifiedTicks, now);
        OnUiThread(() => StoreDownloadsChanged?.Invoke(this, EventArgs.Empty));
    }

    internal void UntrackDownload(StoreDownload download)
    {
        lock (downloadsGate)
        {
            if (downloads.TryGetValue(download.Key, out var current) && current == download) downloads.Remove(download.Key);
        }
        OnUiThread(() => StoreDownloadsChanged?.Invoke(this, EventArgs.Empty));
    }

    public static void OpenInExplorer(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = false });

    public static void OpenUrl(Uri url)
    {
        if (url.Scheme is "https" or "http") Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true });
    }
}
