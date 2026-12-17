using System.Globalization;
using System.Text.RegularExpressions;
using Gizlet.Core.Publish;

namespace Gizlet.Core.Lan;

/// <summary>How one of the account's own LANs stands on this computer, in the order the page checks.</summary>
public enum LanRowKind
{
    /// <summary>Not hosted anywhere (as far as gizlet.io knows).</summary>
    NotHosted,

    /// <summary>gizlet.io has a host for it, and it is not this computer.</summary>
    Elsewhere,
    Starting,
    Hosting,
    Stopping,

    /// <summary>It could not start: <see cref="LanRowState.Code"/> says why.</summary>
    Failed,

    /// <summary>It stopped on its own: taken over, deleted, or the sign-in no longer valid.</summary>
    Ended,
}

/// <summary>What to say about a host that failed or ended.</summary>
public enum LanFailureKind
{
    Conflict,
    Port,
    Tun,
    Auth,
    NotFound,
    Network,
    TakenOver,
    Deleted,
    NoNet,
    Generic,
}

/// <summary>An owned LAN's row: how it is hosted, where, and how many devices are on it.</summary>
/// <param name="Net">Its subnet number on this computer: the host's, else the one kept for it.</param>
/// <param name="Busy">A start not answered yet, or a host still stopping: the switch waits.</param>
public sealed record LanRowState(LanRowKind Kind, int? Net, int Devices = 0, string? Code = null, string? Message = null, int Port = 0, bool Busy = false)
{
    /// <summary>The hosting switch: on while it starts or runs here.</summary>
    public bool SwitchOn => Kind is LanRowKind.Starting or LanRowKind.Hosting;

    /// <summary>It runs here: its status page opens.</summary>
    public bool HostedHere => Kind == LanRowKind.Hosting;

    public LanFailureKind Failure => LanView.FailureOf(Code);
}

public enum LanWaitingKind
{
    /// <summary>Someone invited this account: accept or decline.</summary>
    Invite,

    /// <summary>Someone asked to join a LAN this account owns: approve or reject.</summary>
    Request,
}

/// <summary>Something waiting for this account in "Waiting for you".</summary>
/// <param name="Who">The inviter's handle, or the handle of who asked to join.</param>
/// <param name="UserId">Who asked to join, for <see cref="LanWaitingKind.Request"/>.</param>
public sealed record LanWaiting(LanWaitingKind Kind, string GatewayId, string GatewayName, string Who, string? UserId = null);

/// <summary>A LAN of someone else's in "LANs I joined": a member, or a request still waiting.</summary>
public sealed record LanJoined(string GatewayId, string Name, string Owner, bool Online, bool Pending);

/// <summary>What can be done about a member in the Members sheet.</summary>
public enum LanMemberAction
{
    Kick,
    Approve,
    Reject,
    RevokeInvite,
    Reinvite,
}

