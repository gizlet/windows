using System.Globalization;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;
using Gizlet.Windows;
using Microsoft.UI.Dispatching;

namespace Gizlet.Launcher.Services;

/// <summary>
/// The Virtual LAN page's model. The account's LANs come from gizlet.io and are managed with the same API calls
/// as the website (<c>/account#gateways</c>), with the account's token. This PC hosts the LANs the account owns,
/// several at once, through the gizlet-lan daemon that the elevated helper (<c>Gizlet.FlashHelper.exe --lan</c>)
/// runs once it is started through UAC; every connection to <c>\\.\pipe\gizlet-lan</c> is checked to be served by
/// that daemon's process before anything is sent. One connection starts and owns the hosts, another watches them.
/// Nothing is hosted when the Launcher starts; signing out stops every host, and quitting stops them and waits up
/// to 3 seconds for them to leave gizlet.io. The account's handhelds on the LANs hosted here go to
/// <see cref="LanHandhelds"/>. <c>GIZLET_DEMO_LAN=1</c> uses <see cref="DemoLan"/> instead of gizlet.io and the daemon.
/// </summary>
sealed class VirtualLanService : IDisposable
{
    static readonly TimeSpan ListEvery = TimeSpan.FromSeconds(15);
    static readonly TimeSpan StatusEvery = TimeSpan.FromSeconds(4);
    static readonly TimeSpan QuitWait = TimeSpan.FromSeconds(3);

    readonly Launcher launcher;
    readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    readonly DispatcherQueueTimer listTimer;
    readonly DispatcherQueueTimer statusTimer;
    readonly DemoLan? demo = DemoLan.Enabled ? new DemoLan() : null;
    readonly HttpClient statusHttp = LanHostStatus.CreateHttpClient();
    readonly HttpClient? demoHttp;
    readonly LanHosting hosting;
    readonly LanDirectory directory = new();
    readonly HashSet<string> staleOnline = new(StringComparer.Ordinal);
    readonly HashSet<string> wasLive = new(StringComparer.Ordinal);
    readonly HashSet<string> wasRunning = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> loggedIssues = new(StringComparer.Ordinal);
    // The LANs turned on while the background service starts, each waiting for that start; turning one off drops its wait.
    readonly Dictionary<string, object> awaitingService = new(StringComparer.Ordinal);
    Task starting = Task.CompletedTask;
    OpenLanHelper? helper;
    string? helperError;
    bool signedIn;
    bool visible;
    bool polling;
    bool disposed;
    long listRequest;
    int changeQueued;

    public VirtualLanService(Launcher launcher)
    {
        this.launcher = launcher;
        signedIn = launcher.Publishing.SignedIn;
        listTimer = dispatcher.CreateTimer();
        listTimer.Interval = ListEvery;
        listTimer.IsRepeating = true;
        listTimer.Tick += (_, _) => _ = RefreshAsync();
        // The list shows as soon as it is read, and the members as each answers, on the page's thread.
        directory.Changed += (_, _) => dispatcher.TryEnqueue(Raise);
        statusTimer = dispatcher.CreateTimer();
        statusTimer.Interval = StatusEvery;
        statusTimer.IsRepeating = true;
        statusTimer.Tick += (_, _) => _ = PollAsync();
        if (demo is not null)
        {
            demoHttp = new HttpClient(demo.CreateServer());
            var kept = new LanSettingsStore(null);
            foreach (var (id, n) in DemoLan.Nets) kept.Keep(id, n);
            hosting = new LanHosting(demo.Daemon, kept, () => new LocalNetworkUse(), demo.StatusAsync);
        }
        else
        {
            // Only the daemon process of the helper this Launcher started and checked: never another pipe server.
            var daemon = new VirtualLanClient(verifyServer: handle =>
                Volatile.Read(ref helper) is { HasExited: false } running && FlashPipe.IsServerProcess(handle, running.DaemonProcessId));
            hosting = new LanHosting(daemon, new LanSettingsStore(launcher.Layout.LanSettings), LocalNetworkUse.Read,
                (host, cancellationToken) => LanHostStatus.ReadAsync(statusHttp, host.StatusPort, cancellationToken));
        }
        hosting.Changed += (_, _) => QueueChanged();
        hosting.Conflict += (_, id) => dispatcher.TryEnqueue(() =>
        {
            if (!disposed) TakeoverNeeded?.Invoke(this, id);
        });
        launcher.Publishing.Changed += (_, _) => OnAccountChanged();
        launcher.SiteChanged += (_, _) =>
        {
            if (visible) _ = RefreshAsync();
        };
        // The demo hosts one LAN, which only a signed-in account can.
        if (demo is not null && signedIn) _ = hosting.ConnectAsync();
    }

