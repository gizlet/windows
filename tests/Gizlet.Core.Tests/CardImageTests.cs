using Gizlet.Core.Flash;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

/// <summary>A Gizlet site and an image cache in memory, for <see cref="CardImages"/>.</summary>
sealed class FakeImageSource : ICardImageSource
{
    public Dictionary<ReleaseChannel, DateTimeOffset?> CheckedAtByChannel { get; } = [];
    public Dictionary<ReleaseChannel, string?> ReleaseErrorByChannel { get; } = [];
    /// <summary>The newest release's tag by board for each channel; null value means that channel failed.</summary>
    public Dictionary<ReleaseChannel, Dictionary<string, string>?> Sites { get; } = new()
    {
        [ReleaseChannel.Stable] = new() { ["gameconsole/r36"] = "v0.5.1" },
        [ReleaseChannel.Dev] = new() { ["gameconsole/r36"] = "v0.5.2-dev.1" },
    };
    public Dictionary<string, string>? Site
    {
        get => Sites.GetValueOrDefault(ReleaseChannel.Stable);
        set => Sites[ReleaseChannel.Stable] = value;
    }
    public Dictionary<OsImageKey, string> Releases { get; } = [];
    public Dictionary<OsImageKey, string> Images { get; } = [];
    public HashSet<string> Systems { get; } = [];
    public Dictionary<OsImageKey, CardImageTransfer> Transfers { get; } = [];
    public Dictionary<OsImageKey, string> Failures { get; } = [];
    public string? FailDownload { get; set; }
    public string? FailSystem { get; set; }
    public int Checks { get; private set; }
    public List<string> Downloads { get; } = [];
    public TaskCompletionSource? HoldCheck { get; set; }
    public TaskCompletionSource? HoldDownload { get; set; }
    public TaskCompletionSource? HoldSystem { get; set; }
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UnixEpoch;

    public DateTimeOffset? CheckedAt(ReleaseChannel channel) => CheckedAtByChannel.GetValueOrDefault(channel);
    public string? ReleaseError(ReleaseChannel channel) => ReleaseErrorByChannel.GetValueOrDefault(channel);

    public async Task CheckReleaseAsync()
    {
        Checks++;
        if (HoldCheck is { } hold) await hold.Task;
        foreach (var ch in new[] { ReleaseChannel.Stable, ReleaseChannel.Dev })
        {
            var feed = Sites.GetValueOrDefault(ch);
            if (feed is null)
            {
                ReleaseErrorByChannel[ch] = ch == ReleaseChannel.Dev ? "dev feed did not answer" : "the network did not answer";
                continue;
            }
            foreach (var stale in Releases.Keys.Where(k => k.Channel == ch).ToList()) Releases.Remove(stale);
            foreach (var (board, tag) in feed) Releases[new OsImageKey(board, ch)] = tag;
            ReleaseErrorByChannel[ch] = null;
            CheckedAtByChannel[ch] = Now();
        }
    }

    public string? Newest(OsImageKey key) => Releases.GetValueOrDefault(key);
    public string? Cached(OsImageKey key) => Images.GetValueOrDefault(key);
    public bool HasSystem(OsImageKey key, string tag) => Systems.Contains($"{key.Board}|{key.Channel}@{tag}");
    public CardImageTransfer? Transfer(OsImageKey key) => Transfers.GetValueOrDefault(key);
    public string? Failure(OsImageKey key) => Failures.GetValueOrDefault(key);

    public async Task<bool> DownloadImageAsync(OsImageKey key)
    {
        var tag = Releases[key];
        Downloads.Add($"image {key.Board} {key.Channel} {tag}");
        Failures.Remove(key);
        Transfers[key] = new CardImageTransfer(tag, false, 0.5);
        try
        {
            if (HoldDownload is { } hold) await hold.Task;
            if (FailDownload is { } failure)
            {
                Failures[key] = failure;
                return false;
            }
            // Its Runtime and Launcher next; the image here changes only once they are done, as on Windows.
            Transfers[key] = new CardImageTransfer(tag, true, 0.3);
            if (HoldSystem is { } holdSystem) await holdSystem.Task;
            Images[key] = tag;
            if (FailSystem is { } systemFailure)
            {
                Failures[key] = systemFailure;
                return false;
            }
            Systems.Add($"{key.Board}|{key.Channel}@{tag}");
            return true;
        }
        finally
        {
            Transfers.Remove(key);
        }
    }

    public async Task<bool> DownloadSystemAsync(OsImageKey key)
    {
        var tag = Images[key];
        Downloads.Add($"system {key.Board} {key.Channel} {tag}");
        Transfers[key] = new CardImageTransfer(tag, true, 0.3);
        try
        {
            if (HoldSystem is { } hold) await hold.Task;
            if (FailSystem is { } failure)
            {
                Failures[key] = failure;
                return false;
            }
            Systems.Add($"{key.Board}|{key.Channel}@{tag}");
            return true;
        }
        finally
        {
            Transfers.Remove(key);
        }
    }
}

