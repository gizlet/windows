using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Gizlet.Core.Sites;

/// <summary>
/// The active Gizlet site origin used by all first-party requests (Store, Launcher updates and OS images).
/// </summary>
public sealed class GizletSite
{
    public const string MirrorEnvVar = "GIZLET_MIRROR";
    public static readonly Uri CanonicalOrigin = new($"https://{MirrorTable.DefaultHost}");
    public static readonly GizletSite OfficialDefault = new(CanonicalOrigin, MirrorTable.Empty, isOverride: false);

    public GizletSite(Uri origin, MirrorTable mirrors, bool isOverride)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(mirrors);
        OriginText = FormatOrigin(origin);
        Origin = new Uri(OriginText);
        Host = Origin.Host;
        Mirrors = mirrors;
        IsOverride = isOverride;
    }

    public Uri Origin { get; }

    /// <summary>Normalized origin without a trailing slash, e.g. <c>https://gizlet.cc</c> or <c>http://127.0.0.1:8080</c>.</summary>
    public string OriginText { get; }

    public string Host { get; }
    public MirrorTable Mirrors { get; }
    public bool IsOverride { get; }

    /// <summary>Shown in Settings: the full <c>GIZLET_MIRROR</c> origin when overridden, otherwise the host name.</summary>
    public string DisplayText => IsOverride ? OriginText : Host;

    public Uri ApiUri => new($"{OriginText}/api/");
    public Uri WindowsUpdateManifestUri => new($"{OriginText}/assets/windows/update.json");

    /// <summary>
    /// Parses <c>GIZLET_MIRROR</c>: any valid <c>http://</c> or <c>https://</c> origin with an optional port
    /// and optional single trailing slash, and no path, query, fragment or userinfo.
    /// </summary>
    public static Uri? ParseMirrorOrigin(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var text = input.Trim();
        if (text.Any(character => char.IsWhiteSpace(character) || char.IsControl(character))) return null;
        if (text.Contains('\\', StringComparison.Ordinal) || text.Contains('?', StringComparison.Ordinal)
            || text.Contains('#', StringComparison.Ordinal) || text.Contains('@', StringComparison.Ordinal))
        {
            return null;
        }

        string scheme;
        string rest;
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = Uri.UriSchemeHttps;
            rest = text[8..];
        }
        else if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            scheme = Uri.UriSchemeHttp;
            rest = text[7..];
        }
        else
        {
            return null;
        }

        if (rest.EndsWith('/')) rest = rest[..^1];
        if (rest.Length == 0 || rest.Contains('/', StringComparison.Ordinal) || rest.EndsWith(':')) return null;

        string hostPart;
        string? portPart = null;
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']', StringComparison.Ordinal);
            if (close < 2) return null;
            var ipv6 = rest[1..close];
            if (!IPAddress.TryParse(ipv6, out var address) || address.AddressFamily != AddressFamily.InterNetworkV6) return null;
            hostPart = rest[..(close + 1)];
            var tail = rest[(close + 1)..];
            if (tail.Length > 0)
            {
                if (!tail.StartsWith(':')) return null;
                portPart = tail[1..];
            }
        }
        else
        {
            var colon = rest.IndexOf(':', StringComparison.Ordinal);
            if (colon >= 0)
            {
                if (rest.IndexOf(':', colon + 1) >= 0) return null;
                hostPart = rest[..colon];
                portPart = rest[(colon + 1)..];
            }
            else
            {
                hostPart = rest;
            }
            if (hostPart.Length == 0) return null;
            var hostType = Uri.CheckHostName(hostPart);
            if (hostType == UriHostNameType.IPv4)
            {
                if (!IPAddress.TryParse(hostPart, out var address) || address.AddressFamily != AddressFamily.InterNetwork
                    || hostPart.Count(character => character == '.') != 3)
                {
                    return null;
                }
            }
            else if (hostType == UriHostNameType.Dns)
            {
                if (!IsValidHostName(hostPart)) return null;
            }
            else
            {
                return null;
            }
        }

        if (portPart is not null)
        {
            if (portPart.Length is 0 or > 5 || !portPart.All(char.IsAsciiDigit)) return null;
            if (!int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535) return null;
        }

        var candidate = portPart is null ? $"{scheme}://{hostPart}" : $"{scheme}://{hostPart}:{portPart}";
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || uri.Host.Length == 0)
        {
            return null;
        }
        return new Uri(FormatOrigin(uri));
    }

    public static GizletSite Resolve(SitePreferences preferences, MirrorTable mirrors, SiteLocation? location, string? mirrorEnv = null)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(mirrors);
        if (ParseMirrorOrigin(mirrorEnv) is { } overrideOrigin)
        {
            return new GizletSite(overrideOrigin, mirrors, isOverride: true);
        }
        var host = preferences.ResolveHost(mirrors, location);
        return new GizletSite(new Uri($"https://{host}"), mirrors, isOverride: false);
    }

    public static GizletSite FromEnvironment(SitePreferences preferences, MirrorTable mirrors, SiteLocation? location) =>
        Resolve(preferences, mirrors, location, Environment.GetEnvironmentVariable(MirrorEnvVar));

    /// <summary>
    /// Rewrites any <c>https://&lt;official&gt;/assets/...</c> URL (where <c>&lt;official&gt;</c> is
    /// <c>gizlet.io</c> or listed in <see cref="Mirrors"/>) to the current site origin.
    /// </summary>
    public Uri AssetUri(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || !string.IsNullOrEmpty(url.UserInfo))
        {
            return url;
        }
        if (!Mirrors.IsOfficial(url.Host) || !url.AbsolutePath.StartsWith("/assets/", StringComparison.Ordinal))
        {
            return url;
        }
        return new Uri($"{OriginText}{url.PathAndQuery}{url.Fragment}");
    }

    /// <summary>
    /// Strictly requires <c>https</c>, except when <c>GIZLET_MIRROR</c> uses <c>http://</c> and
    /// <paramref name="url"/> matches that exact <c>GIZLET_MIRROR</c> origin (scheme, host and port).
    /// </summary>
    public bool AllowsScheme(Uri? url)
    {
        if (url is null || !url.IsAbsoluteUri) return false;
        if (url.Scheme == Uri.UriSchemeHttps) return true;
        return url.Scheme == Uri.UriSchemeHttp && IsOverride && Origin.Scheme == Uri.UriSchemeHttp && IsSameOrigin(url);
    }

    public bool IsSameOrigin(Uri? url) =>
        url is not null && url.IsAbsoluteUri
        && string.Equals(url.Scheme, Origin.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(url.Host, Origin.Host, StringComparison.OrdinalIgnoreCase)
        && url.Port == Origin.Port;

    internal static string FormatOrigin(Uri origin) =>
        origin.GetComponents(UriComponents.SchemeAndServer, UriFormat.Unescaped).ToLowerInvariant();

    static bool IsValidHostName(string host)
    {
        var lower = host.ToLowerInvariant();
        if (lower.Length is 0 or > 253) return false;
        var labels = lower.Split('.');
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')
                || !label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
            {
                return false;
            }
        }
        return labels[^1].Any(char.IsAsciiLetter);
    }
}
