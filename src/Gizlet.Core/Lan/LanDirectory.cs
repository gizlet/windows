using Gizlet.Core.Publish;

namespace Gizlet.Core.Lan;

/// <summary>
/// The account's LANs as the Virtual LAN page reads them from gizlet.io: the list, and the members of the account's
/// own LANs the page shows, those with requests to join waiting ("Waiting for you") and those whose Members sheet is
/// open. An open sheet's members are read again with every list, so what each of its rows offers follows what happened
/// meanwhile, such as an invite accepted. Of the reads of one LAN's members, the one asked for last is kept, whatever
/// order they answer in; nothing read for one sign-in is kept after <see cref="Clear"/>. Thread-safe.
/// </summary>
public sealed class LanDirectory
{
    readonly Lock gate = new();
    readonly Dictionary<string, int> sheets = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> keptFrom = new(StringComparer.Ordinal);
    long asked;
    long cleared;
    long refreshing;
    MyGateways? list;

    // Replaced whole, never changed once published, so readers need no lock.
    Dictionary<string, GatewayMembers> members = new(StringComparer.Ordinal);

    /// <summary>The account's LANs, the invites it has and the requests to join it sent; null until read.</summary>
    public MyGateways? List
    {
        get
        {
            lock (gate) return list;
        }
    }

    /// <summary>The members read for the LANs the page shows them for, by gateway id.</summary>
    public IReadOnlyDictionary<string, GatewayMembers> Members => Volatile.Read(ref members);

    /// <summary>A LAN's Members sheet opened: its members are read with every list until it closes.</summary>
    public void OpenMembers(string gatewayId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gatewayId);
        lock (gate) sheets[gatewayId] = sheets.GetValueOrDefault(gatewayId) + 1;
    }

    /// <summary>A LAN's Members sheet closed.</summary>
    public void CloseMembers(string gatewayId)
    {
        ArgumentException.ThrowIfNullOrEmpty(gatewayId);
        lock (gate)
        {
            if (sheets.GetValueOrDefault(gatewayId) > 1) sheets[gatewayId]--;
            else sheets.Remove(gatewayId);
        }
    }

    /// <summary>
    /// Reads the list, then the members of the LANs that need them (<see cref="LanView.MembersToRead"/>). Members that
    /// cannot be read now keep what was read before; those of LANs no longer shown are dropped. A token gizlet.io no
    /// longer takes fails the whole read.
    /// </summary>
    /// <returns>
    /// False when a later read of the list began meanwhile, or the sign-in changed (<see cref="Clear"/>): this list is
    /// not kept then.
    /// </returns>
    public async Task<bool> RefreshAsync(PublishClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        long mine;
        lock (gate) mine = refreshing = ++asked;
        var read = await client.GatewaysAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string> needed;
        lock (gate)
        {
            if (refreshing != mine) return false;
            needed = LanView.MembersToRead(read, sheets.Keys);
        }
        foreach (var id in needed)
        {
            try
            {
                await MembersAsync(client, id, cancellationToken).ConfigureAwait(false);
            }
            catch (PublishException e) when (e.Status != 401 && e.Code != PublishErrors.Unauthorized)
            {
                // Read again with the next list; what was read before shows meanwhile.
            }
        }
        lock (gate)
        {
            if (refreshing != mine) return false;
            list = read;
            // Only what the page shows now: a sheet opened meanwhile keeps the members it read.
            var shown = LanView.MembersToRead(read, sheets.Keys).ToHashSet(StringComparer.Ordinal);
            if (members.Keys.Any(id => !shown.Contains(id))) members = members.Where(pair => shown.Contains(pair.Key)).ToDictionary(StringComparer.Ordinal);
            return true;
        }
    }

    /// <summary>
    /// Reads a LAN's members, as its Members sheet does when it opens and after each change made from it. They are
    /// kept unless a read asked for after this one has answered already.
    /// </summary>
    /// <returns>The newest members known: this read's, or that later read's.</returns>
    public async Task<GatewayMembers> MembersAsync(PublishClient client, string gatewayId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(gatewayId);
        long ticket;
        lock (gate) ticket = ++asked;
        var read = await client.GatewayMembersAsync(gatewayId, cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            // Asked for before the sign-in changed: it is the other account's.
            if (ticket <= cleared) return read;
            if (keptFrom.GetValueOrDefault(gatewayId) > ticket) return members.GetValueOrDefault(gatewayId) ?? read;
            keptFrom[gatewayId] = ticket;
            members = new Dictionary<string, GatewayMembers>(members, StringComparer.Ordinal) { [gatewayId] = read };
            return read;
        }
    }

    /// <summary>
    /// Removes <paramref name="userId"/> from one of the account's LANs only while they are still
    /// <paramref name="status"/>, read again first: a request is rejected only while it waits, an invite cancelled only
    /// while nobody has accepted it, a member removed only while they are one. Someone who joined meanwhile is not
    /// removed by a button that was for their request or invite: removing a member is confirmed first.
    /// </summary>
    /// <returns>False, with nothing removed, when their status changed; the members read show how.</returns>
    public async Task<bool> RemoveIfAsync(PublishClient client, string gatewayId, string userId, string status, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(status);
        var now = await MembersAsync(client, gatewayId, cancellationToken).ConfigureAwait(false);
        if (now.Members.FirstOrDefault(member => member.UserId == userId) is not { } found || found.Status != status) return false;
        await client.RemoveGatewayMemberAsync(gatewayId, userId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Another sign-in: the list and the members go, and nothing of the reads still on their way is kept.</summary>
    public void Clear()
    {
        lock (gate)
        {
            cleared = refreshing = ++asked;
            list = null;
            members = new Dictionary<string, GatewayMembers>(StringComparer.Ordinal);
            keptFrom.Clear();
        }
    }
}
