using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gizlet.Core.Publish;

/// <summary><c>GET /api/v1/me/gateways</c>: the account's Virtual LANs, the invites it has and the requests it sent.</summary>
public sealed record MyGateways
{
    public List<GatewaySummary> Gateways { get; init; } = [];

    /// <summary>Someone invited this account.</summary>
    public List<GatewayInvite> Invites { get; init; } = [];

    /// <summary>This account asked to join with a join code, not approved yet.</summary>
    public List<GatewayApplication> Applications { get; init; } = [];
}

/// <summary>A Virtual LAN the account is in: its own (<see cref="IsAdmin"/>) or someone else's.</summary>
public sealed record GatewaySummary
{
    public const string Admin = "admin";
    public const string Member = "member";

    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string OwnerUserId { get; init; } = "";
    public string? OwnerHandle { get; init; }
    public string OwnerName { get; init; } = "";

    /// <summary><see cref="Admin"/> or <see cref="Member"/>.</summary>
    public string Role { get; init; } = "";
    public string Status { get; init; } = "";

    /// <summary>Only for admins.</summary>
    public string? JoinCode { get; init; }

    /// <summary>Whether people may ask to join with the join code.</summary>
    public bool AcceptApplies { get; init; }
    public int MaxDevices { get; init; }
    public int Rev { get; init; }
    public bool Shared { get; init; }
    public int MemberCount { get; init; }

    /// <summary>Requests to join waiting for an admin; only for admins.</summary>
    public int PendingCount { get; init; }

    /// <summary>Some computer sent a host heartbeat in the last 120 seconds.</summary>
    public bool Online { get; init; }
    public DateTimeOffset? HostSeenAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonIgnore]
    public bool IsAdmin => Role == Admin;

    /// <summary>Its owner's handle, else name.</summary>
    [JsonIgnore]
    public string Owner => OwnerHandle is { Length: > 0 } handle ? handle : OwnerName;
}

/// <summary>An invite to this account, waiting for it to accept or decline.</summary>
public sealed record GatewayInvite
{
    public string GatewayId { get; init; } = "";
    public string GatewayName { get; init; } = "";
    public string OwnerUserId { get; init; } = "";
    public string? OwnerHandle { get; init; }
    public string OwnerName { get; init; } = "";
    public string? InvitedByHandle { get; init; }
    public string? InvitedByName { get; init; }
    public bool Online { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Who invited: their handle, else the owner's handle, else a name.</summary>
    [JsonIgnore]
    public string From => InvitedByHandle is { Length: > 0 } by ? by
        : OwnerHandle is { Length: > 0 } owner ? owner
        : InvitedByName is { Length: > 0 } name ? name : OwnerName;
}

/// <summary>A request this account sent with a join code, waiting for the owner.</summary>
public sealed record GatewayApplication
{
    public string GatewayId { get; init; } = "";
    public string GatewayName { get; init; } = "";
    public string OwnerUserId { get; init; } = "";
    public string? OwnerHandle { get; init; }
    public string OwnerName { get; init; } = "";
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonIgnore]
    public string Owner => OwnerHandle is { Length: > 0 } handle ? handle : OwnerName;
}

/// <summary><c>GET /api/v1/gateways/{id}/members</c>, for admins.</summary>
public sealed record GatewayMembers
{
    public string GatewayId { get; init; } = "";
    public int Rev { get; init; }
    public List<GatewayMember> Members { get; init; } = [];
}

/// <summary>A member of a LAN, or someone on the way in or out.</summary>
public sealed record GatewayMember
{
    /// <summary>Asked to join with the join code: an admin approves or rejects.</summary>
    public const string PendingAdmin = "pending_admin";

    /// <summary>Invited: they accept or decline, or an admin cancels the invite.</summary>
    public const string PendingUser = "pending_user";
    public const string Active = "active";

    /// <summary>Removed by an admin: kept so they cannot ask again, and can be invited again.</summary>
    public const string Kicked = "kicked";

