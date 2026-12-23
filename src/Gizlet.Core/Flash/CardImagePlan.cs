namespace Gizlet.Core.Flash;

public enum CardImageAction
{
    /// <summary>The image on this PC is the newest, and its release's system update is here too.</summary>
    Current,
    /// <summary>The image on this PC is the newest; its release's system update is still to download.</summary>
    DownloadSystem,
    /// <summary>The newest release's image is missing, or newer than the one on this PC.</summary>
    DownloadImage,
    /// <summary>The newest release is not known (offline, or the site failed): the image on this PC, if any, is used.</summary>
    Offline,
}

/// <summary>
/// What the TF card page does about the Gizlet OS image it writes, once it has asked the Gizlet site
/// for the newest release. It never needs a visit to Updates: a missing or older image, and its
/// release's system update, are downloaded; offline, the image already on this PC is used.
/// <see cref="Tag"/> is the release downloaded, or the one on this PC.
/// </summary>
public sealed record CardImagePlan(CardImageAction Action, string? Tag)
{
    /// <param name="cached">The release of the board's image on this PC, if any.</param>
    /// <param name="cachedHasSystem">Whether that release's system update is on this PC too (or it has none).</param>
    /// <param name="newest">The newest release's image for the board; null when the site could not say.</param>
    public static CardImagePlan Decide(string? cached, bool cachedHasSystem, string? newest)
    {
        if (newest is null) return new(CardImageAction.Offline, cached);
        if (cached is null || GizletVersion.Compare(cached, newest) < 0) return new(CardImageAction.DownloadImage, newest);
        return new(cachedHasSystem ? CardImageAction.Current : CardImageAction.DownloadSystem, cached);
    }

    /// <summary>
    /// The board whose newest image a card gets: only the card's own. A board chosen for the card comes
    /// first. Without a model reported by the card's kernel, none until one is chosen. Otherwise the
    /// board of the image on this PC whose update models list the model, while the newest release still
    /// has that board; an image kept under a board name the release no longer lists gives way to the
    /// release's one image (one Gizlet OS image runs on the R36S and R36MAX2), as does a card no image
    /// here lists, whose download is then checked against the card's model like any other. With several
    /// boards in the release and none known to be the card's, none until one is chosen.
    /// </summary>
    /// <param name="cached">Each image on this PC by board, with its update models (null when it has no list).</param>
    /// <param name="released">The boards of the newest release; empty when it is not known.</param>
    /// <param name="detectedBoard">The canonical SoC board detected from the card's boot partition, if known.</param>
    public static string? CardBoard(IReadOnlyDictionary<string, IReadOnlyList<string>?> cached, IReadOnlyCollection<string> released, string? machineModel, string? chosen, string? detectedBoard = null)
    {
        ArgumentNullException.ThrowIfNull(cached);
        ArgumentNullException.ThrowIfNull(released);
        if (chosen is not null && (cached.ContainsKey(chosen) || released.Contains(chosen, StringComparer.Ordinal))) return chosen;
        if (detectedBoard is not null)
        {
            var compatible = OsImages.CompatibleBoards(detectedBoard);
            foreach (var candidate in compatible)
            {
                if (released.Contains(candidate, StringComparer.Ordinal)) return candidate;
            }
            foreach (var candidate in compatible)
            {
                if (cached.ContainsKey(candidate)) return candidate;
            }
            return released.Count == 0 ? detectedBoard : null;
        }
        if (machineModel is null) return null;
        var listing = cached.Where(pair => pair.Value?.Contains(machineModel, StringComparer.Ordinal) == true).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToList();
        var stillReleased = listing.Where(board => released.Contains(board, StringComparer.Ordinal)).ToList();
        if (stillReleased.Count == 1) return stillReleased[0];
        if (stillReleased.Count > 1) return null;
        if (released.Count == 1) return released.First();
        // Offline: the image here that lists the card's model.
        if (released.Count == 0 && listing.Count == 1) return listing[0];
        return null;
    }

    /// <summary>
    /// After a confirmation, right before writing: null when the downloaded image chosen before it
    /// (<paramref name="chosen"/>, its release) is still the one to write; otherwise why not, so an older
    /// image is never written once a newer one is here or coming. <paramref name="now"/> is the image to
    /// write now, and <paramref name="work"/> what the page is doing about it.
    /// </summary>
    public static CardImageChange? AfterConfirmation(string? chosen, string? now, CardImageWork? work)
    {
        if (work is not null) return CardImageChange.Coming;
        return string.Equals(chosen, now, StringComparison.Ordinal) && now is not null ? null : CardImageChange.Changed;
    }

