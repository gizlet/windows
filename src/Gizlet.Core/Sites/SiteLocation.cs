using System.Net;
using System.Net.Sockets;

namespace Gizlet.Core.Sites;

public sealed record PublicAddress(string? Ip, string? Region)
{
    public static readonly PublicAddress Empty = new(null, null);

    public bool IsComplete => Ip is not null && Region is not null;
}

/// <summary>
/// Cached public IP region lookup under <c>device/settings/site-location.json</c>.
/// Complete answers hold for 1 hour; incomplete answers retry after 30 seconds.
/// </summary>
public sealed record SiteLocation
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);
    public static readonly TimeSpan RetryAge = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(3);

    public string? Ip { get; init; }
    public string? Region { get; init; }
    public bool Complete { get; init; }
    public DateTimeOffset CheckedAt { get; init; }

    public bool IsFresh(DateTimeOffset now)
    {
        var age = now - CheckedAt;
        return age >= TimeSpan.Zero && age < (Complete ? MaxAge : RetryAge);
    }

    public static SiteLocation? Read(string path)
    {
        var raw = JsonFile.Read<SiteLocation>(path);
        if (raw is null) return null;
        var ip = ParseIp(raw.Ip);
        var region = NormalizeRegionCode(raw.Region);
        return raw with
        {
            Ip = ip,
            Region = region,
            Complete = raw.Complete && ip is not null && region is not null,
        };
    }

    public static void Write(string path, SiteLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        JsonFile.Write(path, location);
    }

    public static string? ParseIp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (trimmed.Any(char.IsWhiteSpace)) return null;
        if (!trimmed.Contains('.', StringComparison.Ordinal) && !trimmed.Contains(':', StringComparison.Ordinal)) return null;
        if (!IPAddress.TryParse(trimmed, out var ip)) return null;
        if (ip.AddressFamily == AddressFamily.InterNetwork && trimmed.Count(character => character == '.') != 3) return null;
        return ip.ToString();
    }

    public static string? NormalizeRegionCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var trimmed = code.Trim();
        return trimmed.Length == 2 && trimmed.All(char.IsAsciiLetter) ? trimmed.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Races configured public RFC 5389 STUN servers in parallel and maps the discovered public IP
    /// offline to a 2-letter ISO region code using <see cref="RirGeoIp"/>.
    /// </summary>
    public static async Task<PublicAddress> LookupAddressAsync(
        IReadOnlyList<string>? stunServers = null,
        CancellationToken cancellationToken = default)
    {
        var probe = await StunClient.ProbeAsync(
            LookupTimeout,
            static ip => RirGeoIp.Lookup(ip) is not null,
            stunServers,
            cancellationToken).ConfigureAwait(false);
        return AddressFromStun(probe);
    }

    internal static PublicAddress AddressFromStun(StunProbeResult? probe)
    {
        if (probe is null) return PublicAddress.Empty;
        var ip = probe.Endpoint.Address;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return new PublicAddress(ip.ToString(), RirGeoIp.Lookup(ip));
    }
}