    public string UserId { get; init; } = "";
    public string? Handle { get; init; }
    public string Name { get; init; } = "";
    public string Role { get; init; } = "";
    public string Status { get; init; } = "";
    public string? InvitedBy { get; init; }
    public string? InvitedByHandle { get; init; }
    public DateTimeOffset? KickedAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonIgnore]
    public bool IsAdmin => Role == GatewaySummary.Admin;

    /// <summary>Their handle, else their name.</summary>
    [JsonIgnore]
    public string Shown => Handle is { Length: > 0 } handle ? handle : Name;
}

/// <summary><c>POST /api/v1/gateways/apply</c>: joined at once (invited already), or waiting for the owner.</summary>
public sealed record GatewayJoin
{
    public string GatewayId { get; init; } = "";
    public string GatewayName { get; init; } = "";

    /// <summary><c>active</c> or <c>pending_admin</c>.</summary>
    public string Status { get; init; } = "";

    [JsonIgnore]
    public bool Joined => Status == GatewayMember.Active;
}

/// <summary><c>POST /api/v1/gateways/{id}/invite</c>: invited, or a member at once when they had asked to join.</summary>
public sealed record GatewayInvited
{
    public string GatewayId { get; init; } = "";
    public string UserId { get; init; } = "";
    public string? Handle { get; init; }
    public string Name { get; init; } = "";
    public string Role { get; init; } = "";
    public string Status { get; init; } = "";
    public int Rev { get; init; }
}

/// <summary><c>DELETE /api/v1/gateways/{id}/members/{userId}</c>: an active member is <c>kicked</c>, anyone else <c>removed</c>.</summary>
public sealed record GatewayRemoval
{
    public string Action { get; init; } = "";
    public int Rev { get; init; }
}

/// <summary><c>PATCH /api/v1/gateways/{id}</c>: only what is set changes.</summary>
public sealed record GatewayChange
{
    public string? Name { get; init; }
    public bool? AcceptApplies { get; init; }
    public int? MaxDevices { get; init; }
    public bool? ResetJoinCode { get; init; }
}

/// <summary>The gateway API's own error codes.</summary>
public static class GatewayErrors
{
    public const string BadName = "bad_name";
    public const string TooManyGateways = "too_many_gateways";
    public const string BadJoinCode = "bad_join_code";
    public const string Kicked = "kicked";
    public const string AppliesClosed = "applies_closed";
    public const string AlreadyMember = "already_member";
    public const string AlreadyPending = "already_pending";
    public const string BadHandle = "bad_handle";
    public const string UserNotFound = "user_not_found";
    public const string SelfInvite = "self_invite";
    public const string AlreadyInvited = "already_invited";
    public const string OwnerCannotLeave = "owner_cannot_leave";
    /// <summary>A removal given the status the caller saw found another: nothing was removed.</summary>
    public const string StatusChanged = "status_changed";
}

/// <summary>What the gateway API accepts, checked before asking it.</summary>
public static partial class GatewayInput
{
    public const int MaxNameLength = 48;
    public const int MaxGatewaysPerAccount = 16;
    public const int MinDevices = 2;
    public const int MaxDevices = 253;

    /// <summary>A name as gizlet.io keeps it: control characters as spaces, runs of space as one, trimmed.</summary>
    public static string CleanName(string? name) => Spaces().Replace(ControlCharacters().Replace(name ?? "", " "), " ").Trim();

    /// <summary>1 to 48 characters once cleaned.</summary>
    public static bool IsName(string? name) => CleanName(name).EnumerateRunes().Count() is >= 1 and <= MaxNameLength;

    public static bool IsMaxDevices(int devices) => devices is >= MinDevices and <= MaxDevices;

    /// <summary>A join code as typed, upper-cased; null unless 4 to 32 letters, digits and hyphens.</summary>
    public static string? JoinCode(string? text)
    {
        var code = (text ?? "").Trim().ToUpperInvariant();
        return JoinCodePattern().IsMatch(code) ? code : null;
    }

    /// <summary>A handle as typed, without its <c>@</c>; null when empty or longer than 39 characters.</summary>
    public static string? Handle(string? text)
    {
        var handle = (text ?? "").Trim().TrimStart('@');
        return handle.Length is >= 1 and <= 39 ? handle : null;
    }

    [GeneratedRegex(@"[\u0000-\u001f\u007f]")]
    private static partial Regex ControlCharacters();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex("^[A-Z0-9-]{4,32}$")]
    private static partial Regex JoinCodePattern();
}
