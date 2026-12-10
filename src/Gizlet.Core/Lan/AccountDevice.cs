using System.Net;
using System.Net.Sockets;

namespace Gizlet.Core.Lan;

/// <summary>
/// A device signed in to the gizlet.io account through the device flow, as <c>GET /api/v1/me/devices</c>
/// lists it. A handheld (<c>gizlet-os</c>) whose Gizlet OS has Wi-Fi access says how to reach it in
/// <see cref="Lan"/>; one that does not runs an older Gizlet OS.
/// </summary>
public sealed record AccountDevice
{
    /// <summary>The client handhelds sign in as.</summary>
    public const string HandheldClient = "gizlet-os";

    /// <summary>Its session's id: what the account page and the ticket request name it by.</summary>
    public string Id { get; init; } = "";
    public string ClientId { get; init; } = "";

    /// <summary>The handheld's hostname, such as <c>gizlet-a1b2</c>.</summary>
    public string? Name { get; init; }
    public string? Model { get; init; }
    public string? OsVersion { get; init; }
    public string? UserAgent { get; init; }
    public DateTimeOffset? SignedInAt { get; init; }
    public DateTimeOffset? LastActiveAt { get; init; }
    public LanInfo? Lan { get; init; }

    public bool IsHandheld => ClientId == HandheldClient;

    /// <summary>What it is called here: its name, else its model, else its id.</summary>
    public string Shown => Name is { Length: > 0 } name ? name : Model is { Length: > 0 } model ? model : Id;

    /// <summary>Its Wi-Fi access, when it reported a well-formed one.</summary>
    public LanInfo? ValidLan => Lan is { } lan && LanKey.IsKey(lan.Key) ? lan : null;
}

/// <summary>How a handheld said it can be reached: its LAN key, hostname, addresses, and whether Wi-Fi access is on.</summary>
public sealed record LanInfo
{
    /// <summary>Lower-case hex SHA-256 of its LAN certificate's SubjectPublicKeyInfo.</summary>
    public string Key { get; init; } = "";

    /// <summary>Its hostname, without <c>.local</c>.</summary>
    public string Host { get; init; } = "";
    public List<string> Addresses { get; init; } = [];
    public bool Access { get; init; }

    /// <summary>The reported addresses this PC can try: IPv4, and IPv6 that is not link-local.</summary>
    public IReadOnlyList<IPAddress> Reachable() => Addresses
        .Select(text => IPAddress.TryParse(text, out var address) ? address : null)
        .OfType<IPAddress>()
        .Where(address => address.AddressFamily == AddressFamily.InterNetwork
            || address.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal && address.ScopeId == 0)
        .Distinct()
        .ToList();
}

/// <summary>Where a handheld was looked for, and what answered.</summary>
public enum PresenceKind
{
    /// <summary>Nothing answered at any address it could be at.</summary>
    Absent,

    /// <summary>It answered, with the key gizlet.io recorded for it.</summary>
    Found,

    /// <summary>Something answered at one of its addresses with another key, and nothing with its own.</summary>
    Mismatch,
}

/// <summary>What looking for one handheld found: where it is, or what answered in its place.</summary>
/// <param name="Presented">For <see cref="PresenceKind.Mismatch"/>, the key that answered.</param>
public sealed record HandheldPresence(PresenceKind Kind, IPAddress? Address = null, string? Presented = null)
{
    public static HandheldPresence Absent { get; } = new(PresenceKind.Absent);
}

/// <summary>How a handheld of the account shows in the list.</summary>
public enum HandheldState
{
    /// <summary>Its Gizlet OS predates Wi-Fi access: it reported no <c>lan</c>.</summary>
    NeedsUpdate,

    /// <summary>Wi-Fi access is turned off on the handheld.</summary>
    AccessOff,

    /// <summary>Being looked for on this network.</summary>
    Searching,

    /// <summary>On this network, with the key gizlet.io recorded.</summary>
    OnNetwork,

    /// <summary>Not found on this network.</summary>
    NotOnNetwork,

    /// <summary>Something at its address answers with another key: nothing is sent to it.</summary>
    Mismatch,
}

public static class HandheldStates
{
    /// <summary>
    /// A handheld's state: <see cref="HandheldState.NeedsUpdate"/> without a <c>lan</c>,
    /// <see cref="HandheldState.AccessOff"/> while it is off, else what looking for it found
    /// (<paramref name="presence"/> null while it is being looked for).
    /// </summary>
    public static HandheldState Of(AccountDevice device, HandheldPresence? presence)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.ValidLan is not { } lan) return HandheldState.NeedsUpdate;
        if (!lan.Access) return HandheldState.AccessOff;
        return presence?.Kind switch
        {
            null => HandheldState.Searching,
            PresenceKind.Found => HandheldState.OnNetwork,
            PresenceKind.Mismatch => HandheldState.Mismatch,
            _ => HandheldState.NotOnNetwork,
        };
    }

    /// <summary>The account's handhelds, those that can be reached first, then by name.</summary>
    public static IReadOnlyList<AccountDevice> Handhelds(IEnumerable<AccountDevice> devices) =>
        devices.Where(d => d.IsHandheld && d.Id.Length > 0)
            .OrderBy(d => d.ValidLan is null ? 2 : d.ValidLan.Access ? 0 : 1)
            .ThenBy(d => d.Shown, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
}
