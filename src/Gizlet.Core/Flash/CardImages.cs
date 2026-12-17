namespace Gizlet.Core.Flash;

/// <summary>Where the TF card page's images come from: the Gizlet site's newest release and this PC's cache.</summary>
public interface ICardImageSource
{
    /// <summary>When the newest release was last found.</summary>
    DateTimeOffset? CheckedAt { get; }

    /// <summary>Why the last release check failed; null after one that reached the site.</summary>
    string? ReleaseError { get; }

    /// <summary>Asks the site for the newest release, waiting for a check already running.</summary>
    Task CheckReleaseAsync();

    /// <summary>The newest release's tag for the board, when the release has an image for it.</summary>
    string? Newest(string board);

    /// <summary>The release of the board's image on this PC.</summary>
    string? Cached(string board);

    /// <summary>Whether the release's system update for the board's image is on this PC, or the release has none.</summary>
    bool HasSystem(string board, string tag);

    /// <summary>The board's download running now.</summary>
    CardImageTransfer? Transfer(string board);

    /// <summary>Why the board's last download failed.</summary>
    string? Failure(string board);

    /// <summary>Downloads the board's newest image and its release's system update, checked; false when it failed (<see cref="Failure"/>).</summary>
    Task<bool> DownloadImageAsync(string board);

    /// <summary>Downloads the system update of the board's image's release, which is the newest; false when it failed.</summary>
    Task<bool> DownloadSystemAsync(string board);
}

/// <summary>
/// The TF card page's Gizlet OS image, brought to the newest release on the Gizlet site by itself: when
/// a card is selected or opened and when Erase and write shows, it asks the site (reusing an answer
/// under a minute old) and downloads what is missing or older, through the same checked download as
/// Updates, the image and then its release's Runtime and Launcher. One refresh runs at a time; another
/// waits for it. Offline, the image on this PC stays in use, <see cref="Status"/> says so, and the next
/// release check that reaches the site asks for a refresh again (<see cref="SiteAnswered"/>). An image a
/// pending system update is going to write is never replaced, and nothing downloads while a card is written.
/// </summary>
public sealed class CardImages(ICardImageSource source, Func<DateTimeOffset>? clock = null) : IDisposable
{
    public static TimeSpan Freshness { get; } = TimeSpan.FromMinutes(1);

