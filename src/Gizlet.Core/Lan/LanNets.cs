using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gizlet.Core.Lan;

/// <summary>
/// A hosted LAN's subnet number n on this computer (1–255): the LAN is <c>10.199.n.0/24</c>, this computer
/// <c>10.199.n.1</c>, its UDP port <c>51820 + n</c> and its status page <c>127.0.0.1:(7779 + n)</c>. The first
/// time this computer hosts a LAN it takes the smallest n that no other LAN here has, that no other network
/// interface has an address in, and whose two ports are free. That n is kept per LAN and used again while it is
/// still free; once something else uses it (a program bound one of its ports, an interface has an address in its
/// subnet), the LAN moves to the smallest free n, which is kept instead.
/// </summary>
public static class LanNets
{
    public const int First = 1;
    public const int Last = 255;

    public static bool IsValid(int n) => n is >= First and <= Last;

    public static string Subnet(int n) => string.Create(CultureInfo.InvariantCulture, $"10.199.{n}.0/24");

    /// <summary>This computer's address on the LAN.</summary>
    public static string Address(int n) => string.Create(CultureInfo.InvariantCulture, $"10.199.{n}.1");

    public static int UdpPort(int n) => 51820 + n;

    public static int StatusPort(int n) => 7779 + n;

    /// <summary>Whether <paramref name="address"/> is in <c>10.199.n.0/24</c>.</summary>
    public static bool InSubnet(int n, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out _) && bytes[0] == 10 && bytes[1] == 199 && bytes[2] == n;
    }

    /// <summary>A gateway id as gizlet-lan takes it: <c>gw_</c>, then letters, digits, <c>_</c> and <c>-</c>, 64 characters at most.</summary>
    public static bool IsGatewayId(string? id) =>
        id is { Length: > 3 and <= 64 }
        && id.StartsWith("gw_", StringComparison.Ordinal)
        && id.AsSpan(3).IndexOfAnyExcept(GatewayIdCharacters) < 0;

    static readonly System.Buffers.SearchValues<char> GatewayIdCharacters =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-");

    /// <summary>
    /// The subnet number for <paramref name="gatewayId"/>: the one kept for it while no other LAN keeps it and
    /// <paramref name="machine"/> does not use it, else the smallest such number; null when every one is taken.
    /// </summary>
    public static int? Choose(string gatewayId, IReadOnlyDictionary<string, int> kept, LocalNetworkUse machine)
    {
        ArgumentNullException.ThrowIfNull(kept);
        ArgumentNullException.ThrowIfNull(machine);
        var others = kept.Where(pair => pair.Key != gatewayId).Select(pair => pair.Value).ToHashSet();
        if (kept.TryGetValue(gatewayId, out var mine) && IsValid(mine) && !others.Contains(mine) && !machine.Uses(mine)) return mine;
        for (var n = First; n <= Last; n++)
        {
            if (!others.Contains(n) && !machine.Uses(n)) return n;
        }
        return null;
    }
}

/// <summary>What this computer uses that a new subnet number must stay clear of: other interfaces' IPv4 addresses and bound ports.</summary>
public sealed record LocalNetworkUse
{
    public IReadOnlyList<IPAddress> Addresses { get; init; } = [];
    public IReadOnlySet<int> UdpPorts { get; init; } = new HashSet<int>();
    public IReadOnlySet<int> TcpPorts { get; init; } = new HashSet<int>();

    /// <summary>Whether n clashes: an address in its subnet, its UDP port bound, or its status page's TCP port bound.</summary>
    public bool Uses(int n) =>
        Addresses.Any(address => LanNets.InSubnet(n, address))
        || UdpPorts.Contains(LanNets.UdpPort(n))
        || TcpPorts.Contains(LanNets.StatusPort(n));

    /// <summary>This computer now. What cannot be read is left out: hosting then says why it could not start.</summary>
    public static LocalNetworkUse Read()
    {
        var addresses = new List<IPAddress>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork) addresses.Add(unicast.Address);
                }
            }
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
        {
        }
        var udp = new HashSet<int>();
        var tcp = new HashSet<int>();
        try
        {
            foreach (var endpoint in IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners()) udp.Add(endpoint.Port);
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
        {
        }
        try
        {
            foreach (var endpoint in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()) tcp.Add(endpoint.Port);
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
        {
        }
        return new LocalNetworkUse { Addresses = addresses, UdpPorts = udp, TcpPorts = tcp };
    }
}

