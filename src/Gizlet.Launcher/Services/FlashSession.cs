using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Gizlet.Core;
using Gizlet.Core.Diagnostics;
using Gizlet.Core.Flash;
using Gizlet.Core.Signing;
using Gizlet.Core.Store;
using Gizlet.Windows;

namespace Gizlet.Launcher.Services;

/// <summary>
/// Writing a card from the unelevated Launcher: lists the card readers, prepares the image, then
/// starts the helper through UAC, once it is the one this build shipped (<see cref="HelperTrust"/>),
/// with what the user confirmed and follows its progress over a named pipe. The helper decides for
/// itself whether the write may go ahead.
/// </summary>
sealed class FlashSession : ICardImageSource
{
    public const string HelperName = "Gizlet.FlashHelper.exe";
    const int ErrorCancelled = 1223;

    readonly Launcher launcher;
    readonly SshPublicKey releaseKey = SshPublicKey.Parse(OsImages.ReleaseKey);
    readonly SemaphoreSlim releaseCheckLock = new(1, 1);
    readonly Dictionary<ReleaseChannel, RepeatErrorGate> releaseErrorGates = new()
    {
        [ReleaseChannel.Stable] = new(),
        [ReleaseChannel.Dev] = new(),
    };
    readonly Dictionary<ReleaseChannel, IReadOnlyDictionary<string, OsRelease>> channelReleases = new()
    {
        [ReleaseChannel.Stable] = new Dictionary<string, OsRelease>(StringComparer.Ordinal),
        [ReleaseChannel.Dev] = new Dictionary<string, OsRelease>(StringComparer.Ordinal),
    };
    readonly Dictionary<ReleaseChannel, OsSystemRelease?> latestSystems = new()
    {
        [ReleaseChannel.Stable] = null,
        [ReleaseChannel.Dev] = null,
    };
    readonly Dictionary<ReleaseChannel, DateTimeOffset?> checkedAt = new()
    {
        [ReleaseChannel.Stable] = null,
        [ReleaseChannel.Dev] = null,
    };
    readonly Dictionary<ReleaseChannel, string?> releaseErrors = new()
    {
        [ReleaseChannel.Stable] = null,
        [ReleaseChannel.Dev] = null,
    };
    CancellationTokenSource? releaseCheckCts;
    int releaseGeneration;
    bool releaseCheckStarted;
    bool releaseCheckManual;

