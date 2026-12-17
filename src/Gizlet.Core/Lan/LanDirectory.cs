using Gizlet.Core.Publish;

namespace Gizlet.Core.Lan;

/// <summary>
/// The account's LANs as the Virtual LAN page reads them from gizlet.io: the list, and the members of the account's
/// own LANs the page shows, those with requests to join waiting ("Waiting for you") and those whose Members sheet is
/// open. An open sheet's members are read again with every list, so what each of its rows offers follows what happened
/// meanwhile, such as an invite accepted. Of the reads of one LAN's members, the one asked for last is kept, whatever
/// order they answer in; nothing read for one sign-in is kept after <see cref="Clear"/>. The list shows as soon as it
/// is read, and the members as each answers (<see cref="Changed"/>); each request to gizlet.io gets a time limit, so
/// one that stalls holds nothing up for long. Thread-safe.
/// </summary>
public sealed class LanDirectory
{
    /// <summary>How long one request to gizlet.io may take, unless given otherwise.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    readonly Lock gate = new();
    readonly TimeSpan timeout;
    readonly Dictionary<string, int> sheets = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> keptFrom = new(StringComparer.Ordinal);
    long asked;
    long cleared;
    long refreshing;
    MyGateways? list;
    // The read of the list running now answers `current`; calls made while it runs wait for the read after it, `next`.
    TaskCompletionSource<bool>? current;
    TaskCompletionSource<bool>? next;

    // Replaced whole, never changed once published, so readers need no lock.
    Dictionary<string, GatewayMembers> members = new(StringComparer.Ordinal);

    public LanDirectory()
        : this(DefaultTimeout)
    {
    }

    /// <param name="timeout">
    /// How long one request to gizlet.io may take: a list slower than that fails as a network error, and a LAN's
    /// members slower than that keep what was read before.
    /// </param>
    public LanDirectory(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        this.timeout = timeout;
    }

    /// <summary>The list or the members read changed; raised on the thread that read them, outside the lock.</summary>
    public event EventHandler? Changed;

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
    /// Reads the list, then the members of the LANs that need them (<see cref="LanView.MembersToRead"/>). One read
    /// runs at a time. A call made while one runs waits for the read after it, which sees what changed meanwhile, and
    /// every call made during one read shares that next read. So each call is answered by a read begun after it, and a
    /// read slower than the page's timer still answers its own calls, shows, and fails visibly, rather than being
    /// overtaken. Members that cannot be read now keep what was read before; those of LANs no longer shown are dropped.
    /// A token gizlet.io no longer takes fails the whole read.
    /// </summary>
    /// <param name="client">
    /// The client for each read, made as it begins, so a read after a sign-in change is that sign-in's; null when there
    /// is no sign-in, which reads nothing.
    /// </param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>
    /// False when the sign-in changed (<see cref="Clear"/>) during the read, or there was no client for it: that list
    /// is not kept.
    /// </returns>
    public Task<bool> RefreshAsync(Func<PublishClient?> client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        TaskCompletionSource<bool> first;
        lock (gate)
        {
            if (current is not null)
            {
                next ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return next.Task;
            }
            first = current = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = ReadWhileAskedAsync(first, client, cancellationToken);
        return first.Task;
    }

    /// <inheritdoc cref="RefreshAsync(Func{PublishClient?}, CancellationToken)"/>
    public Task<bool> RefreshAsync(PublishClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        return RefreshAsync(() => client, cancellationToken);
    }

    /// <summary>
    /// Reads the list for the calls <paramref name="answering"/> stands for, answers them, then reads again for those
    /// that called meanwhile, until nobody did.
    /// </summary>
    async Task ReadWhileAskedAsync(TaskCompletionSource<bool> answering, Func<PublishClient?> client, CancellationToken cancellationToken)
    {
        while (true)
        {
            var kept = false;
            Exception? failed = null;
            try
            {
                kept = client() is { } now && await ReadOnceAsync(now, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                failed = e;
            }
            TaskCompletionSource<bool>? following;
            lock (gate)
            {
                following = next;
                next = null;
                current = following;
            }
            if (failed is not null) answering.SetException(failed);
            else answering.SetResult(kept);
            if (following is null) return;
            answering = following;
        }
    }

    /// <summary>One read of the list and the members it needs; false when the sign-in changed meanwhile.</summary>
    async Task<bool> ReadOnceAsync(PublishClient client, CancellationToken cancellationToken)
    {
        long mine;
        lock (gate) mine = refreshing = ++asked;
        var read = await WithinAsync(limit => client.GatewaysAsync(limit), cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string> needed;
        lock (gate)
        {
            if (refreshing != mine) return false;
            // The list shows now, however long its members take.
            list = read;
            needed = LanView.MembersToRead(read, sheets.Keys);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        foreach (var id in needed)
        {
            long ticket;
            lock (gate)
            {
                // Signed out meanwhile: this client is the other account's, so nothing more is read with it.
                if (refreshing != mine) return false;
                ticket = ++asked;
            }
            try
            {
                await ReadMembersAsync(client, id, ticket, cancellationToken).ConfigureAwait(false);
            }
            catch (PublishException e) when (e.Status != 401 && e.Code != PublishErrors.Unauthorized)
            {
                // Read again with the next list (one that took too long, too); what was read before shows meanwhile.
            }
        }
        lock (gate)
        {
            if (refreshing != mine) return false;
            // Only what the page shows now: a sheet opened meanwhile keeps the members it read.
            var shown = LanView.MembersToRead(read, sheets.Keys).ToHashSet(StringComparer.Ordinal);
            if (!members.Keys.Any(id => !shown.Contains(id))) return true;
            members = members.Where(pair => shown.Contains(pair.Key)).ToDictionary(StringComparer.Ordinal);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>One request to gizlet.io, failed as a network error when it takes longer than the time limit.</summary>
    async Task<T> WithinAsync<T>(Func<CancellationToken, Task<T>> request, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await request(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PublishException(0, PublishErrors.Network, $"gizlet.io did not answer within {timeout.TotalSeconds:0.#} s", inner: e);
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
        return await ReadMembersAsync(client, gatewayId, ticket, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A read of a LAN's members asked for as <paramref name="ticket"/>, kept as <see cref="MembersAsync"/> says.</summary>
    async Task<GatewayMembers> ReadMembersAsync(PublishClient client, string gatewayId, long ticket, CancellationToken cancellationToken)
    {
        var read = await WithinAsync(limit => client.GatewayMembersAsync(gatewayId, limit), cancellationToken).ConfigureAwait(false);
        lock (gate)
        {
            // Asked for before the sign-in changed: it is the other account's.
            if (ticket <= cleared) return read;
            if (keptFrom.GetValueOrDefault(gatewayId) > ticket) return members.GetValueOrDefault(gatewayId) ?? read;
            keptFrom[gatewayId] = ticket;
            members = new Dictionary<string, GatewayMembers>(members, StringComparer.Ordinal) { [gatewayId] = read };
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return read;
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
        try
        {
            // gizlet.io checks the status again with the removal itself, for a change in the moment since the read.
            await client.RemoveGatewayMemberAsync(gatewayId, userId, status, cancellationToken).ConfigureAwait(false);
        }
        catch (PublishException e) when (e.Code is GatewayErrors.StatusChanged or PublishErrors.NotFound)
        {
            // Changed, or gone, in that moment: the members read again show how.
            await MembersAsync(client, gatewayId, cancellationToken).ConfigureAwait(false);
            return false;
        }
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