    /// <summary>Something the page shows changed. Always on the UI thread.</summary>
    public event EventHandler? Changed;

    /// <summary>A LAN turned on here found another computer hosting it: the page asks whether to take it over.</summary>
    public event EventHandler<string>? TakeoverNeeded;

    /// <summary>The account's LANs, invites and requests; null until read.</summary>
    public MyGateways? List => directory.List;

    /// <summary>Why the list could not be read, the last time.</summary>
    public string? ListError { get; private set; }

    public bool Loading { get; private set; }

    /// <summary>
    /// The members of the account's LANs that show: those with requests waiting, and those whose Members sheet is
    /// open, read again with every list.
    /// </summary>
    public IReadOnlyDictionary<string, GatewayMembers> Members => directory.Members;

    /// <summary>How many LANs this PC hosts now.</summary>
    public int HostedHere => hosting.Hosts.Values.Count(host => host.State == LanHost.Running);

    /// <summary>The background service runs: hosts can be started.</summary>
    public bool DaemonReachable => hosting.Connected;

    /// <summary>The background service is being started (UAC).</summary>
    public bool Enabling { get; private set; }

    /// <summary>Why the background service did not start, or went away.</summary>
    public string? DaemonError => helperError ?? hosting.Error;

    /// <summary>The account's user id, for accepting an invite, leaving, and knowing oneself among members.</summary>
    public string? MyUserId => launcher.Publishing.Account?.Id is { Length: > 0 } id ? id : demo is not null ? DemoLan.MyUserId : null;

    /// <summary>Each LAN's subnet number kept on this PC.</summary>
    public IReadOnlyDictionary<string, int> KeptNets() => hosting.KeptNets();