    readonly SemaphoreSlim gate = new(1, 1);
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.Now);
    int checking;
    int queued;
    int refreshing;

    /// <summary>The page asked the site, and the site could not be reached: the next check that reaches it asks again.</summary>
    public bool WaitsForSite { get; private set; }

    /// <summary>The release a pending system update writes from this PC: an image of that release is not replaced.</summary>
    public Func<string?>? Protected { get; set; }

    /// <summary>A card is being written: downloads wait for the next refresh.</summary>
    public Func<bool>? Busy { get; set; }

    /// <summary>Whether a refresh downloads; without, it only finds the newest release (the demo cards of ui-check).</summary>
    public bool Downloads { get; set; } = true;

    public Action<string>? Log { get; set; }

    /// <summary>A check or download started or ended.</summary>
    public event EventHandler? Changed;

    /// <summary>Refreshes the image of <paramref name="board"/>, asked once the newest release is known.</summary>
    /// <returns>What was decided; null when there is no board to refresh.</returns>
    public async Task<CardImagePlan?> RefreshAsync(Func<string?> board, string reason)
    {
        ArgumentNullException.ThrowIfNull(board);
        Interlocked.Increment(ref refreshing);
        Interlocked.Increment(ref queued);
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            await gate.WaitAsync().ConfigureAwait(true);
        }
        catch
        {
            Interlocked.Decrement(ref queued);
            Interlocked.Decrement(ref refreshing);
            throw;
        }
        Interlocked.Decrement(ref queued);
        try
        {
            WaitsForSite = false;
            if (source.ReleaseError is not null || source.CheckedAt is not { } at || now() - at > Freshness)
            {
                checking++;
                Changed?.Invoke(this, EventArgs.Empty);
                try
                {
                    await source.CheckReleaseAsync().ConfigureAwait(true);
                }
                finally
                {
                    checking--;
                }
            }
            var target = board();
            if (target is null)
            {
                WaitsForSite = source.ReleaseError is not null;
                Log?.Invoke($"Card: no image to refresh ({reason}): {source.ReleaseError ?? "the card's handheld is not known"}.");
                return null;
            }
            var cached = source.Cached(target);
            var plan = CardImagePlan.Decide(cached, cached is not null && source.HasSystem(target, cached), source.ReleaseError is null ? source.Newest(target) : null);
            switch (plan.Action)
            {
                case CardImageAction.Current:
                    break;
                case CardImageAction.Offline:
                    WaitsForSite = source.ReleaseError is not null;
                    Log?.Invoke($"Card: the newest Gizlet OS cannot be found ({reason}): {source.ReleaseError ?? $"the release has no image for {target}"}; {(cached is null ? "no image is on this PC" : $"using {cached} from this PC")}.");
                    break;
                case CardImageAction.DownloadImage when cached is not null && Protected?.Invoke() == cached:
                    Log?.Invoke($"Card: Gizlet OS {plan.Tag} is not downloaded now ({reason}): a pending system update writes {cached}.");
                    break;
                case CardImageAction.DownloadImage or CardImageAction.DownloadSystem when !Downloads:
                    Log?.Invoke($"Card: Gizlet OS {plan.Tag} is not downloaded ({reason}): downloads are off for the demo cards.");
                    break;
                case CardImageAction.DownloadImage when Busy?.Invoke() == true:
                    Log?.Invoke($"Card: Gizlet OS {plan.Tag} is downloaded once no card is being written ({reason}).");
                    break;
                case CardImageAction.DownloadImage:
                    Log?.Invoke($"Card: downloading Gizlet OS {plan.Tag} for {target} ({reason}); this PC has {cached ?? "no image"}.");
                    var downloaded = await source.DownloadImageAsync(target).ConfigureAwait(true);
                    Log?.Invoke(downloaded && source.Cached(target) == plan.Tag
                        ? $"Card: Gizlet OS {plan.Tag} is downloaded."
                        : $"Card: Gizlet OS {plan.Tag} did not download ({source.Failure(target) ?? "unknown"}); {(source.Cached(target) is { } kept ? $"using {kept} from this PC" : "no image is on this PC")}.");
                    break;
                case CardImageAction.DownloadSystem:
                    Log?.Invoke($"Card: downloading the Runtime and Launcher of Gizlet OS {plan.Tag} ({reason}).");
                    if (await source.DownloadSystemAsync(target).ConfigureAwait(true)) Log?.Invoke($"Card: the Runtime and Launcher of Gizlet OS {plan.Tag} are downloaded.");
                    break;
            }
            return plan;
        }
        finally
        {
            Interlocked.Decrement(ref refreshing);
            gate.Release();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// After a release check that reached the site: true, once, when the page's last refresh found it
    /// unreachable and none runs now, so the page refreshes again.
    /// </summary>
    public bool SiteAnswered()
    {
        if (!WaitsForSite || Volatile.Read(ref refreshing) > 0) return false;
        WaitsForSite = false;
        return true;
    }

    /// <summary>What the page says about the image of <paramref name="board"/>; null when there is nothing to say.</summary>
    public CardImageStatus? Status(string? board)
    {
        if (board is not null && source.Transfer(board) is { } transfer) return new(CardImageState.Downloading, transfer.Tag, source.Cached(board), Transfer: transfer);
        if (checking > 0 || Volatile.Read(ref queued) > 0) return new(CardImageState.Checking);
        var cached = board is null ? null : source.Cached(board);
        var newest = board is null ? null : source.Newest(board);
        if (board is not null && source.Failure(board) is { } error) return new(CardImageState.Failed, newest, cached, error);
        if (source.ReleaseError is { } offline) return new(CardImageState.Offline, null, cached, offline);
        if (cached is not null && newest is not null && GizletVersion.Compare(cached, newest) >= 0) return new(CardImageState.Current, newest, cached);
        return null;
    }

    /// <summary>What a write of <paramref name="board"/>'s image waits for now; null when nothing.</summary>
    public CardImageWork? Work(string? board)
    {
        if (board is not null && source.Transfer(board) is { } transfer) return new(transfer.System ? CardImageWorkKind.System : CardImageWorkKind.Image, transfer.Tag);
        return checking > 0 || Volatile.Read(ref queued) > 0 ? new(CardImageWorkKind.Checking) : null;
    }

    public void Dispose() => gate.Dispose();
}
