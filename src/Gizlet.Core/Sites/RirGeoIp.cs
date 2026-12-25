using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;

namespace Gizlet.Core.Sites;

/// <summary>
/// Offline IP-to-region lookup backed by the embedded RIR allocation table (<c>rir-geoip.bin</c>),
/// matching gizlet/os <c>launcher/src/rir_geoip.rs</c> (<c>GZIR</c> v1).
/// </summary>
public static class RirGeoIp
{
    const string ResourceName = "Gizlet.Core.Sites.rir-geoip.bin";
    const byte FormatVersion = 1;

    static readonly Lazy<RirTable> Embedded = new(LoadEmbedded);

    /// <summary>Returns the YYYYMMDD snapshot date recorded in the embedded RIR table header.</summary>
    public static uint SnapshotDate => Embedded.Value.SnapshotDate;

    internal static RirTable Table => Embedded.Value;

    /// <summary>
    /// Returns the 2-letter lowercase ISO territory code for a public IP address,
    /// or <c>null</c> when the IP is private, reserved, or unallocated in the RIR table.
    /// </summary>
    public static string? Lookup(IPAddress? ip)
    {
        if (ip is null) return null;
        var table = Embedded.Value;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return ip.AddressFamily switch
        {
            AddressFamily.InterNetwork => LookupV4(table, ReadIPv4UInt32(ip)),
            AddressFamily.InterNetworkV6 => LookupV6(table, ReadIPv6Top64(ip)),
            _ => null,
        };
    }