/// <summary>
/// <c>device/settings/lan.json</c>: each LAN's subnet number on this computer, by gateway id
/// (<c>{"nets": {"gw_…": 1}}</c>). Fields this version does not know are kept when it is written again.
/// </summary>
public sealed record LanSettings
{
    public Dictionary<string, int> Nets { get; init; } = new(StringComparer.Ordinal);

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Unknown { get; init; }
}

/// <summary>Reads and writes <see cref="LanSettings"/>, whole, one change at a time; in memory only without a path.</summary>
public sealed class LanSettingsStore(string? path)
{
    readonly Lock gate = new();
    LanSettings memory = new();

    /// <summary>Every LAN's subnet number kept on this computer.</summary>
    public IReadOnlyDictionary<string, int> Nets()
    {
        lock (gate) return new Dictionary<string, int>(ReadLocked().Nets, StringComparer.Ordinal);
    }

    /// <summary>The subnet number kept for <paramref name="gatewayId"/>, if this computer has hosted it.</summary>
    public int? NetFor(string gatewayId)
    {
        lock (gate) return ReadLocked().Nets.TryGetValue(gatewayId, out var n) ? n : null;
    }

    /// <summary>
    /// The subnet number to host <paramref name="gatewayId"/> on (<see cref="LanNets.Choose"/> against
    /// <paramref name="machine"/> now): the one kept for it while it is still free, else another, kept in its place
    /// before it is used. Null when every number is taken.
    /// </summary>
    public int? Reserve(string gatewayId, Func<LocalNetworkUse> machine)
    {
        ArgumentException.ThrowIfNullOrEmpty(gatewayId);
        ArgumentNullException.ThrowIfNull(machine);
        lock (gate)
        {
            var current = ReadLocked();
            if (LanNets.Choose(gatewayId, current.Nets, machine()) is not { } chosen) return null;
            if (!current.Nets.TryGetValue(gatewayId, out var kept) || kept != chosen)
            {
                WriteLocked(current with { Nets = new Dictionary<string, int>(current.Nets, StringComparer.Ordinal) { [gatewayId] = chosen } });
            }
            return chosen;
        }
    }

    /// <summary>Keeps <paramref name="n"/> for <paramref name="gatewayId"/>, as the demo seeds it.</summary>
    public void Keep(string gatewayId, int n)
    {
        if (!LanNets.IsGatewayId(gatewayId) || !LanNets.IsValid(n)) throw new ArgumentOutOfRangeException(nameof(n), "not a gateway's subnet number");
        lock (gate)
        {
            var current = ReadLocked();
            WriteLocked(current with { Nets = new Dictionary<string, int>(current.Nets, StringComparer.Ordinal) { [gatewayId] = n } });
        }
    }

    /// <summary>The LAN is gone: its number is free for another.</summary>
    public void Forget(string gatewayId)
    {
        lock (gate)
        {
            var current = ReadLocked();
            if (!current.Nets.ContainsKey(gatewayId)) return;
            WriteLocked(current with { Nets = current.Nets.Where(pair => pair.Key != gatewayId).ToDictionary(StringComparer.Ordinal) });
        }
    }

    LanSettings ReadLocked()
    {
        var read = path is null ? memory : JsonFile.Read<LanSettings>(path) ?? new LanSettings();
        // Numbers that are not a LAN's, or that two LANs claim, are dropped: the first claim keeps its number.
        var nets = new Dictionary<string, int>(StringComparer.Ordinal);
        var taken = new HashSet<int>();
        foreach (var (id, n) in read.Nets ?? [])
        {
            if (LanNets.IsGatewayId(id) && LanNets.IsValid(n) && taken.Add(n)) nets[id] = n;
        }
        return read with { Nets = nets };
    }

    void WriteLocked(LanSettings settings)
    {
        if (path is null) memory = settings;
        else JsonFile.Write(path, settings);
    }
}
