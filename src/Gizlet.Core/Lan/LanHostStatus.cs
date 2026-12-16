using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Card;

namespace Gizlet.Core.Lan;

/// <summary>A device on a hosted LAN, as its status page lists it (this computer is not listed).</summary>
public sealed record LanStatusPeer
{
    public string? UserId { get; init; }
    public string Handle { get; init; } = "";
    public string Hostname { get; init; } = "";
    public string Ipv4 { get; init; } = "";

    /// <summary>What the device runs, such as <c>gizlet-os</c>.</summary>
    public string Client { get; init; } = "";
    public string Role { get; init; } = "";

    /// <summary>Only for the LAN owner's own handhelds: the key its connections are pinned to.</summary>
    public string? LanKey { get; init; }
    public string? Path { get; init; }
    public int? RttMs { get; init; }
    public long TxBps { get; init; }
    public long RxBps { get; init; }
}

/// <summary>
/// A hosted LAN's live state from its status page, <c>GET http://127.0.0.1:(7779 + n)/api/status</c>: the
/// devices online, and the addresses of the owner's own handhelds for the Handhelds page.
/// </summary>
public sealed record LanHostStatus
{
    public string State { get; init; } = "";
    public string GatewayId { get; init; } = "";
    public string GatewayName { get; init; } = "";
    public int Net { get; init; }
    public string Subnet { get; init; } = "";
    public string Ipv4 { get; init; } = "";
    public int MaxDevices { get; init; }
    public IReadOnlyList<LanStatusPeer> Peers { get; init; } = [];

    public static LanHostStatus Parse(JsonNode? node)
    {
        if (node is not JsonObject status) throw new IOException("the status page answered something other than a JSON object");
        var peers = new List<LanStatusPeer>();
        if (status["peers"] is JsonArray list)
        {
            foreach (var item in list)
            {
                if (item is not JsonObject peer) continue;
                peers.Add(new LanStatusPeer
                {
                    UserId = Nodes.Text(peer["user_id"]),
                    Handle = Nodes.Text(peer["handle"]) ?? "",
                    Hostname = Nodes.Text(peer["hostname"]) ?? "",
                    Ipv4 = Nodes.Text(peer["ipv4"]) ?? "",
                    Client = Nodes.Text(peer["client"]) ?? "",
                    Role = Nodes.Text(peer["role"]) ?? "",
                    LanKey = Nodes.Text(peer["lan_key"]),
                    Path = Nodes.Text(peer["path"]),
                    RttMs = Nodes.Number(peer["rtt_ms"]) is { } rtt and >= 0 and <= int.MaxValue ? (int)rtt : null,
                    TxBps = Nodes.Number(peer["tx_bps"]) ?? 0,
                    RxBps = Nodes.Number(peer["rx_bps"]) ?? 0,
                });
            }
        }
        return new LanHostStatus
        {
            State = Nodes.Text(status["state"]) ?? "",
            GatewayId = Nodes.Text(status["gateway_id"]) ?? "",
            GatewayName = Nodes.Text(status["gateway_name"]) ?? "",
            Net = Nodes.Number(status["net"]) is { } n and >= LanNets.First and <= LanNets.Last ? (int)n : 0,
            Subnet = Nodes.Text(status["subnet"]) ?? "",
            Ipv4 = Nodes.Text(status["ipv4"]) ?? "",
            MaxDevices = Nodes.Number(status["max_devices"]) is { } max and >= 0 and <= 1000 ? (int)max : 0,
            Peers = peers,
        };
    }

    /// <summary>
    /// The owner's own handhelds on this LAN, by LAN key: only a valid key at an address a device may have on
    /// this LAN's subnet (<c>10.199.n.2</c>–<c>.254</c>).
    /// </summary>
    public IReadOnlyDictionary<string, IPAddress> HandheldAddresses()
    {
        var found = new Dictionary<string, IPAddress>(StringComparer.Ordinal);
        if (!LanNets.IsValid(Net)) return found;
        foreach (var peer in Peers)
        {
            if (!LanKey.IsKey(peer.LanKey) || !IPAddress.TryParse(peer.Ipv4, out var address)) continue;
            if (address.AddressFamily != AddressFamily.InterNetwork || !LanNets.InSubnet(Net, address)) continue;
            var host = address.GetAddressBytes()[3];
            if (host is < 2 or > 254) continue;
            found[peer.LanKey!] = address;
        }
        return found;
    }

    /// <summary>The owner's handhelds on every LAN this computer hosts, by LAN key.</summary>
    public static IReadOnlyDictionary<string, IPAddress> HandheldAddresses(IEnumerable<LanHostStatus> statuses)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        var merged = new Dictionary<string, IPAddress>(StringComparer.Ordinal);
        foreach (var status in statuses.OrderBy(s => s.Net))
        {
            foreach (var (key, address) in status.HandheldAddresses()) merged.TryAdd(key, address);
        }
        return merged;
    }

    /// <summary>Reads the status page on <c>127.0.0.1:<paramref name="port"/></c>.</summary>
    public static async Task<LanHostStatus> ReadAsync(HttpClient http, int port, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        var uri = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/api/status"));
        using var response = await http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return Parse(JsonNode.Parse(text));
        }
        catch (JsonException e)
        {
            throw new IOException("the status page answered with invalid JSON", e);
        }
    }

    /// <summary>A client for the status pages: straight to <c>127.0.0.1</c>, never through a proxy, and quick to give up.</summary>
    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2) })
    {
        Timeout = TimeSpan.FromSeconds(3),
    };
}
