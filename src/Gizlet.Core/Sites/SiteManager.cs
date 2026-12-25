using System.Net.NetworkInformation;

namespace Gizlet.Core.Sites;

/// <summary>
/// Manages Gizlet site discovery, public IP region caching, device-wide preferences and
/// network-change re-detection.
/// </summary>
public sealed class SiteManager : IDisposable
{
    readonly DataLayout layout;
    readonly HttpClient http;
    readonly Func<string?> readMirrorEnv;
    readonly Func<DateTimeOffset> clock;
    readonly Func<CancellationToken, Task<PublicAddress>> lookupAddress;
    readonly bool watchNetwork;
    readonly Lock gate = new();
    readonly SemaphoreSlim refreshLock = new(1, 1);
    Timer? networkDebounce;
    bool disposed;

    SitePreferences preferences;
    MirrorTable mirrors;
    SiteLocation? location;
    GizletSite current;
    bool refreshing;

    public SiteManager(
        DataLayout layout,
        HttpClient http,
        Func<string?>? mirrorEnv = null,
        Func<DateTimeOffset>? clock = null,
        bool watchNetwork = true,
        Func<CancellationToken, Task<PublicAddress>>? lookupAddress = null)
    {
        this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        readMirrorEnv = mirrorEnv ?? (() => Environment.GetEnvironmentVariable(GizletSite.MirrorEnvVar));
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.lookupAddress = lookupAddress ?? (ct => SiteLocation.LookupAddressAsync(cancellationToken: ct));
        this.watchNetwork = watchNetwork;

        preferences = SitePreferences.Load(layout.SitePreferences);
        mirrors = MirrorTable.ReadCached(layout.Mirrors);
        location = SiteLocation.Read(layout.SiteLocation);
        current = GizletSite.Resolve(preferences, mirrors, location, readMirrorEnv());

        if (watchNetwork)
        {
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
    }

    public GizletSite Current
    {
        get { lock (gate) return current; }
    }

    public SitePreferences Preferences
    {
        get { lock (gate) return preferences; }
    }

    public MirrorTable Mirrors
    {
        get { lock (gate) return mirrors; }
    }

    public SiteLocation? Location
    {
        get { lock (gate) return location; }
    }

    public string? EffectiveRegion
    {
        get { lock (gate) return preferences.EffectiveRegion(location); }
    }

    public bool Refreshing
    {
        get { lock (gate) return refreshing; }
    }

    /// <summary>True on first startup when no cached mirror list or location exists and <c>GIZLET_MIRROR</c> is unset.</summary>
    public bool NeedsInitialDetection
    {
        get { lock (gate) return !current.IsOverride && (!mirrors.Discovered || location is null); }
    }

    /// <summary>Raised whenever the resolved effective site origin changes.</summary>
    public event EventHandler? SiteChanged;

    /// <summary>Raised whenever site preferences, detected location, mirror table, refreshing state or current site changes.</summary>
    public event EventHandler? StateChanged;

    public static readonly TimeSpan InitialDetectionTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// On first startup without cached mirror list or location (and without <c>GIZLET_MIRROR</c>),
    /// awaits one short-timeout detection so initial Store and update requests go straight to the
    /// right site. When a stale cache exists, refreshes in the background without blocking startup.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Current.IsOverride) return;
        if (NeedsInitialDetection)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(InitialDetectionTimeout);
            try
            {
                await RefreshAsync(forceMirrors: false, forceLocation: false, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
            return;
        }
        var now = clock();
        var cachedMirrors = MirrorTable.Read(layout.Mirrors, now);
        var mirrorsFresh = cachedMirrors is { Fresh: true };
        var locationFresh = Location is { } loc && loc.IsFresh(now);
        if (!mirrorsFresh || !locationFresh)
        {
            _ = RefreshInBackgroundAsync(forceMirrors: false, forceLocation: false);
        }
    }

    public Task RefreshIfStaleAsync(CancellationToken cancellationToken = default) =>
        RefreshAsync(forceMirrors: false, forceLocation: false, cancellationToken);

    public async Task RefreshAsync(bool forceMirrors = true, bool forceLocation = true, CancellationToken cancellationToken = default)
    {
        if (disposed || Current.IsOverride) return;
        await refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (disposed || Current.IsOverride) return;
            var now = clock();
            var cachedMirrors = MirrorTable.Read(layout.Mirrors, now);
            var diskMirrors = cachedMirrors?.Table ?? MirrorTable.Empty;
            var mirrorsFresh = cachedMirrors is { Fresh: true };
            var cachedLocation = SiteLocation.Read(layout.SiteLocation) ?? Location;
            var locationFresh = cachedLocation is not null && cachedLocation.IsFresh(now);

            var needMirrors = forceMirrors || !mirrorsFresh;
            var needLocation = forceLocation || !locationFresh;
            if (!needMirrors && !needLocation) return;

            SetRefreshing(true);
            try
            {
                var mirrorTask = needMirrors
                    ? MirrorTable.DiscoverAsync(http, cancellationToken)
                    : Task.FromResult<MirrorTable?>(diskMirrors);
                var addressTask = needLocation
                    ? lookupAddress(cancellationToken)
                    : Task.FromResult(new PublicAddress(cachedLocation?.Ip, cachedLocation?.Region));

                await Task.WhenAll(mirrorTask, addressTask).ConfigureAwait(false);

                var discovered = await mirrorTask.ConfigureAwait(false);
                var finishedAt = clock();
                MirrorTable nextMirrors;
                bool nextMirrorsFresh;
                if (needMirrors)
                {
                    if (discovered is not null)
                    {
                        nextMirrors = discovered;
                        nextMirrorsFresh = true;
                        TryWrite(() => MirrorTable.WriteCache(layout.Mirrors, discovered, finishedAt));
                    }
                    else
                    {
                        nextMirrors = diskMirrors.Discovered ? diskMirrors : Mirrors;
                        nextMirrorsFresh = false;
                    }
                }
                else
                {
                    nextMirrors = diskMirrors;
                    nextMirrorsFresh = true;
                }

                var address = await addressTask.ConfigureAwait(false);
                var nextLocation = needLocation
                    ? new SiteLocation
                    {
                        Ip = address.Ip ?? cachedLocation?.Ip,
                        Region = address.Region ?? cachedLocation?.Region,
                        Complete = address.IsComplete && nextMirrorsFresh,
                        CheckedAt = finishedAt,
                    }
                    : cachedLocation is not null
                        ? cachedLocation with
                        {
                            Complete = cachedLocation.Ip is not null && cachedLocation.Region is not null && nextMirrorsFresh,
                            CheckedAt = nextMirrorsFresh ? cachedLocation.CheckedAt : finishedAt,
                        }
                        : new SiteLocation
                        {
                            Ip = null,
                            Region = null,
                            Complete = false,
                            CheckedAt = finishedAt,
                        };

                TryWrite(() => SiteLocation.Write(layout.SiteLocation, nextLocation));

                var originChanged = false;
                lock (gate)
                {
                    mirrors = nextMirrors;
                    location = nextLocation;
                    var next = GizletSite.Resolve(preferences, mirrors, location, readMirrorEnv());
                    originChanged = !string.Equals(next.OriginText, current.OriginText, StringComparison.Ordinal);
                    current = next;
                }
                StateChanged?.Invoke(this, EventArgs.Empty);
                if (originChanged) SiteChanged?.Invoke(this, EventArgs.Empty);
            }
            finally
            {
                SetRefreshing(false);
            }
        }
        finally
        {
            refreshLock.Release();
        }
    }

