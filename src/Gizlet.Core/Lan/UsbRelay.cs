using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Gizlet.Core.Lan;

/// <summary>
/// Wire constants and helpers for Gizlet OS zero-config USB reverse network sharing
/// (<c>gizlet usb-relay serve</c> on handheld <c>usb0:4438</c>).
/// </summary>
public static class UsbRelayProto
{
    public const int Port = 4438;
    public const string Service = "_gizlet-usb._tcp.local";
    public const byte ProtocolVersion = 1;
    public const int HeaderLength = 8;
    public const int MaxPayload = 65_535;
    public const int MaxChunk = 16_384;
    public const uint InitialWindow = 262_144;
    public const uint WindowUpdateThreshold = 65_536;
    public const string DefaultIPv6LL = "fe80::2";

    public const byte TypeHello = 0x00;
    public const byte TypeTcpOpen = 0x01;
    public const byte TypeTcpOpenAck = 0x02;
    public const byte TypeTcpData = 0x03;
    public const byte TypeTcpWindow = 0x04;
    public const byte TypeTcpClose = 0x05;
    public const byte TypeHelloAck = 0x0F;
    public const byte TypeUdpDgram = 0x10;
    public const byte TypeDnsQuery = 0x11;
    public const byte TypeDnsReply = 0x12;
    public const byte TypePing = 0x20;
    public const byte TypePong = 0x21;
    public const byte TypePolicyUpdate = 0x22;

    public const byte FlagFin = 0x01;
    public const byte FlagRst = 0x02;

    public const byte AckOk = 0;
    public const byte AckErr = 1;
    public const byte AckBlocked = 2;

    public const byte AtypeV4 = 1;
    public const byte AtypeV6 = 4;

    static readonly byte[] GadgetMacPrefix = [0x02, 0x67, 0x7A];

    /// <summary>Whether a 6-byte hardware MAC belongs to Gizlet's CDC-NCM gadget (<c>02:67:7a</c>).</summary>
    public static bool IsGizletMac(ReadOnlySpan<byte> mac) =>
        mac.Length == 6
        && mac[0] == GadgetMacPrefix[0]
        && mac[1] == GadgetMacPrefix[1]
        && mac[2] == GadgetMacPrefix[2];

    /// <summary>
    /// Blocks loopback, unspecified, link-local, and any address assigned to a local interface on this PC
    /// (including IPv4-mapped IPv6 equivalents) so the handheld cannot reach host-local services.
    /// </summary>
    public static bool IsBlockedAddress(IPAddress address, IReadOnlySet<IPAddress>? localAddresses = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (!address.TryWriteBytes(bytes, out _)) return true;
            if (IsBlockedV4(bytes[0], bytes[1])) return true;
            return localAddresses is not null && localAddresses.Contains(address);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any))
            {
                return true;
            }
            if (address.IsIPv4MappedToIPv6)
            {
                return IsBlockedAddress(address.MapToIPv4(), localAddresses);
            }
            Span<byte> bytes = stackalloc byte[16];
            if (!address.TryWriteBytes(bytes, out _)) return true;
            // fe80::/10 link-local check independent of ScopeId.
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return true;
            if (localAddresses is not null)
            {
                var normalized = address.ScopeId == 0 ? address : new IPAddress(bytes);
                if (localAddresses.Contains(normalized)) return true;
            }
            return false;
        }
        return true;
    }

    static bool IsBlockedV4(byte a, byte b) => a is 0 or 127 || (a == 169 && b == 254);

    /// <summary>Encodes an IPv4 or IPv6 destination address and port into the relay wire layout.</summary>
    public static byte[] EncodeTarget(IPAddress address, ushort port)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var buf = new byte[7];
            buf[0] = AtypeV4;
            address.TryWriteBytes(buf.AsSpan(1, 4), out _);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(5, 2), port);
            return buf;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var buf = new byte[19];
            buf[0] = AtypeV6;
            address.TryWriteBytes(buf.AsSpan(1, 16), out _);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(17, 2), port);
            return buf;
        }
        throw new ArgumentException("Only IPv4 and IPv6 addresses are supported.", nameof(address));
    }

    /// <summary>Decodes an IPv4 or IPv6 destination address, port, and byte offset of any trailing payload.</summary>
    public static bool TryDecodeTarget(ReadOnlySpan<byte> data, out IPEndPoint? endpoint, out int consumed)
    {
        endpoint = null;
        consumed = 0;
        if (data.Length == 0) return false;
        switch (data[0])
        {
            case AtypeV4 when data.Length >= 7:
                endpoint = new IPEndPoint(new IPAddress(data.Slice(1, 4)), BinaryPrimitives.ReadUInt16BigEndian(data.Slice(5, 2)));
                consumed = 7;
                return true;
            case AtypeV6 when data.Length >= 19:
                endpoint = new IPEndPoint(new IPAddress(data.Slice(1, 16)), BinaryPrimitives.ReadUInt16BigEndian(data.Slice(17, 2)));
                consumed = 19;
                return true;
            default:
                return false;
        }
    }
}

