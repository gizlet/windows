using System.IO.Pipes;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;

namespace Gizlet.Core.Tests;

public sealed class LanToolTests
{
    static readonly JsonSerializerOptions SnakeCase = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    [Fact]
    public void LanHelperRequest_RoundTripsAndRejectsBadPipeOrPort()
    {
        var req = new LanHelperRequest { Pipe = "gizlet-lan-ctl-abcdef123456", DashboardPort = 7780 };
        var decoded = LanHelperRequest.Decode(req.Encode());
        Assert.Equal(req.Pipe, decoded.Pipe);
        Assert.Equal(7780, decoded.DashboardPort);

        var badPipe = new LanHelperRequest { Pipe = "other-pipe", DashboardPort = 7780 };
        Assert.Throws<FormatException>(() => LanHelperRequest.Decode(badPipe.Encode()));

        var badPort = new LanHelperRequest { Pipe = "gizlet-lan-ctl-abcdef", DashboardPort = 80 };
        Assert.Throws<FormatException>(() => LanHelperRequest.Decode(badPort.Encode()));
    }

    [Fact]
    public void LanTool_ValidatesSidAndBuildsServeArguments()
    {
        Assert.True(LanTool.IsValidSid("S-1-5-21-1000-2000-3000-1001"));
        Assert.False(LanTool.IsValidSid("S-1-5-21; rm -rf"));
        Assert.False(LanTool.IsValidSid(""));

        var args = LanTool.ServeArguments("S-1-5-21-1000-1001", @"C:\Windows\Temp\gizlet\wintun.dll", 7780);
        Assert.Equal(["serve", "--pipe", @"\\.\pipe\gizlet-lan", "--allow-sid", "S-1-5-21-1000-1001", "--wintun-path", @"C:\Windows\Temp\gizlet\wintun.dll", "--dashboard-port", "7780"], args);
    }

    [Fact]
    public void VirtualLanStatus_ParsesPeersAndMapsLanKeyToIpv4()
    {
        var obj = (JsonObject)JsonNode.Parse("""
        {
          "ok": true,
          "signed_in": true,
          "dashboard_port": 7780,
          "mode": "host",
          "state": "running",
          "gateway_id": "gw_1",
          "gateway_name": "Weekend",
          "ipv4": "10.199.0.1",
          "shared": true,
          "peers": [
            { "ip": "10.199.0.4", "hostname": "r36s", "user_id": "u_1", "lan_key": "deadbeef", "path": "p2p", "rtt_ms": 12, "is_host": false },
            { "ip": "10.199.0.5", "hostname": "friend-pc", "user_id": "u_2", "path": "relay", "rtt_ms": 40, "is_host": false }
          ]
        }
        """)!;

        var st = VirtualLanStatus.Parse(obj);
        Assert.True(st.SignedIn);
        Assert.True(st.IsActive);
        Assert.Equal("Weekend", st.GatewayName);
        var map = st.PeerAddressesByLanKey();
        Assert.Single(map);
        Assert.Equal(IPAddress.Parse("10.199.0.4"), map["deadbeef"]);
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
        var virtualIp = IPAddress.Parse("10.199.0.4");

        // 1. Both local & virtual answer -> local wins!
        var bothProbe = new StubProbe(addr => addr.Equals(localIp) || addr.Equals(virtualIp) ? key : null);
        var finder1 = new HandheldFinder(bothProbe, null);
        var found1 = await finder1.FindAsync([device], null, null, new Dictionary<string, IReadOnlyList<IPAddress>> { ["dev-1"] = [virtualIp] });
        Assert.Equal(localIp, found1.Presence["dev-1"].Address);

        // 2. Only Virtual LAN answers -> 10.199.0.4 is found!
        var virtualOnlyProbe = new StubProbe(addr => addr.Equals(virtualIp) ? key : null);
        var finder2 = new HandheldFinder(virtualOnlyProbe, null);
        var found2 = await finder2.FindAsync([device], null, null, new Dictionary<string, IReadOnlyList<IPAddress>> { ["dev-1"] = [virtualIp] });
        Assert.Equal(PresenceKind.Found, found2.Presence["dev-1"].Kind);
        Assert.Equal(virtualIp, found2.Presence["dev-1"].Address);
    }

    [Fact]
    public async Task VirtualLanClient_RefusesUnverifiedServerBeforeWritingCredentials()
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

        var client = new VirtualLanClient(pipeName, connectTimeoutMs: 2000, exchangeTimeoutMs: 2000, verifyServer: _ => false);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            client.AuthSyncAsync("secret-bearer-token", "https://gizlet.io", "u_1", "alice"));
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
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
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.StatusAsync());
        release.Cancel();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    sealed class StubProbe(Func<IPAddress, string?> answer) : IHandheldProbe
    {
        public Task<string?> KeyAtAsync(IPAddress address, CancellationToken cancellationToken) =>
            Task.FromResult(answer(address));
    }
}
