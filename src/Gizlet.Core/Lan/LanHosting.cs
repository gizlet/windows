using System.Net;

namespace Gizlet.Core.Lan;

/// <summary>Why hosting a LAN could not start, kept on its row until it is tried again.</summary>
/// <param name="Code">A daemon refusal (<see cref="LanDaemonException"/>'s codes), <see cref="NoNet"/> or <see cref="Daemon"/>.</param>
public sealed record LanHostFailure(string Code, string Message)
{
    /// <summary>No subnet number from 1 to 255 is free on this computer.</summary>
    public const string NoNet = "no_net";

    /// <summary>The daemon is not there, or stopped answering.</summary>
    public const string Daemon = "daemon";
}

/// <summary>
/// This computer hosting the LANs its account owns, through the gizlet-lan daemon: one session that every host
/// is started over (they all stop when it closes, as when the Launcher quits or crashes), the hosts watched on a
/// connection of their own, each LAN's subnet number kept on this computer, and each running host's devices
/// read from its status page. Thread-safe; <see cref="Changed"/> and <see cref="Conflict"/> come on any thread.
/// </summary>
public sealed class LanHosting : IDisposable
{
    /// <summary>How long a host just started may go unlisted before its row stops saying it is starting.</summary>
    static readonly TimeSpan ListedWithin = TimeSpan.FromSeconds(5);

    readonly ILanDaemon daemon;
    readonly LanSettingsStore nets;
    readonly Func<LocalNetworkUse> machine;
    readonly Func<LanHost, CancellationToken, Task<LanHostStatus>> readStatus;
    readonly Func<DateTimeOffset> clock;
    readonly Lock gate = new();
    readonly HashSet<string> requesting = new(StringComparer.Ordinal);
    readonly HashSet<string> watchSawStart = new(StringComparer.Ordinal);
    readonly Dictionary<string, DateTimeOffset> started = new(StringComparer.Ordinal);
    readonly HashSet<string> withoutTakeover = new(StringComparer.Ordinal);
    ILanDaemonSession? session;
    CancellationTokenSource? watching;
    long currentGeneration;
    bool disposed;

    // Each replaced whole, never changed once published, so readers need no lock.
    Dictionary<string, LanHost> hosts = new(StringComparer.Ordinal);
    Dictionary<string, LanHostStatus> statuses = new(StringComparer.Ordinal);
    Dictionary<string, LanHostFailure> failures = new(StringComparer.Ordinal);