    /// <summary>An owned LAN's row, given <see cref="KeptNets"/>. One turned on while the service starts is starting.</summary>
    public LanRowState Row(GatewaySummary gateway, IReadOnlyDictionary<string, int> kept)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(kept);
        var requesting = hosting.IsRequesting(gateway.Id) || awaitingService.ContainsKey(gateway.Id);
        return LanView.Row(gateway, hosting.Hosts.GetValueOrDefault(gateway.Id), requesting, hosting.Failures.GetValueOrDefault(gateway.Id),
            kept.TryGetValue(gateway.Id, out var n) ? n : null, hosting.Statuses.GetValueOrDefault(gateway.Id), staleOnline.Contains(gateway.Id));
    }

    /// <summary>What the status page of a LAN hosted here said last.</summary>
    public LanHostStatus? StatusOf(string gatewayId) => hosting.Statuses.GetValueOrDefault(gatewayId);

    /// <summary>The page is shown: the list is read now and every 15 seconds.</summary>
    public void Shown()
    {
        visible = true;
        if (!launcher.Publishing.SignedIn) return;
        listTimer.Start();
        _ = RefreshAsync();
    }

    public void Hidden()
    {
        visible = false;
        listTimer.Stop();
    }

    /// <summary>
    /// Reads the account's LANs, and the members of those with requests to join waiting or with their Members sheet
    /// open (<see cref="LanDirectory"/>). Asked for while a read runs (the timer, a change), it waits for the read after
    /// that one. Each read's outcome shows as it answers, unless the sign-in changed since it was asked for; reads
    /// answer in the order they ran, so the newest shows last, and a read slower than the timer shows, failure too.
    /// </summary>
    public async Task RefreshAsync()
    {
        if (disposed || !launcher.Publishing.SignedIn) return;
        var request = ++listRequest;
        var session = launcher.Publishing.Session;
        // gizlet.io may still list a host that stopped here a moment ago; a list read from now on knows.
        var settled = staleOnline.ToList();
        Loading = true;
        Raise();
        try
        {
            if (demo is null && launcher.Publishing.Account is null) _ = launcher.Publishing.LoadAccountAsync();
            // Each read is made with the sign-in it begins in.
            if (!await directory.RefreshAsync(() => disposed || !launcher.Publishing.SignedIn ? null : Client()) || !SignedInAs(session)) return;
            ListError = null;
            foreach (var id in settled) staleOnline.Remove(id);
        }
        catch (PublishException e)
        {
            if (SignedInAs(session) && !launcher.Publishing.TokenRefused(e, session)) ListError = S.PublishError(e, host: launcher.Site.Host);
        }
        finally
        {
            if (request == listRequest) Loading = false;
            Raise();
        }
    }

    /// <summary>Still in the sign-in <paramref name="session"/>, so what was read in it shows.</summary>
    bool SignedInAs(long session) => !disposed && launcher.Publishing.Session == session;

    /// <summary>A LAN's Members sheet opened: its members are read again with every list until it closes.</summary>
    public void OpenMembers(string gatewayId) => directory.OpenMembers(gatewayId);

    public void CloseMembers(string gatewayId) => directory.CloseMembers(gatewayId);

    /// <summary>A LAN's members now, read again for its Members sheet: the newest known.</summary>
    public async Task<GatewayMembers> MembersAsync(string gatewayId)
    {
        var read = await ManageAsync(client => directory.MembersAsync(client, gatewayId), refresh: false);
        Raise();
        return read;
    }

    public Task<GatewaySummary> CreateAsync(string name) => ManageAsync(client => client.CreateGatewayAsync(name));

    public Task<GatewayJoin> ApplyAsync(string joinCode) => ManageAsync(client => client.ApplyToGatewayAsync(joinCode));

    public Task<GatewaySummary> UpdateAsync(string gatewayId, GatewayChange change) => ManageAsync(client => client.UpdateGatewayAsync(gatewayId, change));

    public Task<GatewayInvited> InviteAsync(string gatewayId, string handle) => ManageAsync(client => client.InviteToGatewayAsync(gatewayId, handle));

    /// <summary>Approves a request to join one of the account's LANs.</summary>
    public Task ApproveAsync(string gatewayId, string userId) => ManageAsync(async client =>
    {
        await client.ApproveGatewayMemberAsync(gatewayId, userId);
        return true;
    });

    /// <summary>
    /// Removes a member (kept as removed), rejects a request or cancels an invite, only while they are still
    /// <paramref name="status"/>, as their row showed: an invite accepted meanwhile is not cancelled by removing a
    /// member unconfirmed. False when their status changed, with their LAN's members read again so the row follows.
    /// </summary>
    public async Task<bool> RemoveIfAsync(string gatewayId, string userId, string status)
    {
        var removed = await ManageAsync(client => directory.RemoveIfAsync(client, gatewayId, userId, status));
        Raise();
        return removed;
    }

    /// <summary>Accepts an invite to someone's LAN.</summary>
    public async Task AcceptInviteAsync(string gatewayId)
    {
        var me = await MyIdAsync();
        await ApproveAsync(gatewayId, me);
    }

    /// <summary>
    /// Declines an invite (<see cref="GatewayMember.PendingUser"/>), withdraws a request to join
    /// (<see cref="GatewayMember.PendingAdmin"/>) or leaves someone's LAN (<see cref="GatewayMember.Active"/>), only
    /// while the account is still <paramref name="status"/> there, as the page showed it.
    /// </summary>
    public async Task LeaveAsync(string gatewayId, string status)
    {
        var me = await MyIdAsync();
        await ManageAsync(client => client.RemoveGatewayMemberAsync(gatewayId, me, status));
    }

    /// <summary>Deletes one of the account's LANs: stopped here first, and its subnet number on this PC is free again.</summary>
    public async Task DeleteAsync(string gatewayId)
    {
        if (hosting.Hosts.ContainsKey(gatewayId)) await hosting.StopAsync(gatewayId);
        await ManageAsync(async client =>
        {
            await client.DeleteGatewayAsync(gatewayId);
            return true;
        });
        hosting.Forget(gatewayId);
    }

    /// <summary>
    /// Turns hosting of one of the account's LANs on, starting the background service first (one UAC prompt) when it
    /// is not running, or off. <paramref name="takeover"/> moves the hosting from the computer that has it now. A LAN
    /// turned on while the service starts waits for that start, whoever asked for it, and is refused only if it failed.
    /// A start outlived by its sign-in (signed out while the service started, or while the daemon answered) hosts nothing.
    /// </summary>
    public async Task SetHostingAsync(GatewaySummary gateway, bool on, bool takeover = false)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        if (disposed) return;
        if (!on)
        {
            if (awaitingService.Remove(gateway.Id)) Raise();
            await hosting.StopAsync(gateway.Id);
            return;
        }
        // Only a LAN of the account signed in now, read since it signed in.
        if (launcher.Publishing.SessionToken is not { } token || List?.Gateways.Any(lan => lan.IsAdmin && lan.Id == gateway.Id) != true) return;
        var session = launcher.Publishing.Session;
        var generation = hosting.Generation;
        if (!hosting.Connected)
        {
            var wait = new object();
            if (!awaitingService.TryAdd(gateway.Id, wait)) return;
            Raise();
            bool dropped;
            try
            {
                await EnableDaemonAsync();
            }
            finally
            {
                // Turned off meanwhile: its wait was dropped, and it does not start.
                dropped = !awaitingService.TryGetValue(gateway.Id, out var still) || !ReferenceEquals(still, wait);
                if (!dropped) awaitingService.Remove(gateway.Id);
                Raise();
            }
            if (dropped) return;
        }
        // Signed out (and maybe in again) during the UAC prompt: the token above is not this sign-in's.
        if (disposed || launcher.Publishing.Session != session) return;
        if (!hosting.Connected)
        {
            hosting.Refuse(gateway.Id, new LanHostFailure(LanHostFailure.Daemon, DaemonError ?? S.VirtualLanNotRunning));
            return;
        }
        staleOnline.Remove(gateway.Id);
        await hosting.StartAsync(gateway.Id, token, launcher.Site.OriginText, ComputerName.Current(), takeover, generation);
    }

    /// <summary>
    /// Starts the background service through UAC and connects to it. Whatever asks while it starts (Enable, or LANs
    /// turned on) waits for that same start: one UAC prompt, and one outcome for all of them.
    /// </summary>
    public Task EnableDaemonAsync()
    {
        if (Enabling) return starting;
        if (disposed || demo is not null) return Task.CompletedTask;
        Enabling = true;
        helperError = null;
        starting = StartServiceAsync();
        Raise();
        return starting;
    }

    /// <summary>The helper through UAC unless it runs, then the daemon's pipe; why not, in <see cref="DaemonError"/>.</summary>
    async Task StartServiceAsync()
    {
        try
        {
            if (helper is not { HasExited: false })
            {
                helper?.Dispose();
                helper = null;
                var started = await FlashSession.StartLanHelperAsync(CancellationToken.None);
                // Quit during the UAC prompt: the helper goes again at once.
                if (disposed)
                {
                    started.Dispose();
                    return;
                }
                helper = started;
            }
            // The daemon opens its pipe a moment after it starts.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await hosting.ConnectAsync();
                    break;
                }
                catch (Exception e) when (attempt < 4 && e is TimeoutException or IOException && helper is { HasExited: false })
                {
                    await Task.Delay(500);
                }
            }
            App.Log("Virtual LAN: connected to the gizlet-lan daemon.");
        }
        catch (OperationCanceledException e)
        {
            helperError = e.Message;
        }
        catch (Exception e)
        {
            App.Log("Virtual LAN: the background service did not start", e);
            helperError = e.Message;
        }
        finally
        {
            Enabling = false;
            Raise();
        }
    }

    /// <summary>Opens a LAN hosted here's status page in the default browser, in this language and theme.</summary>
    public void OpenStatusPage(string gatewayId, bool dark)
    {
        if (hosting.Hosts.GetValueOrDefault(gatewayId) is not { State: LanHost.Running, StatusPort: > 0 } host) return;
        Launcher.OpenUrl(new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{host.StatusPort}/?lang={S.Language}&theme={(dark ? "dark" : "light")}")));
    }

    PublishClient Client() => demoHttp is not null ? new PublishClient(demoHttp, launcher.Site, "demo") : launcher.Publishing.AccountClient();

    /// <summary>
    /// A management request for the page, which shows its error; an answer that the token is no longer good signs
    /// out first. The list is read again after it.
    /// </summary>
    async Task<T> ManageAsync<T>(Func<PublishClient, Task<T>> request, bool refresh = true)
    {
        var session = launcher.Publishing.Session;
        try
        {
            return await request(Client());
        }
        catch (PublishException e)
        {
            launcher.Publishing.TokenRefused(e, session);
            throw;
        }
        finally
        {
            if (refresh) _ = RefreshAsync();
        }
    }

    async Task<string> MyIdAsync()
    {
        if (MyUserId is { } id) return id;
        await launcher.Publishing.LoadAccountAsync();
        return MyUserId ?? throw new PublishException(0, PublishErrors.Network, "the account could not be read");
    }

    void OnAccountChanged()
    {
        if (disposed || launcher.Publishing.SignedIn == signedIn) return;
        signedIn = launcher.Publishing.SignedIn;
        // Whatever was read belongs to the other sign-in.
        listRequest++;
        directory.Clear();
        ListError = null;
        Loading = false;
        staleOnline.Clear();
        loggedIssues.Clear();
        if (!signedIn)
        {
            // The hosts ran on the account's token: signing out stops every one of them.
            listTimer.Stop();
            _ = hosting.StopAllAsync(TimeSpan.Zero);
        }
        else
        {
            if (demo is not null) _ = hosting.ConnectAsync();
            if (visible)
            {
                listTimer.Start();
                _ = RefreshAsync();
            }
        }
        Raise();
    }

    void QueueChanged()
    {
        if (Interlocked.Exchange(ref changeQueued, 1) == 1) return;
        dispatcher.TryEnqueue(() =>
        {
            Volatile.Write(ref changeQueued, 0);
            OnHostingChanged();
        });
    }

    /// <summary>On the UI thread: the hosts, their devices or a failure changed.</summary>
    void OnHostingChanged()
    {
        if (disposed) return;
        var hosts = hosting.Hosts;
        var live = hosts.Values.Where(host => host.IsLive).Select(host => host.GatewayId).ToHashSet(StringComparer.Ordinal);
        // gizlet.io says a LAN whose host just stopped here is online until it is asked again.
        var stopped = wasLive.Where(id => !live.Contains(id)).ToList();
        foreach (var id in stopped) staleOnline.Add(id);
        wasLive.Clear();
        wasLive.UnionWith(live);
        if (stopped.Count > 0) _ = RefreshSoonAsync();
        var running = hosts.Values.Where(host => host.State == LanHost.Running).Select(host => host.GatewayId).ToHashSet(StringComparer.Ordinal);
        var started = !running.SetEquals(wasRunning);
        wasRunning.Clear();
        wasRunning.UnionWith(running);
        if (running.Count > 0)
        {
            if (!statusTimer.IsRunning) statusTimer.Start();
            if (started) _ = PollAsync();
        }
        else
        {
            statusTimer.Stop();
        }
        if (!hosting.Connected && helper is { HasExited: true } ended)
        {
            ended.Dispose();
            helper = null;
        }
        LogHostIssues(hosts);
        launcher.Lan.UpdateVirtualLanPeers(hosting.HandheldAddresses());
        Raise();
    }

    void LogHostIssues(IReadOnlyDictionary<string, LanHost> hosts)
    {
        var issues = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var host in hosts.Values)
        {
            if (host.State is LanHost.Failed or LanHost.Ended)
            {
                issues[host.GatewayId] = string.IsNullOrWhiteSpace(host.Message)
                    ? $"{host.State} ({host.Code ?? "unknown"})"
                    : $"{host.State} ({host.Code ?? "unknown"}): {host.Message}";
            }
        }
        foreach (var (gatewayId, failure) in hosting.Failures)
        {
            issues[gatewayId] = $"refused ({failure.Code}): {failure.Message}";
        }
        foreach (var (gatewayId, detail) in issues)
        {
            if (!loggedIssues.TryGetValue(gatewayId, out var last) || !string.Equals(last, detail, StringComparison.Ordinal))
            {
                loggedIssues[gatewayId] = detail;
                App.Log($"Virtual LAN: host {gatewayId} {detail}");
            }
        }
        foreach (var id in loggedIssues.Keys.Where(id => !issues.ContainsKey(id)).ToArray())
        {
            loggedIssues.Remove(id);
        }
    }

    async Task RefreshSoonAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(2));
        if (!disposed && visible) await RefreshAsync();
    }

    async Task PollAsync()
    {
        if (polling || disposed) return;
        polling = true;
        try
        {
            await hosting.PollAsync();
        }
        finally
        {
            polling = false;
        }
    }

    void Raise()
    {
        if (!disposed) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Quitting: every host is stopped and given up to 3 seconds to leave gizlet.io before the helper stops the
    /// daemon; then the helper goes.
    /// </summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        listTimer.Stop();
        statusTimer.Stop();
        try
        {
            using var limit = new CancellationTokenSource(QuitWait + TimeSpan.FromSeconds(1));
            Task.Run(() => hosting.StopAllAsync(QuitWait, limit.Token)).Wait(QuitWait + TimeSpan.FromSeconds(1));
        }
        catch (AggregateException e)
        {
            App.Log(e);
        }
        hosting.Dispose();
        helper?.Dispose();
        helper = null;
        statusHttp.Dispose();
        demoHttp?.Dispose();
    }
}
