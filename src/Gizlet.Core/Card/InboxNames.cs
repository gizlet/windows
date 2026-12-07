using System.Text;

namespace Gizlet.Core.Card;

/// <summary>
/// Names that come from the Launcher over the pipe and become one path component: of an inbox entry
/// on the card, or of a file the elevated helper stages on this PC. Each must be a single, plain
/// Windows file name, so that combined with a folder it can never leave it.
/// </summary>
public static class InboxNames
{
    /// <summary>
    /// A Windows file name that names a file in a folder and nothing else: not empty, <c>.</c> or
    /// <c>..</c>, at most 255 characters, no <c>\ / : * ? " &lt; &gt; |</c> or control characters, no
    /// trailing dot or space (Windows drops them), not a device name such as <c>CON</c> or <c>COM1.txt</c>
    /// (<see cref="WindowsNames.IsDevice"/>).
    /// </summary>
    public static bool IsWindowsName(string? name) =>
        name is { Length: > 0 and <= 255 } && name is not ("." or "..")
        && !name.Any(c => c < 0x20 || c == 0x7F || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
        && name[^1] is not ('.' or ' ')
        && !WindowsNames.IsDevice(name);

    /// <summary>
    /// An inbox entry's name, as gizlet-card's <c>stage</c> takes it (one component, at most 240 bytes,
    /// not starting with a dot, not <c>plan.json</c>, <c>plan.json.new</c> or <c>results.json</c>), and a
    /// plain Windows file name besides.
    /// </summary>
    public static bool IsValid(string? name) =>
        IsWindowsName(name) && Encoding.UTF8.GetByteCount(name!) <= 240 && name![0] != '.'
        && name is not ("plan.json" or "plan.json.new" or "results.json");
}
