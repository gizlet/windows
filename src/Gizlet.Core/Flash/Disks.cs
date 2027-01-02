using System.Globalization;

namespace Gizlet.Core.Flash;

/// <summary>Windows storage bus type as reported by <c>STORAGE_DEVICE_DESCRIPTOR.BusType</c>.</summary>
public enum DiskBus
{
    Other,
    Usb,
    Sd,
    Mmc,
    Scsi,
    Ata,
    Sata,
    Raid,
    Iscsi,
    Sas,
    Virtual,
    FileBackedVirtual,
    Spaces,
    Nvme,
}

/// <summary>Structured reason why a disk is refused for writing or opening.</summary>
public enum DiskRefusalReason
{
    HoldsSystem,
    NoMedia,
    UnsupportedBus,
    FixedDisk,
    NoMediaChangeCount,
    NoArrivalTime,
    UnsupportedSectorSize,
    SmallerThanImage,
}

/// <summary>How an enumerated disk is presented on the TF card page.</summary>
public enum DiskVisibility
{
    /// <summary>Passed all write safety checks and can be selected, opened, or flashed.</summary>
    Eligible,
    /// <summary>Refused for writing, but relevant to surface with its refusal reason and optional read-only diagnostics.</summary>
    Skipped,
    /// <summary>System disk, internal non-card fixed disk, or empty reader slot: never shown in the UI.</summary>
    Hidden,
}

/// <summary>A non-system disk filtered out by <see cref="DiskRules"/> that is worth explaining on the TF card page.</summary>
public sealed record SkippedDisk(DiskInfo Disk, DiskRefusalReason Reason)
{
    public bool CanInspectBootLogs => DiskRules.CanInspectBootLogsReadOnly(Disk);
}

/// <summary>Result of partitioning all enumerated disks into eligible cards and user-visible skipped disks.</summary>
public sealed record DiskScanResult(
    IReadOnlyList<DiskInfo> Eligible,
    IReadOnlyList<SkippedDisk> Skipped,
    int HiddenSystemCount,
    int HiddenEmptyCount,
    int HiddenInternalCount);

public sealed record DiskVolume
{
    /// <summary><c>\\?\Volume{GUID}\</c>.</summary>
    public string GuidPath { get; init; } = "";
    /// <summary>A drive letter such as <c>E:\</c>, when it has one.</summary>
    public string? MountPoint { get; init; }
    public string? Label { get; init; }
    public string? FileSystem { get; init; }
    public uint? Serial { get; init; }
}

/// <summary>What Windows tells about a disk, as the Launcher (unelevated) and the helper read it.</summary>
public sealed record DiskInfo
{
    public int Number { get; init; }
    /// <summary>The disk's device interface path, stable while it stays plugged in.</summary>
    public string DevicePath { get; init; } = "";
    public long Size { get; init; }
    public int BytesPerSector { get; init; } = 512;
    public DiskBus Bus { get; init; }
    public bool RemovableMedia { get; init; }
    public string Vendor { get; init; } = "";
    public string Product { get; init; } = "";
    public string? Serial { get; init; }
    /// <summary>The reader's media change count: it moves when a card is taken out or put in.</summary>
    public uint? MediaChangeCount { get; init; }
    /// <summary>
    /// When Windows last saw the disk device arrive (a FILETIME): it moves when the whole reader is
    /// unplugged and plugged in again, which can reset the media change count.
    /// </summary>
    public long? ArrivedAt { get; init; }
    public IReadOnlyList<DiskVolume> Volumes { get; init; } = [];
    /// <summary>Holds Windows, the boot or EFI system partition, a page file, or the Launcher itself.</summary>
    public bool HoldsSystem { get; init; }

    public const string GizletBootLabel = "GIZLETBOOT";
    public const string GizletDataLabel = "GIZLETDATA";