    public LanHosting(ILanDaemon daemon, LanSettingsStore nets, Func<LocalNetworkUse> machine,
        Func<LanHost, CancellationToken, Task<LanHostStatus>> readStatus, Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(daemon);
        ArgumentNullException.ThrowIfNull(nets);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(readStatus);
        this.daemon = daemon;
        this.nets = nets;
        this.machine = machine;
        this.readStatus = readStatus;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Something shown changed: the hosts, their devices, a failure, a start answered.</summary>
    public event EventHandler? Changed;

    /// <summary>A LAN started without taking over found another computer hosting it: ask whether to take it over.</summary>
    public event EventHandler<string>? Conflict;

    /// <summary>The session is open: hosts can be started.</summary>
    public bool Connected
    {
        get
        {
            lock (gate) return session is { IsOpen: true };
        }
    }

    /// <summary>Why the daemon could not be reached or stopped streaming, the last time.</summary>
    public string? Error { get; private set; }

    /// <summary>
    /// Moves on each time every host is stopped (<see cref="StopAllAsync"/>: signing out, quitting). A start asked
    /// for under an earlier one belongs to the account that left: it is dropped before <c>host_start</c>, or its
    /// host stopped as soon as the daemon answers.
    /// </summary>
    public long Generation
    {
        get
        {
            lock (gate) return currentGeneration;
        }
    }

    /// <summary>The daemon's hosts, by gateway id: running, on their way, or why they failed or ended.</summary>
    public IReadOnlyDictionary<string, LanHost> Hosts => Volatile.Read(ref hosts);

    /// <summary>What each running host's status page said last, by gateway id.</summary>
    public IReadOnlyDictionary<string, LanHostStatus> Statuses => Volatile.Read(ref statuses);

    /// <summary>Why a start was refused before the daemon listed it, by gateway id.</summary>
    public IReadOnlyDictionary<string, LanHostFailure> Failures => Volatile.Read(ref failures);

    /// <summary>Its start was asked for and the daemon has not listed it yet.</summary>
    public bool IsRequesting(string gatewayId)
    {
        lock (gate) return requesting.Contains(gatewayId) || started.TryGetValue(gatewayId, out var at) && clock() - at < ListedWithin;
    }

    /// <summary>The subnet number this computer keeps for a LAN it has hosted.</summary>
    public int? NetFor(string gatewayId) => nets.NetFor(gatewayId);

    /// <summary>Every LAN's subnet number kept on this computer, read once.</summary>
    public IReadOnlyDictionary<string, int> KeptNets() => nets.Nets();

    /// <summary>A LAN was deleted: its subnet number is free for another.</summary>
    public void Forget(string gatewayId) => nets.Forget(gatewayId);

    /// <summary>The owner's handhelds on every running LAN, by LAN key, for the Handhelds page.</summary>
    public IReadOnlyDictionary<string, IPAddress> HandheldAddresses() => LanHostStatus.HandheldAddresses(Statuses.Values);

    /// <summary>Opens the session hosts are started over and watches the hosts; nothing when it is open already.</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Connected) return;
        ILanDaemonSession opened;
        IReadOnlyList<LanHost> now;
        try
        {
            opened = await daemon.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Error = e.Message;
            throw;
        }
        try
        {
            now = await opened.HostsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            opened.Dispose();
            Error = e.Message;
            throw;
        }
        var watch = new CancellationTokenSource();
        (CancellationTokenSource?, ILanDaemonSession?) left;
        lock (gate)
        {
            if (disposed || session is { IsOpen: true })
            {
                // Disposed meanwhile, or another call connected first.
                left = (null, opened);
            }
            else
            {
                left = DetachLocked();
                session = opened;
                watching = watch;
                hosts = Map(now);
                Error = null;
            }
        }
        Release(left);
        if (ReferenceEquals(left.Item2, opened)) return;
        _ = WatchAsync(watch);
        Raise();
    }

    /// <summary>Closes the session: the daemon stops every host started over it.</summary>
    public void Disconnect()
    {
        (CancellationTokenSource?, ILanDaemonSession?) left;
        lock (gate) left = DetachLocked();
        Release(left);
        Raise();
    }

