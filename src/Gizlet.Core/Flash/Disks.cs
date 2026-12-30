namespace Gizlet.Core.Flash;

public enum DiskBus { Other, Usb, Sd, Mmc }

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
    /// Why the disk may not be written, or null when it may: only removable media in a USB, SD or
    /// MMC reader that tells when its card is changed, never a disk holding Windows or the system,
    /// and large enough for the image.
    /// </summary>
    public static string? Refusal(DiskInfo disk, long imageBytes = 0)
    {
        if (disk.HoldsSystem) return "holds the system";
        if (disk.Bus is not (DiskBus.Usb or DiskBus.Sd or DiskBus.Mmc)) return "is not a USB or SD card reader";
        if (!disk.RemovableMedia) return "is a fixed disk, not a card";
        if (disk.MediaChangeCount is null) return "cannot tell when its card is changed";
        if (disk.ArrivedAt is null) return "cannot tell when the reader is plugged in again";
        if (disk.Size <= 0) return "has no media";
        if (disk.BytesPerSector is not (512 or 4096)) return $"has {disk.BytesPerSector}-byte sectors";
        if (imageBytes > disk.Size) return "is smaller than the image";
        return null;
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
