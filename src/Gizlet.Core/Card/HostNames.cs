using System.Text;

namespace Gizlet.Core.Card;

/// <summary>
/// Names for files copied from a card to Windows. A handheld allows <c>\ : * ? " &lt; &gt; |</c> and
/// names that differ only in case; Windows does not. gizlet-card renames inside a copied folder; these
/// rules name what is exported itself, the same way.
/// </summary>
public static class HostNames
{
    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// <paramref name="name"/> with the characters Windows does not allow, and control characters,
    /// replaced by <c>_</c>; a trailing dot or space and a device name such as <c>CON</c> too.
    /// </summary>
    public static string ForWindows(string name)
    {
        var text = new StringBuilder(name.Length);
        foreach (var c in name) text.Append(c < 0x20 || c == 0x7F || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c);
        if (text.Length == 0) return "_";
        if (text[^1] is '.' or ' ') text[^1] = '_';
        var result = text.ToString();
        var stem = result.Split('.')[0];
        return Reserved.Contains(stem) ? "_" + result : result;
    }

    /// <summary>
    /// A name in <paramref name="folder"/> that nothing has: <paramref name="name"/>, or with
    /// <c> (2)</c>, <c> (3)</c>… before its extension.
    /// </summary>
    public static string Unique(string folder, string name, Func<string, bool>? exists = null)
    {
        exists ??= path => File.Exists(path) || Directory.Exists(path);
        if (!exists(Path.Combine(folder, name))) return Path.Combine(folder, name);
        var dot = name.LastIndexOf('.');
        var (stem, extension) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({n}){extension}");
            if (!exists(candidate)) return candidate;
        }
    }
}
