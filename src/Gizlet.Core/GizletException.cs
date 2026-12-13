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
    SignatureInvalid,
    UpdateBadManifest,
    UpdateDownloadMismatch,
    UpdatePublisher,
    ImageBadChecksum,
    ImageBadLayout,
    ImageTooLarge,
    DiskChanged,
    DiskNotEligible,
    DiskWriteFailed,
    DiskVerifyFailed,
    CardUpdateIncompatible,
    CardUpdateBootFiles,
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
}

public sealed class GizletException(GizletError error, string detail, Exception? inner = null)
    : Exception($"{error}: {detail}", inner)
{
    public GizletError Error { get; } = error;
    public string Detail { get; } = detail;
    /// <summary>For <see cref="GizletError.DiskVerifyFailed"/>: the byte offset on the card where read-back differed.</summary>
    public long? Offset { get; init; }
}
