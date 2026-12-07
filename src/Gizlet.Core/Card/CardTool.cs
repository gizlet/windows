namespace Gizlet.Core.Card;

/// <summary>
/// gizlet/card-tool's <c>gizlet-card</c>, which reads and writes a Gizlet OS card's ext4 data
/// partition through libext2fs. The Launcher ships it beside itself; only the elevated flash helper
/// runs it, after copying it into a folder only administrators can write and checking that its
/// SHA-256 is <see cref="Sha256"/>, pinned at build time from <c>Directory.Build.props</c>.
/// </summary>
public static partial class CardTool
{
    public const string FileName = "gizlet-card.exe";

    /// <summary>
    /// The device gizlet-card is given for a card in the reader at <paramref name="devicePath"/>, a device
    /// interface path (<c>\\?\usbstor#…</c>): the same path as <c>\\.\usbstor#…</c>, which gizlet-card opens as
    /// a raw disk. It names that reader only, unlike <c>\\.\PhysicalDriveN</c>, whose number another disk
    /// takes once the reader is gone.
    /// </summary>
    public static string Device(string devicePath) =>
        devicePath is { Length: > 4 and <= 1024 } && devicePath.StartsWith(@"\\?\", StringComparison.Ordinal)
        && !devicePath[4..].Any(c => c is '\\' or '/' || char.IsControl(c))
            ? @"\\.\" + devicePath[4..]
            : throw new ArgumentException("Not a device interface path", nameof(devicePath));

    /// <summary>Whether <paramref name="sha256"/> is the pinned build of gizlet-card.</summary>
    public static bool Allows(string sha256) => Sha256.Length == 64 && string.Equals(sha256, Sha256, StringComparison.OrdinalIgnoreCase);
}
