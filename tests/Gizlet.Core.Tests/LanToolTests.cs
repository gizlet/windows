using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;

namespace Gizlet.Core.Tests;

public sealed class LanToolTests
{
    static readonly JsonSerializerOptions SnakeCase = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static string Base64Url(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public void LanHelperRequest_RoundTripsAndRefusesBadPipesAndAnythingElse()
    {
        var req = new LanHelperRequest { Pipe = "gizlet-lan-ctl-abcdef123456" };
        Assert.Equal(req.Pipe, LanHelperRequest.Decode(req.Encode()).Pipe);

        var badPipe = new LanHelperRequest { Pipe = "other-pipe" };
        Assert.Throws<FormatException>(() => LanHelperRequest.Decode(badPipe.Encode()));

        // The helper takes only the pipe's name from the Launcher: a field it does not know is refused.
        Assert.ThrowsAny<JsonException>(() => LanHelperRequest.Decode(Base64Url("""{"schema":1,"pipe":"gizlet-lan-ctl-abcdef","dashboard_port":7780}""")));
        Assert.Throws<FormatException>(() => LanHelperRequest.Decode(Base64Url("""{"schema":2,"pipe":"gizlet-lan-ctl-abcdef"}""")));
        Assert.Equal("gizlet-lan-ctl-abcdef", LanHelperRequest.Decode(Base64Url("""{"schema":1,"pipe":"gizlet-lan-ctl-abcdef"}""")).Pipe);
    }

    [Fact]
    public void LanTool_ValidatesSidAndBuildsServeArgumentsWithoutAWebPage()
    {
        Assert.True(LanTool.IsValidSid("S-1-5-21-1000-2000-3000-1001"));
        Assert.False(LanTool.IsValidSid("S-1-5-21; rm -rf"));
        Assert.False(LanTool.IsValidSid(""));

        var args = LanTool.ServeArguments("S-1-5-21-1000-1001", @"C:\Windows\Temp\gizlet\wintun.dll");
        Assert.Equal(["serve", "--pipe", @"\\.\pipe\gizlet-lan", "--allow-sid", "S-1-5-21-1000-1001", "--wintun-path", @"C:\Windows\Temp\gizlet\wintun.dll"], args);
        Assert.DoesNotContain("--dashboard-port", args);
        Assert.Throws<ArgumentException>(() => LanTool.ServeArguments("not-a-sid", @"C:\wintun.dll"));
    }

    [Fact]
    public void LanHost_ParsesTheDaemonsEntriesAndSkipsWhatIsNotOne()
    {
        var hosts = LanHost.ParseList(JsonNode.Parse("""
            [{"gateway_id":"gw_a","net":2,"subnet":"10.199.2.0/24","ipv4":"10.199.2.1","udp_port":51822,"status_port":7781,"state":"running","endpoint_id":"ep","pid":4242},
             {"gateway_id":"gw_b","net":3,"subnet":"10.199.3.0/24","ipv4":"10.199.3.1","udp_port":51823,"status_port":7782,"state":"failed","code":"port_in_use","message":"UDP 51823: address in use"},
             {"net":4,"state":"running"}, 7, null, "gw_c"]
            """));
        Assert.Equal(2, hosts.Count);
        var running = hosts[0];
        Assert.Equal(("gw_a", 2, "10.199.2.0/24", "10.199.2.1", 51822, 7781), (running.GatewayId, running.Net, running.Subnet, running.Ipv4, running.UdpPort, running.StatusPort));
        Assert.Equal((LanHost.Running, (string?)"ep", (int?)4242, true), (running.State, running.EndpointId, running.Pid, running.IsLive));
        var failed = hosts[1];
        Assert.Equal((LanHost.Failed, (string?)"port_in_use", (string?)"UDP 51823: address in use", false), (failed.State, failed.Code, failed.Message, failed.IsLive));
        Assert.Null(failed.Pid);
        Assert.Empty(LanHost.ParseList(JsonNode.Parse("""{"hosts":[]}""")));
    }

    [Fact]
    public void LanHostStart_NeverPrintsItsToken()
    {
        var start = new LanHostStart("gw_a", 2, "secret-bearer-token", "https://gizlet.io", "Desk", Takeover: true);
        Assert.DoesNotContain("secret", start.ToString(), StringComparison.Ordinal);
        Assert.Contains("10.199.2.0/24", start.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void GizletAccount_DecodesOptionalId()
    {
        var a = JsonSerializer.Deserialize<GizletAccount>("""{"id":"u_99","name":"Alice","handle":"alice"}""", SnakeCase)!;
        Assert.Equal("u_99", a.Id);
        Assert.Equal("alice", a.Handle);
    }

    [Fact]
    public async Task HandheldFinder_PrefersLocalLanOverVirtualLanFallbackAndFallsBackWhenLocalUnreachable()
    {
        var key = new string('a', 64);
        var device = new AccountDevice
        {
            Id = "dev-1",
            Name = "r36s",
            ClientId = AccountDevice.HandheldClient,
            Lan = new LanInfo { Key = key, Host = "r36s", Access = true, Addresses = ["192.168.1.50"] },
        };
        var localIp = IPAddress.Parse("192.168.1.50");
        var virtualIp = IPAddress.Parse("10.199.2.4");

        // 1. Both local & virtual answer -> local wins!
        var bothProbe = new StubProbe(addr => addr.Equals(localIp) || addr.Equals(virtualIp) ? key : null);
        var finder1 = new HandheldFinder(bothProbe, null);
        var found1 = await finder1.FindAsync([device], null, null, new Dictionary<string, IReadOnlyList<IPAddress>> { ["dev-1"] = [virtualIp] });
        Assert.Equal(localIp, found1.Presence["dev-1"].Address);

        // 2. Only Virtual LAN answers -> 10.199.2.4 is found!
        var virtualOnlyProbe = new StubProbe(addr => addr.Equals(virtualIp) ? key : null);
        var finder2 = new HandheldFinder(virtualOnlyProbe, null);
        var found2 = await finder2.FindAsync([device], null, null, new Dictionary<string, IReadOnlyList<IPAddress>> { ["dev-1"] = [virtualIp] });
        Assert.Equal(PresenceKind.Found, found2.Presence["dev-1"].Kind);
        Assert.Equal(virtualIp, found2.Presence["dev-1"].Address);
    }

    [Fact]
    public async Task VirtualLanClient_RefusesUnverifiedServerBeforeWritingAnything()
    {
        var pipeName = $"gl-verify-{Guid.NewGuid():N}"[..24];
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var receivedBytes = 0;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await server.WaitForConnectionAsync();
                var buf = new byte[256];
                receivedBytes = await server.ReadAsync(buf);
            }
            catch (IOException)
            {
                // On Windows, closing the client handle immediately after rejecting the server
                // can cause WaitForConnectionAsync/ReadAsync to observe ERROR_NO_DATA / pipe closing
                // before any bytes are written.
            }
        });

        // A host_start carries the account's token: no session opens on a pipe served by another process.
        var client = new VirtualLanClient(pipeName, connectTimeoutMs: 2000, exchangeTimeoutMs: 2000, verifyServer: _ => false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.OpenAsync(Ct));
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(0, receivedBytes);
    }

