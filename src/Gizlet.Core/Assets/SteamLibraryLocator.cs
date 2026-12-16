using System.Globalization;
using System.Text;

namespace Gizlet.Core.Assets;

/// <summary>
/// Discovered Steam libraries and installed app directories read directly from <c>libraryfolders.vdf</c>
/// and <c>appmanifest_&lt;id&gt;.acf</c> without walking <c>steamapps/common</c>.
/// </summary>
public sealed record SteamDiscovery(
    IReadOnlyDictionary<long, string> AppInstallDirs,
    IReadOnlyList<string> CommonRoots);

/// <summary>
/// Pure-C# Valve KeyValues (VDF / ACF) parser and O(1) Steam install locator for Windows/desktop.
/// </summary>
public static class SteamLibraryLocator
{
    public sealed class VdfNode
    {
        public string? Value { get; init; }
        public Dictionary<string, VdfNode>? Children { get; init; }

        public VdfNode? Get(string key) =>
            Children is not null && Children.TryGetValue(key, out var child) ? child : null;

        public string? GetString(string key) => Get(key)?.Value;
    }

    /// <summary>Standard Steam install paths on Windows (augmented by caller-provided registry roots).</summary>
    public static IReadOnlyList<string> DefaultWindowsRoots() =>
    [
        @"C:\Program Files (x86)\Steam",
        @"C:\Program Files\Steam",
    ];

