using System.Diagnostics;
using System.Reflection;
using Gizlet.Core;
using Gizlet.Core.Flash;
using Gizlet.Core.Input;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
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

    public Launcher()
    {
        Layout = DataLayout.Default;
        Directory.CreateDirectory(Layout.Device);
        Http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"GizletLauncher/{Version} (Windows; {Target.Preferred})");
        Library = new AppLibrary(Layout, Target);
        Library.Clean();
        Profiles = new ProfileStore(Layout);
        Sites = new SiteManager(Layout, Http, watchNetwork: true);
        Store = new StoreClient(Http, Target, Sites.Current);
        Runner = new AppRunner(this);
        _ = Task.Run(Runner.Rediscover);
        AppUpdates = new AppUpdates(this);
        Flash = new FlashSession(this);
        Updates = new LauncherUpdates(this);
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
    readonly Dictionary<string, StoreDownload> downloads = new(StringComparer.Ordinal);
    public IEnumerable<StoreDownload> StoreDownloads => downloads.Values;
    public event EventHandler? StoreDownloadsChanged;
    public event EventHandler? SiteChanged;
    public event EventHandler? SiteStateChanged;

    internal sealed class StoreDownload(string repo, string name)
    {
        public string Repo { get; } = repo;
        public string Name { get; } = name;
        public double? Fraction { get; set; }
        public bool Installing { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Cancelling => Cancellation.IsCancellationRequested;
    }
    public AppRunner Runner { get; }
    public AppUpdates AppUpdates { get; }
    public FlashSession Flash { get; }
    public LauncherUpdates Updates { get; }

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

    public void ToggleFavorite(string id) => ChangeSettings(s => s with
    {
        Favorites = s.Favorites.Contains(id) ? s.Favorites.Where(f => f != id).ToList() : [.. s.Favorites, id],
    }, rebuild: false);

    /// <summary>Installs a package file from the Store or from disk, then tells the pages.</summary>
    public async Task<InstalledApp> InstallAsync(string packagePath, AppOrigin? origin, CancellationToken cancellationToken = default)
    {
        var app = await Task.Run(() => Library.Install(packagePath, origin, Runner.IsRunning, cancellationToken), cancellationToken);
        AppUpdates.Forget(app.Id);
        RaiseAppsChanged();
        return app;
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
        _ = CheckAppUpdatesAsync();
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
        if (started) _ = CheckAppUpdatesAsync();
    }

    void OnUiThread(Action action)
    {
        if (dispatcher.HasThreadAccess) action();
        else dispatcher.TryEnqueue(() => action());
    }

    public void Dispose() => Sites.Dispose();

    public void CancelStoreDownload(string repo)
    {
        if (!downloads.TryGetValue(repo, out var task) || task.Installing || task.Cancelling) return;
        task.Cancellation.Cancel();
        StoreDownloadsChanged?.Invoke(this, EventArgs.Empty);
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
            var update = Library.Find(install.Id)?.Origin is { } existing && existing.RepositoryId == install.RepositoryId;
            return (install.Package!, new AppOrigin(install.Repo, install.RepositoryId, install.Tag) { Channel = update ? null : channel.Name() });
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
        var app = await StoreDownloadAsync(origin.Repo, name, (_, _) => Task.FromResult((package, origin with { Channel = null })));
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
        Func<StoreClient, CancellationToken, Task<(StorePackage Package, AppOrigin Origin)>> request)
    {
        if (downloads.ContainsKey(repo)) throw new OperationCanceledException();
        var store = Store;
        var task = new StoreDownload(repo, name);
        downloads.Add(repo, task);
        StoreDownloadsChanged?.Invoke(this, EventArgs.Empty);
        var token = task.Cancellation.Token;
        try
        {
            var (package, origin) = await request(store, token);
            var progress = new Progress<double>(value =>
            {
                if (task.Installing || task.Cancelling || !downloads.TryGetValue(repo, out var current) || current != task) return;
                var fraction = Math.Floor(value * 100) / 100;
                if (task.Fraction == fraction) return;
                task.Fraction = fraction;
                StoreDownloadsChanged?.Invoke(this, EventArgs.Empty);
            });
            var file = await store.DownloadAsync(package, Layout.Downloads, progress, token);
            try
            {
                token.ThrowIfCancellationRequested();
                task.Installing = true;
                StoreDownloadsChanged?.Invoke(this, EventArgs.Empty);
                return await InstallAsync(file, origin);
            }
            finally
            {
                File.Delete(file);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            downloads.Remove(repo);
            task.Cancellation.Dispose();
            StoreDownloadsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Sets a Store install's update channel for every profile. What is installed stays until an
    /// update from that channel is installed; check with <see cref="AppUpdates.CheckAsync(string, CancellationToken)"/>.
    /// </summary>
    public async Task SetChannelAsync(string id, ReleaseChannel channel)
    {
        await Task.Run(() => Library.SetChannel(id, channel));
        AppUpdates.Forget(id);
        RaiseAppsChanged();
    }

    public async Task UninstallAsync(string id)
    {
        await Task.Run(() => Library.Uninstall(id, Runner.IsRunning));
        AppUpdates.Forget(id);
        RaiseAppsChanged();
    }

    public static void OpenInExplorer(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = false });

    public static void OpenUrl(Uri url)
    {
        if (url.Scheme is "https" or "http") Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true });
    }
}