    public string Reader => string.Join(' ', new[] { Vendor, Product }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
    public string VolumeNames => string.Join(", ", Volumes.Select(v => v.Label).Where(l => !string.IsNullOrWhiteSpace(l)));
    public bool HasGizletOs => Volumes.Any(v => string.Equals(v.Label, GizletBootLabel, StringComparison.OrdinalIgnoreCase));
    /// <summary>The mounted exFAT <c>GIZLETDATA</c> user storage volume on a 4-partition <c>storage-v2</c> card, if present.</summary>
    public DiskVolume? GizletDataVolume => Volumes.FirstOrDefault(v => string.Equals(v.Label, GizletDataLabel, StringComparison.OrdinalIgnoreCase));
    /// <summary>Whether Windows sees a <c>GIZLETDATA</c> user storage volume on this card (4-partition layout).</summary>
    public bool HasUserDataVolume => GizletDataVolume is not null;
    public bool LooksLikeStockCard => Volumes.Any(v => string.Equals(v.Label, "ROMS", StringComparison.OrdinalIgnoreCase)
        || string.Equals(v.Label, "EASYROMS", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The facts a confirmation was given for. The helper reads them again after elevation and writes
/// nothing unless every one is the same: another card, a card taken out and put back, or a disk
/// renumbered since is refused.
/// </summary>
public sealed record DiskIdentity
{
    public int Number { get; init; }
    public string DevicePath { get; init; } = "";
    public long Size { get; init; }
    public DiskBus Bus { get; init; }
    public string Vendor { get; init; } = "";
    public string Product { get; init; } = "";
    public string? Serial { get; init; }
    public uint? MediaChangeCount { get; init; }
    public long? ArrivedAt { get; init; }
    public IReadOnlyList<string> Volumes { get; init; } = [];

    public static DiskIdentity Of(DiskInfo disk) => new()
    {
        Number = disk.Number,
        DevicePath = disk.DevicePath,
        Size = disk.Size,
        Bus = disk.Bus,
        Vendor = disk.Vendor,
        Product = disk.Product,
        Serial = disk.Serial,
        MediaChangeCount = disk.MediaChangeCount,
        ArrivedAt = disk.ArrivedAt,
        Volumes = disk.Volumes.Select(v => $"{v.GuidPath}|{v.Serial?.ToString("x8", System.Globalization.CultureInfo.InvariantCulture)}").Order(StringComparer.Ordinal).ToList(),
    };

    public bool SameAs(DiskIdentity other) =>
        Number == other.Number
        && string.Equals(DevicePath, other.DevicePath, StringComparison.OrdinalIgnoreCase)
        && Size == other.Size
        && Bus == other.Bus
        && Vendor == other.Vendor
        && Product == other.Product
        && Serial == other.Serial
        && MediaChangeCount == other.MediaChangeCount
        && ArrivedAt == other.ArrivedAt
        && Volumes.SequenceEqual(other.Volumes, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The same reader with the same card in it, its volumes aside: for a card the helper has open, whose
    /// volumes it holds locked and Windows then cannot describe. Opening still needs <see cref="SameAs"/>.
    /// </summary>
    public bool SameMedia(DiskIdentity other) =>
        Number == other.Number
        && string.Equals(DevicePath, other.DevicePath, StringComparison.OrdinalIgnoreCase)
        && Size == other.Size
        && Bus == other.Bus
        && Vendor == other.Vendor
        && Product == other.Product
        && Serial == other.Serial
        && MediaChangeCount == other.MediaChangeCount
        && ArrivedAt == other.ArrivedAt;
}

public static class DiskRules
{
    /// <summary>TF cards are rarely larger: a bigger disk is probably an external drive.</summary>
    public const long LargeCard = 256_000_000_000;

    /// <summary>
    /// Whether <paramref name="bus"/> is an eligible card reader bus: USB, SD, MMC, or SCSI
    /// (used by Windows Storport miniports for built-in PCIe SD/TF card readers such as Realtek, BayHub/O2Micro, and Genesys).
    /// Fixed disks on any bus remain blocked by <see cref="DiskInfo.RemovableMedia"/>.
    /// </summary>
    public static bool IsSupportedBus(DiskBus bus) =>
        bus is DiskBus.Usb or DiskBus.Sd or DiskBus.Mmc or DiskBus.Scsi;

    /// <summary>Compact technical bus name for diagnostics and error messages.</summary>
    public static string BusLabel(DiskBus bus) => bus switch
    {
        DiskBus.Usb => "USB",
        DiskBus.Sd => "SD",
        DiskBus.Mmc => "MMC",
        DiskBus.Scsi => "PCIe/SCSI",
        DiskBus.Ata => "ATA",
        DiskBus.Sata => "SATA",
        DiskBus.Raid => "RAID",
        DiskBus.Iscsi => "iSCSI",
        DiskBus.Sas => "SAS",
        DiskBus.Virtual => "Virtual",
        DiskBus.FileBackedVirtual => "VHD",
        DiskBus.Spaces => "Storage Spaces",
        DiskBus.Nvme => "NVMe",
        _ => "Other",
    };

    /// <summary>
    /// Structured reason why <paramref name="disk"/> may not be written, or <see langword="null"/> when eligible:
    /// only removable media in a USB, SD, MMC, or PCIe/SCSI card reader that reports card changes and arrival time,
    /// never a disk holding Windows or the system, with media present and large enough for the image.
    /// </summary>
    public static DiskRefusalReason? RefusalReason(DiskInfo disk, long imageBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (disk.HoldsSystem) return DiskRefusalReason.HoldsSystem;
        if (disk.Size <= 0) return DiskRefusalReason.NoMedia;
        if (!IsSupportedBus(disk.Bus)) return DiskRefusalReason.UnsupportedBus;
        if (!disk.RemovableMedia) return DiskRefusalReason.FixedDisk;
        if (disk.MediaChangeCount is null) return DiskRefusalReason.NoMediaChangeCount;
        if (disk.ArrivedAt is null) return DiskRefusalReason.NoArrivalTime;
        if (disk.BytesPerSector is not (512 or 4096)) return DiskRefusalReason.UnsupportedSectorSize;
        if (imageBytes > disk.Size) return DiskRefusalReason.SmallerThanImage;
        return null;
    }

    /// <summary>
    /// Why the disk may not be written, or null when it may: only removable media in a USB, SD, MMC,
    /// or PCIe/SCSI reader that tells when its card is changed, never a disk holding Windows or the
    /// system, and large enough for the image.
    /// </summary>
    public static string? Refusal(DiskInfo disk, long imageBytes = 0) => RefusalReason(disk, imageBytes) switch
    {
        null => null,
        DiskRefusalReason.HoldsSystem => "holds the system",
        DiskRefusalReason.NoMedia => "has no media",
        DiskRefusalReason.UnsupportedBus => $"is on an unsupported bus ({BusLabel(disk.Bus)})",
        DiskRefusalReason.FixedDisk => "is a fixed disk, not a card",
        DiskRefusalReason.NoMediaChangeCount => "cannot tell when its card is changed",
        DiskRefusalReason.NoArrivalTime => "cannot tell when the reader is plugged in again",
        DiskRefusalReason.UnsupportedSectorSize => $"has {disk.BytesPerSector}-byte sectors",
        DiskRefusalReason.SmallerThanImage => "is smaller than the image",
        _ => "is not eligible",
    };

    /// <summary>
    /// Classifies <paramref name="disk"/> into <see cref="DiskVisibility.Eligible"/>,
    /// <see cref="DiskVisibility.Skipped"/> (non-system candidate worth explaining to the user),
    /// or <see cref="DiskVisibility.Hidden"/> (system disk, internal fixed drive, or empty reader slot).
    /// </summary>
    public static DiskVisibility Visibility(DiskInfo disk) => RefusalReason(disk) switch
    {
        null => DiskVisibility.Eligible,
        DiskRefusalReason.HoldsSystem or DiskRefusalReason.NoMedia => DiskVisibility.Hidden,
        _ when disk.RemovableMedia
            || disk.Bus is DiskBus.Usb or DiskBus.Sd or DiskBus.Mmc
            || disk.HasGizletOs
            || disk.LooksLikeStockCard => DiskVisibility.Skipped,
        _ => DiskVisibility.Hidden,
    };

    /// <summary>
    /// Whether unprivileged read-only boot-log / DTB inspection should be offered for a skipped
    /// (non-writable) disk: never on system disks, always on Gizlet/stock cards, and on
    /// non-oversized disks with a mounted FAT/exFAT volume.
    /// </summary>
    public static bool CanInspectBootLogsReadOnly(DiskInfo disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (disk.HoldsSystem || disk.Size <= 0 || disk.Volumes.Count == 0) return false;
        if (disk.HasGizletOs || disk.LooksLikeStockCard) return true;
        return disk.Size <= LargeCard && disk.Volumes.Any(v =>
            !string.IsNullOrWhiteSpace(v.MountPoint ?? v.GuidPath)
            && IsFatFamily(v.FileSystem));
    }

    static bool IsFatFamily(string? fileSystem) =>
        fileSystem is not null && (
            fileSystem.Equals("FAT", StringComparison.OrdinalIgnoreCase)
            || fileSystem.Equals("FAT12", StringComparison.OrdinalIgnoreCase)
            || fileSystem.Equals("FAT16", StringComparison.OrdinalIgnoreCase)
            || fileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase)
            || fileSystem.Equals("exFAT", StringComparison.OrdinalIgnoreCase));

    /// <summary>Partitions all enumerated disks into sorted eligible cards, sorted skipped disks, and hidden counts.</summary>
    public static DiskScanResult Partition(IEnumerable<DiskInfo> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        var eligible = new List<DiskInfo>();
        var skipped = new List<SkippedDisk>();
        int hiddenSystem = 0, hiddenEmpty = 0, hiddenInternal = 0;

        foreach (var disk in disks)
        {
            var reason = RefusalReason(disk);
            if (reason is null)
            {
                eligible.Add(disk);
                continue;
            }
            if (reason == DiskRefusalReason.HoldsSystem)
            {
                hiddenSystem++;
                continue;
            }
            if (reason == DiskRefusalReason.NoMedia)
            {
                hiddenEmpty++;
                continue;
            }
            if (Visibility(disk) == DiskVisibility.Skipped)
            {
                skipped.Add(new SkippedDisk(disk, reason.Value));
            }
            else
            {
                hiddenInternal++;
            }
        }

        eligible.Sort((a, b) =>
        {
            var sizeCmp = a.Size.CompareTo(b.Size);
            return sizeCmp != 0 ? sizeCmp : a.Number.CompareTo(b.Number);
        });
        skipped.Sort((a, b) =>
        {
            var gizletCmp = b.Disk.HasGizletOs.CompareTo(a.Disk.HasGizletOs);
            if (gizletCmp != 0) return gizletCmp;
            var stockCmp = b.Disk.LooksLikeStockCard.CompareTo(a.Disk.LooksLikeStockCard);
            if (stockCmp != 0) return stockCmp;
            var remCmp = b.Disk.RemovableMedia.CompareTo(a.Disk.RemovableMedia);
            if (remCmp != 0) return remCmp;
            var sizeCmp = a.Disk.Size.CompareTo(b.Disk.Size);
            return sizeCmp != 0 ? sizeCmp : a.Disk.Number.CompareTo(b.Disk.Number);
        });

        return new DiskScanResult(eligible, skipped, hiddenSystem, hiddenEmpty, hiddenInternal);
    }

    /// <summary>
    /// Auto-expands the skipped-disk section when no eligible cards are present and at least one
    /// skipped disk looks like a TF card or removable reader (avoids auto-expanding for large USB backup drives).
    /// </summary>
    public static bool ShouldAutoExpandSkipped(int eligibleCount, IEnumerable<SkippedDisk> skipped)
    {
        ArgumentNullException.ThrowIfNull(skipped);
        if (eligibleCount > 0) return false;
        return skipped.Any(s =>
            s.Disk.HasGizletOs
            || s.Disk.LooksLikeStockCard
            || s.Disk.RemovableMedia
            || s.Disk.Size <= LargeCard);
    }

    /// <summary>
    /// Deterministic, privacy-safe single-line topology summary for <c>launcher.log</c>
    /// (omits arbitrary user volume labels and volatile counter values so 2-second polls only log on real changes).
    /// </summary>
    public static string FormatScanDiagnostic(DiskScanResult scan)
    {
        ArgumentNullException.ThrowIfNull(scan);
        static string FormatDisk(DiskInfo d, DiskRefusalReason? reason)
        {
            var reader = d.Reader is { Length: > 0 } name ? $" ({name})" : "";
            var reasonPart = reason is { } r ? $", reason={r}" : "";
            return string.Create(CultureInfo.InvariantCulture,
                $"disk {d.Number}{reader}: bus={d.Bus}, removable={d.RemovableMedia}, media_changes={(d.MediaChangeCount is not null ? "yes" : "no")}, arrived={(d.ArrivedAt is not null ? "yes" : "no")}, size={d.Size}, sector={d.BytesPerSector}, gizlet_boot={d.HasGizletOs}, stock={d.LooksLikeStockCard}{reasonPart}");
        }

        var eligiblePart = scan.Eligible.Count > 0
            ? $" [{string.Join("; ", scan.Eligible.Select(d => FormatDisk(d, null)))}]"
            : "";
        var skippedPart = scan.Skipped.Count > 0
            ? $" [{string.Join("; ", scan.Skipped.Select(s => FormatDisk(s.Disk, s.Reason)))}]"
            : "";
        var hiddenTotal = scan.HiddenSystemCount + scan.HiddenInternalCount + scan.HiddenEmptyCount;
        return string.Create(CultureInfo.InvariantCulture,
            $"Card scan: {scan.Eligible.Count} eligible{eligiblePart}, {scan.Skipped.Count} skipped{skippedPart}, {hiddenTotal} hidden ({scan.HiddenSystemCount} system, {scan.HiddenInternalCount} internal, {scan.HiddenEmptyCount} empty).");
    }
}

/// <summary>
/// Matches a user's typed disk confirmation against the displayed disk label (e.g. <c>"磁盘 2"</c>,
/// <c>"Disk 2"</c>, <c>"ディスク 2"</c>), ignoring whitespace (including full-width spaces) and
/// normalizing full-width ASCII characters so <c>"磁盘2"</c> and <c>"磁盘２"</c> match <c>"磁盘 2"</c>.
/// </summary>
public static class DiskConfirmation
{
    public static bool Matches(string? typed, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var normalizedExpected = Normalize(expected);
        if (normalizedExpected.Length == 0 || string.IsNullOrEmpty(typed)) return false;
        return string.Equals(Normalize(typed), normalizedExpected, StringComparison.OrdinalIgnoreCase);
    }

    static string Normalize(string text)
    {
        var chars = new char[text.Length];
        var count = 0;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) continue;
            chars[count++] = ch is >= '\uFF01' and <= '\uFF5E' ? (char)(ch - 0xFEE0) : ch;
        }
        return new string(chars, 0, count);
    }
}
