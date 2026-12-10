using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Gizlet.Core.Lan;

/// <summary>A DNS record from an mDNS answer, with the address the answer came from.</summary>
public sealed record DnsRecord(string Name, ushort Type)
{
    public const ushort A = 1;
    public const ushort PointerRecord = 12;
    public const ushort Txt = 16;
    public const ushort Aaaa = 28;
    public const ushort Srv = 33;

    /// <summary>A PTR's or SRV's target name.</summary>
    public string? Target { get; init; }
    public int Port { get; init; }
    public IReadOnlyDictionary<string, string>? Text { get; init; }
    public IPAddress? Address { get; init; }

    /// <summary>Who sent the answer holding this record.</summary>
    public IPAddress? From { get; init; }
}

/// <summary>An instance of a service found with mDNS: its name, host, port, TXT and addresses.</summary>
public sealed record MdnsService(string Instance, string Host, int Port, IReadOnlyDictionary<string, string> Text, IReadOnlyList<IPAddress> Addresses)
{
    public string? this[string key] => Text.TryGetValue(key, out var value) ? value : null;
}

/// <summary>
/// Looks for a DNS-SD service on the local networks with multicast DNS (RFC 6762, 6763): a query
/// from an ordinary port on each IPv4 interface, which responders answer directly to that port
/// ("legacy unicast"; the question also asks for a unicast answer), so nothing on this PC needs
/// port 5353. Records arrive in any section and order and are put together at the end.
/// </summary>
public static class Mdns
{
    /// <summary>The handhelds' service.</summary>
    public const string GizletService = "_gizlet._tcp.local";