    public FlashSession(Launcher launcher)
    {
        this.launcher = launcher;
        Images = CreateImages();
        CardImages = new CardImages(this)
        {
            // A system update pending from this PC writes its release's image: a newer one does not replace it.
            Protected = () => Card?.Session.Editor?.System is { Directory: not null } pending ? pending.Tag : null,
            Busy = () => writing || CardWriting,
            Log = message => App.Log(message),
            // ui-check's demo cards walk the page against the real site: nothing is downloaded for them.
            Downloads = !DemoCards.Enabled,
        };
        CardImages.Changed += (_, _) => ReleaseChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The TF card page's image, brought to the newest release by itself.</summary>
    public CardImages CardImages { get; }

    OsImages CreateImages() => new(launcher.Http, releaseKey, launcher.Layout.Images, launcher.Site);

    bool writing;

    /// <summary>A card is being written: Launcher updates wait, and closing the window only hides it.</summary>
    /// <summary>A card is being written, or the open card's files are being copied or deleted.</summary>
    public bool Busy => writing || CardWriting || Card is { Session.Busy: true };

    /// <summary>Whether any OS image or system update download is currently running.</summary>
    public bool HasActiveDownloads => downloads.Count > 0 || Downloading.Count > 0 || transfers.Count > 0;

    /// <summary>The TF card page is writing an open card.</summary>
    public bool CardWriting { get; set; }

    /// <summary>The card open on the TF card page, closed with the Launcher; its unwritten changes are in its session.</summary>
    public OpenCard? Card { get; set; }

    /// <summary>
    /// Updates downloaded for the open card's changes (full paths), kept while a change names them. They
    /// outlive the TF card page, which is built again for another language, theme or profile.
    /// </summary>
    public HashSet<string> CardDownloads { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The OS image board chosen on the TF card page (e.g. <c>rockchip/rk3326</c>, <c>allwinner/h700</c>, <c>allwinner/h700-lpddr3</c>, <c>allwinner/a133</c>), kept when the page is built again.</summary>
    public string? SelectedBoard { get; set; }

    /// <summary>The Gizlet OS release channel chosen on the TF card page (defaults to <see cref="ReleaseChannel.Stable"/>).</summary>
    public ReleaseChannel SelectedChannel { get; set; } = ReleaseChannel.Stable;

    /// <summary>Tracks per-card OS image, channel, and Start board defaulting across page rebuilds without locking manual switches.</summary>
    public CardBoardDefaults BoardDefaults { get; } = new();

    /// <summary>Stable media identity key of the card currently selected or open on the TF card page.</summary>
    public string? ActiveCardKey { get; set; }

    /// <summary>The Start board (DTB or <c>"auto"</c>) chosen for Erase and Write, kept when the page is built again.</summary>
    public string? SelectedDtb { get; set; }

    /// <summary>Optional explicit Start board override for Update System (<see langword="null"/> preserves the card's existing setting on same-SoC updates).</summary>
    public string? UpdateSelectedDtb { get; set; }

    /// <summary>The OS image staged by a pending system update on the open card, kept when the page is built again.</summary>
    public (OsImageKey Key, CardImage Image)? StagedSystemImage { get; set; }

    /// <summary>The Start board (DTB or <c>"auto"</c>) staged by a pending system update on the open card, kept when the page is built again.</summary>
    public string? StagedSystemBoardSelection { get; set; }

    /// <summary>The services confirmed on the TF card page, each for its exact package, for as long as the Launcher runs.</summary>
    public Core.Card.ServiceConsent Consent { get; } = new();

    public OsImages Images { get; private set; }

    public IReadOnlyDictionary<OsImageKey, OsRelease> Releases { get; private set; } = new Dictionary<OsImageKey, OsRelease>();
    public IReadOnlyDictionary<string, OsRelease> ReleasesFor(ReleaseChannel channel) => channelReleases[channel];
    public OsSystemRelease? LatestSystem(ReleaseChannel channel) => latestSystems[channel];
    IReadOnlyDictionary<OsImageKey, CardImage>? cached;
    public IReadOnlyDictionary<OsImageKey, CardImage> Cached => cached ??= Images.CachedImagesAll();
    public HashSet<OsImageKey> Downloading { get; } = [];
    public Dictionary<OsImageKey, string> Errors { get; } = [];
    public DateTimeOffset? CheckedAt(ReleaseChannel channel) => checkedAt[channel];
    public DateTimeOffset? LatestCheckedAt => checkedAt[ReleaseChannel.Stable] is { } s && checkedAt[ReleaseChannel.Dev] is { } d
        ? (s >= d ? s : d)
        : checkedAt[ReleaseChannel.Stable] ?? checkedAt[ReleaseChannel.Dev];
    public bool CheckingRelease { get; private set; }
    public bool ReleaseCheckFailed(ReleaseChannel channel) => releaseErrors[channel] is not null;
    /// <summary>Why the last release check for <paramref name="channel"/> failed; null after one that reached the site.</summary>
    public string? ReleaseError(ReleaseChannel channel) => releaseErrors[channel];
    public event EventHandler? ReleaseChanged;
    /// <summary>A download's progress moved: raised at most a few times a second, without rebuilding pages.</summary>
    public event EventHandler? ImageProgress;
    /// <summary>A release check reached the site after the TF card page found it unreachable: the page refreshes its image.</summary>
    public event EventHandler? ImageSiteAnswered;

    readonly Dictionary<OsImageKey, Task> downloads = [];
    readonly Dictionary<OsImageKey, CancellationTokenSource> downloadCts = [];
    readonly Dictionary<OsImageKey, CardImageTransfer> transfers = [];
    long lastProgress;

    public void ResetForSiteChange()
    {
        releaseGeneration++;
        Images = CreateImages();
        releaseCheckCts?.Cancel();
        foreach (var ch in new[] { ReleaseChannel.Stable, ReleaseChannel.Dev })
        {
            releaseErrorGates[ch].Reset();
            channelReleases[ch] = new Dictionary<string, OsRelease>(StringComparer.Ordinal);
            latestSystems[ch] = null;
            checkedAt[ch] = null;
            releaseErrors[ch] = null;
        }
        Releases = new Dictionary<OsImageKey, OsRelease>();
        CheckingRelease = false;
        ReleaseChanged?.Invoke(this, EventArgs.Empty);
        if (releaseCheckStarted) _ = CheckReleaseAsync(wait: true, reuseFresh: false, manual: false);
    }

    public Task CheckReleaseAsync(bool manual = false) => CheckReleaseAsync(wait: false, reuseFresh: false, manual: manual);

    bool IsChannelFresh(ReleaseChannel channel) =>
        releaseErrors[channel] is null
        && checkedAt[channel] is { } at
        && DateTimeOffset.Now - at < CardImages.Freshness;

    void RebuildReleases()
    {
        var merged = new Dictionary<OsImageKey, OsRelease>();
        foreach (var ch in new[] { ReleaseChannel.Stable, ReleaseChannel.Dev })
        {
            foreach (var (board, release) in channelReleases[ch])
            {
                merged[new OsImageKey(board, ch)] = release;
            }
        }
        Releases = merged;
    }

    sealed record ChannelFetchResult(ReleaseChannel Channel, OsFeedRelease? Feed, Exception? Error, bool Stale);

    async Task<ChannelFetchResult> FetchChannelAsync(OsImages images, ReleaseChannel channel, int targetGeneration, CancellationToken token)
    {
        try
        {
            var feed = await images.LatestFeedAsync(channel, token);
            return new ChannelFetchResult(channel, feed, null, targetGeneration != releaseGeneration);
        }
        catch (OperationCanceledException) when (targetGeneration != releaseGeneration)
        {
            return new ChannelFetchResult(channel, null, null, Stale: true);
        }
        catch (Exception error)
        {
            return new ChannelFetchResult(channel, null, error, targetGeneration != releaseGeneration);
        }
    }

    /// <param name="wait">Waits for a check already running, instead of leaving it to that one.</param>
    /// <param name="reuseFresh">Keeps an answer under a minute old, which a check waited for may have just brought.</param>
    /// <param name="manual">Whether the user asked for the check; background checks deduplicate identical failures in the log.</param>
    async Task CheckReleaseAsync(bool wait, bool reuseFresh, bool manual)
    {
        releaseCheckStarted = true;
        var targetGeneration = releaseGeneration;
        if (wait)
        {
            if (manual) Volatile.Write(ref releaseCheckManual, true);
            await releaseCheckLock.WaitAsync();
        }
        else if (!await releaseCheckLock.WaitAsync(0))
        {
            if (manual) Volatile.Write(ref releaseCheckManual, true);
            return;
        }
        CancellationTokenSource? timeout = null;
        var answered = false;
        try
        {
            if (targetGeneration != releaseGeneration) return;
            var fetchStable = !reuseFresh || !IsChannelFresh(ReleaseChannel.Stable);
            var fetchDev = !reuseFresh || !IsChannelFresh(ReleaseChannel.Dev);
            if (!fetchStable && !fetchDev) return;
            Volatile.Write(ref releaseCheckManual, manual);
            var images = Images;
            CheckingRelease = true;
            ReleaseChanged?.Invoke(this, EventArgs.Empty);
            timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            releaseCheckCts = timeout;
            var tasks = new List<Task<ChannelFetchResult>>(2);
            if (fetchStable) tasks.Add(FetchChannelAsync(images, ReleaseChannel.Stable, targetGeneration, timeout.Token));
            if (fetchDev) tasks.Add(FetchChannelAsync(images, ReleaseChannel.Dev, targetGeneration, timeout.Token));
            var results = await Task.WhenAll(tasks);
            if (targetGeneration != releaseGeneration) return;
            foreach (var result in results)
            {
                if (result.Stale) continue;
                if (result.Feed is { } feed)
                {
                    channelReleases[result.Channel] = feed.Images;
                    latestSystems[result.Channel] = feed.System;
                    checkedAt[result.Channel] = DateTimeOffset.Now;
                    releaseErrors[result.Channel] = null;
                    if (releaseErrorGates[result.Channel].RecordSuccess())
                    {
                        App.Log($"Gizlet OS ({result.Channel.Name()}) update check recovered.");
                    }
                    answered = true;
                }
                else if (result.Error is { } error)
                {
                    releaseErrors[result.Channel] = S.Error(error);
                    var summary = LauncherLogStore.FormatError(error);
                    if (releaseErrorGates[result.Channel].ShouldLogFailure(summary, manual: Volatile.Read(ref releaseCheckManual)))
                    {
                        App.Log($"Could not check for Gizlet OS ({result.Channel.Name()}) updates: {summary}");
                    }
                }
            }
            RebuildReleases();
            ApplyDeferredCardDefault();
        }
        finally
        {
            if (timeout is not null)
            {
                if (ReferenceEquals(releaseCheckCts, timeout)) releaseCheckCts = null;
                timeout.Dispose();
            }
            Volatile.Write(ref releaseCheckManual, false);
            if (targetGeneration == releaseGeneration) CheckingRelease = false;
            ReleaseChanged?.Invoke(this, EventArgs.Empty);
            releaseCheckLock.Release();
        }
        if (answered && CardImages.SiteAnswered()) ImageSiteAnswered?.Invoke(this, EventArgs.Empty);
    }

    public bool HasDownload(OsImageKey key) => Releases.TryGetValue(key, out var release)
        && (!Cached.TryGetValue(key, out var local) || local.Tag is null || GizletVersion.Compare(release.Tag, local.Tag) > 0);

    public bool IsProtectedForPendingUpdate(OsImageKey key)
    {
        if (Card?.Session.Editor?.System is not { Directory: not null } pending) return false;
        if (StagedSystemImage is { } staged)
        {
            return staged.Key == key
                || (Cached.TryGetValue(key, out var local) && string.Equals(local.Path, staged.Image.Path, StringComparison.OrdinalIgnoreCase));
        }
        return ActiveImage() is { } active
            && active.Image.Tag == pending.Tag
            && (active.Key == key
                || (Cached.TryGetValue(key, out var fallback) && string.Equals(fallback.Path, active.Image.Path, StringComparison.OrdinalIgnoreCase)));
    }

    public bool IsTagProtectedForPendingUpdate(OsImageKey key, string tag)
    {
        if (Card?.Session.Editor?.System is not { Directory: not null } pending) return false;
        if (!string.Equals(pending.Tag, tag, StringComparison.Ordinal)) return false;
        if (StagedSystemImage is { } staged)
        {
            return staged.Key.Channel == key.Channel
                && string.Equals(OsImages.CanonicalBoard(staged.Key.Board), OsImages.CanonicalBoard(key.Board), StringComparison.Ordinal);
        }
        return ActiveImage() is { } active
            && active.Key.Channel == key.Channel
            && string.Equals(OsImages.CanonicalBoard(active.Key.Board), OsImages.CanonicalBoard(key.Board), StringComparison.Ordinal);
    }

    public bool CanDelete(OsImageKey key) =>
        Cached.ContainsKey(key) && !Downloading.Contains(key) && !downloads.ContainsKey(key) && !Busy && !IsProtectedForPendingUpdate(key);

    public void DeleteCached(OsImageKey key)
    {
        if (!CanDelete(key)) return;
        var tag = Cached.GetValueOrDefault(key)?.Tag;
        Images.DeleteCached(key.Board, key.Channel);
        cached = Images.CachedImagesAll();
        Errors.Remove(key);
        if (string.Equals(SelectedBoard, key.Board, StringComparison.Ordinal)
            && !Cached.Keys.Any(k => string.Equals(k.Board, key.Board, StringComparison.Ordinal))
            && !Releases.Keys.Any(k => string.Equals(k.Board, key.Board, StringComparison.Ordinal)))
        {
            SelectedBoard = null;
        }
        App.Log($"Deleted cached Gizlet OS image for {key} ({tag ?? "unknown"}).");
        ReleaseChanged?.Invoke(this, EventArgs.Empty);
    }

    public void CancelDownload(OsImageKey key)
    {
        if (downloadCts.TryGetValue(key, out var cts)) cts.Cancel();
    }

    public Task RetryDownloadAsync(OsImageKey key)
    {
        if (HasDownload(key)) return DownloadAsync(key);
        if (Cached.ContainsKey(key)) return DownloadSystemAsync(key);
        return CheckReleaseAsync(manual: true);
    }

    /// <summary>
    /// Downloads and checks the track's newest image and its release's system update in place;
    /// a download of the track already running is waited for, not started again.
    /// </summary>
    public Task DownloadAsync(OsImageKey key)
    {
        if (downloads.TryGetValue(key, out var running)) return running;
        if (!HasDownload(key)) return Task.CompletedTask;
        var task = RunDownloadAsync(key, Releases[key], system: false);
        downloads[key] = task;
        return task;
    }

    /// <summary>
    /// The system update (Runtime and Launcher) of the track's downloaded image when its update is not
    /// here yet; fetches that cached tag's signed manifest if it differs from the latest release.
    /// A download of the track already running is waited for.
    /// </summary>
    public Task DownloadSystemAsync(OsImageKey key)
    {
        if (downloads.TryGetValue(key, out var running)) return running;
        if (!Cached.TryGetValue(key, out var image) || image.Tag is not { } tag
            || Images.CachedSystem(key.Board, key.Channel, tag) is not null) return Task.CompletedTask;
        var release = Releases.TryGetValue(key, out var latest) && latest.Tag == tag ? latest : null;
        var task = RunDownloadSystemAsync(key, tag, release);
        downloads[key] = task;
        return task;
    }

    async Task RunDownloadSystemAsync(OsImageKey key, string tag, OsRelease? knownRelease)
    {
        var images = Images;
        using var cts = new CancellationTokenSource();
        downloadCts[key] = cts;
        await Task.Yield();
        Errors.Remove(key);
        transfers[key] = new CardImageTransfer(tag, System: true, null);
        ReleaseChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            var release = knownRelease ?? await images.ReleaseAsync(tag, key.Board, key.Channel, cts.Token);
            var progress = new Progress<(string Stage, double Fraction)>(p => Report(key, tag, p.Stage, p.Fraction));
            await images.DownloadSystemAsync(release, progress, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Errors.Remove(key);
            App.Log($"Cancelled download of the system update of Gizlet OS {tag} for {key}.");
        }
        catch (Exception error)
        {
            Errors[key] = S.Error(error);
            App.Log($"Could not download the system update of Gizlet OS {tag} for {key}", error);
        }
        finally
        {
            downloadCts.Remove(key);
            transfers.Remove(key);
            downloads.Remove(key);
            ReleaseChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    async Task RunDownloadAsync(OsImageKey key, OsRelease release, bool system)
    {
        var images = Images;
        using var cts = new CancellationTokenSource();
        downloadCts[key] = cts;
        // In downloads before anything runs, so it is removed after it was put there.
        await Task.Yield();
        if (!system) Downloading.Add(key);
        Errors.Remove(key);
        transfers[key] = new CardImageTransfer(release.Tag, system, null);
        ReleaseChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            var progress = new Progress<(string Stage, double Fraction)>(p => Report(key, release.Tag, p.Stage, p.Fraction));
            if (system)
            {
                await images.DownloadSystemAsync(release, progress, cts.Token);
            }
            else
            {
                await images.DownloadAsync(release, progress, tag => IsTagProtectedForPendingUpdate(key, tag), cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Errors.Remove(key);
            if (!system && !string.Equals(Cached.GetValueOrDefault(key)?.Tag, release.Tag, StringComparison.Ordinal))
            {
                try
                {
                    images.DeleteCachedTag(key.Board, key.Channel, release.Tag);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException or GizletException)
                {
                    App.Log($"Could not remove partial files for cancelled Gizlet OS {release.Tag} ({key})", cleanup);
                }
            }
            App.Log($"Cancelled download of {(system ? "the system update of " : "")}Gizlet OS {release.Tag} for {key}.");
        }
        catch (Exception error)
        {
            Errors[key] = S.Error(error);
            App.Log($"Could not download {(system ? "the system update of " : "")}Gizlet OS {release.Tag} for {key}", error);
        }
        finally
        {
            downloadCts.Remove(key);
            // The image is read again even when its Runtime and Launcher failed after it: it is here and checked.
            if (!system) cached = Images.CachedImagesAll();
            Downloading.Remove(key);
            transfers.Remove(key);
            downloads.Remove(key);
            ReleaseChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    void Report(OsImageKey key, string tag, string stage, double fraction)
    {
        if (!transfers.ContainsKey(key)) return;
        transfers[key] = new CardImageTransfer(tag, stage == "system", Math.Clamp(fraction, 0, 1), stage == "unpack");
        var tick = Environment.TickCount64;
        if (tick - lastProgress < 150 && fraction < 1) return;
        lastProgress = tick;
        ImageProgress?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The download of the track running now, as far as it has come.</summary>
    public CardImageTransfer? Transfer(OsImageKey key) => transfers.GetValueOrDefault(key);

    /// <summary>
    /// For every downloaded image across both Stable and Dev tracks, ensure that release's Runtime and
    /// Launcher update for cards is also cached (images downloaded by an earlier version lack it).
    /// </summary>
    public async Task EnsureSystemAsync()
    {
        foreach (var key in Cached.Keys.ToList()) await DownloadSystemAsync(key);
        ReleaseChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---------- the TF card page's images (ICardImageSource)

    DateTimeOffset? ICardImageSource.CheckedAt(ReleaseChannel channel) => CheckedAt(channel);

    string? ICardImageSource.ReleaseError(ReleaseChannel channel) => ReleaseError(channel);

    Task ICardImageSource.CheckReleaseAsync() => CheckReleaseAsync(wait: true, reuseFresh: true, manual: false);

    string? ICardImageSource.Newest(OsImageKey key) => Releases.TryGetValue(key, out var release) ? release.Tag : null;

    string? ICardImageSource.Cached(OsImageKey key) => Cached.TryGetValue(key, out var image) ? image.Tag : null;

    bool ICardImageSource.HasSystem(OsImageKey key, string tag)
    {
        if (Images.CachedSystem(key.Board, key.Channel, tag) is not null) return true;
        // A release without a system update for cards (before Gizlet OS 0.5.0) has none to download.
        try
        {
            return Releases.TryGetValue(key, out var release) && release.Tag == tag && (release.Manifest is null || OsImages.OtaFiles(release.Manifest).Count == 0);
        }
        catch (Exception e) when (e is GizletException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    string? ICardImageSource.Failure(OsImageKey key) => Errors.GetValueOrDefault(key);

    async Task<bool> ICardImageSource.DownloadImageAsync(OsImageKey key)
    {
        await DownloadAsync(key);
        return !Errors.ContainsKey(key);
    }

    async Task<bool> ICardImageSource.DownloadSystemAsync(OsImageKey key)
    {
        await DownloadSystemAsync(key);
        return !Errors.ContainsKey(key);
    }

    /// <summary>The boards of <paramref name="channel"/>'s newest release, when its last check reached the site.</summary>
    List<string> ReleasedFor(ReleaseChannel channel) => releaseErrors[channel] is null ? [.. channelReleases[channel].Keys] : [];

    /// <summary>All boards present across either channel's newest release.</summary>
    List<string> AllReleasedBoards => ReleasedFor(ReleaseChannel.Stable)
        .Concat(ReleasedFor(ReleaseChannel.Dev))
        .Distinct(StringComparer.Ordinal)
        .ToList();

    Dictionary<string, CardImage> CachedByBoard()
    {
        var map = new Dictionary<string, CardImage>(StringComparer.Ordinal);
        foreach (var (key, image) in Cached)
        {
            if (key.Channel == SelectedChannel) map[key.Board] = image;
        }
        foreach (var (key, image) in Cached)
        {
            map.TryAdd(key.Board, image);
        }
        return map;
    }

    /// <summary>
    /// Applies a card's detected SoC/memory board once per card unless the user already switched images,
    /// a write is active, or a system update is already staged.
    /// </summary>
    public bool ApplyCardDefaults(string cardKey, string? detectedBoard)
    {
        if (Busy || Card?.Session.Editor?.System is not null) return false;
        if (BoardDefaults.TryApplyCardDefault(cardKey, detectedBoard, SelectedBoard, AllReleasedBoards, CachedByBoard(), out var next))
        {
            SelectedBoard = next;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Applies an opened card's <c>device/info.json</c> <c>system_channel</c> once per card without
    /// locking subsequent manual channel switches.
    /// </summary>
    public bool ApplyCardChannelDefault(string cardKey, string? systemChannel)
    {
        if (Busy || Card?.Session.Editor?.System is not null) return false;
        if (BoardDefaults.TryApplyCardChannelDefault(cardKey, systemChannel, SelectedChannel, out var next))
        {
            SelectedChannel = next;
            return true;
        }
        return false;
    }

    /// <summary>Applies any deferred per-card OS image default once the release list arrives.</summary>
    public bool ApplyDeferredCardDefault()
    {
        if (Busy || Card?.Session.Editor?.System is not null) return false;
        if (BoardDefaults.TryApplyDeferred(ActiveCardKey, SelectedBoard, AllReleasedBoards, CachedByBoard(), out var next))
        {
            SelectedBoard = next;
            return true;
        }
        return false;
    }

    /// <summary>The OS image board currently selected on the TF card page, defaulting to RK3326 first.</summary>
    public string? ActiveBoard() => CardImagePlan.EraseBoard(Cached.Keys.Select(k => k.Board).Distinct(StringComparer.Ordinal).ToList(), AllReleasedBoards, SelectedBoard);

    /// <summary>The OS image (board, channel) track currently selected on the TF card page.</summary>
    public OsImageKey? ActiveKey() => ActiveBoard() is { } board ? new OsImageKey(board, SelectedChannel) : null;

    /// <summary>The downloaded cache entry for <see cref="ActiveKey"/>, if any.</summary>
    public (OsImageKey Key, CardImage Image)? ActiveImage() => ActiveKey() is { } key ? CachedEntryFor(key) : null;

    /// <summary>
    /// The boards the TF card page offers: those of either channel's newest release, plus any downloaded
    /// boards whose canonical SoC is not already covered by a release, ordered with RK3326 first.
    /// </summary>
    public IReadOnlyList<string> EraseBoards()
    {
        var released = AllReleasedBoards;
        var releasedCanonical = released.Select(OsImages.CanonicalBoard).ToHashSet(StringComparer.Ordinal);
        var boards = released
            .Concat(Cached.Keys.Select(k => k.Board).Where(b => !releasedCanonical.Contains(OsImages.CanonicalBoard(b))))
            .Distinct(StringComparer.Ordinal);
        return OsImages.SortBoards(boards);
    }

    /// <summary>
    /// The downloaded cache entry for <paramref name="key"/>: an exact match first, otherwise the newest
    /// compatible legacy alias on the same SoC within the same channel (never crossing SoCs or channels).
    /// </summary>
    public (OsImageKey Key, CardImage Image)? CachedEntryFor(OsImageKey key)
    {
        if (Cached.TryGetValue(key, out var exact)) return (key, exact);
        (OsImageKey Key, CardImage Image)? best = null;
        foreach (var candidate in OsImages.CompatibleBoards(key.Board))
        {
            if (candidate == key.Board) continue;
            var candidateKey = new OsImageKey(candidate, key.Channel);
            if (!Cached.TryGetValue(candidateKey, out var image)) continue;
            if (best is null || (image.Tag is not null && (best.Value.Image.Tag is null || GizletVersion.Compare(image.Tag, best.Value.Image.Tag) > 0)))
                best = (candidateKey, image);
        }
        return best;
    }

    /// <summary>The downloaded image for <paramref name="key"/>, falling back to a compatible legacy alias on the same SoC and channel.</summary>
    public CardImage? CachedImageFor(OsImageKey key) => CachedEntryFor(key)?.Image;

    /// <summary>Scans all Windows disks and partitions them into eligible card readers, user-visible skipped disks, and hidden counts.</summary>
    public static Task<DiskScanResult> ScanCardsAsync() => Task.Run(() =>
        DiskRules.Partition(DiskEnumerator.List([AppContext.BaseDirectory, DataLayout.Default.Root])));

    /// <summary>Eligible card readers: removable USB, SD, MMC and PCIe/SCSI disks holding no system volume, smallest first.</summary>
    public static async Task<IReadOnlyList<DiskInfo>> CardsAsync() => (await ScanCardsAsync()).Eligible;

    /// <summary>
    /// Writes and verifies <paramref name="image"/> on <paramref name="confirmed"/>.
    /// Updates and closing the window wait for the helper to finish.
    /// </summary>
    public async Task WriteAsync(DiskIdentity confirmed, CardImage image, bool keepData, Action<FlashEvent> progress, Action asking, string? boardSelection = null, CancellationToken cancellationToken = default)
    {
        if (Busy) throw new InvalidOperationException("busy");
        writing = true;
        try
        {
            var (helper, pinned) = await PinnedHelperAsync(cancellationToken);
            using var held = pinned;

            var pipeName = "gizlet-flash-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
            var request = new FlashRequest
            {
                Schema = keepData ? 2 : 1,
                KeepData = keepData,
                BoardSelection = boardSelection,
                Disk = confirmed,
                ImagePath = image.Path,
                ImageSize = image.Size,
                ImageSha256 = image.Sha256,
                Pipe = pipeName,
                Language = S.Language,
            };
            await using var pipe = FlashPipe.CreateServer(pipeName);
            asking();
            Process process;
            try
            {
                process = Process.Start(new ProcessStartInfo(helper, request.Encode()) { UseShellExecute = true, Verb = "runas" })
                    ?? throw new GizletException(GizletError.DiskWriteFailed, "helper did not start");
            }
            catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
            {
                throw new OperationCanceledException(S.PermissionDenied, e);
            }
            using (process)
            {
                App.Log("Flash helper: started; waiting for connection.");
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connect.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await pipe.WaitForConnectionAsync(connect.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    App.Log("Flash helper: did not connect within 30 seconds.");
                    throw new InvalidOperationException(S.HelperConnectionTimeout);
                }
                // Only the helper this Launcher started may report: its process, whoever it runs as.
                if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != (uint)process.Id)
                {
                    throw new GizletException(GizletError.DiskWriteFailed, "another process answered on the pipe");
                }
                App.Log("Flash helper: connected.");
                using var reader = new StreamReader(pipe, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                await using var stop = cancellationToken.Register(() =>
                {
                    try
                    {
                        writer.WriteLine("cancel");
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException)
                    {
                    }
                });
                FlashEvent? last = null;
                while (await reader.ReadLineAsync(CancellationToken.None) is { } line)
                {
                    if (FlashEvent.FromLine(line) is not { } flashEvent) continue;
                    if (flashEvent.Stage == FlashStage.Log)
                    {
                        if (!string.IsNullOrWhiteSpace(flashEvent.Detail)) App.Log($"Flash helper: {flashEvent.Detail}");
                        continue;
                    }
                    if (flashEvent.Stage == FlashStage.Failed) App.Log($"Flash helper failed: {flashEvent.Error} {flashEvent.Detail}".Trim());
                    else if (last?.Stage != flashEvent.Stage) App.Log($"Flash helper: {flashEvent.Stage}.");
                    last = flashEvent;
                    progress(flashEvent);
                    if (flashEvent.Stage is FlashStage.Done or FlashStage.Failed) break;
                }
                await process.WaitForExitAsync(CancellationToken.None);
                switch (last)
                {
                    case { Stage: FlashStage.Done } when process.ExitCode == 0:
                        break;
                    case { Stage: FlashStage.Failed, Error: { } error }:
                        throw new GizletException(error, last.Detail ?? "") { Offset = last.Offset };
                    case { Stage: FlashStage.Failed }:
                        throw new OperationCanceledException(S.NothingWritten);
                    default:
                        throw new GizletException(GizletError.DiskWriteFailed, $"helper exited with {process.ExitCode}");
                }
            }
        }
        finally
        {
            writing = false;
        }
    }

    /// <summary>
    /// The helper beside the Launcher, open and denying writes, renames and deletes until it has
    /// connected (the file checked is the file elevated), once it is the one this build shipped.
    /// </summary>
    static async Task<(string Path, FileStream Pinned)> PinnedHelperAsync(CancellationToken cancellationToken)
    {
        var helper = Path.Combine(AppContext.BaseDirectory, HelperName);
        if (!File.Exists(helper)) throw new FileNotFoundException(helper);
        var pinned = new FileStream(helper, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(pinned, cancellationToken));
            var publisher = await Task.Run(() => Authenticode.SamePublisherAsSelf(helper), cancellationToken);
            if (!HelperTrust.Allows(publisher, Launcher.HelperSha256, actual, Launcher.Packaged)) throw new InvalidOperationException(S.HelperUntrusted);
            return (helper, pinned);
        }
        catch
        {
            await pinned.DisposeAsync();
            throw;
        }
    }

    static async Task HandOverAsync(string? name, uint helper)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await UserFiles.HandOverAsync(name ?? "", helper, timeout.Token);
        }
        catch (Exception e)
        {
            App.Log("Could not hand the card helper this user's identity", e);
        }
    }

    /// <summary>
    /// Opens a Gizlet OS card for the TF card page: the helper is started once through UAC in card
    /// mode with the card's identity, checks it with the rules for a write, and runs the pinned
    /// gizlet-card on its data partition until the card is ejected or the Launcher closes.
    /// </summary>
    public static async Task<OpenCard> OpenCardAsync(CardDisk disk, Action asking, CancellationToken cancellationToken)
    {
        var (helper, pinned) = await PinnedHelperAsync(cancellationToken);
        var pipeName = Core.Card.CardHelperRequest.PipePrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var request = new Core.Card.CardHelperRequest { Disk = DiskIdentity.Of(disk.Disk), Pipe = pipeName, Language = S.Language };
        var pipe = FlashPipe.CreateServer(pipeName);
        Process? process = null;
        try
        {
            asking();
            try
            {
                process = Process.Start(new ProcessStartInfo(helper, $"{Core.Card.CardHelperRequest.Argument} {request.Encode()}") { UseShellExecute = true, Verb = "runas" })
                    ?? throw new GizletException(GizletError.DiskWriteFailed, "helper did not start");
            }
            catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
            {
                throw new OperationCanceledException(S.PermissionDenied, e);
            }
            App.Log("Card helper: started; waiting for connection.");
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await pipe.WaitForConnectionAsync(connect.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException(S.HelperConnectionTimeout);
                }
            }
            await pinned.DisposeAsync();
            if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != (uint)process.Id)
            {
                throw new GizletException(GizletError.DiskWriteFailed, "another process answered on the pipe");
            }
            var reader = new StreamReader(pipe, new System.Text.UTF8Encoding(false), false, 4096, leaveOpen: true);
            var writer = new StreamWriter(pipe, new System.Text.UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            OpenCard? opened = null;
            var helperId = (uint)process.Id;
            // Given to the client before it reads, so the helper's one "ready" cannot go by unseen.
            void OnEvent(System.Text.Json.Nodes.JsonObject line)
            {
                switch (Core.Card.Nodes.Text(line["event"]))
                {
                    case "identify":
                        // The helper acts as this Launcher's user for the user's files: it asks on a pipe of its own.
                        _ = HandOverAsync(Core.Card.Nodes.Text(line["detail"]), helperId);
                        break;
                    case "ready":
                        ready.TrySetResult();
                        break;
                    case "failed":
                        var error = Enum.TryParse<GizletError>(Core.Card.Nodes.Text(line["error"]), out var parsed) ? parsed : GizletError.DiskNotEligible;
                        ready.TrySetException(new GizletException(error, Core.Card.Nodes.Text(line["detail"]) ?? ""));
                        break;
                    case "disk_changed":
                        App.Log("Card helper: the card was taken out or changed.");
                        opened?.RaiseDiskChanged();
                        break;
                    case "log":
                        if (Core.Card.Nodes.Text(line["detail"]) is { Length: > 0 } logLine) App.Log($"Card helper: {logLine}");
                        break;
                }
            }
            var cardClient = new Core.Card.CardClient(reader, writer, OnEvent);
            _ = cardClient.Ended.ContinueWith(_ => ready.TrySetException(new Core.Card.CardToolException(Core.Card.CardToolException.Closed, "the card helper stopped")), TaskScheduler.Default);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            App.Log($"Card helper: disk {disk.Disk.Number} open.");
            var running = process;
            process = null;
            opened = new OpenCard(disk, cardClient, () =>
            {
                pipe.Dispose();
                running.Dispose();
            });
            return opened;
        }
        catch
        {
            await pinned.DisposeAsync();
            await pipe.DisposeAsync();
            process?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Starts the verified <c>Gizlet.FlashHelper.exe</c> once through UAC in <c>--lan</c> mode so
    /// it stages and verifies <c>gizlet-lan.exe</c> + <c>wintun.dll</c> in an admin-only folder and
    /// runs <c>gizlet-lan serve</c> on <c>\\.\pipe\gizlet-lan</c>, open only to this Windows user, until
    /// disposed. The daemon then starts one <c>gizlet-lan host</c> per LAN this PC hosts.
    /// </summary>
    public static async Task<OpenLanHelper> StartLanHelperAsync(CancellationToken cancellationToken)
    {
        var (helper, pinned) = await PinnedHelperAsync(cancellationToken);
        var pipeName = Core.Lan.LanHelperRequest.PipePrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var request = new Core.Lan.LanHelperRequest { Pipe = pipeName };
        var pipe = FlashPipe.CreateServer(pipeName);
        Process? process = null;
        try
        {
            try
            {
                process = Process.Start(new ProcessStartInfo(helper, $"{Core.Lan.LanHelperRequest.Argument} {request.Encode()}") { UseShellExecute = true, Verb = "runas" })
                    ?? throw new IOException("LAN helper did not start");
            }
            catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
            {
                throw new OperationCanceledException(S.VirtualLanPermissionDenied, e);
            }
            App.Log("LAN helper: started; waiting for connection.");
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await pipe.WaitForConnectionAsync(connect.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException(S.HelperConnectionTimeout);
                }
            }
            await pinned.DisposeAsync();
            if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != (uint)process.Id)
            {
                throw new InvalidOperationException("another process answered on the LAN helper pipe");
            }
            var reader = new StreamReader(pipe, new System.Text.UTF8Encoding(false), false, 4096, leaveOpen: true);
            var writer = new StreamWriter(pipe, new System.Text.UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            var helperId = (uint)process.Id;
            uint daemonPid = 0;
            while (true)
            {
                var line = await reader.ReadLineAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                    ?? throw new IOException("LAN helper stopped before becoming ready");
                if (System.Text.Json.Nodes.JsonNode.Parse(line) is not System.Text.Json.Nodes.JsonObject obj) continue;
                var ev = Core.Card.Nodes.Text(obj["event"]);
                if (ev == "identify")
                {
                    _ = HandOverAsync(Core.Card.Nodes.Text(obj["detail"]), helperId);
                }
                else if (ev == "ready")
                {
                    if (obj["pid"] is System.Text.Json.Nodes.JsonValue pidVal && pidVal.TryGetValue<int>(out var pid) && pid > 0)
                    {
                        daemonPid = (uint)pid;
                    }
                    else
                    {
                        throw new IOException("LAN helper did not report daemon process ID");
                    }
                    break;
                }
                else if (ev == "failed")
                {
                    throw new InvalidOperationException(Core.Card.Nodes.Text(obj["detail"]) ?? "LAN helper failed");
                }
            }
            App.Log($"LAN helper: gizlet-lan daemon ready (PID {daemonPid}).");
            var running = process;
            process = null;
            return new OpenLanHelper(pipe, writer, reader, running, daemonPid);
        }
        catch
        {
            await pinned.DisposeAsync();
            await pipe.DisposeAsync();
            process?.Dispose();
            throw;
        }
    }
}

sealed class OpenLanHelper(System.IO.Pipes.NamedPipeServerStream pipe, StreamWriter writer, StreamReader reader, Process process, uint daemonProcessId) : IDisposable
{
    public uint DaemonProcessId { get; } = daemonProcessId;
    public bool HasExited => process.HasExited;

    public void Dispose()
    {
        try
        {
            writer.WriteLine("stop");
        }
        catch
        {
        }
        try { writer.Dispose(); } catch { }
        try { reader.Dispose(); } catch { }
        try { pipe.Dispose(); } catch { }
        try { process.Dispose(); } catch { }
    }
}
