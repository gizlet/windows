using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Gizlet.Core.Lan;

public sealed record VirtualLanPeer
{
    public string Ip { get; init; } = "";
    public string Hostname { get; init; } = "";
    public string UserId { get; init; } = "";
    public string? LanKey { get; init; }
    public string Path { get; init; } = "";
    public int? RttMs { get; init; }
    public bool IsHost { get; init; }
}

public sealed record VirtualLanStatus
{
    public bool SignedIn { get; init; }
    public int DashboardPort { get; init; } = LanTool.DefaultDashboardPort;
    public string Mode { get; init; } = "idle";
    public string State { get; init; } = "idle";
    public string? GatewayId { get; init; }
    public string? GatewayName { get; init; }
    public string? Ipv4 { get; init; }
    public bool Shared { get; init; }
    public string? Path { get; init; }
    public int? RttMs { get; init; }
    public IReadOnlyList<VirtualLanPeer> Peers { get; init; } = [];

    public bool IsActive => Mode == "host" || (Mode == "client" && State is "connected" or "connecting" or "reconnecting");

    public IReadOnlyDictionary<string, IPAddress> PeerAddressesByLanKey()
    {
        var map = new Dictionary<string, IPAddress>(StringComparer.Ordinal);
        foreach (var peer in Peers)
        {
            if (!string.IsNullOrEmpty(peer.LanKey) && IPAddress.TryParse(peer.Ip, out var ip))
            {
                map[peer.LanKey] = ip;
            }
        }
        return map;
    }

    public static VirtualLanStatus Parse(JsonObject obj)
    {
        var peers = new List<VirtualLanPeer>();
        if (obj["peers"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject p) continue;
                peers.Add(new VirtualLanPeer
                {
                    Ip = Str(p["ip"]) ?? "",
                    Hostname = Str(p["hostname"]) ?? "",
                    UserId = Str(p["user_id"]) ?? "",
                    LanKey = Str(p["lan_key"]),
                    Path = Str(p["path"]) ?? "",
                    RttMs = Int(p["rtt_ms"]),
                    IsHost = Bool(p["is_host"]),
                });
            }
        }
        return new VirtualLanStatus
        {
            SignedIn = Bool(obj["signed_in"]),
            DashboardPort = Int(obj["dashboard_port"]) ?? LanTool.DefaultDashboardPort,
            Mode = Str(obj["mode"]) ?? "idle",
            State = Str(obj["state"]) ?? "idle",
            GatewayId = Str(obj["gateway_id"]),
            GatewayName = Str(obj["gateway_name"]),
            Ipv4 = Str(obj["ipv4"]),
            Shared = Bool(obj["shared"]),
            Path = Str(obj["path"]),
            RttMs = Int(obj["rtt_ms"]),
            Peers = peers,
        };
    }

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
    static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}

public sealed record VirtualLanLaunch(string Token, int Port, string Url);

/// <summary>
/// Line-delimited JSON Named Pipe client talking to the local <c>gizlet-lan</c> daemon on <c>\\.\pipe\gizlet-lan</c>.
/// When <paramref name="verifyServer"/> is supplied, the server process handle is authenticated
/// immediately after connecting and before any request or credential is written.
/// </summary>
public sealed class VirtualLanClient(
    string pipeName = LanTool.PipeName,
    int connectTimeoutMs = 2500,
    int exchangeTimeoutMs = 5000,
    Func<SafePipeHandle, bool>? verifyServer = null)
{
    static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    public Task<VirtualLanStatus> StatusAsync(CancellationToken ct = default) =>
        SendStatusAsync(new JsonObject { ["op"] = "status" }, ct);

    public Task<VirtualLanStatus> AuthSyncAsync(string token, string apiBase, string? userId, string? handle, CancellationToken ct = default)
    {
        var req = new JsonObject
        {
            ["op"] = "auth_sync",
            ["token"] = token,
            ["api_base"] = apiBase,
        };
        if (!string.IsNullOrEmpty(userId)) req["user_id"] = userId;
        if (!string.IsNullOrEmpty(handle)) req["handle"] = handle;
        return SendStatusAsync(req, ct);
    }

    public Task<VirtualLanStatus> AuthClearAsync(CancellationToken ct = default) =>
        SendStatusAsync(new JsonObject { ["op"] = "auth_clear" }, ct);

    public Task<VirtualLanStatus> StopAsync(CancellationToken ct = default) =>
        SendStatusAsync(new JsonObject { ["op"] = "stop" }, ct);

    public async Task<VirtualLanLaunch> DashboardTokenAsync(CancellationToken ct = default)
    {
        var obj = await ExchangeAsync(new JsonObject { ["op"] = "dashboard_token" }, ct).ConfigureAwait(false);
        var token = obj["token"]?.GetValue<string>() ?? throw new IOException("missing dashboard token");
        var port = obj["port"]?.GetValue<int>() ?? LanTool.DefaultDashboardPort;
        var url = obj["url"]?.GetValue<string>() ?? $"http://127.0.0.1:{port}/auth/launch?token={token}";
        return new VirtualLanLaunch(token, port, url);
    }

    async Task<VirtualLanStatus> SendStatusAsync(JsonObject req, CancellationToken ct)
    {
        var obj = await ExchangeAsync(req, ct).ConfigureAwait(false);
        return VirtualLanStatus.Parse(obj);
    }

    async Task<JsonObject> ExchangeAsync(JsonObject req, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(exchangeTimeoutMs);
        var token = timeoutCts.Token;

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(Math.Min(connectTimeoutMs, exchangeTimeoutMs), token).ConfigureAwait(false);
        if (verifyServer is not null && !verifyServer(pipe.SafePipeHandle))
        {
            throw new UnauthorizedAccessException("unexpected process serving gizlet-lan pipe");
        }
        using var writer = new StreamWriter(pipe, Utf8NoBom, 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        using var reader = new StreamReader(pipe, Utf8NoBom, false, 4096, leaveOpen: true);
        await writer.WriteLineAsync(req.ToJsonString().AsMemory(), token).ConfigureAwait(false);
        await writer.FlushAsync(token).ConfigureAwait(false);
        var line = await reader.ReadLineAsync(token).ConfigureAwait(false)
            ?? throw new IOException("gizlet-lan closed IPC pipe");
        var obj = JsonNode.Parse(line) as JsonObject
            ?? throw new IOException("invalid JSON response from gizlet-lan");
        if (obj["ok"] is not JsonValue okVal || !okVal.TryGetValue<bool>(out var ok) || !ok)
        {
            var err = obj["error"]?.GetValue<string>() ?? "gizlet-lan rejected request";
            throw new InvalidOperationException(err);
        }
        return obj;
    }
}
