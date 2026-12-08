using System.Text;
using System.Text.RegularExpressions;
using Gizlet.Core.Store;

namespace Gizlet.Core.Publish;

/// <summary>
/// A project's <c>gizlet.toml</c> as text. The server reads it (<c>POST /api/v1/hosted/inspect</c>);
/// here it is only read from disk and given its <c>hosted</c> key, a top-level line written before
/// the first table, with every other byte kept as it was.
/// </summary>
public static partial class GizletToml
{
    public const string FileName = "gizlet.toml";

    /// <summary>A <c>gizlet.toml</c> larger than this is not one.</summary>
    public const int MaxBytes = 1 << 20;

    /// <summary>The project folder's <c>gizlet.toml</c>, as text.</summary>
    public static string Read(string folder)
    {
        var path = Path.Combine(folder, FileName);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException($"{FileName} is not in {folder}", path);
        if (info.Length > MaxBytes) throw new InvalidDataException($"{path} is larger than {MaxBytes} bytes");
        return File.ReadAllText(path, new UTF8Encoding(false, true));
    }

    /// <summary>
    /// Writes <c>hosted = "&lt;key&gt;"</c> into the project's <c>gizlet.toml</c>. True when the file
    /// changed; false when it already says so.
    /// </summary>
    public static bool WriteHosted(string folder, RepoKey key)
    {
        var path = Path.Combine(folder, FileName);
        var bytes = File.ReadAllBytes(path);
        var bom = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]);
        var text = new UTF8Encoding(false, true).GetString(bom ? bytes[3..] : bytes);
        var updated = WithHosted(text, key);
        if (updated == text) return false;
        var output = Encoding.UTF8.GetBytes(updated);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (bom) stream.Write([0xEF, 0xBB, 0xBF]);
                stream.Write(output);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return true;
    }

    /// <summary>
    /// <paramref name="toml"/> with <c>hosted = "&lt;key&gt;"</c> as a top-level key: an existing
    /// top-level <c>hosted</c> value is replaced whole, a multi-line string with every line of it;
    /// otherwise the line goes after the last top-level
    /// line before the first table (blank lines and comments just above the table stay with it), or
    /// at the end when there is no table. The file's line endings are kept.
    /// </summary>
    public static string WithHosted(string toml, RepoKey key)
    {
        ArgumentNullException.ThrowIfNull(toml);
        ArgumentNullException.ThrowIfNull(key);
        var line = $"hosted = \"{key}\"";
        var newline = toml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = Lines(toml);
        var kinds = Classify(lines.Select(l => l.Text).ToList());

        var firstTable = kinds.IndexOf(LineKind.Table);
        var topLevel = firstTable < 0 ? kinds.Count : firstTable;
        for (var i = 0; i < topLevel; i++)
        {
            if (kinds[i] == LineKind.KeyValue && HostedKey().IsMatch(lines[i].Text))
            {
                // The value's own lines: a multi-line string goes on until its closing quotes.
                var end = i + 1;
                while (end < kinds.Count && kinds[end] == LineKind.Continuation) end++;
                var indent = lines[i].Text[..(lines[i].Text.Length - lines[i].Text.TrimStart().Length)];
                // A comment after a one-line value stays.
                var comment = end == i + 1 ? TrailingComment(lines[i].Text) : null;
                var replaced = indent + line + (comment is null ? "" : " " + comment);
                if (end == i + 1 && replaced == lines[i].Text) return toml;
                var ending = lines[end - 1].Ending;
                lines.RemoveRange(i, end - i);
                lines.Insert(i, new TomlLine(replaced, ending));
                return Join(lines);
            }
        }

        if (firstTable < 0)
        {
            var end = toml.Length == 0 || toml.EndsWith('\n') ? "" : newline;
            return toml + end + line + newline;
        }
        var at = firstTable;
        while (at > 0 && kinds[at - 1] is LineKind.Blank or LineKind.Comment) at--;
        lines.Insert(at, new TomlLine(line, newline));
        return Join(lines);
    }

    enum LineKind
    {
        Blank,
        Comment,
        KeyValue,

        /// <summary>A line inside a value that started on an earlier line: a multi-line string or array.</summary>
        Continuation,
        Table,
    }

    record struct TomlLine(string Text, string Ending);

    static List<TomlLine> Lines(string text)
    {
        var lines = new List<TomlLine>();
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0)
            {
                lines.Add(new TomlLine(text[start..], ""));
                break;
            }
            var crlf = end > start && text[end - 1] == '\r';
            lines.Add(new TomlLine(text[start..(crlf ? end - 1 : end)], crlf ? "\r\n" : "\n"));
            start = end + 1;
        }
        return lines;
    }

    /// <summary>The lines again; only the last may lack an ending, and nothing is ever inserted after it.</summary>
    static string Join(List<TomlLine> lines)
    {
        var builder = new StringBuilder();
        foreach (var line in lines) builder.Append(line.Text).Append(line.Ending);
        return builder.ToString();
    }

    /// <summary>
    /// What each line is, read as TOML's lexer would: strings (basic, literal and both multi-line
    /// kinds) and comments are skipped, and brackets are counted, so a <c>[</c> inside a string or
    /// a multi-line array is never taken for a table.
    /// </summary>
    static List<LineKind> Classify(List<string> lines)
    {
        var kinds = new List<LineKind>(lines.Count);
        string? multiline = null; // """ or ''' while inside a multi-line string
        var depth = 0; // open [ and { of a value
        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (multiline is null && depth == 0)
            {
                if (trimmed.Length == 0) { kinds.Add(LineKind.Blank); continue; }
                if (trimmed[0] == '#') { kinds.Add(LineKind.Comment); continue; }
                if (trimmed[0] == '[') { kinds.Add(LineKind.Table); continue; }
                kinds.Add(LineKind.KeyValue);
            }
            else
            {
                kinds.Add(LineKind.Continuation);
            }
            Scan(line, ref multiline, ref depth);
        }
        return kinds;
    }

    static void Scan(string line, ref string? multiline, ref int depth)
    {
        var i = 0;
        while (i < line.Length)
        {
            if (multiline is not null)
            {
                var close = line.IndexOf(multiline, i, StringComparison.Ordinal);
                // A basic multi-line string's \""" does not close it.
                while (close > 0 && multiline == "\"\"\"" && Escaped(line, close)) close = line.IndexOf(multiline, close + 1, StringComparison.Ordinal);
                if (close < 0) return;
                i = close + 3;
                // Up to two more quotes right after belong to the string.
                while (i < line.Length && line[i] == multiline[0] && i < close + 5) i++;
                multiline = null;
                continue;
            }
            var c = line[i];
            if (c == '#') return;
            if (string.CompareOrdinal(line, i, "\"\"\"", 0, 3) == 0 || string.CompareOrdinal(line, i, "'''", 0, 3) == 0)
            {
                multiline = line.Substring(i, 3);
                i += 3;
                continue;
            }
            if (c is '"' or '\'')
            {
                var j = i + 1;
                while (j < line.Length && (line[j] != c || (c == '"' && Escaped(line, j)))) j++;
                i = j + 1;
                continue;
            }
            if (c is '[' or '{') depth++;
            else if (c is ']' or '}') depth = Math.Max(0, depth - 1);
            i++;
        }
    }

    /// <summary>Whether the character at <paramref name="at"/> follows an odd number of backslashes.</summary>
    static bool Escaped(string line, int at)
    {
        var slashes = 0;
        for (var k = at - 1; k >= 0 && line[k] == '\\'; k--) slashes++;
        return slashes % 2 == 1;
    }

    /// <summary>The <c># …</c> after a one-line value, if any.</summary>
    static string? TrailingComment(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '#' && OutsideStrings(line[..i])) return line[i..];
        }
        return null;
    }

    /// <summary>Whether every string opened in <paramref name="head"/> is closed in it.</summary>
    static bool OutsideStrings(string head)
    {
        var i = 0;
        while (i < head.Length)
        {
            var c = head[i];
            if (c is '"' or '\'')
            {
                var j = i + 1;
                while (j < head.Length && (head[j] != c || (c == '"' && Escaped(head, j)))) j++;
                if (j >= head.Length) return false;
                i = j + 1;
                continue;
            }
            i++;
        }
        return true;
    }

    [GeneratedRegex("""^\s*(hosted|"hosted"|'hosted')\s*=""")]
    private static partial Regex HostedKey();
}
