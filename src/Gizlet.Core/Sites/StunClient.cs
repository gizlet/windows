using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Gizlet.Core.Sites;

public sealed record StunProbeResult(IPEndPoint Endpoint, string Server);

/// <summary>
/// Lightweight RFC 5389 UDP STUN client matching gizlet/os <c>launcher/src/stun.rs</c>.
/// Races public mainland-China and global STUN servers in parallel and returns the first
/// usable public endpoint whose IP maps to a region in <see cref="RirGeoIp"/>.
/// </summary>
public static class StunClient
{
    public const string StunServersEnvVar = "GIZLET_STUN_SERVERS";

    /// <summary>Default public STUN servers raced in parallel (four mainland-China plus Cloudflare).</summary>
    public static readonly IReadOnlyList<string> DefaultServers =
    [
        "stun.miwifi.com:3478",
        "stun.chat.bilibili.com:3478",
        "stun.hitv.com:3478",
        "stun.qq.com:3478",
        "stun.cloudflare.com:3478",
    ];

    const int MaxServers = 8;
    const ushort BindingRequest = 0x0001;
    const ushort BindingSuccessResponse = 0x0101;
    const uint MagicCookie = 0x2112_A442;
    const ushort AttrMappedAddress = 0x0001;
    const ushort AttrXorMappedAddress = 0x0020;
    const byte FamilyIPv4 = 0x01;
    const byte FamilyIPv6 = 0x02;
    static readonly TimeSpan RetransmitInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>Returns the configured STUN servers (<c>GIZLET_STUN_SERVERS</c> when set, else <see cref="DefaultServers"/>).</summary>
    public static IReadOnlyList<string> ConfiguredServers(Func<string?>? readEnv = null)
    {
        var raw = readEnv is not null ? readEnv() : Environment.GetEnvironmentVariable(StunServersEnvVar);
        return raw is not null ? ParseServerList(raw) : DefaultServers;
    }

    public static IReadOnlyList<string> ParseServerList(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var result = new List<string>();
        foreach (var part in raw.Split(','))
        {
            if (result.Count >= MaxServers) break;
            var item = part.Trim();
            if (item.Length == 0) continue;
            if (TrySplitHostPort(item, out _, out _) && !result.Contains(item, StringComparer.Ordinal))
            {
                result.Add(item);
            }
        }
        return result;
    }