    /// <summary>
    /// Reads <c>steamapps/libraryfolders.vdf</c> and <c>appmanifest_*.acf</c> under each candidate
    /// Steam root to resolve installed <c>steam_app_id</c> directories in O(installed manifests).
    /// </summary>
    public static SteamDiscovery Discover(IEnumerable<string> candidateSteamRoots)
    {
        ArgumentNullException.ThrowIfNull(candidateSteamRoots);
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawRoot in candidateSteamRoots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot)) continue;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawRoot));
            if (!Directory.Exists(root) || PathSafety.IsReparsePointOrSymlink(root)) continue;
            libraries.Add(root);
            var vdfPath = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdfPath) || PathSafety.IsReparsePointOrSymlink(vdfPath)) continue;
            try
            {
                var content = File.ReadAllText(vdfPath, Encoding.UTF8);
                foreach (var lib in ParseLibraryFolders(content))
                {
                    if (!string.IsNullOrWhiteSpace(lib))
                    {
                        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(lib));
                        if (Directory.Exists(full) && !PathSafety.IsReparsePointOrSymlink(full))
                            libraries.Add(full);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        var appDirs = new Dictionary<long, string>();
        var commonRoots = new List<string>();
        foreach (var lib in libraries)
        {
            var steamapps = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(steamapps) || PathSafety.IsReparsePointOrSymlink(steamapps)) continue;
            var common = Path.Combine(steamapps, "common");
            if (Directory.Exists(common) && !PathSafety.IsReparsePointOrSymlink(common) && !PathSafety.IsForbiddenPath(common))
            {
                commonRoots.Add(common);
            }
            try
            {
                foreach (var acf in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
                {
                    if (PathSafety.IsReparsePointOrSymlink(acf)) continue;
                    try
                    {
                        var parsed = ParseAppManifest(File.ReadAllText(acf, Encoding.UTF8));
                        if (parsed is not { } info || string.IsNullOrWhiteSpace(info.InstallDir)) continue;
                        if (info.InstallDir.IndexOfAny(['/', '\\', ':', '\0']) >= 0 || info.InstallDir is "." or "..") continue;
                        var dir = Path.Combine(common, info.InstallDir);
                        if (Directory.Exists(dir) && !PathSafety.IsReparsePointOrSymlink(dir))
                        {
                            appDirs.TryAdd(info.AppId, dir);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        return new SteamDiscovery(appDirs, commonRoots);
    }

    /// <summary>Extracts all library folder paths from a Steam <c>libraryfolders.vdf</c> file (both modern and legacy formats).</summary>
    public static IReadOnlyList<string> ParseLibraryFolders(string vdfText)
    {
        if (string.IsNullOrWhiteSpace(vdfText)) return [];
        var root = ParseKeyValues(vdfText);
        var container = root.Get("libraryfolders") ?? root;
        if (container.Children is null) return [];
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, node) in container.Children)
        {
            string? path = null;
            if (node.Children is not null)
            {
                path = node.GetString("path");
            }
            else if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out _) && node.Value is { Length: > 0 })
            {
                // Legacy VDF format: "1" "D:\\SteamLibrary"
                path = node.Value;
            }
            if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
            {
                results.Add(path);
            }
        }
        return results;
    }

    /// <summary>Extracts <c>(appid, installdir)</c> from a Steam <c>appmanifest_&lt;id&gt;.acf</c> file.</summary>
    public static (long AppId, string InstallDir)? ParseAppManifest(string acfText)
    {
        if (string.IsNullOrWhiteSpace(acfText)) return null;
        var root = ParseKeyValues(acfText);
        var state = root.Get("AppState") ?? root;
        var idText = state.GetString("appid");
        var installDir = state.GetString("installdir");
        if (idText is null || installDir is null || !long.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId <= 0)
        {
            return null;
        }
        return (appId, installDir.Trim());
    }

    /// <summary>Parses a Valve KeyValues (VDF/ACF) text document into a case-insensitive tree.</summary>
    public static VdfNode ParseKeyValues(string text)
    {
        var pos = 0;
        var children = ParseObject(text, ref pos, expectClosingBrace: false, depth: 0);
        return new VdfNode { Children = children };
    }

    static Dictionary<string, VdfNode> ParseObject(string text, ref int pos, bool expectClosingBrace, int depth)
    {
        var dict = new Dictionary<string, VdfNode>(StringComparer.OrdinalIgnoreCase);
        if (depth > 32) return dict;
        while (true)
        {
            SkipWhitespaceAndComments(text, ref pos);
            if (pos >= text.Length) break;
            if (text[pos] == '}')
            {
                if (expectClosingBrace) pos++;
                break;
            }
            var key = ReadToken(text, ref pos);
            if (key is null) break;
            SkipWhitespaceAndComments(text, ref pos);
            if (pos >= text.Length) break;
            if (text[pos] == '{')
            {
                pos++;
                var nested = ParseObject(text, ref pos, expectClosingBrace: true, depth + 1);
                dict[key] = new VdfNode { Children = nested };
            }
            else if (text[pos] == '}')
            {
                if (expectClosingBrace) pos++;
                break;
            }
            else
            {
                var value = ReadToken(text, ref pos) ?? "";
                dict[key] = new VdfNode { Value = value };
            }
        }
        return dict;
    }

    static void SkipWhitespaceAndComments(string text, ref int pos)
    {
        while (pos < text.Length)
        {
            var c = text[pos];
            if (char.IsWhiteSpace(c))
            {
                pos++;
            }
            else if (c == '/' && pos + 1 < text.Length && text[pos + 1] == '/')
            {
                pos += 2;
                while (pos < text.Length && text[pos] != '\n') pos++;
            }
            else
            {
                break;
            }
        }
    }

    static string? ReadToken(string text, ref int pos)
    {
        SkipWhitespaceAndComments(text, ref pos);
        if (pos >= text.Length) return null;
        if (text[pos] == '"')
        {
            pos++;
            var sb = new StringBuilder();
            while (pos < text.Length)
            {
                var c = text[pos++];
                if (c == '"') return sb.ToString();
                if (c == '\\' && pos < text.Length)
                {
                    var next = text[pos++];
                    sb.Append(next switch
                    {
                        '\\' => '\\',
                        '"' => '"',
                        'n' => '\n',
                        't' => '\t',
                        _ => next,
                    });
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }
        var start = pos;
        while (pos < text.Length && !char.IsWhiteSpace(text[pos]) && text[pos] is not ('{' or '}' or '"'))
            pos++;
        return pos > start ? text[start..pos] : null;
    }
}
