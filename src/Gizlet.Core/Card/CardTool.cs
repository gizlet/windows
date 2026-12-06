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

    /// <summary>Whether this build ships a gizlet-card, false while the pin is a placeholder.</summary>
    public static bool Pinned => Sha256.Length == 64 && Sha256.Any(c => c != '0') && Sha256.All(Uri.IsHexDigit);

    /// <summary>Whether <paramref name="sha256"/> is the pinned build of gizlet-card.</summary>
    public static bool Allows(string sha256) => Pinned && string.Equals(sha256, Sha256, StringComparison.OrdinalIgnoreCase);
}