    /// <summary>
    /// Races configured STUN servers in parallel and returns the first response whose IP satisfies
    /// <paramref name="isPreferred"/>, or falls back to the first usable public endpoint if none satisfies it.
    /// </summary>
    public static Task<StunProbeResult?> ProbeAsync(
        TimeSpan timeout,
        Func<IPAddress, bool> isPreferred,
        IReadOnlyList<string>? servers = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isPreferred);
        return ProbeServersAsync(servers ?? ConfiguredServers(), timeout, isPreferred, cancellationToken);
    }

    public static async Task<StunProbeResult?> ProbeServersAsync(
        IReadOnlyList<string> servers,
        TimeSpan timeout,
        Func<IPAddress, bool> isPreferred,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(servers);
        ArgumentNullException.ThrowIfNull(isPreferred);
        if (servers.Count == 0 || timeout <= TimeSpan.Zero) return null;

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        raceCts.CancelAfter(timeout);
        var deadline = DateTimeOffset.UtcNow + timeout;

        var tasks = new List<Task<StunProbeResult?>>(Math.Min(servers.Count, MaxServers));
        foreach (var server in servers.Take(MaxServers))
        {
            tasks.Add(SafeProbeOneAsync(server, deadline, isPreferred, raceCts.Token));
        }

        StunProbeResult? fallback = null;
        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(finished);
            var result = await finished.ConfigureAwait(false);
            if (result is null) continue;
            if (isPreferred(result.Endpoint.Address))
            {
                await raceCts.CancelAsync().ConfigureAwait(false);
                foreach (var pending in tasks)
                {
                    _ = pending.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
                return result;
            }
            fallback ??= result;
        }

        return fallback;
    }

    static async Task<StunProbeResult?> SafeProbeOneAsync(
        string server,
        DateTimeOffset deadline,
        Func<IPAddress, bool> isPreferred,
        CancellationToken ct)
    {
        try
        {
            return await ProbeOneAsync(server, deadline, isPreferred, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    static async Task<StunProbeResult?> ProbeOneAsync(
        string server,
        DateTimeOffset deadline,
        Func<IPAddress, bool> isPreferred,
        CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow >= deadline || ct.IsCancellationRequested) return null;
        if (!TrySplitHostPort(server, out var host, out var port)) return null;

        IPAddress[] resolved;
        if (IPAddress.TryParse(host, out var literal))
        {
            resolved = [literal];
        }
        else
        {
            resolved = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }

        var targets = SelectProbeTargets(resolved.Select(ip => new IPEndPoint(ip, port)));
        if (targets.Count == 0) return null;
        return await ProbeTargetsAsync(server, targets, deadline, isPreferred, ct).ConfigureAwait(false);
    }

    internal static async Task<StunProbeResult?> ProbeTargetsAsync(
        string server,
        IReadOnlyList<IPEndPoint> targets,
        DateTimeOffset deadline,
        Func<IPAddress, bool> isPreferred,
        CancellationToken ct)
    {
        if (targets.Count == 0 || DateTimeOffset.UtcNow >= deadline || ct.IsCancellationRequested) return null;
        if (targets.Count == 1)
        {
            var single = await SafeQueryEndpointAsync(targets[0], deadline, ct).ConfigureAwait(false);
            return single is not null ? new StunProbeResult(single, server) : null;
        }

        using var targetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = targets
            .Select(target => SafeQueryEndpointAsync(target, deadline, targetCts.Token))
            .ToList();

        StunProbeResult? fallback = null;
        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
            tasks.Remove(finished);
            var endpoint = await finished.ConfigureAwait(false);
            if (endpoint is null) continue;
            var candidate = new StunProbeResult(endpoint, server);
            if (isPreferred(endpoint.Address))
            {
                await targetCts.CancelAsync().ConfigureAwait(false);
                foreach (var pending in tasks)
                {
                    _ = pending.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
                return candidate;
            }
            fallback ??= candidate;
        }
        return fallback;
    }

    static async Task<IPEndPoint?> SafeQueryEndpointAsync(IPEndPoint target, DateTimeOffset deadline, CancellationToken ct)
    {
        try
        {
            return await QueryEndpointAsync(target, deadline, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Limits resolved STUN targets to at most two addresses while preserving both IPv4 and IPv6
    /// when available (preferring IPv4 first, then IPv6).
    /// </summary>
    internal static IReadOnlyList<IPEndPoint> SelectProbeTargets(IEnumerable<IPEndPoint> endpoints)
    {
        var v4 = new List<IPEndPoint>();
        var v6 = new List<IPEndPoint>();
        foreach (var ep in endpoints)
        {
            if (ep.AddressFamily == AddressFamily.InterNetwork)
            {
                if (!v4.Contains(ep)) v4.Add(ep);
            }
            else if (ep.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (!v6.Contains(ep)) v6.Add(ep);
            }
        }
        if (v4.Count > 0 && v6.Count > 0) return [v4[0], v6[0]];
        if (v4.Count > 0) return v4.Take(2).ToList();
        if (v6.Count > 0) return v6.Take(2).ToList();
        return [];
    }

    static async Task<IPEndPoint?> QueryEndpointAsync(IPEndPoint target, DateTimeOffset deadline, CancellationToken ct)
    {
        using var udp = new UdpClient(target.AddressFamily);
        try
        {
            udp.Connect(target);
        }
        catch (SocketException)
        {
            return null;
        }

        var txid = RandomNumberGenerator.GetBytes(12);
        var request = BuildBindingRequest(txid);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= deadline || ct.IsCancellationRequested) break;
            try
            {
                await udp.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (SocketException e) when (IsHardSocketError(e.SocketErrorCode))
            {
                return null;
            }
            catch (SocketException)
            {
                continue;
            }

            var stepEnd = now + RetransmitInterval;
            if (stepEnd > deadline) stepEnd = deadline;

            while (true)
            {
                var remaining = stepEnd - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero || ct.IsCancellationRequested) break;

                using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stepCts.CancelAfter(remaining);
                try
                {
                    var packet = await udp.ReceiveAsync(stepCts.Token).ConfigureAwait(false);
                    if (ParseBindingResponse(packet.Buffer, txid) is { } mapped
                        && IsUsablePublicIp(mapped.Address)
                        && mapped.Port != 0)
                    {
                        return mapped;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    static bool IsHardSocketError(SocketError error) =>
        error is SocketError.ConnectionRefused
            or SocketError.AccessDenied
            or SocketError.AddressNotAvailable
            or SocketError.NetworkUnreachable
            or SocketError.HostUnreachable;

    internal static byte[] BuildBindingRequest(ReadOnlySpan<byte> txid)
    {
        if (txid.Length != 12) throw new ArgumentException("Transaction ID must be 12 bytes.", nameof(txid));
        var pkt = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(0, 2), BindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(pkt.AsSpan(4, 4), MagicCookie);
        txid.CopyTo(pkt.AsSpan(8, 12));
        return pkt;
    }

    internal static byte[] BuildBindingResponse(ReadOnlySpan<byte> txid, IPEndPoint mapped)
    {
        if (txid.Length != 12) throw new ArgumentException("Transaction ID must be 12 bytes.", nameof(txid));
        var ip = mapped.Address.IsIPv4MappedToIPv6 ? mapped.Address.MapToIPv4() : mapped.Address;
        var attr = ip.AddressFamily == AddressFamily.InterNetwork
            ? BuildXorIPv4Attr(ip, (ushort)mapped.Port)
            : BuildXorIPv6Attr(ip, (ushort)mapped.Port, txid);

        var pkt = new byte[20 + attr.Length];
        BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(0, 2), BindingSuccessResponse);
        BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(2, 2), (ushort)attr.Length);
        BinaryPrimitives.WriteUInt32BigEndian(pkt.AsSpan(4, 4), MagicCookie);
        txid.CopyTo(pkt.AsSpan(8, 12));
        attr.CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    static byte[] BuildXorIPv4Attr(IPAddress ip, ushort port)
    {
        var attr = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(0, 2), AttrXorMappedAddress);
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(2, 2), 8);
        attr[4] = 0;
        attr[5] = FamilyIPv4;
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(6, 2), (ushort)(port ^ (ushort)(MagicCookie >> 16)));
        Span<byte> raw = stackalloc byte[4];
        ip.TryWriteBytes(raw, out _);
        BinaryPrimitives.WriteUInt32BigEndian(attr.AsSpan(8, 4), BinaryPrimitives.ReadUInt32BigEndian(raw) ^ MagicCookie);
        return attr;
    }

    static byte[] BuildXorIPv6Attr(IPAddress ip, ushort port, ReadOnlySpan<byte> txid)
    {
        var attr = new byte[24];
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(0, 2), AttrXorMappedAddress);
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(2, 2), 20);
        attr[4] = 0;
        attr[5] = FamilyIPv6;
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(6, 2), (ushort)(port ^ (ushort)(MagicCookie >> 16)));
        Span<byte> octets = stackalloc byte[16];
        ip.TryWriteBytes(octets, out _);
        Span<byte> cookie = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(cookie, MagicCookie);
        for (var i = 0; i < 4; i++) octets[i] ^= cookie[i];
        for (var i = 0; i < 12; i++) octets[4 + i] ^= txid[i];
        octets.CopyTo(attr.AsSpan(8, 16));
        return attr;
    }

    internal static IPEndPoint? ParseBindingResponse(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> expectedTxid)
    {
        if (packet.Length < 20 || expectedTxid.Length != 12) return null;
        if (BinaryPrimitives.ReadUInt16BigEndian(packet[0..2]) != BindingSuccessResponse) return null;
        var msgLen = (int)BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        if (msgLen % 4 != 0 || 20 + msgLen > packet.Length) return null;
        if (BinaryPrimitives.ReadUInt32BigEndian(packet[4..8]) != MagicCookie) return null;
        if (!packet[8..20].SequenceEqual(expectedTxid)) return null;

        var pos = 20;
        var end = 20 + msgLen;
        IPEndPoint? fallback = null;

        while (pos + 4 <= end)
        {
            var attrType = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(pos, 2));
            var attrLen = (int)BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(pos + 2, 2));
            pos += 4;
            if (pos + attrLen > end) return null;
            var val = packet.Slice(pos, attrLen);
            if (attrType == AttrXorMappedAddress)
            {
                if (ParseAddressAttr(val, expectedTxid) is { } addr) return addr;
            }
            else if (attrType == AttrMappedAddress && fallback is null)
            {
                fallback = ParseAddressAttr(val, ReadOnlySpan<byte>.Empty);
            }
            var padded = (attrLen + 3) & ~3;
            if (pos > end - padded) return null;
            pos += padded;
        }

        return fallback;
    }

    static IPEndPoint? ParseAddressAttr(ReadOnlySpan<byte> val, ReadOnlySpan<byte> xorTxid)
    {
        if (val.Length < 4) return null;
        var family = val[1];
        var rawPort = BinaryPrimitives.ReadUInt16BigEndian(val[2..4]);
        var port = xorTxid.IsEmpty ? rawPort : (ushort)(rawPort ^ (ushort)(MagicCookie >> 16));
        if (port == 0) return null;

        if (family == FamilyIPv4)
        {
            if (val.Length != 8) return null;
            var rawIp = BinaryPrimitives.ReadUInt32BigEndian(val[4..8]);
            var hostIp = xorTxid.IsEmpty ? rawIp : rawIp ^ MagicCookie;
            Span<byte> ipBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(ipBytes, hostIp);
            return new IPEndPoint(new IPAddress(ipBytes), port);
        }

        if (family == FamilyIPv6)
        {
            if (val.Length != 20) return null;
            Span<byte> octets = stackalloc byte[16];
            val[4..20].CopyTo(octets);
            if (!xorTxid.IsEmpty)
            {
                Span<byte> cookie = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(cookie, MagicCookie);
                for (var i = 0; i < 4; i++) octets[i] ^= cookie[i];
                for (var i = 0; i < 12; i++) octets[4 + i] ^= xorTxid[i];
            }
            var v6 = new IPAddress(octets);
            return new IPEndPoint(v6.IsIPv4MappedToIPv6 ? v6.MapToIPv4() : v6, port);
        }

        return null;
    }

    internal static bool IsUsablePublicIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> o = stackalloc byte[4];
            if (!ip.TryWriteBytes(o, out var written) || written != 4) return false;
            var isUnspecified = o[0] == 0;
            var isLoopback = o[0] == 127;
            var isPrivate = o[0] == 10
                || (o[0] == 172 && o[1] is >= 16 and <= 31)
                || (o[0] == 192 && o[1] == 168);
            var isLinkLocal = o[0] == 169 && o[1] == 254;
            var isCgnat = o[0] == 100 && o[1] is >= 64 and <= 127;
            var isMulticastOrReserved = o[0] >= 224;
            return !(isUnspecified || isLoopback || isPrivate || isLinkLocal || isCgnat || isMulticastOrReserved);
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Loopback)) return false;
            Span<byte> o = stackalloc byte[16];
            if (!ip.TryWriteBytes(o, out var written) || written != 16) return false;
            if (o[0] == 0xff) return false; // multicast
            var seg0 = BinaryPrimitives.ReadUInt16BigEndian(o[..2]);
            if ((seg0 & 0xffc0) == 0xfe80) return false; // link-local fe80::/10
            if ((seg0 & 0xfe00) == 0xfc00) return false; // ULA fc00::/7
            return true;
        }

        return false;
    }

    static bool TrySplitHostPort(string input, out string host, out int port)
    {
        host = "";
        port = 0;
        if (input.Length is 0 or > 260) return false;
        foreach (var ch in input)
        {
            if (ch <= 0x20 || ch >= 0x7f) return false;
        }

        string portStr;
        if (input.StartsWith('['))
        {
            var close = input.IndexOf(']', StringComparison.Ordinal);
            if (close < 2 || close + 2 > input.Length || input[close + 1] != ':') return false;
            host = input[1..close];
            if (!IPAddress.TryParse(host, out var v6) || v6.AddressFamily != AddressFamily.InterNetworkV6) return false;
            portStr = input[(close + 2)..];
        }
        else
        {
            var colon = input.LastIndexOf(':');
            if (colon <= 0 || colon == input.Length - 1) return false;
            host = input[..colon];
            if (host.Contains(':', StringComparison.Ordinal)) return false;
            portStr = input[(colon + 1)..];
        }

        if (portStr.Length is 0 or > 5 || !portStr.All(char.IsAsciiDigit)) return false;
        if (!int.TryParse(portStr, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
        {
            return false;
        }
        return true;
    }
}