    /// <summary>
    /// Starts hosting <paramref name="gatewayId"/> on its subnet number: the one kept for it while it is still free,
    /// else one chosen and kept now (<see cref="LanSettingsStore.Reserve"/>). How it goes shows in <see cref="Hosts"/>;
    /// a start refused at once keeps why in <see cref="Failures"/>.
    /// Without <paramref name="takeover"/>, finding another computer hosting it raises <see cref="Conflict"/>.
    /// Every host stopped meanwhile (<see cref="StopAllAsync"/>: the account signed out) drops the start: after the
    /// subnet number is chosen nothing reaches the daemon, and a host the daemon started all the same is stopped as
    /// soon as it answers, and not kept.
    /// </summary>
    /// <param name="generation">
    /// The <see cref="Generation"/> the start was asked for in, when the caller waited for something before calling
    /// (such as the daemon starting); a start asked for before every host was stopped does nothing.
    /// </param>
    /// <returns>Whether the daemon took the start, for the account that asked for it.</returns>
    public async Task<bool> StartAsync(string gatewayId, string token, string apiBase, string hostname, bool takeover, long? generation = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(gatewayId);
        ILanDaemonSession? current;
        long mine;
        lock (gate)
        {
            mine = currentGeneration;
            if (generation is { } asked && asked != mine) return false;
            current = session is { IsOpen: true } open ? open : null;
            if (current is not null && !requesting.Add(gatewayId)) return false;
            watchSawStart.Remove(gatewayId);
            started.Remove(gatewayId);
            if (takeover || current is null) withoutTakeover.Remove(gatewayId);
            else withoutTakeover.Add(gatewayId);
            failures = Without(failures, gatewayId);
            if (current is null) failures = With(failures, gatewayId, new LanHostFailure(LanHostFailure.Daemon, Error ?? "gizlet-lan is not running"));
        }
        Raise();
        if (current is null) return false;
        LanHostFailure? failure = null;
        var answered = false;
        try
        {
            if (await Task.Run(() => nets.Reserve(gatewayId, machine), cancellationToken).ConfigureAwait(false) is not { } n)
            {
                failure = new LanHostFailure(LanHostFailure.NoNet, "every subnet from 10.199.1.0/24 to 10.199.255.0/24 is in use on this computer");
            }
            else if (PrepareDaemonStart(mine, gatewayId))
            {
                await current.HostStartAsync(new LanHostStart(gatewayId, n, token, apiBase, hostname, takeover), cancellationToken).ConfigureAwait(false);
                answered = true;
            }
        }
        catch (LanDaemonException e)
        {
            failure = new LanHostFailure(e.Code, e.Message);
        }
        catch (ArgumentException e)
        {
            failure = new LanHostFailure(LanDaemonException.BadRequest, e.Message);
        }
        catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException or OperationCanceledException or UnauthorizedAccessException)
        {
            failure = new LanHostFailure(LanHostFailure.Daemon, e.Message);
        }
        (CancellationTokenSource?, ILanDaemonSession?) left = (null, null);
        bool stale;
        lock (gate)
        {
            // Decided under the lock StopAllAsync moves the generation on in: either it finds this start in started
            // and stops its host, or this start finds the account gone and stops it below.
            stale = currentGeneration != mine;
            var sawStart = watchSawStart.Remove(gatewayId);
            if (stale)
            {
                withoutTakeover.Remove(gatewayId);
                // A host to stop first: until then no other start of this LAN begins.
                if (!answered) requesting.Remove(gatewayId);
            }
            else
            {
                requesting.Remove(gatewayId);
                if (failure is null)
                {
                    // The daemon lists it on the other connection; until then the row keeps saying it is starting.
                    // If the watch already reported this start (including one that failed before HostStartAsync returned),
                    // do not mask that failure behind the unlisted grace window.
                    if (!sawStart && (!hosts.TryGetValue(gatewayId, out var listed) || !listed.IsLive)) started[gatewayId] = clock();
                }
                else
                {
                    failures = With(failures, gatewayId, failure);
                    withoutTakeover.Remove(gatewayId);
                }
            }
            if (ReferenceEquals(session, current) && !current.IsOpen) left = DetachLocked();
        }
        Release(left);
        if (!stale || !answered)
        {
            Raise();
            return !stale && failure is null;
        }
        // Started on the token of an account that has signed out since: stopped at once.
        try
        {
            await current.HostStopAsync(gatewayId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is LanDaemonException or IOException or TimeoutException or ObjectDisposedException or OperationCanceledException)
        {
            // A session that broke is closed, and the daemon stops every host started over it.
        }
        lock (gate) requesting.Remove(gatewayId);
        DropIfBroken(current);
        return false;
    }

    bool PrepareDaemonStart(long mine, string gatewayId)
    {
        lock (gate)
        {
            if (currentGeneration != mine) return false;
            watchSawStart.Remove(gatewayId);
            return true;
        }
    }