/// <summary>What the Virtual LAN page shows, worked out from gizlet.io's lists and this computer's hosts.</summary>
public static partial class LanView
{
    /// <summary>
    /// An owned LAN's row. A start not answered yet comes first, then a host the daemon runs, then a start
    /// refused here, then how its host failed or ended; otherwise gizlet.io saying it is online means another
    /// computer hosts it, unless that is this computer's host that just stopped (<paramref name="onlineStale"/>).
    /// </summary>
    public static LanRowState Row(GatewaySummary gateway, LanHost? host, bool requesting, LanHostFailure? failure, int? keptNet,
        LanHostStatus? status, bool onlineStale = false)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        var net = host is { Net: > 0 } ? host.Net : keptNet;
        if (requesting) return new LanRowState(LanRowKind.Starting, net, Busy: true);
        if (host is { IsLive: true })
        {
            return host.State switch
            {
                LanHost.Running => new LanRowState(LanRowKind.Hosting, net, status?.Peers.Count ?? 0),
                LanHost.Starting => new LanRowState(LanRowKind.Starting, net),
                _ => new LanRowState(LanRowKind.Stopping, net, Busy: true),
            };
        }
        if (failure is not null) return new LanRowState(LanRowKind.Failed, keptNet, Code: failure.Code, Message: failure.Message);
        if (host is { State: LanHost.Failed })
        {
            return new LanRowState(LanRowKind.Failed, net, Code: host.Code, Message: host.Message, Port: FailedPort(host));
        }
        if (host is { State: LanHost.Ended }) return new LanRowState(LanRowKind.Ended, net, Code: host.Code, Message: host.Message);
        if (gateway.Online && !onlineStale) return new LanRowState(LanRowKind.Elsewhere, keptNet);
        return new LanRowState(LanRowKind.NotHosted, keptNet);
    }

    /// <summary>What to say about a failed or ended host's code.</summary>
    public static LanFailureKind FailureOf(string? code) => code switch
    {
        "host_conflict" => LanFailureKind.Conflict,
        "port_in_use" => LanFailureKind.Port,
        "tun_failed" => LanFailureKind.Tun,
        "unauthorized" => LanFailureKind.Auth,
        "not_found" => LanFailureKind.NotFound,
        "network" => LanFailureKind.Network,
        "taken_over" => LanFailureKind.TakenOver,
        "gateway_deleted" => LanFailureKind.Deleted,
        LanHostFailure.NoNet => LanFailureKind.NoNet,
        _ => LanFailureKind.Generic,
    };

    /// <summary>
    /// The port a <c>port_in_use</c> failure is about: the status page's (<c>127.0.0.1:7781 is used…</c>) or the
    /// UDP port (<c>UDP 51822: …</c>) its message names, else the host's UDP port.
    /// </summary>
    public static int FailedPort(LanHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.Message is { } message && PortInMessage().Match(message) is { Success: true } match
            && int.TryParse(match.Groups["port"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535)
        {
            return port;
        }
        return host.UdpPort > 0 ? host.UdpPort : LanNets.IsValid(host.Net) ? LanNets.UdpPort(host.Net) : 0;
    }

    [GeneratedRegex(@"(?:127\.0\.0\.1:|UDP )(?<port>[0-9]{1,5})\b")]
    private static partial Regex PortInMessage();

    /// <summary>The LANs this account owns, oldest first, so a row stays where it is while it is hosted or not.</summary>
    public static IReadOnlyList<GatewaySummary> Owned(MyGateways list)
    {
        ArgumentNullException.ThrowIfNull(list);
        return list.Gateways.Where(gateway => gateway.IsAdmin)
            .OrderBy(gateway => gateway.CreatedAt ?? DateTimeOffset.MaxValue).ThenBy(gateway => gateway.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Other people's LANs this account is in, then the requests to join it sent.</summary>
    public static IReadOnlyList<LanJoined> Joined(MyGateways list)
    {
        ArgumentNullException.ThrowIfNull(list);
        var joined = list.Gateways.Where(gateway => !gateway.IsAdmin)
            .Select(gateway => new LanJoined(gateway.Id, gateway.Name, gateway.Owner, gateway.Online, Pending: false));
        var asked = list.Applications.Select(request => new LanJoined(request.GatewayId, request.GatewayName, request.Owner, Online: false, Pending: true));
        return [.. joined, .. asked];
    }

    /// <summary>
    /// The invites this account has, then the requests to join its LANs (read from each LAN's members, for those
    /// gizlet.io says have some waiting).
    /// </summary>
    public static IReadOnlyList<LanWaiting> Waiting(MyGateways list, IReadOnlyDictionary<string, GatewayMembers> members)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(members);
        var waiting = list.Invites.Select(invite => new LanWaiting(LanWaitingKind.Invite, invite.GatewayId, invite.GatewayName, invite.From)).ToList();
        foreach (var gateway in Owned(list))
        {
            if (gateway.PendingCount <= 0 || !members.TryGetValue(gateway.Id, out var read)) continue;
            foreach (var member in read.Members.Where(member => member.Status == GatewayMember.PendingAdmin))
            {
                waiting.Add(new LanWaiting(LanWaitingKind.Request, gateway.Id, gateway.Name, member.Shown, member.UserId));
            }
        }
        return waiting;
    }

    /// <summary>The LANs whose requests to join "Waiting for you" lists: owned ones with some waiting.</summary>
    public static IReadOnlyList<string> WithRequests(MyGateways list) =>
        [.. Owned(list).Where(gateway => gateway.PendingCount > 0).Select(gateway => gateway.Id)];

    /// <summary>
    /// The LANs whose members are read with every list: the account's own with requests to join waiting, for "Waiting
    /// for you", and those whose Members sheet is open (<paramref name="open"/>), so what a sheet offers follows what
    /// happened meanwhile, such as an invite accepted. In the order of <see cref="Owned"/>.
    /// </summary>
    public static IReadOnlyList<string> MembersToRead(MyGateways list, IEnumerable<string> open)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(open);
        var sheets = open.ToHashSet(StringComparer.Ordinal);
        return [.. Owned(list).Where(gateway => gateway.PendingCount > 0 || sheets.Contains(gateway.Id)).Select(gateway => gateway.Id)];
    }

    /// <summary>The Members sheet's order: admins, members, requests, invites, then those removed.</summary>
    public static IReadOnlyList<GatewayMember> MemberOrder(IEnumerable<GatewayMember> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        return members.OrderBy(member => member switch
        {
            { IsAdmin: true, Status: GatewayMember.Active } => 0,
            { Status: GatewayMember.Active } => 1,
            { Status: GatewayMember.PendingAdmin } => 2,
            { Status: GatewayMember.PendingUser } => 3,
            _ => 4,
        }).ThenBy(member => member.CreatedAt ?? DateTimeOffset.MaxValue).ToList();
    }

    /// <summary>
    /// What an admin can do about <paramref name="member"/>: remove an active member, approve or reject a request,
    /// cancel an invite, invite someone removed again (by their handle). Nothing about an admin or oneself.
    /// </summary>
    public static IReadOnlyList<LanMemberAction> Actions(GatewayMember member, string? myUserId)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (member.IsAdmin || member.UserId == myUserId) return [];
        return member.Status switch
        {
            GatewayMember.Active => [LanMemberAction.Kick],
            GatewayMember.PendingAdmin => [LanMemberAction.Reject, LanMemberAction.Approve],
            GatewayMember.PendingUser => [LanMemberAction.RevokeInvite],
            GatewayMember.Kicked when member.Handle is { Length: > 0 } => [LanMemberAction.Reinvite],
            _ => [],
        };
    }

    /// <summary>Whether one of <paramref name="member"/>'s devices is on the LAN this computer hosts.</summary>
    public static bool DeviceOnline(GatewayMember member, LanHostStatus? status) =>
        member is not null && status is not null && status.Peers.Any(peer => peer.UserId is { Length: > 0 } id && id == member.UserId);

    /// <summary>The summary line: LANs hosted here and devices on them.</summary>
    public static (int Lans, int Devices) Hosting(IEnumerable<LanRowState> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var hosting = rows.Where(row => row.HostedHere).ToList();
        return (hosting.Count, hosting.Sum(row => row.Devices));
    }
}