/// <summary>One multiplexed frame on the USB relay TCP stream.</summary>
public sealed record UsbRelayFrame(byte Type, byte Flags, uint StreamId, ReadOnlyMemory<byte> Payload)
{
    public byte[] Encode()
    {
        if (Payload.Length > UsbRelayProto.MaxPayload)
        {
            throw new InvalidOperationException("USB relay frame payload exceeds 65535 bytes.");
        }
        var buf = new byte[UsbRelayProto.HeaderLength + Payload.Length];
        buf[0] = Type;
        buf[1] = Flags;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(2, 4), StreamId);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), (ushort)Payload.Length);
        Payload.Span.CopyTo(buf.AsSpan(UsbRelayProto.HeaderLength));
        return buf;
    }

    public async Task WriteAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var encoded = Encode();
        await stream.WriteAsync(encoded, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<UsbRelayFrame?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new byte[UsbRelayProto.HeaderLength];
        var read = 0;
        while (read < header.Length)
        {
            var n = await stream.ReadAsync(header.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (n == 0) return read == 0 ? null : throw new EndOfStreamException("Truncated USB relay frame header.");
            read += n;
        }
        var type = header[0];
        var flags = header[1];
        var streamId = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(2, 4));
        var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6, 2));
        var payload = length == 0 ? Array.Empty<byte>() : new byte[length];
        if (length > 0)
        {
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        return new UsbRelayFrame(type, flags, streamId, payload);
    }

    public static UsbRelayFrame Hello(UsbHello message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new UsbRelayFrame(UsbRelayProto.TypeHello, 0, 0, JsonSerializer.SerializeToUtf8Bytes(message));
    }

    public static UsbRelayFrame HelloAck(UsbHelloAck message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new UsbRelayFrame(UsbRelayProto.TypeHelloAck, 0, 0, JsonSerializer.SerializeToUtf8Bytes(message));
    }

    public static UsbRelayFrame PolicyUpdate(bool shareInternet, bool? gamepadMode = null) =>
        new(UsbRelayProto.TypePolicyUpdate, 0, 0, JsonSerializer.SerializeToUtf8Bytes(new UsbPolicyUpdate(shareInternet, gamepadMode)));

    public static UsbRelayFrame TcpOpenAck(uint streamId, byte status) =>
        new(UsbRelayProto.TypeTcpOpenAck, 0, streamId, new byte[] { status });

    public static UsbRelayFrame TcpData(uint streamId, ReadOnlyMemory<byte> data, bool fin = false) =>
        new(UsbRelayProto.TypeTcpData, fin ? UsbRelayProto.FlagFin : (byte)0, streamId, data);

    public static UsbRelayFrame TcpWindow(uint streamId, uint credit)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, credit);
        return new UsbRelayFrame(UsbRelayProto.TypeTcpWindow, 0, streamId, payload);
    }

    public static UsbRelayFrame TcpClose(uint streamId, bool rst = false) =>
        new(UsbRelayProto.TypeTcpClose, rst ? UsbRelayProto.FlagRst : UsbRelayProto.FlagFin, streamId, ReadOnlyMemory<byte>.Empty);

    public static UsbRelayFrame UdpDgram(uint streamId, IPEndPoint remote, ReadOnlySpan<byte> data)
    {
        ArgumentNullException.ThrowIfNull(remote);
        var prefix = UsbRelayProto.EncodeTarget(remote.Address, (ushort)remote.Port);
        var payload = new byte[prefix.Length + data.Length];
        prefix.CopyTo(payload, 0);
        data.CopyTo(payload.AsSpan(prefix.Length));
        return new UsbRelayFrame(UsbRelayProto.TypeUdpDgram, 0, streamId, payload);
    }

    public static UsbRelayFrame DnsReply(uint streamId, ReadOnlyMemory<byte> rawPacket) =>
        new(UsbRelayProto.TypeDnsReply, 0, streamId, rawPacket);

    public static UsbRelayFrame Ping(uint seq) =>
        new(UsbRelayProto.TypePing, 0, seq, ReadOnlyMemory<byte>.Empty);

    public static UsbRelayFrame Pong(uint seq) =>
        new(UsbRelayProto.TypePong, 0, seq, ReadOnlyMemory<byte>.Empty);
}

public sealed record UsbHello(
    [property: JsonPropertyName("v")] byte Version,
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("os")] string Os,
    [property: JsonPropertyName("share_internet")] bool ShareInternet);

public sealed record UsbHelloAck(
    [property: JsonPropertyName("v")] byte Version,
    [property: JsonPropertyName("hostname")] string Hostname,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("signed_in")] bool SignedIn,
    [property: JsonPropertyName("key_prefix")] string KeyPrefix,
    [property: JsonPropertyName("ipv4")] string? Ipv4,
    [property: JsonPropertyName("ipv6_ll")] string? Ipv6LL,
    [property: JsonPropertyName("gamepad_available")] bool GamepadAvailable = false,
    [property: JsonPropertyName("gamepad_active")] bool GamepadActive = false);