    /// <summary>
    /// The board whose image Erase and write uses: the one picked, while there is an image of it here or
    /// in the newest release; else the newest release's first board; else the first image on this PC.
    /// </summary>
    public static string? EraseBoard(IReadOnlyCollection<string> cached, IReadOnlyCollection<string> released, string? picked)
    {
        ArgumentNullException.ThrowIfNull(cached);
        ArgumentNullException.ThrowIfNull(released);
        if (picked is not null && (cached.Contains(picked, StringComparer.Ordinal) || released.Contains(picked, StringComparer.Ordinal))) return picked;
        var sortedReleased = OsImages.SortBoards(released);
        if (sortedReleased.Count > 0) return sortedReleased[0];
        var sortedCached = OsImages.SortBoards(cached);
        return sortedCached.Count > 0 ? sortedCached[0] : null;
    }
}

public enum CardImageWorkKind
{
    /// <summary>Asking the Gizlet site for the newest release.</summary>
    Checking,
    /// <summary>Downloading the newest release's image.</summary>
    Image,
    /// <summary>Downloading the release's system update (Runtime and Launcher), after its image.</summary>
    System,
}

/// <summary>
/// What the TF card page is doing about its image now. Update system and Erase and write both wait for all
/// of it, the release's Runtime and Launcher included: the image is the newest one here only once they are in.
/// </summary>
public sealed record CardImageWork(CardImageWorkKind Kind, string? Tag = null);

/// <summary>Why the image chosen before a confirmation is not written after it.</summary>
public enum CardImageChange
{
    /// <summary>The newest is being looked for or downloaded now.</summary>
    Coming,
    /// <summary>Another image is the one to write now: a newer one finished downloading meanwhile.</summary>
    Changed,
}

public enum EraseRefusal
{
    /// <summary>The newest image is being looked for or downloaded, its Runtime and Launcher included.</summary>
    ImageComing,
    /// <summary>No Gizlet OS image is on this PC.</summary>
    NoImage,
}

public static class EraseCheck
{
    /// <summary>
    /// Why Erase and write with the downloaded image (<paramref name="official"/>) cannot start now; null when
    /// it can, or when it writes a file chosen on this PC.
    /// </summary>
    public static EraseRefusal? Check(bool official, CardImageWork? work, bool hasImage)
    {
        if (!official) return null;
        if (work is not null) return EraseRefusal.ImageComing;
        return hasImage ? null : EraseRefusal.NoImage;
    }
}

/// <summary>A download of a board's image or its release's system update, as far as it has come.</summary>
public sealed record CardImageTransfer(string Tag, bool System, double? Fraction, bool Unpacking = false);

public enum CardImageState
{
    Checking,
    Downloading,
    /// <summary>The newest release's image is on this PC.</summary>
    Current,
    /// <summary>A newer release is available; <see cref="CardImageStatus.Cached"/> (if any) stays in use until the user clicks to update or download.</summary>
    UpdateAvailable,
    /// <summary>The Gizlet site could not be asked; the image on this PC, if any, is used.</summary>
    Offline,
    /// <summary>The newest could not be downloaded; the image on this PC, if any, is used.</summary>
    Failed,
}

/// <summary>What the TF card page says about its image: <see cref="Tag"/> the newest, <see cref="Cached"/> the one on this PC.</summary>
public sealed record CardImageStatus(CardImageState State, string? Tag = null, string? Cached = null, string? Reason = null, CardImageTransfer? Transfer = null);

public enum SystemUpdateRefusal
{
    /// <summary>Something is being written to or read from the card.</summary>
    Busy,
    /// <summary>The newest image is being looked for or downloaded: the update waits for it rather than write an older one.</summary>
    ImageComing,
    /// <summary>The card has not said which handheld it is in: its model is chosen first.</summary>
    ChooseBoard,
    /// <summary>No Gizlet OS image for the card's handheld is on this PC.</summary>
    NoImage,
    /// <summary>The opened card can only be viewed.</summary>
    ReadOnly,
    /// <summary>The card has the image's release, or a newer one, already.</summary>
    UpToDate,
    /// <summary>The release's Runtime and Launcher, which go in the card's inbox with the system, are not on this PC.</summary>
    NoSystemFiles,
}

public static class SystemUpdateCheck
{
    /// <summary>
    /// The first reason an update of a card's system cannot start, in the order the person can do
    /// something about it; null when it can. Every way of asking for an update says this reason
    /// instead of doing nothing.
    /// </summary>
    public static SystemUpdateRefusal? Check(bool busy, CardImageWork? work, bool chooseBoard, bool hasImage, bool readOnly, bool newer, bool needsSystemFiles, bool hasSystemFiles)
    {
        if (busy) return SystemUpdateRefusal.Busy;
        if (work is not null) return SystemUpdateRefusal.ImageComing;
        if (!hasImage) return chooseBoard ? SystemUpdateRefusal.ChooseBoard : SystemUpdateRefusal.NoImage;
        if (readOnly) return SystemUpdateRefusal.ReadOnly;
        if (!newer) return SystemUpdateRefusal.UpToDate;
        if (needsSystemFiles && !hasSystemFiles) return SystemUpdateRefusal.NoSystemFiles;
        return null;
    }
}