    [Fact]
    public async Task VirtualLanClient_TimesOutWhenServerStallsWithoutResponding()
    {
        var pipeName = $"gl-stall-{Guid.NewGuid():N}"[..24];
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var release = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(release.Token);
            using var reader = new StreamReader(server, leaveOpen: true);
            _ = await reader.ReadLineAsync(release.Token);
            try { await Task.Delay(Timeout.Infinite, release.Token); } catch (OperationCanceledException) { }
        });

        var client = new VirtualLanClient(pipeName, connectTimeoutMs: 1000, exchangeTimeoutMs: 300, verifyServer: _ => true);
        await Assert.ThrowsAsync<TimeoutException>(() => client.HostsAsync(Ct));
        release.Cancel();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task VirtualLanClient_StartsListsAndStopsHostsOverOneSession()
    {
        var pipeName = $"gl-host-{Guid.NewGuid():N}"[..24];
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var asked = new List<JsonObject>();
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            var reader = new StreamReader(server, leaveOpen: true);
            var writer = new StreamWriter(server, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            string[] answers =
            [
                """{"ok":true,"host":{"gateway_id":"gw_lan_aaaaaaaa","net":2,"subnet":"10.199.2.0/24","ipv4":"10.199.2.1","udp_port":51822,"status_port":7781,"state":"starting","pid":77}}""",
                """{"ok":true,"hosts":[{"gateway_id":"gw_lan_aaaaaaaa","net":2,"subnet":"10.199.2.0/24","state":"running"}]}""",
                """{"ok":false,"error":"10.199.2.0/24 is used by gw_lan_aaaaaaaa","code":"net_in_use"}""",
                """{"ok":true,"stopped":true}""",
            ];
            foreach (var answer in answers)
            {
                var line = await reader.ReadLineAsync();
                lock (asked) asked.Add((JsonObject)JsonNode.Parse(line!)!);
                await writer.WriteLineAsync(answer);
            }
            // The session closes: the daemon would stop the hosts it started.
            return await reader.ReadLineAsync();
        });

        var client = new VirtualLanClient(pipeName, connectTimeoutMs: 5000, exchangeTimeoutMs: 5000, verifyServer: _ => true);
        using (var session = await client.OpenAsync(Ct))
        {
            var started = await session.HostStartAsync(new LanHostStart("gw_lan_aaaaaaaa", 2, "secret-token", "https://gizlet.io", "Desk", Takeover: false), Ct);
            Assert.Equal((LanHost.Starting, 7781, (int?)77), (started.State, started.StatusPort, started.Pid));
            Assert.Equal(LanHost.Running, Assert.Single(await session.HostsAsync(Ct)).State);
            var refused = await Assert.ThrowsAsync<LanDaemonException>(() =>
                session.HostStartAsync(new LanHostStart("gw_lan_bbbbbbbb", 2, "secret-token", "https://gizlet.io", null, Takeover: true), Ct));
            Assert.Equal(LanDaemonException.NetInUse, refused.Code);
            // A refusal leaves the session, and the hosts it owns, as they were.
            Assert.True(session.IsOpen);
            Assert.True(await session.HostStopAsync("gw_lan_aaaaaaaa", Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => session.HostStartAsync(new LanHostStart("--takeover", 2, "t", "https://gizlet.io", null, false), Ct));
        }
        Assert.Null(await serverTask.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(4, asked.Count);
        Assert.Equal("host_start", (string?)asked[0]["op"]);
        Assert.Equal("gw_lan_aaaaaaaa", (string?)asked[0]["gateway_id"]);
        Assert.Equal(2, (int?)asked[0]["net"]);
        Assert.Equal("secret-token", (string?)asked[0]["token"]);
        Assert.Equal("https://gizlet.io", (string?)asked[0]["api_base"]);
        Assert.Equal("Desk", (string?)asked[0]["hostname"]);
        Assert.False((bool?)asked[0]["takeover"]);
        Assert.Equal("hosts", (string?)asked[1]["op"]);
        Assert.True((bool?)asked[2]["takeover"]);
        Assert.False(asked[2].ContainsKey("hostname"));
        Assert.Equal("host_stop", (string?)asked[3]["op"]);
        Assert.Equal("gw_lan_aaaaaaaa", (string?)asked[3]["gateway_id"]);
    }

    [Fact]
    public async Task VirtualLanClient_SessionClosesWhenTheDaemonGoesAway()
    {
        var pipeName = $"gl-gone-{Guid.NewGuid():N}"[..24];
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            using var reader = new StreamReader(server, leaveOpen: true);
            _ = await reader.ReadLineAsync();
            await server.DisposeAsync();
        });

        var client = new VirtualLanClient(pipeName, connectTimeoutMs: 5000, exchangeTimeoutMs: 5000, verifyServer: _ => true);
        using var session = await client.OpenAsync(Ct);
        await Assert.ThrowsAsync<IOException>(() => session.HostsAsync(Ct));
        Assert.False(session.IsOpen);
        // Every later request fails at once: the hosts it started went with the connection.
        await Assert.ThrowsAsync<IOException>(() => session.HostStopAsync("gw_a", Ct));
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task VirtualLanClient_WatchesHostsUntilTheDaemonEndsTheStream()
    {
        var pipeName = $"gl-watch-{Guid.NewGuid():N}"[..24];
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            var reader = new StreamReader(server, leaveOpen: true);
            var writer = new StreamWriter(server, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            var request = await reader.ReadLineAsync();
            await writer.WriteLineAsync("""{"hosts":[]}""");
            await writer.WriteLineAsync("""{"hosts":[{"gateway_id":"gw_a","net":1,"state":"starting"}]}""");
            await writer.WriteLineAsync("""{"hosts":[{"gateway_id":"gw_a","net":1,"state":"running"},{"gateway_id":"gw_b","net":2,"state":"failed","code":"tun_failed"}]}""");
            // The daemon goes away.
            await server.DisposeAsync();
            return request;
        });

        var seen = new List<IReadOnlyList<LanHost>>();
        var client = new VirtualLanClient(pipeName, connectTimeoutMs: 5000, exchangeTimeoutMs: 5000, verifyServer: _ => true);
        await client.WatchHostsAsync(seen.Add, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal("hosts_subscribe", (string?)JsonNode.Parse((await serverTask)!)!["op"]);
        Assert.Equal(3, seen.Count);
        Assert.Empty(seen[0]);
        Assert.Equal(LanHost.Starting, Assert.Single(seen[1]).State);
        Assert.Equal(["running", "failed"], seen[2].Select(host => host.State));
        Assert.Equal("tun_failed", seen[2][1].Code);
    }

    sealed class StubProbe(Func<IPAddress, string?> answer) : IHandheldProbe
    {
        public Task<string?> KeyAtAsync(IPAddress address, CancellationToken cancellationToken) =>
            Task.FromResult(answer(address));
    }
}