public class CardImageTests
{
    const string R36 = "gameconsole/r36";
    const string R36S = "gameconsole/r36s";
    const string Model = "Game Console R36S V30";
    static readonly OsImageKey R36Stable = new(R36, ReleaseChannel.Stable);
    static readonly OsImageKey R36SStable = new(R36S, ReleaseChannel.Stable);
    static readonly OsImageKey Rk3326Stable = new(OsImages.Rk3326, ReleaseChannel.Stable);
    static readonly OsImageKey Rk3326Dev = new(OsImages.Rk3326, ReleaseChannel.Dev);
    static readonly OsImageKey H700Stable = new(OsImages.H700, ReleaseChannel.Stable);

    [Fact]
    public void DecidesWhatToDownload()
    {
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadImage, "v0.5.1"), CardImagePlan.Decide(null, false, "v0.5.1"));
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadImage, "v0.5.1"), CardImagePlan.Decide("v0.5.0", true, "v0.5.1"));
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadImage, "v0.10.0"), CardImagePlan.Decide("v0.9.0", true, "v0.10.0"));
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadSystem, "v0.5.1"), CardImagePlan.Decide("v0.5.1", false, "v0.5.1"));
        Assert.Equal(new CardImagePlan(CardImageAction.Current, "v0.5.1"), CardImagePlan.Decide("v0.5.1", true, "v0.5.1"));
        // An image newer than the site's (another site, or a release taken back) is kept.
        Assert.Equal(CardImageAction.Current, CardImagePlan.Decide("v0.6.0", true, "v0.5.1").Action);
        // Offline: what is here, if anything.
        Assert.Equal(new CardImagePlan(CardImageAction.Offline, "v0.5.0"), CardImagePlan.Decide("v0.5.0", false, null));
        Assert.Equal(new CardImagePlan(CardImageAction.Offline, null), CardImagePlan.Decide(null, false, null));
    }

    [Fact]
    public void GetsOnlyTheCardsOwnBoard()
    {
        var none = new Dictionary<string, IReadOnlyList<string>?>();
        // A chosen board, while there is an image of it here or in the release.
        Assert.Equal(R36, CardImagePlan.CardBoard(none, [R36], null, R36));
        Assert.Null(CardImagePlan.CardBoard(none, [R36], null, "gameconsole/other"));
        // A card that has not said which handheld it is in: nothing until its model is chosen.
        Assert.Null(CardImagePlan.CardBoard(none, [R36], null, null));
        // The release's one image, for a card whose model nothing here lists; checked against the card once here.
        Assert.Equal(R36, CardImagePlan.CardBoard(none, [R36], Model, null));
        // The image here that lists the card, while the release has its board.
        var listing = new Dictionary<string, IReadOnlyList<string>?> { [R36S] = [Model] };
        Assert.Equal(R36S, CardImagePlan.CardBoard(listing, [R36S, R36], Model, null));
        // Kept under a board name the release no longer lists: it gives way to the release's one image.
        Assert.Equal(R36, CardImagePlan.CardBoard(listing, [R36], Model, null));
        // Offline: the image here that lists the card.
        Assert.Equal(R36S, CardImagePlan.CardBoard(listing, [], Model, null));
        Assert.Null(CardImagePlan.CardBoard(none, [], Model, null));
        // Several boards in the release, none known to be the card's: chosen first, never guessed by name.
        Assert.Null(CardImagePlan.CardBoard(none, [R36, "gameconsole/r36max2"], Model, null));
        var other = new Dictionary<string, IReadOnlyList<string>?> { [R36S] = ["R36MAX2 (1024x768)"] };
        Assert.Null(CardImagePlan.CardBoard(other, [R36S, "gameconsole/r36max2"], Model, null));
    }

    [Fact]
    public void EraseAndWriteUsesTheReleasesBoardUntilOneIsPicked()
    {
        Assert.Equal(R36, CardImagePlan.EraseBoard([R36S], [R36], null));
        Assert.Equal(R36S, CardImagePlan.EraseBoard([R36S], [R36], R36S));
        Assert.Equal(R36, CardImagePlan.EraseBoard([R36S], [R36], "gameconsole/gone"));
        Assert.Equal(R36S, CardImagePlan.EraseBoard([R36S], [], null));
        Assert.Null(CardImagePlan.EraseBoard([], [], null));
        // Multi-SoC releases default to RK3326 instead of alphabetical A133.
        Assert.Equal(OsImages.Rk3326, CardImagePlan.EraseBoard([], [OsImages.A133, OsImages.H700, OsImages.Rk3326], null));
        Assert.Equal(OsImages.A133, CardImagePlan.EraseBoard([], [OsImages.A133, OsImages.H700, OsImages.Rk3326], OsImages.A133));
        Assert.Equal(OsImages.H700, CardImagePlan.EraseBoard([], [OsImages.A133, OsImages.H700, OsImages.Rk3326], OsImages.H700));
    }

    [Fact]
    public void MatchesDetectedSoCBoardAndSortsRk3326First()
    {
        Assert.Equal(OsImages.Rk3326, OsImages.CanonicalBoard(R36));
        Assert.Equal(OsImages.Rk3326, OsImages.CanonicalBoard(R36S));
        Assert.Equal(OsImages.A133, OsImages.CanonicalBoard(OsImages.A133));
        Assert.Equal([OsImages.Rk3326, R36, R36S], OsImages.CompatibleBoards(OsImages.Rk3326));
        Assert.Equal([OsImages.A133], OsImages.CompatibleBoards(OsImages.A133));
        Assert.Equal([OsImages.Rk3326, OsImages.A133, OsImages.H700], OsImages.SortBoards([OsImages.A133, OsImages.H700, OsImages.Rk3326]));

        var none = new Dictionary<string, IReadOnlyList<string>?>();
        string[] multi = [OsImages.A133, OsImages.H700, OsImages.Rk3326];

        // Boot-partition SoC detection resolves each SoC directly, even before first boot (null machineModel).
        Assert.Equal(OsImages.Rk3326, CardImagePlan.CardBoard(none, multi, null, null, OsImages.Rk3326));
        Assert.Equal(OsImages.H700, CardImagePlan.CardBoard(none, multi, null, null, OsImages.H700));
        Assert.Equal(OsImages.A133, CardImagePlan.CardBoard(none, multi, null, null, OsImages.A133));

        // Older release naming RK3326 as gameconsole/r36: RK3326 resolves to it, A133 never crosses SoCs.
        Assert.Equal(R36, CardImagePlan.CardBoard(none, [R36], null, null, OsImages.Rk3326));
        Assert.Null(CardImagePlan.CardBoard(none, [R36], null, null, OsImages.A133));

        // Offline with a legacy RK3326 cache: RK3326 uses legacy cache; A133 keeps its own board id.
        var legacyCache = new Dictionary<string, IReadOnlyList<string>?> { [R36] = [Model] };
        Assert.Equal(R36, CardImagePlan.CardBoard(legacyCache, [], null, null, OsImages.Rk3326));
        Assert.Equal(OsImages.A133, CardImagePlan.CardBoard(legacyCache, [], null, null, OsImages.A133));
    }

    [Fact]
    public void PicksTheNewestOfImagesThatListTheCard()
    {
        var boards = new Dictionary<string, IReadOnlyList<string>?> { [R36S] = [Model], [R36] = [Model] };
        var tags = new Dictionary<string, string?> { [R36S] = "v0.5.0", [R36] = "v0.5.1" };
        Assert.Equal(R36, UpdateModels.Pick(boards, Model, null, tags));
        Assert.Empty(UpdateModels.Choices(boards, Model, tags));
        // Of the same release, or without tags: chosen, as before.
        Assert.Null(UpdateModels.Pick(boards, Model, null, new Dictionary<string, string?> { [R36S] = "v0.5.1", [R36] = "v0.5.1" }));
        Assert.Null(UpdateModels.Pick(boards, Model, null));
        Assert.Equal([R36, R36S], UpdateModels.Choices(boards, Model));
        // Never an image that does not list the card, however new.
        var other = new Dictionary<string, IReadOnlyList<string>?> { [R36S] = [Model], [R36] = ["R36MAX2 (1024x768)"] };
        Assert.Equal(R36S, UpdateModels.Pick(other, Model, null, new Dictionary<string, string?> { [R36S] = "v0.4.0", [R36] = "v0.5.1" }));
    }

    [Fact]
    public void SaysWhyASystemUpdateDoesNotStart()
    {
        var checking = new CardImageWork(CardImageWorkKind.Checking);
        Assert.Equal(SystemUpdateRefusal.Busy, SystemUpdateCheck.Check(true, checking, false, false, true, false, true, false));
        Assert.Equal(SystemUpdateRefusal.ImageComing, SystemUpdateCheck.Check(false, checking, true, false, true, false, true, false));
        Assert.Equal(SystemUpdateRefusal.ImageComing, SystemUpdateCheck.Check(false, new CardImageWork(CardImageWorkKind.System, "v0.5.1"), false, true, false, true, true, false));
        Assert.Equal(SystemUpdateRefusal.ChooseBoard, SystemUpdateCheck.Check(false, null, true, false, false, false, false, false));
        Assert.Equal(SystemUpdateRefusal.NoImage, SystemUpdateCheck.Check(false, null, false, false, true, false, false, false));
        Assert.Equal(SystemUpdateRefusal.ReadOnly, SystemUpdateCheck.Check(false, null, false, true, true, true, false, false));
        Assert.Equal(SystemUpdateRefusal.UpToDate, SystemUpdateCheck.Check(false, null, false, true, false, false, true, true));
        Assert.Equal(SystemUpdateRefusal.NoSystemFiles, SystemUpdateCheck.Check(false, null, false, true, false, true, true, false));
        Assert.Null(SystemUpdateCheck.Check(false, null, false, true, false, true, true, true));
        Assert.Null(SystemUpdateCheck.Check(false, null, false, true, false, true, false, false));
    }

    [Fact]
    public void EraseAndWriteWaitsForTheWholeImage()
    {
        // The check, the image and its Runtime and Launcher: the image here is the newest only once all are in.
        foreach (var kind in new[] { CardImageWorkKind.Checking, CardImageWorkKind.Image, CardImageWorkKind.System })
        {
            Assert.Equal(EraseRefusal.ImageComing, EraseCheck.Check(true, new CardImageWork(kind, "v0.5.1"), true));
        }
        Assert.Equal(EraseRefusal.NoImage, EraseCheck.Check(true, null, false));
        Assert.Null(EraseCheck.Check(true, null, true));
        // A file chosen on this PC is written as chosen.
        Assert.Null(EraseCheck.Check(false, new CardImageWork(CardImageWorkKind.Image, "v0.5.1"), false));
    }

    [Fact]
    public void AfterAConfirmationOnlyTheImageConfirmedIsWritten()
    {
        Assert.Null(CardImagePlan.AfterConfirmation("v0.5.1", "v0.5.1", null));
        // A newer image finished downloading while the dialog was up: the older one is not written.
        Assert.Equal(CardImageChange.Changed, CardImagePlan.AfterConfirmation("v0.5.0", "v0.5.1", null));
        // The image went: nothing is written either.
        Assert.Equal(CardImageChange.Changed, CardImagePlan.AfterConfirmation("v0.5.0", null, null));
        // The newest started coming meanwhile, its Runtime and Launcher included.
        Assert.Equal(CardImageChange.Coming, CardImagePlan.AfterConfirmation("v0.5.0", "v0.5.0", new CardImageWork(CardImageWorkKind.Checking)));
        Assert.Equal(CardImageChange.Coming, CardImagePlan.AfterConfirmation("v0.5.1", "v0.5.1", new CardImageWork(CardImageWorkKind.System, "v0.5.1")));
    }

    [Fact]
    public async Task WritesWaitWhileAUserStartedDownloadRuns()
    {
        var source = new FakeImageSource { HoldSystem = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        source.Images[R36Stable] = "v0.5.0";
        using var images = new CardImages(source, () => source.Now());
        // Offline, the image here was chosen and an erase confirmed with it.
        source.Site = null;
        await images.RefreshAsync(() => R36Stable, "offline");
        var chosen = source.Cached(R36Stable);
        Assert.Null(EraseCheck.Check(true, images.Work(R36Stable), chosen is not null));
        // The site answers: metadata refresh advertises v0.5.1 without auto-downloading or blocking v0.5.0.
        source.Site = new() { [R36] = "v0.5.1" };
        await images.RefreshAsync(() => R36Stable, "the Gizlet site answered again");
        Assert.Null(images.Work(R36Stable));
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.5.1", "v0.5.0"), images.Status(R36Stable));
        Assert.Null(CardImagePlan.AfterConfirmation(chosen, source.Cached(R36Stable), images.Work(R36Stable)));
        // Once the user starts downloading v0.5.1 explicitly, writes wait until its image and system bundle finish.
        var download = source.DownloadImageAsync(R36Stable);
        for (var i = 0; i < 100 && images.Work(R36Stable)?.Kind != CardImageWorkKind.System; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        var work = images.Work(R36Stable)!;
        Assert.Equal(new CardImageWork(CardImageWorkKind.System, "v0.5.1"), work);
        Assert.Equal(EraseRefusal.ImageComing, EraseCheck.Check(true, work, true));
        Assert.Equal(SystemUpdateRefusal.ImageComing, SystemUpdateCheck.Check(false, work, false, true, false, true, true, false));
        Assert.Equal(CardImageChange.Coming, CardImagePlan.AfterConfirmation(chosen, source.Cached(R36Stable), work));
        source.HoldSystem.SetResult();
        Assert.True(await download);
        Assert.Null(images.Work(R36Stable));
        // Done: the erase confirmed with v0.5.0 still does not write it; v0.5.1 is ready, confirmed again.
        Assert.Equal(CardImageChange.Changed, CardImagePlan.AfterConfirmation(chosen, source.Cached(R36Stable), images.Work(R36Stable)));
        Assert.Null(CardImagePlan.AfterConfirmation(source.Cached(R36Stable), source.Cached(R36Stable), images.Work(R36Stable)));
        Assert.Null(EraseCheck.Check(true, images.Work(R36Stable), true));
    }

    [Fact]
    public async Task RefreshChecksMetadataOnlyAndNeverAutoDownloads()
    {
        var source = new FakeImageSource();
        using var images = new CardImages(source, () => source.Now());
        var plan = await images.RefreshAsync(() => R36Stable, "test");
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadImage, "v0.5.1"), plan);
        Assert.Empty(source.Downloads);
        Assert.False(source.Images.ContainsKey(R36Stable));
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.5.1", null), images.Status(R36Stable));
        Assert.Null(images.Work(R36Stable));

        // Under a minute later: the metadata answer is reused without hitting the site again.
        source.Now = () => DateTimeOffset.UnixEpoch.AddSeconds(30);
        Assert.Equal(CardImageAction.DownloadImage, (await images.RefreshAsync(() => R36Stable, "test"))!.Action);
        Assert.Equal(1, source.Checks);
        Assert.Empty(source.Downloads);

        // Cached older image stays usable immediately while a newer release is available.
        source.Images[R36Stable] = "v0.5.0";
        source.Systems.Add($"{R36}|{ReleaseChannel.Stable}@v0.5.0");
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.5.1", "v0.5.0"), images.Status(R36Stable));
        Assert.Null(images.Work(R36Stable));
        Assert.Null(EraseCheck.Check(true, images.Work(R36Stable), hasImage: true));
        Assert.Null(CardImagePlan.AfterConfirmation("v0.5.0", source.Cached(R36Stable), images.Work(R36Stable)));

        // Explicit download updates the image in place and moves status to Current.
        Assert.True(await source.DownloadImageAsync(R36Stable));
        Assert.Equal("v0.5.1", source.Images[R36Stable]);
        Assert.Equal(CardImageState.Current, images.Status(R36Stable)!.State);
        Assert.Null(images.Work(R36Stable));

        // Later, a newer release is advertised without auto-downloading.
        source.Now = () => DateTimeOffset.UnixEpoch.AddMinutes(5);
        source.Site![R36] = "v0.5.2";
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadImage, "v0.5.2"), await images.RefreshAsync(() => R36Stable, "test"));
        Assert.Equal(2, source.Checks);
        Assert.Equal("v0.5.1", source.Images[R36Stable]);
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.5.2", "v0.5.1"), images.Status(R36Stable));
    }

    [Fact]
    public async Task LocalCachedImageIsReadyEvenWithoutSystemBundleUntilExplicitDownload()
    {
        var source = new FakeImageSource { Site = new() { [R36] = "v0.5.1", [R36S] = "v0.5.1" } };
        source.Images[R36Stable] = "v0.5.1";
        using var images = new CardImages(source, () => source.Now());
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadSystem, "v0.5.1"), await images.RefreshAsync(() => R36Stable, "test"));
        Assert.Empty(source.Downloads);
        Assert.Equal(CardImageState.Current, images.Status(R36Stable)!.State);
        Assert.Null(images.Work(R36Stable));

        source.Images[R36SStable] = "v0.5.1";
        source.FailSystem = "the network did not answer";
        Assert.False(await source.DownloadSystemAsync(R36SStable));
        var failed = images.Status(R36SStable)!;
        Assert.Equal(CardImageState.Failed, failed.State);
        Assert.Equal("v0.5.1", failed.Cached);
    }

    [Fact]
    public async Task OfflineUsesTheImageHereAndAsksAgainWhenTheSiteAnswers()
    {
        var source = new FakeImageSource { Site = null };
        source.Images[R36Stable] = "v0.5.0";
        using var images = new CardImages(source, () => source.Now());
        Assert.Equal(new CardImagePlan(CardImageAction.Offline, "v0.5.0"), await images.RefreshAsync(() => R36Stable, "test"));
        Assert.Empty(source.Downloads);
        var offline = images.Status(R36Stable)!;
        Assert.Equal(CardImageState.Offline, offline.State);
        Assert.Equal("v0.5.0", offline.Cached);
        Assert.Equal("the network did not answer", offline.Reason);
        Assert.True(images.WaitsForSite);
        // A failed check is never reused: the next refresh asks again.
        await images.RefreshAsync(() => R36Stable, "test");
        Assert.Equal(2, source.Checks);
        // The site answers a background check: the page refreshes metadata once and advertises the update.
        source.Site = new() { [R36] = "v0.5.1" };
        await source.CheckReleaseAsync();
        Assert.True(images.SiteAnswered());
        Assert.False(images.SiteAnswered());
        await images.RefreshAsync(() => R36Stable, "the Gizlet site answered again");
        Assert.Equal("v0.5.0", source.Images[R36Stable]);
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.5.1", "v0.5.0"), images.Status(R36Stable));
        Assert.False(images.WaitsForSite);
    }

    [Fact]
    public async Task AFailedDownloadKeepsTheImageHere()
    {
        var source = new FakeImageSource { FailDownload = "the image does not match its SHA-256" };
        source.Images[R36Stable] = "v0.5.0";
        source.Systems.Add($"{R36}|{ReleaseChannel.Stable}@v0.5.0");
        using var images = new CardImages(source, () => source.Now());
        await images.RefreshAsync(() => R36Stable, "test");
        Assert.False(await source.DownloadImageAsync(R36Stable));
        Assert.Equal("v0.5.0", source.Images[R36Stable]);
        var failed = images.Status(R36Stable)!;
        Assert.Equal(new CardImageStatus(CardImageState.Failed, "v0.5.1", "v0.5.0", "the image does not match its SHA-256"), failed);
        Assert.False(images.WaitsForSite);
    }

    [Fact]
    public async Task MetadataRefreshNeverDownloadsEvenWhenEnabled()
    {
        var source = new FakeImageSource();
        source.Images[R36Stable] = "v0.5.0";
        using var images = new CardImages(source, () => source.Now()) { Protected = () => "v0.5.0", Busy = () => true, Downloads = true };
        await images.RefreshAsync(() => R36Stable, "test");
        Assert.Empty(source.Downloads);
        images.Protected = () => null;
        images.Busy = () => false;
        await images.RefreshAsync(() => R36Stable, "test");
        Assert.Empty(source.Downloads);
    }

    [Fact]
    public async Task WithoutTheCardsBoardOnlyTheReleaseIsAsked()
    {
        var source = new FakeImageSource { Site = null };
        using var images = new CardImages(source, () => source.Now());
        Assert.Null(await images.RefreshAsync(() => null, "test"));
        Assert.True(images.WaitsForSite);
        Assert.Empty(source.Downloads);
        // Nothing to say about a board not known, but that the site is offline.
        Assert.Equal(CardImageState.Offline, images.Status(null)!.State);
    }

    [Fact]
    public async Task MetadataCheckDoesNotBlockWritingACachedImage()
    {
        var source = new FakeImageSource { HoldCheck = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        source.Images[R36Stable] = "v0.5.0";
        using var images = new CardImages(source, () => source.Now());
        var changes = 0;
        images.Changed += (_, _) => changes++;
        var first = images.RefreshAsync(() => R36Stable, "selected");
        Assert.Null(images.Work(R36Stable));
        Assert.Equal(new CardImageStatus(CardImageState.Checking, Cached: "v0.5.0"), images.Status(R36Stable));
        Assert.Null(EraseCheck.Check(true, images.Work(R36Stable), hasImage: true));
        Assert.False(images.SiteAnswered());
        // A second refresh waits for the first, then reuses its fresh metadata answer.
        var second = images.RefreshAsync(() => R36Stable, "opened");
        source.HoldCheck.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(1, source.Checks);
        Assert.Empty(source.Downloads);
        Assert.Equal(CardImageAction.DownloadImage, (await second)!.Action);
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.5.1", "v0.5.0"), images.Status(R36Stable));
        Assert.Null(images.Work(R36Stable));
        Assert.True(changes >= 2);
    }

    [Fact]
    public async Task QueuedRefreshForAnotherBoardChecksMetadataOnly()
    {
        var source = new FakeImageSource
        {
            Site = new() { [OsImages.Rk3326] = "v0.17.2", [OsImages.H700] = "v0.17.2" },
            HoldCheck = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        using var images = new CardImages(source, () => source.Now());
        var first = images.RefreshAsync(() => Rk3326Stable, "initial");
        var second = images.RefreshAsync(() => H700Stable, "switched");
        Assert.Equal(CardImageState.Checking, images.Status(H700Stable)?.State);
        Assert.Null(images.Work(H700Stable));

        source.HoldCheck.SetResult();
        await Task.WhenAll(first, second);
        Assert.Empty(source.Downloads);
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.17.2", null), images.Status(Rk3326Stable));
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.17.2", null), images.Status(H700Stable));
        Assert.Null(images.Work(H700Stable));
    }

    [Fact]
    public void DecidesCorrectlyAcrossDevAndStableTags()
    {
        // Numeric prerelease ordering: v0.43.6-dev.2 < v0.43.6-dev.10 < v0.43.6 < v0.43.7-dev.1
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadImage, "v0.43.6-dev.10"), CardImagePlan.Decide("v0.43.6-dev.2", true, "v0.43.6-dev.10"));
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadImage, "v0.43.6"), CardImagePlan.Decide("v0.43.6-dev.10", true, "v0.43.6"));
        Assert.Equal(new CardImagePlan(CardImageAction.Current, "v0.43.6"), CardImagePlan.Decide("v0.43.6", true, "v0.43.6"));
        Assert.Equal(new CardImagePlan(CardImageAction.Current, "v0.43.6"), CardImagePlan.Decide("v0.43.6", true, "v0.43.6-dev.10"));
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadImage, "v0.43.7-dev.1"), CardImagePlan.Decide("v0.43.6", true, "v0.43.7-dev.1"));
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadSystem, "v0.43.6-dev.10"), CardImagePlan.Decide("v0.43.6-dev.10", false, "v0.43.6-dev.10"));
    }

    [Fact]
    public async Task IsolatesChannelErrorsAndStateAcrossStableAndDev()
    {
        var source = new FakeImageSource();
        source.Sites[ReleaseChannel.Stable] = new() { [OsImages.Rk3326] = "v0.43.5" };
        source.Sites[ReleaseChannel.Dev] = null; // Dev feed fails while Stable succeeds.
        using var images = new CardImages(source, () => source.Now());

        var stablePlan = await images.RefreshAsync(() => Rk3326Stable, "stable");
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadImage, "v0.43.5"), stablePlan);
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.43.5", null), images.Status(Rk3326Stable));
        Assert.Equal(CardImageState.Offline, images.Status(Rk3326Dev)!.State);
        Assert.Equal("dev feed did not answer", images.Status(Rk3326Dev)!.Reason);

        // Once Dev recovers, both channels track independent versions and downloads.
        source.Sites[ReleaseChannel.Dev] = new() { [OsImages.Rk3326] = "v0.43.6-dev.10" };
        source.Images[Rk3326Dev] = "v0.43.6-dev.2";
        var devPlan = await images.RefreshAsync(() => Rk3326Dev, "dev");
        Assert.Equal(new CardImagePlan(CardImageAction.DownloadImage, "v0.43.6-dev.10"), devPlan);
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.43.6-dev.10", "v0.43.6-dev.2"), images.Status(Rk3326Dev));
        Assert.True(await source.DownloadImageAsync(Rk3326Dev));
        Assert.Equal(CardImageState.Current, images.Status(Rk3326Dev)!.State);
        // Stable remains untouched and still uncached.
        Assert.Equal(new CardImageStatus(CardImageState.UpdateAvailable, "v0.43.5", null), images.Status(Rk3326Stable));
    }

    [Fact]
    public void CardDefaultsApplyChannelOncePerCardAndRespectManualSwitches()
    {
        var defaults = new CardBoardDefaults();

        // Card not opened yet (systemChannel null): does not change channel or lock out future defaulting.
        Assert.False(defaults.TryApplyCardChannelDefault("card-dev", null, ReleaseChannel.Stable, out var ch));
        Assert.Equal(ReleaseChannel.Stable, ch);

        // Opening the Dev card defaults SelectedChannel once to Dev.
        Assert.True(defaults.TryApplyCardChannelDefault("card-dev", "dev", ReleaseChannel.Stable, out ch));
        Assert.Equal(ReleaseChannel.Dev, ch);

        // Manual switch back to Stable on the same card is preserved across subsequent reloads.
        defaults.OnUserSelectedChannel("card-dev");
        Assert.False(defaults.TryApplyCardChannelDefault("card-dev", "dev", ReleaseChannel.Stable, out ch));
        Assert.Equal(ReleaseChannel.Stable, ch);

        // Opening a different Stable card resets per-card state and defaults to Stable.
        Assert.True(defaults.TryApplyCardChannelDefault("card-stable", "stable", ReleaseChannel.Dev, out ch));
        Assert.Equal(ReleaseChannel.Stable, ch);

        // Manual choice made BEFORE opening a card (same card key) is never overwritten on open.
        defaults.SelectCard("card-manual-first");
        defaults.OnUserSelectedChannel("card-manual-first");
        Assert.False(defaults.TryApplyCardChannelDefault("card-manual-first", "stable", ReleaseChannel.Dev, out ch));
        Assert.Equal(ReleaseChannel.Dev, ch);

        // Even if SelectCard was not called beforehand for a card, OnUserSelectedChannel / OnUserSelectedBoard
        // binds to that card key so a subsequent open/sync preserves the confirmed channel.
        defaults.OnUserSelectedChannel("card-pick-update");
        Assert.False(defaults.TryApplyCardChannelDefault("card-pick-update", "dev", ReleaseChannel.Stable, out ch));
        Assert.Equal(ReleaseChannel.Stable, ch);
    }

    [Fact]
    public void H700VariantsStayDistinctAndCardDefaultsPreserveManualSwitches()
    {
        // H700 LPDDR4 and H700 LPDDR3 remain distinct canonical boards while sharing the H700 DTB family.
        Assert.Equal(OsImages.H700, OsImages.CanonicalBoard(OsImages.H700));
        Assert.Equal(OsImages.H700Lpddr3, OsImages.CanonicalBoard(OsImages.H700Lpddr3));
        Assert.Equal([OsImages.H700], OsImages.CompatibleBoards(OsImages.H700));
        Assert.Equal([OsImages.H700Lpddr3], OsImages.CompatibleBoards(OsImages.H700Lpddr3));
        Assert.True(OsImages.SharesStartBoards(OsImages.H700, OsImages.H700Lpddr3));
        Assert.False(OsImages.SharesStartBoards(OsImages.H700, OsImages.A133));
        Assert.True(OsImages.IsMemoryVariantMismatch(OsImages.H700, OsImages.H700Lpddr3));
        Assert.True(OsImages.IsMemoryVariantMismatch(OsImages.H700Lpddr3, OsImages.H700));
        Assert.False(OsImages.IsMemoryVariantMismatch(OsImages.H700, OsImages.H700));
        Assert.False(OsImages.IsMemoryVariantMismatch(OsImages.H700, OsImages.Rk3326));

        var cached = new Dictionary<string, CardImage>(StringComparer.Ordinal)
        {
            [OsImages.Rk3326] = new("rk.img", 1, new string('0', 64), true, "v0.35.1"),
            [OsImages.H700] = new("h700.img", 1, new string('1', 64), true, "v0.35.1"),
        };
        string[] released = [OsImages.Rk3326, OsImages.Rk3566, OsImages.A133, OsImages.H700, OsImages.H700Lpddr3];

        // 1. Inserting an H700 LPDDR3 card when releases are loaded defaults to H700Lpddr3 (never H700).
        var defaults = new CardBoardDefaults();
        Assert.True(defaults.TryApplyCardDefault("card-lpddr3", OsImages.H700Lpddr3, null, released, cached, out var next));
        Assert.Equal(OsImages.H700Lpddr3, next);

        // 2. Manual user switch on the same card is never overwritten by subsequent polls.
        defaults.OnUserSelectedBoard("card-lpddr3");
        Assert.False(defaults.TryApplyCardDefault("card-lpddr3", OsImages.H700Lpddr3, OsImages.H700, released, cached, out _));

        // 3. Switching to an H700 LPDDR4 card resets per-card state and defaults to H700.
        Assert.True(defaults.TryApplyCardDefault("card-lpddr4", OsImages.H700, OsImages.H700Lpddr3, released, cached, out next));
        Assert.Equal(OsImages.H700, next);

        // 4. Deferred defaulting when releases are empty and H700Lpddr3 is not cached yet.
        // Retrying while releases are still empty (e.g. during busy->idle rebuilds) keeps it pending
        // until releases arrive, then applies when retried after becoming idle.
        var deferred = new CardBoardDefaults();
        Assert.False(deferred.TryApplyCardDefault("card-defer", OsImages.H700Lpddr3, null, [], cached, out _));
        Assert.False(deferred.TryApplyDeferred("card-defer", null, [], cached, out _));
        Assert.True(deferred.TryApplyDeferred("card-defer", null, released, cached, out next));
        Assert.Equal(OsImages.H700Lpddr3, next);
        Assert.False(deferred.TryApplyDeferred("card-defer", next, released, cached, out _));

        // 5. If the user manually switches before releases arrive, deferred default is dropped.
        var deferredManual = new CardBoardDefaults();
        Assert.False(deferredManual.TryApplyCardDefault("card-defer-2", OsImages.H700Lpddr3, null, [], cached, out _));
        deferredManual.OnUserSelectedBoard("card-defer-2");
        Assert.False(deferredManual.TryApplyDeferred("card-defer-2", OsImages.H700, released, cached, out _));

        // 6. Delayed GIZLETBOOT mount (board null initially, then populated) still defaults once mounted.
        var delayed = new CardBoardDefaults();
        Assert.False(delayed.TryApplyCardDefault("card-delayed", null, null, released, cached, out _));
        Assert.True(delayed.TryApplyCardDefault("card-delayed", OsImages.H700Lpddr3, null, released, cached, out next));
        Assert.Equal(OsImages.H700Lpddr3, next);
    }
}