    static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);

    /// <summary>A query asking for <paramref name="questions"/>, each in class IN with the unicast-response bit.</summary>
    public static byte[] Query(ushort id, params (string Name, ushort Type)[] questions)
    {
        ArgumentNullException.ThrowIfNull(questions);
        var bytes = new List<byte>(64);
        void U16(int value)
        {
            bytes.Add((byte)(value >> 8));
            bytes.Add((byte)value);
        }
        U16(id);
        U16(0);
        U16(questions.Length);
        U16(0);
        U16(0);
        U16(0);
        foreach (var (name, type) in questions)
        {
            foreach (var label in name.TrimEnd('.').Split('.'))
            {
                var encoded = Encoding.UTF8.GetBytes(label);
                if (encoded.Length is 0 or > 63) throw new ArgumentException($"bad DNS name {name}", nameof(questions));
                bytes.Add((byte)encoded.Length);
                bytes.AddRange(encoded);
            }
            bytes.Add(0);
            U16(type);
            U16(0x8001);
        }
        return [.. bytes];
    }

    /// <summary>The records of an answer, from every section; an answer that is not well formed gives what came before the fault.</summary>
    public static List<DnsRecord> Parse(ReadOnlySpan<byte> packet, IPAddress? from = null)
    {
        var records = new List<DnsRecord>();
        if (packet.Length < 12) return records;
        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        // Queries carry no answers worth reading.
        if ((flags & 0x8000) == 0) return records;
        int questions = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        int count = BinaryPrimitives.ReadUInt16BigEndian(packet[6..]) + BinaryPrimitives.ReadUInt16BigEndian(packet[8..]) + BinaryPrimitives.ReadUInt16BigEndian(packet[10..]);
        var at = 12;
        for (var i = 0; i < questions; i++)
        {
            if (ReadName(packet, ref at) is null || at + 4 > packet.Length) return records;
            at += 4;
        }
        for (var i = 0; i < count; i++)
        {
            var name = ReadName(packet, ref at);
            if (name is null || at + 10 > packet.Length) return records;
            var type = BinaryPrimitives.ReadUInt16BigEndian(packet[at..]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(packet[(at + 8)..]);
            var data = at + 10;
            if (data + length > packet.Length) return records;
            at = data + length;
            var record = new DnsRecord(name, type) { From = from };
            switch (type)
            {
                case DnsRecord.A when length == 4:
                    records.Add(record with { Address = new IPAddress(packet.Slice(data, 4)) });
                    break;
                case DnsRecord.Aaaa when length == 16:
                    records.Add(record with { Address = new IPAddress(packet.Slice(data, 16)) });
                    break;
                case DnsRecord.PointerRecord:
                {
                    var target = data;
                    if (ReadName(packet, ref target) is { } pointed) records.Add(record with { Target = pointed });
                    break;
                }
                case DnsRecord.Srv when length >= 7:
                {
                    var port = BinaryPrimitives.ReadUInt16BigEndian(packet[(data + 4)..]);
                    var target = data + 6;
                    if (ReadName(packet, ref target) is { } host) records.Add(record with { Target = host, Port = port });
                    break;
                }
                case DnsRecord.Txt:
                    records.Add(record with { Text = ReadText(packet.Slice(data, length)) });
                    break;
            }
        }
        return records;
    }

    /// <summary>A name, following compression pointers; null when it is not well formed.</summary>
    static string? ReadName(ReadOnlySpan<byte> packet, ref int at)
    {
        var labels = new List<string>();
        var position = at;
        var jumped = false;
        for (var steps = 0; steps < 128; steps++)
        {
            if (position >= packet.Length) return null;
            var length = packet[position];
            if (length == 0)
            {
                if (!jumped) at = position + 1;
                return string.Join('.', labels);
            }
            if ((length & 0xC0) == 0xC0)
            {
                if (position + 1 >= packet.Length) return null;
                var target = ((length & 0x3F) << 8) | packet[position + 1];
                if (!jumped) at = position + 2;
                jumped = true;
                position = target;
                continue;
            }
            if ((length & 0xC0) != 0 || position + 1 + length > packet.Length) return null;
            labels.Add(Encoding.UTF8.GetString(packet.Slice(position + 1, length)));
            position += 1 + length;
        }
        return null;
    }

    static Dictionary<string, string> ReadText(ReadOnlySpan<byte> data)
    {
        var text = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var at = 0;
        while (at < data.Length)
        {
            var length = data[at];
            if (at + 1 + length > data.Length) break;
            var entry = Encoding.UTF8.GetString(data.Slice(at + 1, length));
            at += 1 + length;
            if (entry.Length == 0) continue;
            var equals = entry.IndexOf('=', StringComparison.Ordinal);
            var key = equals < 0 ? entry : entry[..equals];
            // The first of a key counts (RFC 6763 section 6.4).
            if (key.Length > 0) text.TryAdd(key, equals < 0 ? "" : entry[(equals + 1)..]);
        }
        return text;
    }

    static bool Same(string a, string b) => string.Equals(a.TrimEnd('.'), b.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The instances of <paramref name="service"/> the records describe, each with what is known of it.</summary>
    public static List<MdnsService> Collect(IEnumerable<DnsRecord> records, string service)
    {
        ArgumentNullException.ThrowIfNull(records);
        var all = records.ToList();
        var found = new List<MdnsService>();
        foreach (var instance in all.Where(r => r.Type == DnsRecord.PointerRecord && Same(r.Name, service) && r.Target is not null)
                     .Select(r => r.Target!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var mine = all.Where(r => Same(r.Name, instance)).ToList();
            var srv = mine.FirstOrDefault(r => r.Type == DnsRecord.Srv);
            var text = mine.FirstOrDefault(r => r.Type == DnsRecord.Txt)?.Text ?? new Dictionary<string, string>();
            var host = srv?.Target ?? "";
            List<IPAddress> addresses = host.Length == 0 ? [] : all.Where(r => r.Type is DnsRecord.A or DnsRecord.Aaaa && Same(r.Name, host) && r.Address is not null)
                .Select(r => r.Address!).Distinct().ToList();
            // A responder that gave no address answered from its own.
            if (addresses.Count == 0)
            {
                addresses = all.Where(r => r.From is not null && (Same(r.Name, instance) || r.Type == DnsRecord.PointerRecord && r.Target is { } t && Same(t, instance)))
                    .Select(r => r.From!).Distinct().ToList();
            }
            var name = instance.EndsWith("." + service, StringComparison.OrdinalIgnoreCase) ? instance[..^(service.Length + 1)] : instance;
            found.Add(new MdnsService(name, host, srv?.Port ?? 0, text, addresses));
        }
        return found;
    }

    /// <summary>
    /// Asks every IPv4 network of this PC for <paramref name="service"/> and gathers the answers for
    /// <paramref name="wait"/>; what is missing (an instance's host or TXT, a host's address) is asked
    /// for once more halfway. Never throws for the network: finding nothing gives an empty list.
    /// </summary>
    public static async Task<IReadOnlyList<MdnsService>> BrowseAsync(string service, TimeSpan wait, CancellationToken cancellationToken = default)
    {
        var sockets = new List<Socket>();
        var records = new List<DnsRecord>();
        try
        {
            foreach (var address in LocalAddresses())
            {
                try
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    sockets.Add(socket);
                    socket.Bind(new IPEndPoint(address, 0));
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                }
                catch (SocketException)
                {
                }
            }
            if (sockets.Count == 0) return [];
            var id = (ushort)RandomNumberGenerator.GetInt32(1, ushort.MaxValue);
            await SendAsync(sockets, Query(id, (service, DnsRecord.PointerRecord)), cancellationToken).ConfigureAwait(false);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stop.CancelAfter(wait);
            var receiving = sockets.Select(socket => ReceiveAsync(socket, records, stop.Token)).ToList();
            try
            {
                await Task.Delay(wait / 2, stop.Token).ConfigureAwait(false);
                List<(string, ushort)> more;
                lock (records) more = Missing(Collect(records, service), service);
                if (more.Count > 0) await SendAsync(sockets, Query(id, [.. more]), stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
            await Task.WhenAll(receiving).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (records) return Collect(records, service);
        }
        finally
        {
            foreach (var socket in sockets) socket.Dispose();
        }
    }

    /// <summary>The questions that would complete what was found: SRV and TXT of instances without them, A of hosts without one.</summary>
    static List<(string, ushort)> Missing(List<MdnsService> found, string service)
    {
        var more = new List<(string, ushort)>();
        foreach (var instance in found)
        {
            var full = $"{instance.Instance}.{service}";
            if (instance.Host.Length == 0) more.Add((full, DnsRecord.Srv));
            if (instance.Text.Count == 0) more.Add((full, DnsRecord.Txt));
            if (instance.Host.Length > 0 && instance.Addresses.Count == 0) more.Add((instance.Host, DnsRecord.A));
        }
        return more.Take(20).ToList();
    }

    static async Task SendAsync(List<Socket> sockets, byte[] query, CancellationToken cancellationToken)
    {
        foreach (var socket in sockets)
        {
            try
            {
                await socket.SendToAsync(query, SocketFlags.None, Group, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException)
            {
            }
        }
    }

    static async Task ReceiveAsync(Socket socket, List<DnsRecord> records, CancellationToken cancellationToken)
    {
        var buffer = new byte[9000];
        while (!cancellationToken.IsCancellationRequested)
        {
            SocketReceiveFromResult got;
            try
            {
                got = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                // A port unreachable answer from somewhere, on Windows: keep listening.
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            var parsed = Parse(buffer.AsSpan(0, got.ReceivedBytes), (got.RemoteEndPoint as IPEndPoint)?.Address);
            lock (records) records.AddRange(parsed);
        }
    }

    /// <summary>This PC's IPv4 addresses on networks that are up and take multicast, loopback left out.</summary>
    static List<IPAddress> LocalAddresses()
    {
        var addresses = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || !nic.SupportsMulticast || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(unicast.Address)) addresses.Add(unicast.Address);
                }
            }
        }
        catch (NetworkInformationException)
        {
        }
        return addresses.Distinct().ToList();
    }
}
