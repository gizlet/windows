namespace Gizlet.Core.Card;

/// <summary>
/// What every page showing one open card shares about it: a file copy, export or delete holds the
/// card (<see cref="Busy"/>), so nothing else is started on it meanwhile; a close asked for then
/// (<see cref="CloseWhenIdle"/>) follows the operation's end; and a close or eject already running is
/// awaited, never sent again.
/// </summary>
public sealed class CardSession(CardClient client)
{
    readonly Lock gate = new();
    int operations;
    bool closeWhenIdle;
    Task<CardCheck>? closing;
    Task? ejecting;

    public CardClient Client => client;

    /// <summary>
    /// The changes made to this card and not written yet. They belong to the open card, not to the page
    /// showing it, so a page built again (another language, theme or profile) takes them up as they were,
    /// with the updates downloaded for them.
    /// </summary>
    public CardEditor? Editor { get; set; }

    /// <summary>Gets what a close made when idle found, as nobody awaits it.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>A file operation is running.</summary>
    public bool Busy
    {
        get
        {
            lock (gate) return operations > 0;
        }
    }

    /// <summary>Raised when a file operation starts or ends.</summary>
    public event EventHandler? BusyChanged;

    /// <summary>Runs a file operation, holding the card until it ends; a close asked for meanwhile follows it.</summary>
    public async Task RunAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (gate) operations++;
        BusyChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            await work().ConfigureAwait(true);
        }
        finally
        {
            bool close;
            lock (gate)
            {
                operations--;
                close = operations == 0 && closeWhenIdle;
                if (close) closeWhenIdle = false;
            }
            BusyChanged?.Invoke(this, EventArgs.Empty);
            if (close) _ = CloseQuietlyAsync();
        }
    }

    /// <summary>Closes gizlet-card now, or, while a file operation runs, once it has ended.</summary>
    public void CloseWhenIdle()
    {
        lock (gate)
        {
            if (operations > 0)
            {
                closeWhenIdle = true;
                return;
            }
        }
        _ = CloseQuietlyAsync();
    }

    /// <summary>Drops a close <see cref="CloseWhenIdle"/> left for the end of a file operation.</summary>
    public void KeepOpen()
    {
        lock (gate) closeWhenIdle = false;
    }

    /// <summary>
    /// Closes gizlet-card: the filesystem is marked valid again and checked. A close already running is
    /// awaited, not sent again.
    /// </summary>
    public Task<CardCheck> CloseAsync()
    {
        lock (gate)
        {
            if (closing is { IsCompleted: false } running) return running;
            return closing = client.CloseAsync(CancellationToken.None);
        }
    }

    /// <summary>How long a card Windows cannot eject yet (a volume busy for a moment) is tried again before it is reported.</summary>
    public TimeSpan EjectPatience { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The wait between two tries of a busy eject.</summary>
    public TimeSpan EjectInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Ejects the card; an eject already running is awaited, not sent again. A card Windows cannot eject yet is
    /// tried again for <see cref="EjectPatience"/> before that is reported; any other failure is reported at once.
    /// </summary>
    public Task EjectAsync()
    {
        lock (gate)
        {
            if (ejecting is { IsCompleted: false } running) return running;
            return ejecting = EjectTryingAsync();
        }
    }

    async Task EjectTryingAsync()
    {
        var started = Environment.TickCount64;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await client.EjectAsync(CancellationToken.None).ConfigureAwait(false);
                if (attempt > 1) Log?.Invoke($"Card: ejected at try {attempt}.");
                return;
            }
            catch (CardToolException e) when (e.Code == CardToolException.NotEjected && !client.IsClosed
                && TimeSpan.FromMilliseconds(Environment.TickCount64 - started) + EjectInterval < EjectPatience)
            {
                Log?.Invoke($"Card: Windows could not eject the card yet (try {attempt}): {e.Message}; trying again.");
            }
            await Task.Delay(EjectInterval).ConfigureAwait(false);
        }
    }

    async Task CloseQuietlyAsync()
    {
        if (client.IsClosed) return;
        try
        {
            var check = await CloseAsync().ConfigureAwait(false);
            if (!check.Ok) Log?.Invoke($"Card: the data partition did not check clean: {string.Join("; ", check.Problems)}");
        }
        catch (Exception e) when (e is CardToolException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            Log?.Invoke($"Card: closing failed: {e.Message}");
        }
    }
}