public sealed record UsbPolicyUpdate(
    [property: JsonPropertyName("share_internet")] bool ShareInternet,
    [property: JsonPropertyName("gamepad_mode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? GamepadMode = null);

/// <summary>Parsed first question of an RFC 1035 DNS query.</summary>
public sealed record UsbDnsQuestion(ushort Id, ushort Flags, string Name, ushort QType, ushort QClass, ReadOnlyMemory<byte> QuestionBytes);

/// <summary>
/// Resolves handheld DNS queries: A/AAAA via the Windows resolver (preserving VPN and split DNS),
/// and all other record types (such as TXT for <c>sites.gizlet.io</c>) via upstream UDP DNS.
/// </summary>
public static class UsbRelayDns
{
    static readonly IPAddress[] FallbackDns = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("8.8.8.8")];

    public static bool TryParseQuestion(ReadOnlySpan<byte> packet, out UsbDnsQuestion? question)
    {
        question = null;
        if (packet.Length < 12) return false;
        var id = BinaryPrimitives.ReadUInt16BigEndian(packet[..2]);
        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
        var qdcount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(4, 2));
        if (qdcount < 1) return false;

        var offset = 12;
        var labels = new List<string>();
        while (offset < packet.Length)
        {
            var len = packet[offset];
            if (len == 0)
            {
                offset++;
                break;
            }
            if ((len & 0xC0) != 0 || offset + 1 + len > packet.Length) return false;
            labels.Add(Encoding.UTF8.GetString(packet.Slice(offset + 1, len)));
            offset += 1 + len;
        }
        if (offset + 4 > packet.Length) return false;
        var qtype = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
        var qclass = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2));
        var questionBytes = packet[12..(offset + 4)].ToArray();
        question = new UsbDnsQuestion(id, flags, string.Join('.', labels), qtype, qclass, questionBytes);
        return true;
    }

    public static byte[] ErrorReply(ReadOnlySpan<byte> query, byte rcode)
    {
        if (TryParseQuestion(query, out var question) && question is not null)
        {
            return BuildReply(question, rcode, []);
        }
        if (query.Length < 2) return [];
        var buf = new byte[12];
        buf[0] = query[0];
        buf[1] = query[1];
        buf[2] = 0x81;
        buf[3] = (byte)(0x80 | (rcode & 0x0F));
        return buf;
    }

    public static byte[] BuildReply(UsbDnsQuestion question, byte rcode, IReadOnlyList<(ushort Type, uint Ttl, ReadOnlyMemory<byte> RData)> records)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(records);
        var capacity = 12 + question.QuestionBytes.Length + records.Count * 28;
        var outBytes = new List<byte>(capacity);
        void U16(ushort v)
        {
            outBytes.Add((byte)(v >> 8));
            outBytes.Add((byte)(v & 0xFF));
        }
        void U32(uint v)
        {
            outBytes.Add((byte)((v >> 24) & 0xFF));
            outBytes.Add((byte)((v >> 16) & 0xFF));
            outBytes.Add((byte)((v >> 8) & 0xFF));
            outBytes.Add((byte)(v & 0xFF));
        }

        var rd = (ushort)(question.Flags & 0x0100);
        var respFlags = (ushort)(0x8000 | rd | 0x0080 | (rcode & 0x0F));
        U16(question.Id);
        U16(respFlags);
        U16(1);
        U16((ushort)records.Count);
        U16(0);
        U16(0);
        outBytes.AddRange(question.QuestionBytes.ToArray());
        foreach (var (type, ttl, rdata) in records)
        {
            U16(0xC00C);
            U16(type);
            U16(1);
            U32(ttl);
            U16((ushort)rdata.Length);
            outBytes.AddRange(rdata.ToArray());
        }
        return [.. outBytes];
    }

    public static async Task<byte[]> ResolveAsync(ReadOnlyMemory<byte> query, CancellationToken cancellationToken)
    {
        if (!TryParseQuestion(query.Span, out var question) || question is null)
        {
            return ErrorReply(query.Span, 1);
        }
        if (question.QClass == 1 && question.QType is 1 or 28 && question.Name.Length > 0)
        {
            return await ResolveHostAsync(question, cancellationToken).ConfigureAwait(false);
        }
        var forwarded = await ForwardUdpAsync(query, cancellationToken).ConfigureAwait(false);
        return forwarded ?? BuildReply(question, 2, []);
    }

    static async Task<byte[]> ResolveHostAsync(UsbDnsQuestion question, CancellationToken cancellationToken)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(question.Name, cancellationToken).ConfigureAwait(false);
            var family = question.QType == 1 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
            var records = new List<(ushort, uint, ReadOnlyMemory<byte>)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var addr in addresses)
            {
                if (addr.AddressFamily != family) continue;
                var key = addr.ToString();
                if (!seen.Add(key)) continue;
                records.Add((question.QType, 60u, addr.GetAddressBytes()));
                if (records.Count >= 16) break;
            }
            return BuildReply(question, 0, records);
        }
        catch (SocketException e)
        {
            byte rcode = e.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData ? (byte)3 : (byte)2;
            return BuildReply(question, rcode, []);
        }
    }

    static List<IPAddress> UpstreamServers()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (UsbRelayProto.IsGizletMac(nic.GetPhysicalAddress().GetAddressBytes())) continue;
                foreach (var dns in nic.GetIPProperties().DnsAddresses)
                {
                    if (IPAddress.IsLoopback(dns) || dns.IsIPv6SiteLocal) continue;
                    if (!list.Contains(dns)) list.Add(dns);
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        foreach (var fallback in FallbackDns)
        {
            if (!list.Contains(fallback)) list.Add(fallback);
        }
        return list;
    }

    static async Task<byte[]?> ForwardUdpAsync(ReadOnlyMemory<byte> query, CancellationToken cancellationToken)
    {
        foreach (var server in UpstreamServers().Take(3))
        {
            using var udp = new UdpClient(server.AddressFamily);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(2500));
            try
            {
                await udp.SendAsync(query, new IPEndPoint(server, 53), timeout.Token).ConfigureAwait(false);
                var result = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                if (result.Buffer.Length >= 12) return result.Buffer;
            }
            catch (SocketException)
            {
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }
        return null;
    }
}

/// <summary>An active local network interface carrying Gizlet's CDC-NCM gadget MAC prefix (<c>02:67:7a</c>).</summary>
public sealed record UsbGadgetInterface(string Id, string Name, string Mac, long IPv6ScopeId, IPAddress? IPv4);

public static class UsbInterfaceScanner
{
    public static IReadOnlyList<UsbGadgetInterface> Scan()
    {
        var found = new List<UsbGadgetInterface>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var macBytes = nic.GetPhysicalAddress().GetAddressBytes();
                if (!UsbRelayProto.IsGizletMac(macBytes)) continue;

                long scopeId = 0;
                IPAddress? ipv4 = null;
                var props = nic.GetIPProperties();
                try
                {
                    scopeId = props.GetIPv6Properties()?.Index ?? 0;
                }
                catch (NetworkInformationException)
                {
                }
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(uni.Address))
                    {
                        ipv4 = uni.Address;
                        break;
                    }
                }
                var mac = string.Join(':', macBytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
                found.Add(new UsbGadgetInterface(nic.Id, nic.Name, mac, scopeId, ipv4));
            }
        }
        catch (NetworkInformationException)
        {
        }
        return found.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Returns all IPv4 and IPv6 unicast addresses currently assigned to this PC's network interfaces.</summary>
    public static IReadOnlySet<IPAddress> LocalAddresses()
    {
        var set = new HashSet<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                {
                    var addr = uni.Address;
                    if (addr.AddressFamily == AddressFamily.InterNetwork)
                    {
                        set.Add(addr);
                    }
                    else if (addr.AddressFamily == AddressFamily.InterNetworkV6)
                    {
                        set.Add(addr.ScopeId == 0 ? addr : new IPAddress(addr.GetAddressBytes()));
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        return set;
    }
}

/// <summary>Identification and SDL 2/3 controller mapping for Gizlet OS's composite USB HID Gamepad.</summary>
public static class GizletUsbGamepad
{
    public const ushort VendorId = 0x1D6B;
    public const ushort ProductId = 0x0104;
    public const ushort BcdDevice = 0x0200;

    /// <summary>Whether the USB HID joystick matches Gizlet OS's composite CDC-NCM + Gamepad gadget.</summary>
    public static bool IsMatch(ushort vendor, ushort product, ushort version, string? name) =>
        vendor == VendorId
        && product == ProductId
        && (version == BcdDevice || (name is not null && name.StartsWith("Gizlet", StringComparison.OrdinalIgnoreCase)));

    /// <summary>SDL controller mapping line matching Gizlet OS's 13-byte HID Gamepad report descriptor.</summary>
    public static string SdlMappingLine(string sdlId, string? name, string platform = "Windows")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sdlId);
        var cleanName = (name ?? string.Empty)
            .Replace(',', ' ')
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        var label = cleanName.Length > 0 ? cleanName : "Gizlet Handheld";
        return $"{sdlId},{label},a:b0,b:b1,y:b2,x:b3,leftshoulder:b4,rightshoulder:b5,back:b8,start:b9,guide:b10,leftstick:b11,rightstick:b12,dpup:h0.1,dpright:h0.2,dpdown:h0.4,dpleft:h0.8,leftx:a0,lefty:a1,lefttrigger:a2,rightx:a3,righty:a4,righttrigger:a5,platform:{platform},";
    }
}

