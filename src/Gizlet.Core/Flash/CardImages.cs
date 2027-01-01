using Gizlet.Core.Store;

namespace Gizlet.Core.Flash;

/// <summary>Where the TF card page's images come from: the Gizlet site's newest releases per channel and this PC's cache.</summary>
public interface ICardImageSource
{
    /// <summary>When the newest release for <paramref name="channel"/> was last found.</summary>
    DateTimeOffset? CheckedAt(ReleaseChannel channel);

    /// <summary>Why the last release check for <paramref name="channel"/> failed; null after one that reached the site.</summary>
    string? ReleaseError(ReleaseChannel channel);

    /// <summary>Asks the site for the newest releases across channels, waiting for a check already running.</summary>
    Task CheckReleaseAsync();

    /// <summary>The newest release's tag for <paramref name="key"/>, when that channel's release has an image for it.</summary>
    string? Newest(OsImageKey key);

    /// <summary>The release of <paramref name="key"/>'s image on this PC.</summary>
    string? Cached(OsImageKey key);

    /// <summary>Whether the release's system update for <paramref name="key"/>'s image is on this PC, or the release has none.</summary>
    bool HasSystem(OsImageKey key, string tag);

    /// <summary>The track's download running now.</summary>
    CardImageTransfer? Transfer(OsImageKey key);

    /// <summary>Why the track's last download failed.</summary>
    string? Failure(OsImageKey key);

    /// <summary>Downloads the track's newest image and its release's system update, checked; false when it failed (<see cref="Failure"/>).</summary>
    Task<bool> DownloadImageAsync(OsImageKey key);

    /// <summary>Downloads the system update of the track's cached image's release; false when it failed.</summary>
    Task<bool> DownloadSystemAsync(OsImageKey key);
}

/// <summary>
/// Tracks the TF card page's Gizlet OS release metadata without auto-downloading images.
/// Existing cached images remain usable immediately; the user clicks to download or update
/// in place when a newer release is available.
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

    /// <summary>Kept for caller compatibility; automatic refresh checks metadata only and never downloads images.</summary>
    public bool Downloads { get; set; } = true;

    public Action<string>? Log { get; set; }

    /// <summary>A check or download started or ended.</summary>
    public event EventHandler? Changed;

    bool NeedsCheck(ReleaseChannel channel) =>
        source.ReleaseError(channel) is not null
        || source.CheckedAt(channel) is not { } at
        || now() - at > Freshness;

    /// <summary>Checks the latest release metadata for <paramref name="target"/> without downloading any image.</summary>
    /// <returns>What is available compared with this PC's cache; null when there is no track to check.</returns>
    public async Task<CardImagePlan?> RefreshAsync(Func<OsImageKey?> target, string reason)
    {
        ArgumentNullException.ThrowIfNull(target);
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
            var initial = target();
            var needsCheck = initial is { } current
                ? NeedsCheck(current.Channel)
                : NeedsCheck(ReleaseChannel.Stable) || NeedsCheck(ReleaseChannel.Dev);
            if (needsCheck)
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
            var resolved = target();
            if (resolved is not { } key)
            {
                var err = source.ReleaseError(ReleaseChannel.Stable) ?? source.ReleaseError(ReleaseChannel.Dev);
                WaitsForSite = err is not null;
                Log?.Invoke($"Card: no image to check ({reason}): {err ?? "the card's handheld is not known"}.");
                return null;
            }
            var cached = source.Cached(key);
            var channelError = source.ReleaseError(key.Channel);
            var plan = CardImagePlan.Decide(cached, cached is not null && source.HasSystem(key, cached), channelError is null ? source.Newest(key) : null);
            if (plan.Action == CardImageAction.Offline)
            {
                WaitsForSite = channelError is not null;
                Log?.Invoke($"Card: the newest Gizlet OS cannot be found ({reason}, {key}): {channelError ?? $"the release has no image for {key}"}; {(cached is null ? "no image is on this PC" : $"using {cached} from this PC")}.");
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

    /// <summary>What the page says about the image of <paramref name="key"/>; null when there is nothing to say.</summary>
    public CardImageStatus? Status(OsImageKey? key)
    {
        if (key is { } active && source.Transfer(active) is { } transfer) return new(CardImageState.Downloading, transfer.Tag, source.Cached(active), Transfer: transfer);
        var cached = key is { } k ? source.Cached(k) : null;
        if (checking > 0 || Volatile.Read(ref queued) > 0) return new(CardImageState.Checking, Cached: cached);
        var channel = key?.Channel ?? ReleaseChannel.Stable;
        var newest = key is { } k2 ? source.Newest(k2) : null;
        if (key is { } k3 && source.Failure(k3) is { } error) return new(CardImageState.Failed, newest, cached, error);
        if (source.ReleaseError(channel) is { } offline) return new(CardImageState.Offline, null, cached, offline);
        if (newest is not null && (cached is null || GizletVersion.Compare(cached, newest) < 0)) return new(CardImageState.UpdateAvailable, newest, cached);
        if (cached is not null && newest is not null && GizletVersion.Compare(cached, newest) >= 0) return new(CardImageState.Current, newest, cached);
        return null;
    }

    /// <summary>
    /// What a write of <paramref name="key"/>'s image waits for now: only an active download started
    /// for <paramref name="key"/>. Metadata checks never block writing a cached image.
    /// </summary>
    public CardImageWork? Work(OsImageKey? key)
    {
        if (key is { } active && source.Transfer(active) is { } transfer) return new(transfer.System ? CardImageWorkKind.System : CardImageWorkKind.Image, transfer.Tag);
        return null;
    }

    public void Dispose() => gate.Dispose();
}
