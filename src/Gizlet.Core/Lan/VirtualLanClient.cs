using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Card;
using Microsoft.Win32.SafeHandles;

namespace Gizlet.Core.Lan;

/// <summary>One LAN the daemon hosts, as <c>host_start</c>, <c>hosts</c> and <c>hosts_subscribe</c> report it.</summary>
public sealed record LanHost
{
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Stopping = "stopping";
    public const string Failed = "failed";
    public const string Ended = "ended";

    public string GatewayId { get; init; } = "";

    /// <summary>n of its subnet <c>10.199.n.0/24</c>.</summary>
    public int Net { get; init; }
    public string Subnet { get; init; } = "";

    /// <summary>This computer's address on the LAN, <c>10.199.n.1</c>.</summary>
    public string Ipv4 { get; init; } = "";
    public int UdpPort { get; init; }

    /// <summary>The port of its status page on <c>127.0.0.1</c>.</summary>
    public int StatusPort { get; init; }

    /// <summary><see cref="Starting"/>, <see cref="Running"/>, <see cref="Stopping"/>, <see cref="Failed"/> or <see cref="Ended"/>.</summary>
    public string State { get; init; } = "";

    /// <summary>Why it failed (<c>host_conflict</c>, <c>port_in_use</c>, ...) or ended (<c>taken_over</c>, ...).</summary>
    public string? Code { get; init; }
    public string? Message { get; init; }
    public string? EndpointId { get; init; }
    public int? Pid { get; init; }

    /// <summary>Its process is there: starting, running or stopping.</summary>
    public bool IsLive => State is Starting or Running or Stopping;

    /// <summary>A host entry, or null when <paramref name="node"/> is not one.</summary>
    public static LanHost? Parse(JsonNode? node)
    {
        if (node is not JsonObject entry || Nodes.Text(entry["gateway_id"]) is not { Length: > 0 } id) return null;
        return new LanHost
        {
            GatewayId = id,
            Net = Port(entry["net"]),
            Subnet = Nodes.Text(entry["subnet"]) ?? "",
            Ipv4 = Nodes.Text(entry["ipv4"]) ?? "",
            UdpPort = Port(entry["udp_port"]),
            StatusPort = Port(entry["status_port"]),
            State = Nodes.Text(entry["state"]) ?? "",
            Code = Nodes.Text(entry["code"]),
            Message = Nodes.Text(entry["message"]),
            EndpointId = Nodes.Text(entry["endpoint_id"]),
            Pid = Nodes.Number(entry["pid"]) is { } pid and > 0 and <= int.MaxValue ? (int)pid : null,
        };
    }

    /// <summary>The host entries of a <c>hosts</c> array; anything else is skipped.</summary>
    public static IReadOnlyList<LanHost> ParseList(JsonNode? node) =>
        node is JsonArray entries ? entries.Select(Parse).OfType<LanHost>().ToList() : [];

    static int Port(JsonNode? node) => Nodes.Number(node) is { } value and >= 0 and <= 65535 ? (int)value : 0;
}

/// <summary>
/// <c>host_start</c>: host <paramref name="GatewayId"/> on <c>10.199.<paramref name="Net"/>.0/24</c>, signed in to
/// <paramref name="ApiBase"/> with <paramref name="Token"/>, which the daemon hands its host process in its
/// environment only.
/// </summary>
public sealed record LanHostStart(string GatewayId, int Net, string Token, string ApiBase, string? Hostname, bool Takeover)
{
    /// <summary>Never the token.</summary>
    public override string ToString() => $"host_start {GatewayId} on 10.199.{Net}.0/24{(Takeover ? " taking over" : "")}";

    internal JsonObject ToJson()
    {
        var request = new JsonObject
        {
            ["op"] = "host_start",
            ["gateway_id"] = GatewayId,
            ["net"] = Net,
            ["token"] = Token,
            ["api_base"] = ApiBase,
            ["takeover"] = Takeover,
        };
        if (!string.IsNullOrWhiteSpace(Hostname)) request["hostname"] = Hostname;
        return request;
    }
}

/// <summary>A refusal from the daemon (<c>{"ok":false,"error","code"}</c>), such as <see cref="NetInUse"/>.</summary>
public sealed class LanDaemonException(string code, string message) : Exception(message)
{
    public const string NetInUse = "net_in_use";
    public const string AlreadyHosting = "already_hosting";
    public const string Busy = "busy";
    public const string BadRequest = "bad_request";
    public const string SpawnFailed = "spawn_failed";

    /// <summary>The daemon's code, or <c>error</c> when it gave none.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// The gizlet-lan daemon's hosting requests. A host belongs to the session that started it and stops when
/// that session closes; the hosts are watched on a connection of their own.
/// </summary>
public interface ILanDaemon
{
    /// <summary>Opens the session that starts and stops hosts.</summary>
    Task<ILanDaemonSession> OpenAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Calls <paramref name="onHosts"/> with the hosts now, then after every change, until the daemon ends
    /// the stream (it returns) or <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    Task WatchHostsAsync(Action<IReadOnlyList<LanHost>> onHosts, CancellationToken cancellationToken = default);
}

/// <summary>A session with the daemon: the hosts started over it stop when it is disposed.</summary>
public interface ILanDaemonSession : IDisposable
{
    /// <summary>False once the daemon went away or an answer did not come: its hosts are gone.</summary>
    bool IsOpen { get; }

    Task<LanHost> HostStartAsync(LanHostStart request, CancellationToken cancellationToken = default);