/// <summary>Snapshot of one handheld currently connected over USB Device mode.</summary>
public sealed record UsbHandheld(
    string Id,
    string Hostname,
    string Model,
    bool SignedIn,
    string? KeyPrefix,
    IPAddress? Ipv4,
    string? Ipv6LL,
    string? InterfaceName,
    bool SharingInternet,
    bool Connected,
    bool GamepadAvailable = false,
    bool GamepadActive = false)
{
    public string DisplayName => Hostname.Length > 0 ? Hostname : Model.Length > 0 ? Model : "Gizlet USB";
}

/// <summary>
/// Outbound TCP relay session to one handheld's <c>usb0:4438</c> daemon.
/// Uses standard user-space sockets only (no elevation, no OS ICS/NAT changes).
/// </summary>
public sealed class UsbRelaySession : IAsyncDisposable
{
    sealed class TcpForwardState : IDisposable
    {
        public TcpForwardState(TcpClient client, CancellationTokenSource cts)
        {
            Client = client;
            Stream = client.GetStream();
            Cts = cts;
            WriteQueue = Channel.CreateUnbounded<(ReadOnlyMemory<byte> Data, bool Fin)>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });
        }

        public TcpClient Client { get; }
        public NetworkStream Stream { get; }
        public CancellationTokenSource Cts { get; }
        public Channel<(ReadOnlyMemory<byte> Data, bool Fin)> WriteQueue { get; }
        public SemaphoreSlim CreditSignal { get; } = new(0);
        public long SendCredit = UsbRelayProto.InitialWindow;
        public long QueuedBytes;
        public long ConsumedSinceCredit;
        public int UpstreamEof;
        public int DownstreamEof;

        public void Dispose()
        {
            WriteQueue.Writer.TryComplete();
            Cts.Cancel();
            Cts.Dispose();
            Client.Dispose();
            CreditSignal.Dispose();
        }
    }

    sealed class UdpForwardState : IDisposable
    {
        public UdpForwardState(UdpClient client, AddressFamily family, CancellationTokenSource cts)
        {
            Client = client;
            Family = family;
            Cts = cts;
            LastActivityUtc = DateTimeOffset.UtcNow;
        }

        public UdpClient Client { get; }
        public AddressFamily Family { get; }
        public CancellationTokenSource Cts { get; }
        public DateTimeOffset LastActivityUtc { get; set; }

        public void Dispose()
        {
            Cts.Cancel();
            Cts.Dispose();
            Client.Dispose();
        }
    }

    readonly IPEndPoint endpoint;
    readonly string hostName;
    readonly Action<UsbHelloAck> onHandshake;
    readonly Action<string?> onClosed;
    readonly SemaphoreSlim writeLock = new(1, 1);
    readonly object policyGate = new();
    readonly ConcurrentDictionary<uint, TcpForwardState> tcpStreams = new();
    readonly ConcurrentDictionary<uint, UdpForwardState> udpStreams = new();
    readonly CancellationTokenSource lifetime = new();
    CancellationTokenSource sharingCts = new();
    bool sessionClosed;
    TcpClient? relayClient;
    NetworkStream? relayStream;
    Task? runTask;
    volatile bool shareInternet;
    volatile bool handshakeDone;
    long lastSeenTicks = DateTimeOffset.UtcNow.UtcTicks;

    /// <summary>Internal test hook only: permits loopback forwarding in unit tests while keeping production strictly blocked.</summary>
    internal bool AllowLoopbackForTests { get; set; }

    public UsbRelaySession(IPEndPoint endpoint, string hostName, bool shareInternet,
        Action<UsbHelloAck> onHandshake, Action<string?> onClosed)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(hostName);
        ArgumentNullException.ThrowIfNull(onHandshake);
        ArgumentNullException.ThrowIfNull(onClosed);
        this.endpoint = endpoint;
        this.hostName = hostName;
        this.shareInternet = shareInternet;
        this.onHandshake = onHandshake;
        this.onClosed = onClosed;
    }

    public void Start()
    {
        if (runTask is not null) return;
        runTask = Task.Run(() => RunAsync(lifetime.Token));
    }

    public async Task SetShareInternetAsync(bool enabled)
    {
        CancellationTokenSource? toCancel = null;
        lock (policyGate)
        {
            if (shareInternet == enabled) return;
            shareInternet = enabled;
            if (!enabled)
            {
                toCancel = sharingCts;
                sharingCts = new CancellationTokenSource();
            }
        }
        if (toCancel is not null)
        {
            await toCancel.CancelAsync().ConfigureAwait(false);
            toCancel.Dispose();
            CloseAllForwarded();
        }
        if (handshakeDone)
        {
            try
            {
                await SendFrameAsync(UsbRelayFrame.PolicyUpdate(enabled), lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    public async Task SetGamepadModeAsync(bool enabled)
    {
        bool currentShare;
        lock (policyGate)
        {
            currentShare = shareInternet;
        }
        if (!handshakeDone) return;
        try
        {
            await SendFrameAsync(UsbRelayFrame.PolicyUpdate(currentShare, enabled), lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    async Task RunAsync(CancellationToken ct)
    {
        string? reason = null;
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(6));
            using var client = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
            relayClient = client;
            await client.ConnectAsync(endpoint.Address, endpoint.Port, connectCts.Token).ConfigureAwait(false);
            var stream = client.GetStream();
            relayStream = stream;

            var hello = new UsbHello(UsbRelayProto.ProtocolVersion, hostName, "windows", shareInternet);
            await SendFrameAsync(UsbRelayFrame.Hello(hello), connectCts.Token).ConfigureAwait(false);

            var first = await UsbRelayFrame.ReadAsync(stream, connectCts.Token).ConfigureAwait(false);
            if (first is null || first.Type != UsbRelayProto.TypeHelloAck)
            {
                throw new IOException("Expected HELLO_ACK from handheld USB relay.");
            }
            var ack = JsonSerializer.Deserialize<UsbHelloAck>(first.Payload.Span);
            if (ack is null || ack.Version != UsbRelayProto.ProtocolVersion)
            {
                throw new IOException("Unsupported USB relay protocol version.");
            }
            Interlocked.Exchange(ref lastSeenTicks, DateTimeOffset.UtcNow.UtcTicks);
            handshakeDone = true;
            onHandshake(ack);

            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heartbeat = HeartbeatLoopAsync(heartbeatCts.Token);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var frame = await UsbRelayFrame.ReadAsync(stream, ct).ConfigureAwait(false);
                    if (frame is null) break;
                    Interlocked.Exchange(ref lastSeenTicks, DateTimeOffset.UtcNow.UtcTicks);
                    await HandleFrameAsync(frame, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                await heartbeatCts.CancelAsync().ConfigureAwait(false);
                try { await heartbeat.ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e) when (e is IOException or SocketException or JsonException or ObjectDisposedException or OperationCanceledException)
        {
            reason = e.Message;
        }
        finally
        {
            CancellationTokenSource toCancel;
            lock (policyGate)
            {
                sessionClosed = true;
                toCancel = sharingCts;
            }
            try { await toCancel.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
            try { await lifetime.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
            CloseAllForwarded();
            relayClient = null;
            relayStream = null;
            onClosed(reason);
        }
    }

    async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        uint seq = 1;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            var last = new DateTimeOffset(Interlocked.Read(ref lastSeenTicks), TimeSpan.Zero);
            if (DateTimeOffset.UtcNow - last > TimeSpan.FromSeconds(20))
            {
                relayClient?.Dispose();
                return;
            }
            CleanupIdleUdp();
            try
            {
                await SendFrameAsync(UsbRelayFrame.Ping(seq++), ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    async Task SendFrameAsync(UsbRelayFrame frame, CancellationToken ct)
    {
        var stream = relayStream;
        if (stream is null) return;
        await writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await frame.WriteAsync(stream, ct).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    async Task HandleFrameAsync(UsbRelayFrame frame, CancellationToken ct)
    {
        switch (frame.Type)
        {
            case UsbRelayProto.TypeHelloAck:
                try
                {
                    var updated = JsonSerializer.Deserialize<UsbHelloAck>(frame.Payload.Span);
                    if (updated is not null && updated.Version == UsbRelayProto.ProtocolVersion)
                    {
                        onHandshake(updated);
                    }
                }
                catch (JsonException)
                {
                }
                break;
            case UsbRelayProto.TypePing:
                await SendFrameAsync(UsbRelayFrame.Pong(frame.StreamId), ct).ConfigureAwait(false);
                break;
            case UsbRelayProto.TypePong:
                break;
            case UsbRelayProto.TypeTcpOpen:
                _ = Task.Run(() => HandleTcpOpenAsync(frame.StreamId, frame.Payload, ct), ct);
                break;
            case UsbRelayProto.TypeTcpData:
                HandleTcpData(frame.StreamId, frame.Flags, frame.Payload, ct);
                break;
            case UsbRelayProto.TypeTcpWindow:
                HandleTcpWindow(frame.StreamId, frame.Payload.Span);
                break;
            case UsbRelayProto.TypeTcpClose:
                HandleTcpClose(frame.StreamId, frame.Flags);
                break;
            case UsbRelayProto.TypeUdpDgram:
                _ = Task.Run(() => HandleUdpDgramAsync(frame.StreamId, frame.Payload, ct), ct);
                break;
            case UsbRelayProto.TypeDnsQuery:
                _ = Task.Run(() => HandleDnsQueryAsync(frame.StreamId, frame.Payload, ct), ct);
                break;
        }
    }

    bool TryGetSharingToken(out CancellationToken sharingToken)
    {
        lock (policyGate)
        {
            if (sessionClosed || !shareInternet || lifetime.IsCancellationRequested)
            {
                sharingToken = default;
                return false;
            }
            sharingToken = sharingCts.Token;
            return true;
        }
    }

    async Task HandleTcpOpenAsync(uint streamId, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (!TryGetSharingToken(out var sharingToken))
        {
            await SafeSendAsync(UsbRelayFrame.TcpOpenAck(streamId, UsbRelayProto.AckBlocked), ct).ConfigureAwait(false);
            return;
        }
        if (!UsbRelayProto.TryDecodeTarget(payload.Span, out var target, out _) || target is null)
        {
            await SafeSendAsync(UsbRelayFrame.TcpOpenAck(streamId, UsbRelayProto.AckErr), ct).ConfigureAwait(false);
            return;
        }
        if (!AllowLoopbackForTests && UsbRelayProto.IsBlockedAddress(target.Address, UsbInterfaceScanner.LocalAddresses()))
        {
            await SafeSendAsync(UsbRelayFrame.TcpOpenAck(streamId, UsbRelayProto.AckBlocked), ct).ConfigureAwait(false);
            return;
        }

        CloseTcpStream(streamId);
        var upstream = new TcpClient(target.AddressFamily) { NoDelay = true };
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sharingToken);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            await upstream.ConnectAsync(target.Address, target.Port, connectCts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            upstream.Dispose();
            if (!ct.IsCancellationRequested)
            {
                var status = sharingToken.IsCancellationRequested ? UsbRelayProto.AckBlocked : UsbRelayProto.AckErr;
                await SafeSendAsync(UsbRelayFrame.TcpOpenAck(streamId, status), ct).ConfigureAwait(false);
            }
            return;
        }

        TcpForwardState? state = null;
        lock (policyGate)
        {
            if (sessionClosed || !shareInternet || sharingToken.IsCancellationRequested || lifetime.IsCancellationRequested)
            {
                upstream.Dispose();
            }
            else
            {
                var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sharingToken);
                state = new TcpForwardState(upstream, streamCts);
                if (!tcpStreams.TryAdd(streamId, state))
                {
                    state.Dispose();
                    state = null;
                }
            }
        }
        if (state is null)
        {
            if (!ct.IsCancellationRequested)
            {
                await SafeSendAsync(UsbRelayFrame.TcpOpenAck(streamId, UsbRelayProto.AckBlocked), ct).ConfigureAwait(false);
            }
            return;
        }

        await SafeSendAsync(UsbRelayFrame.TcpOpenAck(streamId, UsbRelayProto.AckOk), ct).ConfigureAwait(false);
        _ = Task.Run(() => PumpTcpUpstreamWriteAsync(streamId, state), state.Cts.Token);
        _ = Task.Run(() => PumpTcpUpstreamReadAsync(streamId, state), state.Cts.Token);
    }

    async Task PumpTcpUpstreamWriteAsync(uint streamId, TcpForwardState state)
    {
        var token = state.Cts.Token;
        try
        {
            var net = state.Stream;
            await foreach (var (data, fin) in state.WriteQueue.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                if (data.Length > 0)
                {
                    await net.WriteAsync(data, token).ConfigureAwait(false);
                    Interlocked.Add(ref state.QueuedBytes, -data.Length);
                    var consumed = Interlocked.Add(ref state.ConsumedSinceCredit, data.Length);
                    if (consumed >= UsbRelayProto.WindowUpdateThreshold)
                    {
                        var credit = Interlocked.Exchange(ref state.ConsumedSinceCredit, 0);
                        if (credit > 0)
                        {
                            await SafeSendAsync(UsbRelayFrame.TcpWindow(streamId, (uint)Math.Min(credit, uint.MaxValue)), lifetime.Token).ConfigureAwait(false);
                        }
                    }
                }
                if (fin)
                {
                    state.Client.Client.Shutdown(SocketShutdown.Send);
                    Interlocked.Exchange(ref state.DownstreamEof, 1);
                    if (Volatile.Read(ref state.UpstreamEof) != 0)
                    {
                        CloseTcpStream(streamId, state);
                    }
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            CloseTcpStream(streamId, state);
            if (!lifetime.IsCancellationRequested)
            {
                await SafeSendAsync(UsbRelayFrame.TcpClose(streamId, rst: true), lifetime.Token).ConfigureAwait(false);
            }
        }
    }

    async Task PumpTcpUpstreamReadAsync(uint streamId, TcpForwardState state)
    {
        var token = state.Cts.Token;
        var buf = new byte[UsbRelayProto.MaxChunk];
        try
        {
            var net = state.Stream;
            while (!token.IsCancellationRequested)
            {
                while (Interlocked.Read(ref state.SendCredit) <= 0)
                {
                    await state.CreditSignal.WaitAsync(token).ConfigureAwait(false);
                }
                var credit = Interlocked.Read(ref state.SendCredit);
                var toRead = (int)Math.Min(buf.Length, credit);
                var n = await net.ReadAsync(buf.AsMemory(0, toRead), token).ConfigureAwait(false);
                if (n == 0)
                {
                    Interlocked.Exchange(ref state.UpstreamEof, 1);
                    await SafeSendAsync(UsbRelayFrame.TcpClose(streamId, rst: false), lifetime.Token).ConfigureAwait(false);
                    if (Volatile.Read(ref state.DownstreamEof) != 0)
                    {
                        CloseTcpStream(streamId, state);
                    }
                    return;
                }
                Interlocked.Add(ref state.SendCredit, -n);
                var copy = new byte[n];
                Buffer.BlockCopy(buf, 0, copy, 0, n);
                await SafeSendAsync(UsbRelayFrame.TcpData(streamId, copy), lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            CloseTcpStream(streamId, state);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            CloseTcpStream(streamId, state);
            if (!lifetime.IsCancellationRequested)
            {
                await SafeSendAsync(UsbRelayFrame.TcpClose(streamId, rst: true), lifetime.Token).ConfigureAwait(false);
            }
        }
    }

    void HandleTcpData(uint streamId, byte flags, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (!tcpStreams.TryGetValue(streamId, out var state)) return;
        var fin = (flags & UsbRelayProto.FlagFin) != 0;
        if (payload.Length == 0 && !fin) return;
        if (payload.Length > 0)
        {
            var queued = Interlocked.Add(ref state.QueuedBytes, payload.Length);
            if (queued > UsbRelayProto.InitialWindow + UsbRelayProto.MaxChunk)
            {
                // Exceeded advertised byte receive window; reset this stream without blocking the relay loop.
                CloseTcpStream(streamId, state);
                _ = SafeSendAsync(UsbRelayFrame.TcpClose(streamId, rst: true), ct);
                return;
            }
        }
        if (!state.WriteQueue.Writer.TryWrite((payload, fin)))
        {
            CloseTcpStream(streamId, state);
            _ = SafeSendAsync(UsbRelayFrame.TcpClose(streamId, rst: true), ct);
        }
    }

    void HandleTcpClose(uint streamId, byte flags)
    {
        if (!tcpStreams.TryGetValue(streamId, out var state)) return;
        if ((flags & UsbRelayProto.FlagRst) != 0)
        {
            CloseTcpStream(streamId, state);
            return;
        }
        // Always enqueue graceful FIN behind queued outbound bytes so the writer drains before closing.
        if (!state.WriteQueue.Writer.TryWrite((ReadOnlyMemory<byte>.Empty, true)))
        {
            CloseTcpStream(streamId, state);
        }
    }

    void HandleTcpWindow(uint streamId, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4 || !tcpStreams.TryGetValue(streamId, out var state)) return;
        var credit = BinaryPrimitives.ReadUInt32BigEndian(payload[..4]);
        Interlocked.Add(ref state.SendCredit, credit);
        try { state.CreditSignal.Release(); } catch (ObjectDisposedException) { }
    }

    void CloseTcpStream(uint streamId, TcpForwardState? expected = null)
    {
        if (expected is not null)
        {
            if (tcpStreams.TryRemove(new KeyValuePair<uint, TcpForwardState>(streamId, expected))) expected.Dispose();
        }
        else if (tcpStreams.TryRemove(streamId, out var state))
        {
            state.Dispose();
        }
    }

    async Task HandleUdpDgramAsync(uint streamId, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (!TryGetSharingToken(out var sharingToken)) return;
        if (!UsbRelayProto.TryDecodeTarget(payload.Span, out var target, out var consumed) || target is null) return;
        if (!AllowLoopbackForTests && UsbRelayProto.IsBlockedAddress(target.Address, UsbInterfaceScanner.LocalAddresses())) return;

        var data = payload[consumed..];
        UdpForwardState? state = null;
        UdpForwardState? started = null;
        UdpForwardState? replaced = null;
        lock (policyGate)
        {
            if (sessionClosed || !shareInternet || sharingToken.IsCancellationRequested || lifetime.IsCancellationRequested)
            {
                return;
            }
            if (udpStreams.TryGetValue(streamId, out var existing) && existing.Family == target.AddressFamily)
            {
                state = existing;
            }
            else
            {
                if (existing is not null && udpStreams.TryRemove(new KeyValuePair<uint, UdpForwardState>(streamId, existing)))
                {
                    replaced = existing;
                }
                var bindAddr = target.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
                var client = new UdpClient(new IPEndPoint(bindAddr, 0));
                var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, sharingToken);
                var created = new UdpForwardState(client, target.AddressFamily, cts);
                udpStreams[streamId] = created;
                state = created;
                started = created;
            }
        }
        replaced?.Dispose();
        if (started is not null)
        {
            _ = Task.Run(() => PumpUdpReceiveAsync(streamId, started), started.Cts.Token);
        }

        state.LastActivityUtc = DateTimeOffset.UtcNow;
        try
        {
            await state.Client.SendAsync(data, target, state.Cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    async Task PumpUdpReceiveAsync(uint streamId, UdpForwardState state)
    {
        var token = state.Cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var received = await state.Client.ReceiveAsync(token).ConfigureAwait(false);
                state.LastActivityUtc = DateTimeOffset.UtcNow;
                if (received.Buffer.Length <= UsbRelayProto.MaxPayload - 19)
                {
                    await SafeSendAsync(UsbRelayFrame.UdpDgram(streamId, received.RemoteEndPoint, received.Buffer), lifetime.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            CloseUdpStream(streamId, state);
        }
    }

    void CloseUdpStream(uint streamId, UdpForwardState? expected = null)
    {
        if (expected is not null)
        {
            if (udpStreams.TryRemove(new KeyValuePair<uint, UdpForwardState>(streamId, expected))) expected.Dispose();
        }
        else if (udpStreams.TryRemove(streamId, out var state))
        {
            state.Dispose();
        }
    }

    void CleanupIdleUdp()
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(60);
        foreach (var pair in udpStreams)
        {
            if (pair.Value.LastActivityUtc < cutoff) CloseUdpStream(pair.Key);
        }
    }

    async Task HandleDnsQueryAsync(uint streamId, ReadOnlyMemory<byte> query, CancellationToken ct)
    {
        byte[] reply;
        if (!TryGetSharingToken(out var sharingToken))
        {
            reply = UsbRelayDns.ErrorReply(query.Span, 5);
        }
        else
        {
            using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sharingToken);
            try
            {
                reply = await UsbRelayDns.ResolveAsync(query, dnsCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                reply = UsbRelayDns.ErrorReply(query.Span, 5);
            }
        }
        if (reply.Length > 0)
        {
            await SafeSendAsync(UsbRelayFrame.DnsReply(streamId, reply), ct).ConfigureAwait(false);
        }
    }

    async Task SafeSendAsync(UsbRelayFrame frame, CancellationToken ct)
    {
        try
        {
            await SendFrameAsync(frame, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    void CloseAllForwarded()
    {
        foreach (var id in tcpStreams.Keys.ToList()) CloseTcpStream(id);
        foreach (var id in udpStreams.Keys.ToList()) CloseUdpStream(id);
    }

    static string NormalizeLowerHex(string text) => string.Create(text.Length, text, static (span, source) =>
    {
        for (var i = 0; i < source.Length; i++) span[i] = char.ToLowerInvariant(source[i]);
    });

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        CancellationTokenSource toDispose;
        lock (policyGate)
        {
            sessionClosed = true;
            toDispose = sharingCts;
        }
        await toDispose.CancelAsync().ConfigureAwait(false);
        relayClient?.Dispose();
        if (runTask is not null)
        {
            try { await runTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        CloseAllForwarded();
        toDispose.Dispose();
        lifetime.Dispose();
        writeLock.Dispose();
    }
}

/// <summary>
/// Watches for Gizlet handhelds plugged in via USB Device mode (CDC-NCM) exclusively on
/// verified <c>02:67:7a</c> network interfaces (<c>[fe80::2%&lt;ScopeId&gt;]:4438</c>),
/// keeping one live <see cref="UsbRelaySession"/> per attached handheld. Non-USB LAN peers
/// are never connected automatically.
/// </summary>
public sealed class UsbHandheldMonitor : IAsyncDisposable
{
    sealed class Entry
    {
        public required string Id { get; init; }
        public required IPEndPoint Endpoint { get; set; }
        public string? InterfaceName { get; set; }
        public UsbRelaySession? Session { get; set; }
        public UsbHelloAck? Ack { get; set; }
        public DateTimeOffset NextRetryUtc { get; set; } = DateTimeOffset.MinValue;
    }

    static readonly byte[] DefaultLinkLocalBytes = IPAddress.Parse(UsbRelayProto.DefaultIPv6LL).GetAddressBytes();

    readonly string hostName;
    readonly Action<IReadOnlyList<UsbHandheld>> onChanged;
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim wake = new(0, 1);
    readonly object gate = new();
    readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    Task? loopTask;
    volatile bool shareInternet;

    public UsbHandheldMonitor(string hostName, bool shareInternet, Action<IReadOnlyList<UsbHandheld>> onChanged)
    {
        ArgumentNullException.ThrowIfNull(hostName);
        ArgumentNullException.ThrowIfNull(onChanged);
        this.hostName = hostName;
        this.shareInternet = shareInternet;
        this.onChanged = onChanged;
    }

    public void Start()
    {
        if (loopTask is not null) return;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        loopTask = Task.Run(() => LoopAsync(lifetime.Token));
    }

    public void SetShareInternet(bool enabled)
    {
        shareInternet = enabled;
        List<UsbRelaySession> active;
        lock (gate)
        {
            active = entries.Values.Select(e => e.Session).OfType<UsbRelaySession>().ToList();
        }
        foreach (var session in active)
        {
            _ = session.SetShareInternetAsync(enabled);
        }
        Emit();
    }

    public void SetGamepadMode(string id, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(id);
        UsbRelaySession? session = null;
        lock (gate)
        {
            if (entries.TryGetValue(id, out var entry)) session = entry.Session;
        }
        if (session is not null)
        {
            _ = session.SetGamepadModeAsync(enabled);
        }
    }

    void OnNetworkChanged(object? sender, EventArgs e)
    {
        try { wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { }
    }

    async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await ReconcileAsync().ConfigureAwait(false);
                try
                {
                    await wake.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            List<UsbRelaySession> toDispose;
            lock (gate)
            {
                toDispose = entries.Values.Select(e => e.Session).OfType<UsbRelaySession>().ToList();
                entries.Clear();
            }
            foreach (var session in toDispose)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    async Task ReconcileAsync()
    {
        var desired = new Dictionary<string, (IPEndPoint Endpoint, string? InterfaceName)>(StringComparer.Ordinal);
        var ifaces = UsbInterfaceScanner.Scan();
        foreach (var iface in ifaces)
        {
            if (iface.IPv6ScopeId > 0)
            {
                var addr = new IPAddress(DefaultLinkLocalBytes, iface.IPv6ScopeId);
                desired[$"if:{iface.Id}"] = (new IPEndPoint(addr, UsbRelayProto.Port), iface.Name);
            }
        }

        List<UsbRelaySession> removed = [];
        var changed = false;
        var now = DateTimeOffset.UtcNow;

        lock (gate)
        {
            foreach (var id in entries.Keys.Where(k => !desired.ContainsKey(k)).ToList())
            {
                if (entries.Remove(id, out var old) && old.Session is not null)
                {
                    removed.Add(old.Session);
                }
                changed = true;
            }

            foreach (var (id, target) in desired)
            {
                if (!entries.TryGetValue(id, out var entry))
                {
                    entry = new Entry { Id = id, Endpoint = target.Endpoint, InterfaceName = target.InterfaceName };
                    entries[id] = entry;
                }
                else
                {
                    entry.Endpoint = target.Endpoint;
                    entry.InterfaceName = target.InterfaceName;
                }

                if (entry.Session is null && now >= entry.NextRetryUtc)
                {
                    var session = new UsbRelaySession(
                        target.Endpoint,
                        hostName,
                        shareInternet,
                        ack => HandleHandshake(id, ack),
                        _ => HandleClosed(id));
                    entry.Session = session;
                    session.Start();
                }
            }
        }

        foreach (var session in removed)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        if (changed) Emit();
    }

    void HandleHandshake(string id, UsbHelloAck ack)
    {
        lock (gate)
        {
            if (entries.TryGetValue(id, out var entry))
            {
                entry.Ack = ack;
            }
        }
        Emit();
    }

    void HandleClosed(string id)
    {
        lock (gate)
        {
            if (entries.TryGetValue(id, out var entry))
            {
                entry.Session = null;
                entry.Ack = null;
                entry.NextRetryUtc = DateTimeOffset.UtcNow.AddSeconds(2);
            }
        }
        Emit();
    }

    void Emit()
    {
        List<UsbHandheld> snapshot;
        lock (gate)
        {
            snapshot = entries.Values
                .Where(e => e.Ack is not null)
                .Select(e =>
                {
                    var ack = e.Ack!;
                    var prefix = string.IsNullOrEmpty(ack.KeyPrefix) ? null : NormalizeLowerHex(ack.KeyPrefix);
                    IPAddress? v4 = ack.Ipv4 is { Length: > 0 } text && IPAddress.TryParse(text, out var parsed)
                        && parsed.AddressFamily == AddressFamily.InterNetwork ? parsed : null;
                    return new UsbHandheld(
                        e.Id,
                        ack.Hostname,
                        ack.Model,
                        ack.SignedIn,
                        prefix,
                        v4,
                        ack.Ipv6LL,
                        e.InterfaceName,
                        shareInternet,
                        Connected: true,
                        GamepadAvailable: ack.GamepadAvailable,
                        GamepadActive: ack.GamepadActive);
                })
                .OrderBy(h => h.Id, StringComparer.Ordinal)
                .ToList();
        }
        onChanged(snapshot);
    }

    static string NormalizeLowerHex(string text) => string.Create(text.Length, text, static (span, source) =>
    {
        for (var i = 0; i < source.Length; i++) span[i] = char.ToLowerInvariant(source[i]);
    });

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        if (loopTask is not null)
        {
            try { await loopTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        lifetime.Dispose();
        wake.Dispose();
    }
}
