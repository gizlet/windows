using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;

namespace Gizlet.Core.Tests;

/// <summary>A gizlet-lan daemon in memory: it hosts what it is asked to, and the test moves its hosts along.</summary>
sealed class FakeDaemon : ILanDaemon
{
    readonly Lock gate = new();
    readonly Dictionary<string, LanHost> hosts = new(StringComparer.Ordinal);
    readonly List<Action> watchers = [];
    readonly TaskCompletionSource gone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<LanHostStart> Started { get; } = [];
    public List<string> Stopped { get; } = [];

    /// <summary>A refusal for a start, as the daemon answers <c>{"ok":false,"code"}</c>.</summary>
    public Func<LanHostStart, LanDaemonException?>? Refuse { get; set; }

    /// <summary>Called with each start before it is answered.</summary>
    public Action<LanHostStart>? Starting { get; set; }

    /// <summary>Waited for with each start before the daemon takes it: slow to answer, and to list the host.</summary>
    public Func<LanHostStart, Task>? Hold { get; set; }

    /// <summary>Waited for right after the daemon lists the started host and before <c>host_start</c> returns.</summary>
    public Func<LanHostStart, Task>? AfterStart { get; set; }

    /// <summary>Whether a start taken is left out of the hosts streamed until something else changes.</summary>
    public bool Unlisted { get; set; }

    /// <summary>Whether a stopped host leaves at once, else it stays stopping until the test removes it.</summary>
    public bool RemoveOnStop { get; set; } = true;

    public Task<ILanDaemonSession> OpenAsync(CancellationToken cancellationToken = default) => Task.FromResult<ILanDaemonSession>(new Session(this));

    public async Task WatchHostsAsync(Action<IReadOnlyList<LanHost>> onHosts, CancellationToken cancellationToken = default)
    {
        var changed = new SemaphoreSlim(0);
        void Wake() => changed.Release();
        lock (gate) watchers.Add(Wake);
        try
        {
            while (true)
            {
                onHosts(List());
                var next = changed.WaitAsync(cancellationToken);
                if (await Task.WhenAny(next, gone.Task) == gone.Task) return;
                await next;
            }
        }
        finally
        {
            lock (gate) watchers.Remove(Wake);
        }
    }

    public IReadOnlyList<LanHost> List()
    {
        lock (gate) return [.. hosts.Values.OrderBy(host => host.GatewayId, StringComparer.Ordinal)];
    }

    public void Set(LanHost host)
    {
        lock (gate) hosts[host.GatewayId] = host;
        Notify();
    }

    public void Remove(string gatewayId)
    {
        lock (gate) hosts.Remove(gatewayId);
        Notify();
    }

    /// <summary>The daemon exits: its connections end, and its hosts with them.</summary>
    public void Exit() => gone.TrySetResult();

    void Notify()
    {
        List<Action> wake;
        lock (gate) wake = [.. watchers];
        foreach (var action in wake) action();
    }

    public static LanHost Entry(string id, int n, string state, string? code = null, string? message = null) => new()
    {
        GatewayId = id,
        Net = n,
        Subnet = LanNets.Subnet(n),
        Ipv4 = LanNets.Address(n),
        UdpPort = LanNets.UdpPort(n),
        StatusPort = LanNets.StatusPort(n),
        State = state,
        Code = code,
        Message = message,
    };

    sealed class Session(FakeDaemon daemon) : ILanDaemonSession
    {
        bool disposed;

        public bool IsOpen => !disposed && !daemon.gone.Task.IsCompleted;

        public async Task<LanHost> HostStartAsync(LanHostStart request, CancellationToken cancellationToken = default)
        {
            if (!IsOpen) throw new IOException("the connection to gizlet-lan is closed");
            daemon.Starting?.Invoke(request);
            if (daemon.Hold is { } hold) await hold(request);
            if (daemon.Refuse?.Invoke(request) is { } refusal) throw refusal;
            var entry = Entry(request.GatewayId, request.Net, LanHost.Starting);
            lock (daemon.gate)
            {
                daemon.Started.Add(request);
                daemon.hosts[request.GatewayId] = entry;
            }
            if (!daemon.Unlisted) daemon.Notify();
            if (daemon.AfterStart is { } after) await after(request);
            return entry;
        }

        public Task<bool> HostStopAsync(string gatewayId, CancellationToken cancellationToken = default)
        {
            if (!IsOpen) throw new IOException("the connection to gizlet-lan is closed");
            lock (daemon.gate) daemon.Stopped.Add(gatewayId);
            if (daemon.List().FirstOrDefault(host => host.GatewayId == gatewayId) is not { } found) return Task.FromResult(false);
            if (daemon.RemoveOnStop) daemon.Remove(gatewayId);
            else daemon.Set(found with { State = LanHost.Stopping });
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<LanHost>> HostsAsync(CancellationToken cancellationToken = default) => Task.FromResult(daemon.List());

        public void Dispose() => disposed = true;
    }
}

/// <summary>This computer hosting its account's LANs: subnet numbers, the daemon's hosts, their status pages, and what the page shows.</summary>
public sealed class LanHostingTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly string KeyA = new('a', 64);
    static readonly string KeyB = new('b', 64);