    /// <summary>Whether there was such a host.</summary>
    Task<bool> HostStopAsync(string gatewayId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LanHost>> HostsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The local <c>gizlet-lan serve</c> daemon on <c>\\.\pipe\gizlet-lan</c>, one JSON request and one JSON answer
/// per line. When <paramref name="verifyServer"/> is supplied, the process serving each connection is checked
/// right after connecting, before anything (a token above all) is written to it.
/// </summary>
public sealed class VirtualLanClient(
    string pipeName = LanTool.PipeName,
    int connectTimeoutMs = 2500,
    int exchangeTimeoutMs = 20_000,
    Func<SafePipeHandle, bool>? verifyServer = null) : ILanDaemon
{
    internal static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    /// <summary>The hosts now, over a connection of its own: whether the daemon answers.</summary>
    public async Task<IReadOnlyList<LanHost>> HostsAsync(CancellationToken cancellationToken = default)
    {
        using var session = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await session.HostsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ILanDaemonSession> OpenAsync(CancellationToken cancellationToken = default) =>
        new VirtualLanSession(await ConnectAsync(cancellationToken).ConfigureAwait(false), exchangeTimeoutMs);

    public async Task WatchHostsAsync(Action<IReadOnlyList<LanHost>> onHosts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onHosts);
        using var pipe = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        // Written straight to the pipe: a writer disposed at the end would flush into the pipe the daemon has
        // closed by then, and on Windows that throws "Pipe is broken" instead of ending the watch.
        await pipe.WriteAsync(Utf8NoBom.GetBytes("{\"op\":\"hosts_subscribe\"}\n"), cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(pipe, Utf8NoBom, false, 4096, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0) continue;
            var answer = VirtualLanSession.Read(line);
            if (answer["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var accepted) && !accepted) throw VirtualLanSession.Refusal(answer);
            if (answer["hosts"] is JsonArray hosts) onHosts(LanHost.ParseList(hosts));
        }
    }

    async Task<NamedPipeClientStream> ConnectAsync(CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(connectTimeoutMs, cancellationToken).ConfigureAwait(false);
            if (verifyServer is not null && !verifyServer(pipe.SafePipeHandle))
            {
                throw new UnauthorizedAccessException("unexpected process serving gizlet-lan pipe");
            }
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>One open connection to the daemon, one request at a time, each answered in turn.</summary>
sealed class VirtualLanSession : ILanDaemonSession
{
    readonly NamedPipeClientStream pipe;
    readonly StreamReader reader;
    readonly StreamWriter writer;
    readonly SemaphoreSlim gate = new(1, 1);
    readonly int timeoutMs;
    volatile bool broken;
    volatile bool disposed;

    public VirtualLanSession(NamedPipeClientStream pipe, int timeoutMs)
    {
        this.pipe = pipe;
        this.timeoutMs = timeoutMs;
        reader = new StreamReader(pipe, VirtualLanClient.Utf8NoBom, false, 4096, leaveOpen: true);
        writer = new StreamWriter(pipe, VirtualLanClient.Utf8NoBom, 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
    }

    public bool IsOpen => !broken && !disposed && pipe.IsConnected;

    public async Task<LanHost> HostStartAsync(LanHostStart request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!LanNets.IsGatewayId(request.GatewayId) || !LanNets.IsValid(request.Net) || string.IsNullOrEmpty(request.Token) || string.IsNullOrEmpty(request.ApiBase))
        {
            throw new ArgumentException($"not a host_start for gizlet-lan: {request}", nameof(request));
        }
        var answer = await ExchangeAsync(request.ToJson(), cancellationToken).ConfigureAwait(false);
        return LanHost.Parse(answer["host"]) ?? throw new IOException("gizlet-lan answered host_start without a host");
    }

    public async Task<bool> HostStopAsync(string gatewayId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(gatewayId);
        var answer = await ExchangeAsync(new JsonObject { ["op"] = "host_stop", ["gateway_id"] = gatewayId }, cancellationToken).ConfigureAwait(false);
        return Nodes.Bool(answer["stopped"]);
    }

    public async Task<IReadOnlyList<LanHost>> HostsAsync(CancellationToken cancellationToken = default) =>
        LanHost.ParseList((await ExchangeAsync(new JsonObject { ["op"] = "hosts" }, cancellationToken).ConfigureAwait(false))["hosts"]);

    async Task<JsonObject> ExchangeAsync(JsonObject request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (broken || disposed) throw new IOException("the connection to gizlet-lan is closed");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(timeoutMs);
            string? line;
            try
            {
                await writer.WriteLineAsync(request.ToJsonString().AsMemory(), timeout.Token).ConfigureAwait(false);
                line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Half a request sent, or an answer still to come: answers can no longer be told apart.
                broken = true;
                if (e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("gizlet-lan did not answer", e);
                }
                throw;
            }
            if (line is null)
            {
                broken = true;
                throw new IOException("gizlet-lan closed the connection");
            }
            JsonObject answer;
            try
            {
                answer = Read(line);
            }
            catch (IOException)
            {
                broken = true;
                throw;
            }
            if (!Nodes.Bool(answer["ok"])) throw Refusal(answer);
            return answer;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>One line from the daemon as a JSON object.</summary>
    internal static JsonObject Read(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject ?? throw new IOException("gizlet-lan answered something other than a JSON object");
        }
        catch (JsonException e)
        {
            throw new IOException("gizlet-lan answered with invalid JSON", e);
        }
    }

    internal static LanDaemonException Refusal(JsonObject answer) =>
        new(Nodes.Text(answer["code"]) ?? "error", Nodes.Text(answer["error"]) ?? "gizlet-lan refused the request");

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        broken = true;
        try
        {
            writer.Dispose();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
        reader.Dispose();
        pipe.Dispose();
    }
}