    static uint ReadIPv4UInt32(IPAddress ip)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!ip.TryWriteBytes(bytes, out var written) || written != 4) return 0;
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    static ulong ReadIPv6Top64(IPAddress ip)
    {
        Span<byte> bytes = stackalloc byte[16];
        if (!ip.TryWriteBytes(bytes, out var written) || written != 16) return 0;
        return BinaryPrimitives.ReadUInt64BigEndian(bytes[..8]);
    }

    static string? LookupV4(RirTable table, uint addr)
    {
        var idx = UpperBound(table.V4Start, addr);
        if (idx == 0) return null;
        var i = idx - 1;
        return addr <= table.V4End[i] ? table.Countries[table.V4Cc[i]] : null;
    }

    static string? LookupV6(RirTable table, ulong addrHi)
    {
        var idx = UpperBound(table.V6Start, addrHi);
        if (idx == 0) return null;
        var i = idx - 1;
        return addrHi <= table.V6End[i] ? table.Countries[table.V6Cc[i]] : null;
    }

    static int UpperBound(uint[] starts, uint value)
    {
        var lo = 0;
        var hi = starts.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (starts[mid] <= value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    static int UpperBound(ulong[] starts, ulong value)
    {
        var lo = 0;
        var hi = starts.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (starts[mid] <= value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    static RirTable LoadEmbedded()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource {ResourceName}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return DecodeTable(ms.ToArray())
            ?? throw new InvalidOperationException($"Embedded {ResourceName} is invalid");
    }

    internal static RirTable? DecodeTable(ReadOnlySpan<byte> compressed)
    {
        if (compressed.IsEmpty) return null;
        byte[] raw;
        try
        {
            using var input = new MemoryStream(compressed.ToArray(), writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            raw = output.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }

        var cursor = new Cursor(raw);
        if (!cursor.TryReadBytes(4, out var magic) || !magic.SequenceEqual("GZIR"u8)) return null;
        if (!cursor.TryReadByte(out var version) || version != FormatVersion) return null;
        if (!cursor.TryReadUInt32(out var snapshotDate)) return null;
        if (!cursor.TryReadUInt16(out var ccCount) || ccCount == 0 || ccCount > 255) return null;

        if (!cursor.TryReadBytes(ccCount * 2, out var ccRaw)) return null;
        var countries = new string[ccCount];
        for (var i = 0; i < ccCount; i++)
        {
            var b0 = ccRaw[i * 2];
            var b1 = ccRaw[i * 2 + 1];
            if (b0 is < (byte)'a' or > (byte)'z' || b1 is < (byte)'a' or > (byte)'z') return null;
            countries[i] = Encoding.ASCII.GetString(ccRaw.Slice(i * 2, 2));
        }

        if (!cursor.TryReadUInt32(out var v4Count) || !cursor.TryReadUInt32(out var v6Count)) return null;
        if (v4Count > int.MaxValue || v6Count > int.MaxValue) return null;

        var v4Start = new uint[v4Count];
        var v4End = new uint[v4Count];
        var v4Cc = new byte[v4Count];
        ulong prev4 = 0;
        for (var i = 0; i < v4Count; i++)
        {
            if (!cursor.TryReadUVarint(out var gap)
                || !cursor.TryReadUVarint(out var span)
                || !cursor.TryReadByte(out var cc)
                || cc >= ccCount)
            {
                return null;
            }
            if (gap > ulong.MaxValue - prev4) return null;
            var start = prev4 + gap;
            if (span > ulong.MaxValue - start) return null;
            var end = start + span;
            if (end > uint.MaxValue) return null;
            v4Start[i] = (uint)start;
            v4End[i] = (uint)end;
            v4Cc[i] = cc;
            prev4 = end + 1;
        }

        var v6Start = new ulong[v6Count];
        var v6End = new ulong[v6Count];
        var v6Cc = new byte[v6Count];
        UInt128 prev6 = 0;
        for (var i = 0; i < v6Count; i++)
        {
            if (!cursor.TryReadUVarint(out var gap)
                || !cursor.TryReadUVarint(out var span)
                || !cursor.TryReadByte(out var cc)
                || cc >= ccCount)
            {
                return null;
            }
            var start = prev6 + gap;
            var end = start + span;
            if (end > ulong.MaxValue) return null;
            v6Start[i] = (ulong)start;
            v6End[i] = (ulong)end;
            v6Cc[i] = cc;
            prev6 = end + 1;
        }

        if (cursor.Position != raw.Length) return null;

        return new RirTable(snapshotDate, countries, v4Start, v4End, v4Cc, v6Start, v6End, v6Cc);
    }

    internal sealed class RirTable(
        uint snapshotDate,
        string[] countries,
        uint[] v4Start,
        uint[] v4End,
        byte[] v4Cc,
        ulong[] v6Start,
        ulong[] v6End,
        byte[] v6Cc)
    {
        public uint SnapshotDate { get; } = snapshotDate;
        public string[] Countries { get; } = countries;
        public uint[] V4Start { get; } = v4Start;
        public uint[] V4End { get; } = v4End;
        public byte[] V4Cc { get; } = v4Cc;
        public ulong[] V6Start { get; } = v6Start;
        public ulong[] V6End { get; } = v6End;
        public byte[] V6Cc { get; } = v6Cc;
    }

    ref struct Cursor(ReadOnlySpan<byte> bytes)
    {
        readonly ReadOnlySpan<byte> bytes = bytes;
        public int Position { get; private set; }

        public bool TryReadBytes(int length, out ReadOnlySpan<byte> slice)
        {
            if (length < 0 || Position > bytes.Length - length)
            {
                slice = default;
                return false;
            }
            slice = bytes.Slice(Position, length);
            Position += length;
            return true;
        }

        public bool TryReadByte(out byte value)
        {
            if (!TryReadBytes(1, out var slice))
            {
                value = 0;
                return false;
            }
            value = slice[0];
            return true;
        }

        public bool TryReadUInt16(out ushort value)
        {
            if (!TryReadBytes(2, out var slice))
            {
                value = 0;
                return false;
            }
            value = BinaryPrimitives.ReadUInt16LittleEndian(slice);
            return true;
        }

        public bool TryReadUInt32(out uint value)
        {
            if (!TryReadBytes(4, out var slice))
            {
                value = 0;
                return false;
            }
            value = BinaryPrimitives.ReadUInt32LittleEndian(slice);
            return true;
        }

        public bool TryReadUVarint(out ulong value)
        {
            value = 0;
            var shift = 0;
            while (true)
            {
                if (!TryReadByte(out var b)) return false;
                var low = (ulong)(b & 0x7f);
                if (shift >= 64 || (shift == 63 && low > 1)) return false;
                value |= low << shift;
                if ((b & 0x80) == 0) return true;
                shift += 7;
            }
        }
    }
}