    static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("the condition never held");
            await Task.Delay(20, Ct);
        }
    }

    static Task<LanHostStatus> NoStatus(LanHost host, CancellationToken cancellationToken) => Task.FromException<LanHostStatus>(new HttpRequestException("no status page"));

    static GatewaySummary Lan(string id, bool online = false, int pending = 0) =>
        new() { Id = id, Name = id, Role = GatewaySummary.Admin, MemberCount = 3, PendingCount = pending, Online = online };

    [Fact]
    public void LanNets_ChooseTheKeptNumberElseTheSmallestOneThisComputerDoesNotUse()
    {
        var idle = new LocalNetworkUse();
        Assert.Equal(1, LanNets.Choose("gw_a", new Dictionary<string, int>(), idle));
        Assert.Equal(7, LanNets.Choose("gw_a", new Dictionary<string, int> { ["gw_a"] = 7, ["gw_b"] = 1 }, idle));
        Assert.Equal(3, LanNets.Choose("gw_c", new Dictionary<string, int> { ["gw_a"] = 1, ["gw_b"] = 2 }, idle));
        // 1: another adapter has 10.199.1.1; 2: an address in 10.199.2.0/24; 3: UDP 51823 is bound; 4: TCP 7783 is bound.
        var busy = new LocalNetworkUse
        {
            Addresses = [IPAddress.Parse("10.199.1.1"), IPAddress.Parse("10.199.2.200"), IPAddress.Parse("192.168.1.20"), IPAddress.Parse("10.199.0.1")],
            UdpPorts = new HashSet<int> { 51823 },
            TcpPorts = new HashSet<int> { 7783 },
        };
        Assert.Equal(5, LanNets.Choose("gw_x", new Dictionary<string, int>(), busy));
        // A kept number the computer now uses is not used again.
        Assert.Equal(5, LanNets.Choose("gw_x", new Dictionary<string, int> { ["gw_x"] = 2 }, busy));
        Assert.Equal(2, LanNets.Choose("gw_x", new Dictionary<string, int>(), new LocalNetworkUse { Addresses = [IPAddress.Parse("::ffff:10.199.1.9")] }));
        Assert.Null(LanNets.Choose("gw_x", new Dictionary<string, int>(), new LocalNetworkUse { UdpPorts = Enumerable.Range(51821, 255).ToHashSet() }));
        Assert.Equal(("10.199.7.0/24", "10.199.7.1", 51827, 7786), (LanNets.Subnet(7), LanNets.Address(7), LanNets.UdpPort(7), LanNets.StatusPort(7)));
        Assert.True(LanNets.IsGatewayId("gw_0123456789abcdef01234567"));
        Assert.False(LanNets.IsGatewayId("gw_"));
        Assert.False(LanNets.IsGatewayId("--takeover"));
        Assert.False(LanNets.IsGatewayId("gw_a b"));
    }

    [Fact]
    public void LocalNetworkUse_ReadsThisComputer()
    {
        var now = LocalNetworkUse.Read();
        Assert.All(now.Addresses, address => Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, address.AddressFamily));
        Assert.All(now.UdpPorts.Concat(now.TcpPorts), port => Assert.InRange(port, 0, 65535));
    }

    [Fact]
    public void LanSettingsStore_KeepsNumbersAndUnknownFieldsAndFreesADeletedLansNumber()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("settings", "lan.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"nets":{"gw_a":1,"gw_b":1,"bad id":3,"gw_c":300},"future":{"x":1}}""");
        var store = new LanSettingsStore(path);
        // Only one LAN may keep a number; ids and numbers that are not a LAN's are dropped.
        Assert.Equal(("gw_a", (int?)1), (Assert.Single(store.Nets()).Key, store.NetFor("gw_a")));
        Assert.Null(store.NetFor("gw_b"));
        Assert.Equal(2, store.Reserve("gw_b", () => new LocalNetworkUse()));
        Assert.Equal(2, store.Reserve("gw_b", () => new LocalNetworkUse()));
        store.Forget("gw_a");
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal(2, (int?)json["nets"]!["gw_b"]);
        Assert.Null(json["nets"]!["gw_a"]);
        Assert.Equal(1, (int?)json["future"]!["x"]);
        Assert.Equal(1, store.Reserve("gw_d", () => new LocalNetworkUse()));
        // In memory, for the demo.
        var memory = new LanSettingsStore(null);
        memory.Keep("gw_a", 4);
        Assert.Equal(4, memory.NetFor("gw_a"));
        Assert.Equal(1, memory.Reserve("gw_b", () => new LocalNetworkUse()));
    }

    [Fact]
    public void LanSettingsStore_UsesAKeptNumberWhileItIsFreeElseMovesToTheSmallestFreeOne()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("lan.json");
        var store = new LanSettingsStore(path);
        store.Keep("gw_home", 1);
        store.Keep("gw_x", 3);
        // Still free: used again.
        Assert.Equal(3, LanNets.Choose("gw_x", store.Nets(), new LocalNetworkUse()));
        Assert.Equal(3, store.Reserve("gw_x", () => new LocalNetworkUse()));
        // Another program bound its UDP port (51823): the smallest free number instead (1 is another LAN's),
        // kept in its place before it is used.
        var udpTaken = new LocalNetworkUse { UdpPorts = new HashSet<int> { LanNets.UdpPort(3) } };
        Assert.Equal(2, LanNets.Choose("gw_x", store.Nets(), udpTaken));
        Assert.Equal(2, store.Reserve("gw_x", () => udpTaken));
        Assert.Equal(new Dictionary<string, int> { ["gw_home"] = 1, ["gw_x"] = 2 }, new LanSettingsStore(path).Nets().OrderBy(pair => pair.Key).ToDictionary());
        // The new number stays once the old one is free again.
        Assert.Equal(2, store.Reserve("gw_x", () => new LocalNetworkUse()));
        // So it does for its status page's TCP port, an address in its subnet, or a number another LAN also claims.
        var kept = new Dictionary<string, int> { ["gw_home"] = 1, ["gw_x"] = 3 };
        Assert.Equal(2, LanNets.Choose("gw_x", kept, new LocalNetworkUse { TcpPorts = new HashSet<int> { LanNets.StatusPort(3) } }));
        Assert.Equal(2, LanNets.Choose("gw_x", kept, new LocalNetworkUse { Addresses = [IPAddress.Parse("10.199.3.20")] }));
        Assert.Equal(2, LanNets.Choose("gw_x", new Dictionary<string, int> { ["gw_home"] = 1, ["gw_y"] = 3, ["gw_x"] = 3 }, new LocalNetworkUse()));
        // Nothing free at all: none, and the kept number is left as it was.
        Assert.Null(store.Reserve("gw_x", () => new LocalNetworkUse { UdpPorts = Enumerable.Range(51821, 255).ToHashSet() }));
        Assert.Equal(2, store.NetFor("gw_x"));
    }

    [Fact]
    public async Task LanHostingStartsOnTheKeptNumberWhileItIsFreeElseOneChosenAndKeptBeforeHostStart()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("lan.json");
        var store = new LanSettingsStore(path);
        store.Keep("gw_home", 1);
        // Kept on 3, whose UDP port another program has bound since.
        store.Keep("gw_moved", 3);
        var machine = new LocalNetworkUse
        {
            Addresses = [IPAddress.Parse("10.199.2.7")],
            UdpPorts = new HashSet<int> { 51823 },
            TcpPorts = new HashSet<int> { 7783 },
        };
        var daemon = new FakeDaemon
        {
            // Stored before host_start: a crash right after still finds it next time.
            Starting = start => Assert.Equal(start.Net, new LanSettingsStore(path).NetFor(start.GatewayId)),
        };
        using var hosting = new LanHosting(daemon, store, () => machine, NoStatus);
        await hosting.ConnectAsync(Ct);
        Assert.True(hosting.Connected);
        Assert.True(await hosting.StartAsync("gw_home", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        Assert.True(await hosting.StartAsync("gw_new", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        Assert.True(await hosting.StartAsync("gw_moved", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        Assert.Equal([1, 5, 6], daemon.Started.Select(start => start.Net));
        Assert.All(daemon.Started, start => Assert.Equal(("tok", "https://gizlet.io", (string?)"Desk"), (start.Token, start.ApiBase, start.Hostname)));
        Assert.Equal(5, store.NetFor("gw_new"));
        await WaitUntil(() => hosting.Hosts.Count == 3);
        Assert.False(hosting.IsRequesting("gw_new"));
        Assert.Equal(new Dictionary<string, int> { ["gw_home"] = 1, ["gw_moved"] = 6, ["gw_new"] = 5 }, hosting.KeptNets().OrderBy(pair => pair.Key).ToDictionary());
    }

    [Fact]
    public async Task LanHostingAsksToTakeOverOnlyAfterAStartWithoutTakingOver()
    {
        var daemon = new FakeDaemon();
        using var hosting = new LanHosting(daemon, new LanSettingsStore(null), () => new LocalNetworkUse(), NoStatus);
        var conflicts = new List<string>();
        hosting.Conflict += (_, id) =>
        {
            lock (conflicts) conflicts.Add(id);
        };
        await hosting.ConnectAsync(Ct);
        await hosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct);
        daemon.Set(FakeDaemon.Entry("gw_a", 1, LanHost.Failed, "host_conflict", "another computer is hosting this Gateway"));
        await WaitUntil(() => conflicts.Count == 1);
        var row = LanView.Row(Lan("gw_a", online: true), hosting.Hosts["gw_a"], hosting.IsRequesting("gw_a"), null, 1, null);
        Assert.Equal((LanRowKind.Failed, LanFailureKind.Conflict, false), (row.Kind, row.Failure, row.SwitchOn));
        // Taking over asks nothing more, whatever happens next.
        await hosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: true, cancellationToken: Ct);
        Assert.True(daemon.Started[1].Takeover);
        daemon.Set(FakeDaemon.Entry("gw_a", 1, LanHost.Failed, "host_conflict"));
        daemon.Set(FakeDaemon.Entry("gw_b", 2, LanHost.Running));
        await WaitUntil(() => hosting.Hosts.ContainsKey("gw_b"));
        Assert.Equal(["gw_a"], conflicts);
    }

    [Fact]
    public async Task LanHostingKeepsARefusalOnItsRowUntilItIsTriedAgain()
    {
        var daemon = new FakeDaemon { Refuse = _ => new LanDaemonException(LanDaemonException.Busy, "the previous host of this Gateway is still stopping") };
        using var hosting = new LanHosting(daemon, new LanSettingsStore(null), () => new LocalNetworkUse(), NoStatus);
        await hosting.ConnectAsync(Ct);
        Assert.False(await hosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        var failure = hosting.Failures["gw_a"];
        Assert.Equal(LanDaemonException.Busy, failure.Code);
        var row = LanView.Row(Lan("gw_a"), null, hosting.IsRequesting("gw_a"), failure, 1, null);
        Assert.Equal((LanRowKind.Failed, LanFailureKind.Generic, (string?)"the previous host of this Gateway is still stopping"), (row.Kind, row.Failure, row.Message));
        daemon.Refuse = null;
        Assert.True(await hosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        Assert.False(hosting.Failures.ContainsKey("gw_a"));
        // Every number taken: said on the row, and nothing reaches the daemon.
        using var full = new LanHosting(daemon, new LanSettingsStore(null), () => new LocalNetworkUse { TcpPorts = Enumerable.Range(7780, 255).ToHashSet() }, NoStatus);
        await full.ConnectAsync(Ct);
        Assert.False(await full.StartAsync("gw_b", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        Assert.Equal(LanFailureKind.NoNet, LanView.FailureOf(full.Failures["gw_b"].Code));
        Assert.DoesNotContain(daemon.Started, start => start.GatewayId == "gw_b");
        // A daemon that could not be started is said on the row too.
        full.Refuse("gw_c", new LanHostFailure(LanHostFailure.Daemon, "Administrator permission was not given"));
        Assert.Equal("Administrator permission was not given", full.Failures["gw_c"].Message);
    }

    [Fact]
    public async Task LanHostingLosesEveryHostWhenTheDaemonGoesAway()
    {
        var daemon = new FakeDaemon();
        using var hosting = new LanHosting(daemon, new LanSettingsStore(null), () => new LocalNetworkUse(), NoStatus);
        var changes = 0;
        hosting.Changed += (_, _) => Interlocked.Increment(ref changes);
        await hosting.ConnectAsync(Ct);
        await hosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct);
        daemon.Set(FakeDaemon.Entry("gw_a", 1, LanHost.Running));
        await WaitUntil(() => hosting.Hosts.TryGetValue("gw_a", out var host) && host.State == LanHost.Running);
        daemon.Exit();
        // The watch ends with the daemon, and takes every host with it.
        await WaitUntil(() => hosting.Error is not null);
        Assert.False(hosting.Connected);
        Assert.Empty(hosting.Hosts);
        Assert.Equal("gizlet-lan stopped", hosting.Error);
        Assert.True(changes > 0);
        Assert.False(await hosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        Assert.Equal(LanHostFailure.Daemon, hosting.Failures["gw_a"].Code);
    }

    [Fact]
    public async Task LanHostingStopsEveryHostAndWaitsForThemToLeave()
    {
        var daemon = new FakeDaemon { RemoveOnStop = false };
        using var hosting = new LanHosting(daemon, new LanSettingsStore(null), () => new LocalNetworkUse(), NoStatus);
        await hosting.ConnectAsync(Ct);
        daemon.Set(FakeDaemon.Entry("gw_a", 1, LanHost.Running));
        daemon.Set(FakeDaemon.Entry("gw_b", 2, LanHost.Starting));
        daemon.Set(FakeDaemon.Entry("gw_c", 3, LanHost.Failed, "tun_failed"));
        await WaitUntil(() => hosting.Hosts.Count == 3);
        // The hosts leave gizlet.io a moment after they are told to stop.
        _ = Task.Run(async () =>
        {
            await WaitUntil(() => daemon.Stopped.Count == 3);
            await Task.Delay(200, Ct);
            foreach (var id in new[] { "gw_a", "gw_b", "gw_c" }) daemon.Remove(id);
        }, Ct);
        await hosting.StopAllAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(["gw_a", "gw_b", "gw_c"], daemon.Stopped.Order());
        Assert.DoesNotContain(hosting.Hosts.Values, host => host.IsLive);
        // Not waiting: the stops are sent and that is all.
        daemon.Set(FakeDaemon.Entry("gw_d", 4, LanHost.Running));
        await WaitUntil(() => hosting.Hosts.ContainsKey("gw_d"));
        await hosting.StopAllAsync(TimeSpan.Zero, Ct);
        Assert.Contains("gw_d", daemon.Stopped);
    }

    [Fact]
    public async Task LanHostingSendsNoStartWhoseSetupOutlivesTheSignIn()
    {
        var daemon = new FakeDaemon();
        using var choosing = new ManualResetEventSlim();
        using var chosen = new ManualResetEventSlim();
        // Choosing a subnet number takes a while (none is kept yet): the account signs out meanwhile.
        LocalNetworkUse Machine()
        {
            choosing.Set();
            chosen.Wait(Ct);
            return new LocalNetworkUse();
        }
        using var hosting = new LanHosting(daemon, new LanSettingsStore(null), Machine, NoStatus);
        await hosting.ConnectAsync(Ct);
        var start = hosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct);
        Assert.True(choosing.Wait(TimeSpan.FromSeconds(10), Ct));
        Assert.True(hosting.IsRequesting("gw_a"));
        await hosting.StopAllAsync(TimeSpan.Zero, Ct);
        chosen.Set();
        Assert.False(await start);
        Assert.Empty(daemon.Started);
        Assert.Empty(daemon.Stopped);
        Assert.False(hosting.IsRequesting("gw_a"));
        Assert.Empty(hosting.Failures);
        // Asked for before a sign-out and made after it, as when the background service's UAC prompt outlives the
        // sign-in: nothing reaches the daemon either.
        var asked = hosting.Generation;
        await hosting.StopAllAsync(TimeSpan.Zero, Ct);
        Assert.False(await hosting.StartAsync("gw_b", "tok", "https://gizlet.io", "Desk", takeover: false, asked, Ct));
        Assert.Empty(daemon.Started);
        Assert.False(hosting.IsRequesting("gw_b"));
        // The next sign-in's start goes ahead.
        Assert.True(await hosting.StartAsync("gw_b", "tok2", "https://gizlet.io", "Desk", takeover: false, hosting.Generation, Ct));
        Assert.Equal(("gw_b", "tok2"), (Assert.Single(daemon.Started).GatewayId, daemon.Started[0].Token));
    }

    [Fact]
    public async Task LanHostingStopsAtOnceAHostTheDaemonAnswersForAfterTheSignOut()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The daemon is slow to start it: the account signs out before it answers, or lists the host.
        var daemon = new FakeDaemon
        {
            Hold = _ =>
            {
                asked.TrySetResult();
                return answer.Task;
            },
        };
        using var hosting = new LanHosting(daemon, new LanSettingsStore(null), () => new LocalNetworkUse(), NoStatus);
        await hosting.ConnectAsync(Ct);
        var start = hosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await hosting.StopAllAsync(TimeSpan.Zero, Ct);
        Assert.Empty(daemon.Stopped);
        answer.SetResult();
        Assert.False(await start);
        // Stopped the moment the daemon answered, once, and not kept as starting or failed.
        Assert.Equal("gw_a", Assert.Single(daemon.Started).GatewayId);
        Assert.Equal(["gw_a"], daemon.Stopped);
        Assert.False(hosting.IsRequesting("gw_a"));
        Assert.Empty(hosting.Failures);
        await WaitUntil(() => !hosting.Hosts.ContainsKey("gw_a"));
    }

    [Fact]
    public async Task LanHostingStopsAHostTheDaemonTookButHasNotListedYet()
    {
        var daemon = new FakeDaemon { Unlisted = true };
        using var hosting = new LanHosting(daemon, new LanSettingsStore(null), () => new LocalNetworkUse(), NoStatus);
        await hosting.ConnectAsync(Ct);
        Assert.True(await hosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        Assert.False(hosting.Hosts.ContainsKey("gw_a"));
        Assert.True(hosting.IsRequesting("gw_a"));
        await hosting.StopAllAsync(TimeSpan.Zero, Ct);
        Assert.Equal(["gw_a"], daemon.Stopped);
        Assert.False(hosting.IsRequesting("gw_a"));
    }

    [Fact]
    public async Task LanHostingDoesNotMaskAFastFailureReportedBeforeHostStartReturns()
    {
        var daemon = new FakeDaemon();
        using var hosting = new LanHosting(daemon, new LanSettingsStore(null), () => new LocalNetworkUse(), NoStatus);
        await hosting.ConnectAsync(Ct);
        daemon.AfterStart = async request =>
        {
            // The host fails (e.g. Wintun open failure) and hosts_subscribe delivers Failed before host_start returns.
            daemon.Set(FakeDaemon.Entry(request.GatewayId, request.Net, LanHost.Failed, "tun_failed", "virtual network interface: os error 87"));
            await WaitUntil(() => hosting.Hosts.TryGetValue(request.GatewayId, out var host) && host.State == LanHost.Failed);
        };
        Assert.True(await hosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        Assert.False(hosting.IsRequesting("gw_a"));
        var row = LanView.Row(Lan("gw_a"), hosting.Hosts["gw_a"], hosting.IsRequesting("gw_a"), null, 1, null);
        Assert.Equal((LanRowKind.Failed, LanFailureKind.Tun, false, (string?)"virtual network interface: os error 87"),
            (row.Kind, row.Failure, row.SwitchOn, row.Message));

        // An unrelated watch update carrying an old failure before HostStartAsync runs must not clear the unlisted grace window.
        daemon.AfterStart = null;
        daemon.Unlisted = true;
        using var choosing = new ManualResetEventSlim();
        using var chosen = new ManualResetEventSlim();
        LocalNetworkUse Machine()
        {
            choosing.Set();
            chosen.Wait(Ct);
            return new LocalNetworkUse();
        }
        using var retryHosting = new LanHosting(daemon, new LanSettingsStore(null), Machine, NoStatus);
        await retryHosting.ConnectAsync(Ct);
        await WaitUntil(() => retryHosting.Hosts.TryGetValue("gw_a", out var host) && host.State == LanHost.Failed);
        var retry = retryHosting.StartAsync("gw_a", "tok", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct);
        Assert.True(choosing.Wait(TimeSpan.FromSeconds(10), Ct));
        daemon.Set(FakeDaemon.Entry("gw_b", 2, LanHost.Running));
        await WaitUntil(() => retryHosting.Hosts.ContainsKey("gw_b"));
        chosen.Set();
        Assert.True(await retry);
        Assert.True(retryHosting.IsRequesting("gw_a"));
    }

    [Fact]
    public async Task LanHostingReadsRunningHostsStatusPagesAndTheirOwnersHandhelds()
    {
        var daemon = new FakeDaemon();
        var failing = false;
        Task<LanHostStatus> Read(LanHost host, CancellationToken cancellationToken)
        {
            if (failing) return Task.FromException<LanHostStatus>(new HttpRequestException("gone"));
            return Task.FromResult(host.GatewayId switch
            {
                "gw_a" => new LanHostStatus
                {
                    GatewayId = "gw_a",
                    Net = 1,
                    Peers = [new LanStatusPeer { UserId = "u_me", Ipv4 = "10.199.1.2", LanKey = KeyA }, new LanStatusPeer { UserId = "u_2", Ipv4 = "10.199.1.3" }],
                },
                // Something else on that port: not believed.
                _ => new LanHostStatus { GatewayId = "gw_other", Net = 2, Peers = [new LanStatusPeer { Ipv4 = "10.199.2.2", LanKey = KeyB }] },
            });
        }
        using var hosting = new LanHosting(daemon, new LanSettingsStore(null), () => new LocalNetworkUse(), Read);
        await hosting.ConnectAsync(Ct);
        daemon.Set(FakeDaemon.Entry("gw_a", 1, LanHost.Running));
        daemon.Set(FakeDaemon.Entry("gw_b", 2, LanHost.Running));
        daemon.Set(FakeDaemon.Entry("gw_c", 3, LanHost.Starting));
        await WaitUntil(() => hosting.Hosts.Count == 3);
        await hosting.PollAsync(Ct);
        Assert.Equal(["gw_a"], hosting.Statuses.Keys);
        Assert.Equal(IPAddress.Parse("10.199.1.2"), hosting.HandheldAddresses()[KeyA]);
        var row = LanView.Row(Lan("gw_a"), hosting.Hosts["gw_a"], false, null, 1, hosting.Statuses["gw_a"]);
        Assert.Equal((LanRowKind.Hosting, 2), (row.Kind, row.Devices));
        // A page that does not answer keeps what it said last.
        failing = true;
        await hosting.PollAsync(Ct);
        Assert.Equal(2, hosting.Statuses["gw_a"].Peers.Count);
        // A host that stops takes its devices with it.
        daemon.Remove("gw_a");
        await WaitUntil(() => hosting.Statuses.Count == 0);
        Assert.Empty(hosting.HandheldAddresses());
    }

    [Fact]
    public async Task LanHostingForgetsTheNumberOfALanDeletedWhileItWasHosted()
    {
        var store = new LanSettingsStore(null);
        store.Keep("gw_a", 3);
        var daemon = new FakeDaemon();
        using var hosting = new LanHosting(daemon, store, () => new LocalNetworkUse(), NoStatus);
        await hosting.ConnectAsync(Ct);
        daemon.Set(FakeDaemon.Entry("gw_a", 3, LanHost.Ended, "gateway_deleted"));
        await WaitUntil(() => hosting.Hosts.ContainsKey("gw_a") && store.NetFor("gw_a") is null);
        var row = LanView.Row(Lan("gw_a"), hosting.Hosts["gw_a"], false, null, null, null);
        Assert.Equal((LanRowKind.Ended, LanFailureKind.Deleted), (row.Kind, row.Failure));
    }

    [Fact]
    public async Task LanHostStatus_ReadsDevicesAndOnlyTheOwnersHandheldsOnItsOwnSubnet()
    {
        var json = $$"""
            {"state":"running","gateway_id":"gw_a","gateway_name":"Weekend","net":2,"subnet":"10.199.2.0/24","ipv4":"10.199.2.1","max_devices":32,
             "tx_bps":1,"rx_bps":2,"broadcast_pps":3,"reachability":{"has_global_ipv6":true},
             "peers":[
               {"user_id":"u_me","handle":"idy","hostname":"r36s","ipv4":"10.199.2.2","client":"gizlet-os","role":"member","lan_key":"{{KeyA}}","path":"lan","rtt_ms":3,"tx_bps":1000,"rx_bps":2000},
               {"user_id":"u_2","handle":"mei","hostname":"R36S","ipv4":"10.199.2.3","client":"gizlet-os","role":"member"},
               {"handle":"x","hostname":"elsewhere","ipv4":"10.199.3.4","client":"gizlet-os","role":"member","lan_key":"{{KeyB}}"},
               {"handle":"x","hostname":"the gateway","ipv4":"10.199.2.1","client":"gizlet-os","role":"member","lan_key":"{{KeyB}}"},
               {"handle":"x","hostname":"bad key","ipv4":"10.199.2.9","client":"gizlet-os","role":"member","lan_key":"NOT-A-KEY"}
             ]}
            """;
        var asked = new List<Uri>();
        using var http = new HttpClient(new Answer(request =>
        {
            asked.Add(request.RequestUri!);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }));
        var status = await LanHostStatus.ReadAsync(http, 7781, Ct);
        Assert.Equal(new Uri("http://127.0.0.1:7781/api/status"), Assert.Single(asked));
        Assert.Equal(("gw_a", "Weekend", 2, 32, 5), (status.GatewayId, status.GatewayName, status.Net, status.MaxDevices, status.Peers.Count));
        Assert.Equal(((string?)"u_me", (string?)"lan", (int?)3, 1000L), (status.Peers[0].UserId, status.Peers[0].Path, status.Peers[0].RttMs, status.Peers[0].TxBps));
        Assert.Equal(IPAddress.Parse("10.199.2.2"), Assert.Single(status.HandheldAddresses()).Value);
        var other = status with { GatewayId = "gw_b", Net = 3, Peers = [new LanStatusPeer { Ipv4 = "10.199.3.5", LanKey = KeyB }] };
        var merged = LanHostStatus.HandheldAddresses([status, other]);
        Assert.Equal((IPAddress.Parse("10.199.2.2"), IPAddress.Parse("10.199.3.5")), (merged[KeyA], merged[KeyB]));
        Assert.Throws<IOException>(() => LanHostStatus.Parse(JsonNode.Parse("[]")));
    }

    [Fact]
    public void LanView_RowFollowsTheHostHereThenRefusalsThenGizletIo()
    {
        var lan = Lan("gw_a", online: true);
        var starting = LanView.Row(lan, null, requesting: true, null, 2, null);
        Assert.Equal((LanRowKind.Starting, (int?)2, true, true), (starting.Kind, starting.Net, starting.Busy, starting.SwitchOn));
        var status = new LanHostStatus { GatewayId = "gw_a", Net = 2, Peers = [new LanStatusPeer(), new LanStatusPeer()] };
        var hosting = LanView.Row(lan, FakeDaemon.Entry("gw_a", 2, LanHost.Running), false, null, 2, status);
        Assert.Equal((LanRowKind.Hosting, (int?)2, 2, true, true, false), (hosting.Kind, hosting.Net, hosting.Devices, hosting.SwitchOn, hosting.HostedHere, hosting.Busy));
        var listedStarting = LanView.Row(lan, FakeDaemon.Entry("gw_a", 2, LanHost.Starting), false, null, 2, null);
        Assert.Equal((LanRowKind.Starting, false, true), (listedStarting.Kind, listedStarting.Busy, listedStarting.SwitchOn));
        var stopping = LanView.Row(lan, FakeDaemon.Entry("gw_a", 2, LanHost.Stopping), false, null, 2, null);
        Assert.Equal((LanRowKind.Stopping, true, false), (stopping.Kind, stopping.Busy, stopping.SwitchOn));
        // A refusal kept here comes before an older failure the daemon still lists.
        var refused = LanView.Row(lan, FakeDaemon.Entry("gw_a", 2, LanHost.Failed, "port_in_use"), false, new LanHostFailure("busy", "still stopping"), 2, null);
        Assert.Equal(((string?)"busy", LanFailureKind.Generic), (refused.Code, refused.Failure));
        var port = LanView.Row(lan, FakeDaemon.Entry("gw_a", 3, LanHost.Failed, "port_in_use", "127.0.0.1:7782 is used by another program"), false, null, 3, null);
        Assert.Equal((LanRowKind.Failed, LanFailureKind.Port, 7782), (port.Kind, port.Failure, port.Port));
        var taken = LanView.Row(lan, FakeDaemon.Entry("gw_a", 2, LanHost.Ended, "taken_over"), false, null, 2, null);
        Assert.Equal((LanRowKind.Ended, LanFailureKind.TakenOver, false), (taken.Kind, taken.Failure, taken.SwitchOn));
        // Not hosted here: online on gizlet.io means another computer, unless it is this computer's host that just stopped.
        Assert.Equal(LanRowKind.Elsewhere, LanView.Row(lan, null, false, null, 2, null).Kind);
        Assert.Equal(LanRowKind.NotHosted, LanView.Row(lan, null, false, null, 2, null, onlineStale: true).Kind);
        var idle = LanView.Row(Lan("gw_b"), null, false, null, 4, null);
        Assert.Equal((LanRowKind.NotHosted, (int?)4, false), (idle.Kind, idle.Net, idle.SwitchOn));
        Assert.Null(LanView.Row(Lan("gw_c"), null, false, null, null, null).Net);
        Assert.Equal((1, 2), LanView.Hosting([hosting, idle, taken]));
    }

    [Fact]
    public void LanView_FailedPortIsTheOneItsMessageNames()
    {
        Assert.Equal(7782, LanView.FailedPort(FakeDaemon.Entry("gw_a", 3, LanHost.Failed, "port_in_use", "127.0.0.1:7782 is used by another program")));
        Assert.Equal(51823, LanView.FailedPort(FakeDaemon.Entry("gw_a", 3, LanHost.Failed, "port_in_use", "UDP 51823: Only one usage of each socket address is normally permitted.")));
        Assert.Equal(51823, LanView.FailedPort(FakeDaemon.Entry("gw_a", 3, LanHost.Failed, "port_in_use", "address in use")));
        Assert.Equal(LanFailureKind.Tun, LanView.FailureOf("tun_failed"));
        Assert.Equal(LanFailureKind.Auth, LanView.FailureOf("unauthorized"));
        Assert.Equal(LanFailureKind.Network, LanView.FailureOf("network"));
        Assert.Equal(LanFailureKind.NotFound, LanView.FailureOf("not_found"));
        Assert.Equal(LanFailureKind.Generic, LanView.FailureOf("not_admin"));
    }

    [Fact]
    public void LanView_ListsWhatWaitsWhatWasJoinedAndWhatCanBeDoneAboutMembers()
    {
        var list = new MyGateways
        {
            Gateways =
            [
                new() { Id = "gw_new", Name = "New", Role = GatewaySummary.Admin, CreatedAt = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero) },
                new() { Id = "gw_old", Name = "Old", Role = GatewaySummary.Admin, PendingCount = 1, CreatedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero) },
                new() { Id = "gw_theirs", Name = "Theirs", Role = GatewaySummary.Member, OwnerHandle = "mei", OwnerName = "Mei", Online = true },
            ],
            Invites = [new() { GatewayId = "gw_party", GatewayName = "Party", OwnerHandle = "lily", InvitedByHandle = "lily" }],
            Applications = [new() { GatewayId = "gw_asked", GatewayName = "Blocks", OwnerName = "Wang" }],
        };
        Assert.Equal(["gw_old", "gw_new"], LanView.Owned(list).Select(gateway => gateway.Id));
        Assert.Equal(["gw_old"], LanView.WithRequests(list));
        // With the list, the members of those with requests and of those with their Members sheet open: only the account's own.
        Assert.Equal(["gw_old"], LanView.MembersToRead(list, []));
        Assert.Equal(["gw_old", "gw_new"], LanView.MembersToRead(list, ["gw_new", "gw_old", "gw_theirs", "gw_gone"]));
        Assert.Equal([new LanJoined("gw_theirs", "Theirs", "mei", true, false), new LanJoined("gw_asked", "Blocks", "Wang", false, true)], LanView.Joined(list));

        var owner = new GatewayMember { UserId = "u_me", Handle = "idy", Role = GatewaySummary.Admin, Status = GatewayMember.Active };
        var asking = new GatewayMember { UserId = "u_2", Handle = "kevin", Role = GatewaySummary.Member, Status = GatewayMember.PendingAdmin };
        var invited = new GatewayMember { UserId = "u_3", Handle = "tom", Role = GatewaySummary.Member, Status = GatewayMember.PendingUser };
        var member = new GatewayMember { UserId = "u_4", Handle = "mei", Role = GatewaySummary.Member, Status = GatewayMember.Active };
        var removed = new GatewayMember { UserId = "u_5", Handle = "spam42", Role = GatewaySummary.Member, Status = GatewayMember.Kicked };
        var nameless = new GatewayMember { UserId = "u_6", Name = "No Handle", Role = GatewaySummary.Member, Status = GatewayMember.Kicked };
        var members = new GatewayMembers { GatewayId = "gw_old", Members = [asking, invited, owner, member, removed, nameless] };
        Assert.Equal(
            [new LanWaiting(LanWaitingKind.Invite, "gw_party", "Party", "lily"), new LanWaiting(LanWaitingKind.Request, "gw_old", "Old", "kevin", "u_2")],
            LanView.Waiting(list, new Dictionary<string, GatewayMembers> { ["gw_old"] = members }));
        // A LAN whose requests were not read yet waits for them.
        Assert.Single(LanView.Waiting(list, new Dictionary<string, GatewayMembers>()));

        Assert.Equal(["u_me", "u_4", "u_2", "u_3", "u_5", "u_6"], LanView.MemberOrder(members.Members).Select(m => m.UserId));
        Assert.Empty(LanView.Actions(owner, "u_me"));
        Assert.Equal([LanMemberAction.Kick], LanView.Actions(member, "u_me"));
        Assert.Equal([LanMemberAction.Reject, LanMemberAction.Approve], LanView.Actions(asking, "u_me"));
        Assert.Equal([LanMemberAction.RevokeInvite], LanView.Actions(invited, "u_me"));
        Assert.Equal([LanMemberAction.Reinvite], LanView.Actions(removed, "u_me"));
        Assert.Empty(LanView.Actions(nameless, "u_me"));
        Assert.Equal("No Handle", nameless.Shown);

        var status = new LanHostStatus { Peers = [new LanStatusPeer { UserId = "u_4" }, new LanStatusPeer()] };
        Assert.True(LanView.DeviceOnline(member, status));
        Assert.False(LanView.DeviceOnline(asking, status));
        Assert.False(LanView.DeviceOnline(member, null));
    }

    sealed class Answer(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
}
