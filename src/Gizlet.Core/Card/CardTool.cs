using System.Globalization;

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
    /// The command line that serves a card to the helper: <c>--handle</c> names the helper's own open handle
    /// to the disk it identified and checked, which gizlet-card inherits, so no card swapped into the reader
    /// meanwhile is opened by its path; <c>--offset</c> is where partition 3 starts on it.
    /// </summary>
    public static IReadOnlyList<string> ServeArguments(long handle, long offset) =>
        handle > 0 && offset >= 0
            ? ["--handle", handle.ToString(CultureInfo.InvariantCulture), "--offset", offset.ToString(CultureInfo.InvariantCulture), "serve"]
            : throw new ArgumentOutOfRangeException(handle > 0 ? nameof(offset) : nameof(handle));

    /// <summary>Whether <paramref name="sha256"/> is the pinned build of gizlet-card.</summary>
    public static bool Allows(string sha256) => Sha256.Length == 64 && string.Equals(sha256, Sha256, StringComparison.OrdinalIgnoreCase);
}