    public void SetRegion(string? region)
    {
        var normalized = region is null
            ? null
            : SiteRegions.NormalizeCode(region) ?? throw new ArgumentException($"Unknown region: {region}", nameof(region));
        UpdatePreferences(currentPreferences => currentPreferences with { Region = normalized });
    }

    public void SetMirror(string? mirror)
    {
        string? normalized;
        if (mirror is null)
        {
            normalized = null;
        }
        else
        {
            normalized = MirrorTable.SavedDomain(mirror);
            if (normalized is null || !Mirrors.IsOfficial(normalized))
            {
                throw new ArgumentException($"Not an official mirror: {mirror}", nameof(mirror));
            }
        }
        UpdatePreferences(currentPreferences => currentPreferences with { Mirror = normalized });
    }

    /// <summary>Triggers a re-check after a network change (for production events and tests).</summary>
    public Task HandleNetworkChangeAsync(CancellationToken cancellationToken = default) =>
        RefreshAsync(forceMirrors: false, forceLocation: true, cancellationToken);

    void UpdatePreferences(Func<SitePreferences, SitePreferences> update)
    {
        SitePreferences saved;
        lock (gate)
        {
            saved = update(preferences);
            if (saved == preferences) return;
        }
        saved.Save(layout.SitePreferences);
        bool originChanged;
        lock (gate)
        {
            preferences = saved;
            var next = GizletSite.Resolve(preferences, mirrors, location, readMirrorEnv());
            originChanged = !string.Equals(next.OriginText, current.OriginText, StringComparison.Ordinal);
            current = next;
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
        if (originChanged) SiteChanged?.Invoke(this, EventArgs.Empty);
    }

    void SetRefreshing(bool value)
    {
        lock (gate)
        {
            if (refreshing == value) return;
            refreshing = value;
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    void OnNetworkChanged(object? sender, EventArgs e) => ScheduleNetworkRefresh();

    void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) ScheduleNetworkRefresh();
    }

    void ScheduleNetworkRefresh()
    {
        if (disposed || Current.IsOverride) return;
        lock (gate)
        {
            if (disposed) return;
            networkDebounce ??= new Timer(_ => _ = RefreshInBackgroundAsync(forceMirrors: false, forceLocation: true));
            networkDebounce.Change(TimeSpan.FromMilliseconds(1500), Timeout.InfiniteTimeSpan);
        }
    }

    async Task RefreshInBackgroundAsync(bool forceMirrors, bool forceLocation)
    {
        try
        {
            await RefreshAsync(forceMirrors, forceLocation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException or HttpRequestException or IOException)
        {
        }
    }

    static void TryWrite(Action write)
    {
        try
        {
            write();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (watchNetwork)
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        }
        lock (gate)
        {
            networkDebounce?.Dispose();
            networkDebounce = null;
        }
        refreshLock.Dispose();
    }
}
