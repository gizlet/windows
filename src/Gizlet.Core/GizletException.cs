namespace Gizlet.Core;

/// <summary>What went wrong, for the Launcher to say in the user's language.</summary>
public enum GizletError
{
    PackageUnreadable,
    PackageTooLarge,
    PackageBadPath,
    PackageLink,
    PackageEncrypted,
    PackageDuplicatePath,
    PackageNoManifest,
    PackageBadManifest,
    PackageChecksums,
    PackageService,
    PackageWrongPlatform,
    PackageNoEntry,
    PackageEntryNotExecutable,
    PackageDownloadMismatch,
    AppRunning,
    AppNotInstalled,
    ProfileNotFound,
    ProfileCurrent,
    ProfileLast,
    ProfileBadName,
    StoreUnavailable,
    StoreNoPackage,
    StoreNotReady,
    /// <summary>A Store API or package download stalled or exceeded its timeout.</summary>
    DownloadTimedOut,
    SignatureInvalid,
    UpdateBadManifest,
    UpdateDownloadMismatch,
    UpdatePublisher,
    ImageBadChecksum,
    ImageBadLayout,
    /// <summary>The chosen image path is not on a local drive (for example a UNC, <c>\\wsl$</c>, or network drive path).</summary>
    ImageNotLocal,
    /// <summary>The chosen image path is missing, a directory, or a symbolic link / reparse point rather than a regular file.</summary>
    ImageNotRegularFile,
    ImageTooLarge,
    DiskChanged,
    DiskNotEligible,
    DiskWriteFailed,
    DiskVerifyFailed,
    CardUpdateIncompatible,
    CardUpdateBootFiles,
    /// <summary>The system update succeeded, but writing back and verifying <c>setup.ini</c> or <c>authorized_keys</c> on <c>GIZLETBOOT</c> failed.</summary>
    CardUpdateBootFilesRestoreFailed,
    /// <summary>The card already uses the 4-partition storage-v2 layout and cannot be updated with an older image lacking <c>storage-v2</c>.</summary>
    CardUpdateDowngrade,
    /// <summary>A package's target is not one the card's handheld runs.</summary>
    HandheldWrongTarget,
    /// <summary>A full-tier package for a lite handheld.</summary>
    HandheldNeedsFull,
    /// <summary>A package's ID is not a valid one, or not the one expected.</summary>
    HandheldBadId,
    /// <summary>gizlet-card is not shipped with this build, or is not the pinned one.</summary>
    CardToolMissing,
    /// <summary>The image's update models do not include the card's board and display.</summary>
    CardUpdateModel,
    AppDataLink,
    /// <summary>A Schema 4 package is missing one or more required sibling .gzla asset packs.</summary>
    PackageMissingAsset,
    /// <summary>A .gzla asset pack is invalid, tampered, or does not match the manifest.</summary>
    PackageBadAsset,
    /// <summary>An installed asset pack failed integrity checks and must be downloaded fresh.</summary>
    AssetReuseInvalid,
    /// <summary>The Store answered 409 launcher_upgrade_required: this Launcher version cannot install the package.</summary>
    StoreLauncherUpgradeRequired,
    /// <summary>The card's Gizlet OS only supports inbox schema 1 and must be updated before staging split-asset changes.</summary>
    CardInboxUpgradeRequired,
    /// <summary>Cannot remove an asset slot declared <c>required = true</c>.</summary>
    AssetRequired,
    /// <summary>An optional DLC for this installed version is no longer available on the Store; update the base app first.</summary>
    AssetVersionOutdated,
    /// <summary>A required local asset slot is not bound yet.</summary>
    AssetSlotMissing,
    /// <summary>A required local asset slot's bound path or removable drive is currently offline.</summary>
    AssetSlotOffline,
    /// <summary>The chosen folder or file lies inside a sensitive system or credential directory and cannot be scanned or bound.</summary>
    SensitivePathForbidden,
}

public sealed class GizletException(GizletError error, string detail, Exception? inner = null)
    : Exception($"{error}: {detail}", inner)
{
    public GizletError Error { get; } = error;
    public string Detail { get; } = detail;
    /// <summary>For <see cref="GizletError.DiskVerifyFailed"/>: the byte offset on the card where read-back differed.</summary>
    public long? Offset { get; init; }
}