    /// <summary>Keeps why a LAN could not start before anything reached the daemon, such as the daemon not starting.</summary>
    public void Refuse(string gatewayId, LanHostFailure failure)
    {
        ArgumentException.ThrowIfNullOrEmpty(gatewayId);
        ArgumentNullException.ThrowIfNull(failure);
        lock (gate)
        {
            watchSawStart.Remove(gatewayId);
            started.Remove(gatewayId);
            withoutTakeover.Remove(gatewayId);
            failures = With(failures, gatewayId, failure);
        }
        Raise();
    }

    /// <summary>Stops hosting <paramref name="gatewayId"/>, or forgets why it failed or ended.</summary>
    public async Task StopAsync(string gatewayId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(gatewayId);
        ILanDaemonSession? current;
        lock (gate)
        {
            current = session;
            watchSawStart.Remove(gatewayId);
            started.Remove(gatewayId);
            withoutTakeover.Remove(gatewayId);
            failures = Without(failures, gatewayId);
        }
        Raise();
        if (current is not { IsOpen: true }) return;
        try
        {
            await current.HostStopAsync(gatewayId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is LanDaemonException or IOException or TimeoutException or ObjectDisposedException or OperationCanceledException)
        {
        }
        DropIfBroken(current);
    }

    /// <summary>
    /// Stops every host, then waits up to <paramref name="wait"/> for them to leave gizlet.io and exit, so their
    /// LANs show offline at once; signing out or quitting. The hosts the daemon lists, and those it took a start for
    /// and has not listed yet, are stopped here; starts still on their way are dropped (<see cref="Generation"/>
    /// moves on), or stop their host themselves when the daemon answers.
    /// </summary>
    public async Task StopAllAsync(TimeSpan wait, CancellationToken cancellationToken = default)
    {
        ILanDaemonSession? current;
        List<string> ids;
        lock (gate)
        {
            currentGeneration++;
            current = session;
            ids = [.. hosts.Keys.Union(started.Keys, StringComparer.Ordinal)];
            watchSawStart.Clear();
            started.Clear();
            withoutTakeover.Clear();
            failures = new Dictionary<string, LanHostFailure>(StringComparer.Ordinal);
        }
        Raise();
        if (current is not { IsOpen: true } || ids.Count == 0) return;
        try
        {
            foreach (var id in ids)
            {
                try
                {
                    await current.HostStopAsync(id, cancellationToken).ConfigureAwait(false);
                }
                catch (LanDaemonException)
                {
                    // That one was refused; the others are still stopped.
                }
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(wait);
            while (Hosts.Values.Any(host => host.IsLive)) await Task.Delay(100, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or TimeoutException or ObjectDisposedException or OperationCanceledException)
        {
        }
        DropIfBroken(current);
    }

    /// <summary>Reads each running host's status page; one that does not answer keeps what it said last.</summary>
    public async Task PollAsync(CancellationToken cancellationToken = default)
    {
        var running = Hosts.Values.Where(host => host.State == LanHost.Running && host.StatusPort > 0).ToList();
        if (running.Count == 0 && Statuses.Count == 0) return;
        var read = await Task.WhenAll(running.Select(host => ReadAsync(host, cancellationToken))).ConfigureAwait(false);
        lock (gate)
        {
            var next = new Dictionary<string, LanHostStatus>(StringComparer.Ordinal);
            foreach (var (id, status) in read)
            {
                if (!hosts.TryGetValue(id, out var host) || host.State != LanHost.Running) continue;
                if (status is not null) next[id] = status;
                else if (statuses.TryGetValue(id, out var last)) next[id] = last;
            }
            statuses = next;
        }
        Raise();
    }

    async Task<(string Id, LanHostStatus? Status)> ReadAsync(LanHost host, CancellationToken cancellationToken)
    {
        try
        {
            var status = await readStatus(host, cancellationToken).ConfigureAwait(false);
            // Only the page of the LAN this host runs: something else on the port is not believed.
            return (host.GatewayId, string.Equals(status.GatewayId, host.GatewayId, StringComparison.Ordinal) ? status : null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            return (host.GatewayId, null);
        }
    }

    async Task WatchAsync(CancellationTokenSource watch)
    {
        string? why = null;
        try
        {
            await daemon.WatchHostsAsync(list => OnHosts(list, watch), watch.Token).ConfigureAwait(false);
            why = "gizlet-lan stopped";
        }
        catch (OperationCanceledException) when (watch.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            why = e.Message;
        }
        (CancellationTokenSource?, ILanDaemonSession?) left = (null, null);
        var dropped = false;
        lock (gate)
        {
            if (ReferenceEquals(watching, watch) && !disposed)
            {
                // The daemon went away: so did every host it ran.
                left = DetachLocked();
                Error = why;
                dropped = true;
            }
        }
        Release(left);
        if (dropped) Raise();
    }

    void OnHosts(IReadOnlyList<LanHost> list, CancellationTokenSource from)
    {
        var conflicts = new List<string>();
        lock (gate)
        {
            if (!ReferenceEquals(watching, from) || disposed) return;
            var next = Map(list);
            foreach (var host in list)
            {
                var id = host.GatewayId;
                started.Remove(id);
                if (requesting.Contains(id) && (host.IsLive || !hosts.TryGetValue(id, out var prior) || !Equals(prior, host)))
                {
                    watchSawStart.Add(id);
                }
                if (host.IsLive) failures = Without(failures, id);
                // Deleted while it was hosted: its subnet number goes with it.
                if (host is { State: LanHost.Ended, Code: "gateway_deleted" }) nets.Forget(id);
                if (host is { State: LanHost.Failed, Code: "host_conflict" })
                {
                    if (withoutTakeover.Remove(id)) conflicts.Add(id);
                }
                else if (host.State != LanHost.Starting)
                {
                    withoutTakeover.Remove(id);
                }
            }
            statuses = statuses.Where(pair => next.TryGetValue(pair.Key, out var host) && host.State == LanHost.Running)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            hosts = next;
        }
        Raise();
        foreach (var id in conflicts) Conflict?.Invoke(this, id);
    }

    void DropIfBroken(ILanDaemonSession current)
    {
        (CancellationTokenSource?, ILanDaemonSession?) left = (null, null);
        lock (gate)
        {
            if (ReferenceEquals(session, current) && !current.IsOpen) left = DetachLocked();
        }
        Release(left);
        Raise();
    }

    /// <summary>Takes the session and its watch away; the caller releases them outside the lock.</summary>
    (CancellationTokenSource?, ILanDaemonSession?) DetachLocked()
    {
        var left = (watching, session);
        watching = null;
        session = null;
        hosts = new Dictionary<string, LanHost>(StringComparer.Ordinal);
        statuses = new Dictionary<string, LanHostStatus>(StringComparer.Ordinal);
        watchSawStart.Clear();
        started.Clear();
        withoutTakeover.Clear();
        return left;
    }

    /// <summary>
    /// Ends a watch and closes a session. A watch's token source is left to the collector: its watch may still
    /// be finishing on another thread.
    /// </summary>
    static void Release((CancellationTokenSource? Watch, ILanDaemonSession? Session) left)
    {
        left.Watch?.Cancel();
        left.Session?.Dispose();
    }

    static Dictionary<string, LanHost> Map(IReadOnlyList<LanHost> list)
    {
        var map = new Dictionary<string, LanHost>(StringComparer.Ordinal);
        foreach (var host in list) map[host.GatewayId] = host;
        return map;
    }

    static Dictionary<string, LanHostFailure> With(Dictionary<string, LanHostFailure> map, string id, LanHostFailure failure) =>
        new(map, StringComparer.Ordinal) { [id] = failure };

    static Dictionary<string, LanHostFailure> Without(Dictionary<string, LanHostFailure> map, string id) =>
        map.ContainsKey(id) ? map.Where(pair => pair.Key != id).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal) : map;

    void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        (CancellationTokenSource?, ILanDaemonSession?) left;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            left = DetachLocked();
        }
        Release(left);
    }
}
