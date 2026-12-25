using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gizlet.Core.Card;

/// <summary>One supported board profile described in <c>GIZLETBOOT/dtbs/boards.json</c>.</summary>
public sealed record BoardOption
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = "";

    [JsonPropertyName("dtb")]
    public string Dtb { get; init; } = "";

    [JsonPropertyName("name")]
    public string Name { get; init; } = "";

    [JsonPropertyName("hint")]
    public Dictionary<string, string> Hint { get; init; } = [];

    [JsonPropertyName("root")]
    public string Root { get; init; } = "";

    /// <summary>Returns the localized silkscreen/panel hint for <paramref name="languageTag"/> (<c>en</c>, <c>zh-CN</c>, <c>zh-TW</c>, <c>ja</c>).</summary>
    public string LocalizedHint(string languageTag)
    {
        if (Hint is null) return "";
        if (Hint.TryGetValue(languageTag, out var exact) && !string.IsNullOrEmpty(exact)) return exact;
        if (Hint.TryGetValue("en", out var english) && !string.IsNullOrEmpty(english)) return english;
        foreach (var pair in Hint.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!string.IsNullOrEmpty(pair.Value)) return pair.Value;
        }
        return "";
    }
}

/// <summary>Board catalog parsed from <c>GIZLETBOOT/dtbs/boards.json</c>.</summary>
public sealed record BoardCatalog
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = 1;

    [JsonPropertyName("default_dtb")]
    public string DefaultDtb { get; init; } = "";

    /// <summary>Raw nullable JSON backing field so omitted <c>supports_auto</c> defaults to <see langword="true"/> under STJ source generation.</summary>
    [JsonPropertyName("supports_auto")]
    public bool? SupportsAutoRaw { get; init; }

    [JsonIgnore]
    public bool SupportsAuto => SupportsAutoRaw ?? true;

    [JsonPropertyName("boards")]
    public List<BoardOption> Boards { get; init; } = [];

    /// <summary>Default selection for this catalog: <c>"auto"</c> when <see cref="SupportsAuto"/> is true, otherwise <see cref="DefaultDtb"/> (or the first listed DTB).</summary>
    [JsonIgnore]
    public string DefaultSelection =>
        SupportsAuto
            ? BoardSelection.Auto
            : !string.IsNullOrEmpty(DefaultDtb)
                ? DefaultDtb.ToLowerInvariant()
                : Boards is { Count: > 0 }
                    ? Boards[0].Dtb.ToLowerInvariant()
                    : BoardSelection.Auto;

    (string? Board, bool Conflict) ScanPartUuids()
    {
        var matched = new HashSet<string>(StringComparer.Ordinal);
        if (Boards is not null)
        {
            foreach (var board in Boards)
            {
                if (board is not null && BootInfo.BoardFromPartUuid(board.Root) is { } found)
                {
                    matched.Add(found);
                }
            }
        }
        return matched.Count switch
        {
            1 => (matched.First(), false),
            > 1 => (null, true),
            _ => (null, false),
        };
    }

    /// <summary>Canonical SoC/memory board explicitly named by <c>boards[].root</c> (<c>PARTUUID=&lt;sig&gt;-...</c>), or <see langword="null"/> if absent or conflicting.</summary>
    [JsonIgnore]
    public string? DetectedPartUuidBoard => ScanPartUuids().Board;

    /// <summary>Canonical SoC board inferred from <c>boards[].root</c> (<c>PARTUUID=&lt;sig&gt;-...</c>) or board DTB filenames.</summary>
    [JsonIgnore]
    public string? DetectedBoard
    {
        get
        {
            var (fromPartUuid, conflict) = ScanPartUuids();
            if (fromPartUuid is not null) return fromPartUuid;
            if (conflict) return null;
            var dtbs = new List<string>();
            if (Boards is not null)
            {
                foreach (var board in Boards)
                {
                    if (board is not null && !string.IsNullOrEmpty(board.Dtb)) dtbs.Add(board.Dtb);
                }
            }
            if (!string.IsNullOrEmpty(DefaultDtb)) dtbs.Add(DefaultDtb);
            return BootInfo.BoardFromDtbNames(dtbs);
        }
    }

    /// <summary>
    /// Returns the card's current Start board selection if it belongs to this catalog's DTB family
    /// and is valid in this catalog (or a custom DTB on a same-DTB-family card when <paramref name="allowCustom"/> is true).
    /// </summary>
    public string? MatchingCardSelection(CardBoardConfig? config, string? cardBoard, string? fallbackTargetBoard = null, bool allowCustom = false)
    {
        if (config is null || config.InvalidToken is not null) return null;
        var targetBoard = DetectedBoard ?? fallbackTargetBoard;
        if (cardBoard is not null && targetBoard is not null && !Flash.OsImages.SharesStartBoards(cardBoard, targetBoard))
        {
            return null;
        }
        if (string.Equals(config.Selection, BoardSelection.Auto, StringComparison.OrdinalIgnoreCase))
        {
            return SupportsAuto ? BoardSelection.Auto : null;
        }
        if (Boards is not null)
        {
            foreach (var board in Boards)
            {
                if (board is not null && string.Equals(board.Dtb, config.Selection, StringComparison.OrdinalIgnoreCase))
                {
                    return board.Dtb.ToLowerInvariant();
                }
            }
        }
        return allowCustom && config.HasSelectionFile && BoardSelection.IsValidDtbFileName(config.Selection)
            ? config.Selection.ToLowerInvariant()
            : null;
    }

    /// <summary>Normalizes a user-requested selection (for Erase and Write) against this catalog's capabilities and listed DTBs.</summary>
    public string ResolveSelection(string? requested)
    {
        if (!string.IsNullOrEmpty(requested))
        {
            if (string.Equals(requested, BoardSelection.Auto, StringComparison.OrdinalIgnoreCase))
            {
                if (SupportsAuto) return BoardSelection.Auto;
            }
            else if (Boards is not null)
            {
                foreach (var board in Boards)
                {
                    if (board is not null && string.Equals(board.Dtb, requested, StringComparison.OrdinalIgnoreCase))
                    {
                        return board.Dtb.ToLowerInvariant();
                    }
                }
            }
        }
        return DefaultSelection;
    }

    /// <summary>
    /// Normalizes an optional Update System override against this catalog: returns <see langword="null"/>
    /// when none was explicitly chosen (or when the override does not apply to this catalog), so
    /// <see cref="Flash.CardUpdate"/> preserves the card's existing setting on same-SoC updates and uses
    /// the target image's default on cross-SoC updates.
    /// </summary>
    public string? ResolveUpdateSelection(string? requested)
    {
        if (string.IsNullOrEmpty(requested)) return null;
        if (string.Equals(requested, BoardSelection.Auto, StringComparison.OrdinalIgnoreCase))
        {
            return SupportsAuto ? BoardSelection.Auto : null;
        }
        if (Boards is not null)
        {
            foreach (var board in Boards)
            {
                if (board is not null && string.Equals(board.Dtb, requested, StringComparison.OrdinalIgnoreCase))
                {
                    return board.Dtb.ToLowerInvariant();
                }
            }
        }
        return null;
    }

    public static BoardCatalog? TryParse(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize(utf8, BoardCatalogJson.Default.BoardCatalog);
            if (parsed is null || parsed.Boards is null) return null;
            var boards = new List<BoardOption>(parsed.Boards.Count);
            foreach (var board in parsed.Boards)
            {
                if (board is null || string.IsNullOrEmpty(board.Dtb)) continue;
                boards.Add(new BoardOption
                {
                    Id = board.Id ?? "",
                    Dtb = board.Dtb,
                    Name = board.Name ?? board.Dtb,
                    Hint = board.Hint ?? [],
                    Root = board.Root ?? "",
                });
            }
            return parsed with
            {
                DefaultDtb = parsed.DefaultDtb ?? "",
                Boards = boards,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

[JsonSerializable(typeof(BoardCatalog))]
internal sealed partial class BoardCatalogJson : JsonSerializerContext;

/// <summary>Board selection state read from a mounted <c>GIZLETBOOT</c> volume's <c>dtbs/</c> directory.</summary>
public sealed record CardBoardConfig(
    string Selection,
    string? InvalidToken,
    BoardCatalog? Catalog,
    IReadOnlyList<string> AvailableDtbs,
    bool HasSelectionFile)
{
    /// <summary><see langword="true"/> for Gizlet OS &gt;= v0.13.0 cards that carry <c>GIZLETBOOT/dtbs/</c>.</summary>
    public bool SupportsSelection => HasSelectionFile || Catalog is not null || AvailableDtbs.Count > 0;
}

/// <summary>
/// Validation and parsing for <c>GIZLETBOOT/dtbs/selection.txt</c>, matching U-Boot's
/// <c>gizlet_parse_selection</c> rules.
/// </summary>
public static class BoardSelection
{
    public const string Auto = "auto";
    public const int MaxFileNameLength = 64;

    static readonly (string Flag, string Dtb)[] LegacyForceFlags =
    [
        ("force-r36s", "r36s-v30.dtb"),
        ("force-r36max-1024", "r36max-1024.dtb"),
        ("force-r36s-v12", "r36s-v12.dtb"),
        ("force-g80c", "g80c.dtb"),
        ("force-r36s-v20", "r36s-v20.dtb"),
    ];

    /// <summary>Whether <paramref name="name"/> is a safe single-segment <c>*.dtb</c> filename.</summary>
    public static bool IsValidDtbFileName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length < 5 || name.Length > MaxFileNameLength || name[0] == '.')
        {
            return false;
        }
        var prevDot = false;
        foreach (var c in name)
        {
            var allowed = (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z') || (c is >= '0' and <= '9') || c is '.' or '_' or '-';
            if (!allowed) return false;
            if (c == '.')
            {
                if (prevDot) return false;
                prevDot = true;
            }
            else
            {
                prevDot = false;
            }
        }
        return name.EndsWith(".dtb", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses <c>dtbs/selection.txt</c> contents into <c>"auto"</c> or a lowercase <c>*.dtb</c> filename.
    /// Returns <see langword="false"/> when the first non-comment line is invalid.
    /// </summary>
    public static bool TryParse(string? text, out string normalized)
    {
        normalized = Auto;
        if (string.IsNullOrEmpty(text)) return true;

        var span = text.AsSpan();
        if (span.Length > 0 && span[0] == '\uFEFF') span = span[1..];

        var i = 0;
        while (i < span.Length)
        {
            var start = i;
            while (i < span.Length && span[i] != '\n' && span[i] != '\r') i++;
            var line = span[start..i].Trim(" \t");
            while (i < span.Length && (span[i] == '\n' || span[i] == '\r')) i++;

            if (line.IsEmpty || line[0] == '#') continue;
            if (line.Equals(Auto, StringComparison.OrdinalIgnoreCase))
            {
                normalized = Auto;
                return true;
            }
            var token = line.ToString();
            if (IsValidDtbFileName(token))
            {
                normalized = token.ToLowerInvariant();
                return true;
            }
            normalized = Auto;
            return false;
        }

        normalized = Auto;
        return true;
    }

    /// <summary>First non-blank, non-comment trimmed line from <c>selection.txt</c>, if any.</summary>
    public static string? FirstActiveToken(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var span = text.AsSpan();
        if (span.Length > 0 && span[0] == '\uFEFF') span = span[1..];

        var i = 0;
        while (i < span.Length)
        {
            var start = i;
            while (i < span.Length && span[i] != '\n' && span[i] != '\r') i++;
            var line = span[start..i].Trim(" \t");
            while (i < span.Length && (span[i] == '\n' || span[i] == '\r')) i++;
            if (line.IsEmpty || line[0] == '#') continue;
            return line.ToString();
        }
        return null;
    }

    /// <summary>Parses raw UTF-8 bytes from <c>dtbs/selection.txt</c>, defaulting to <c>"auto"</c> when absent or invalid.</summary>
    public static string ParseOrAuto(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return Auto;
        var slice = bytes.Length > 512 ? bytes[..512] : bytes;
        var text = Encoding.UTF8.GetString(slice);
        return TryParse(text, out var normalized) ? normalized : Auto;
    }

    /// <summary>Encodes a normalized selection (<c>"auto"</c> or <c>"*.dtb"</c>) as UTF-8 bytes with trailing LF.</summary>
    public static byte[] FormatBytes(string selection)
    {
        if (!TryParse(selection, out var normalized))
        {
            throw new ArgumentException($"Invalid board selection: {selection}", nameof(selection));
        }
        return Encoding.UTF8.GetBytes(normalized + "\n");
    }

    /// <summary>
    /// One-way migration from pre-v0.13.0 root <c>force-*</c> flags (preserving old <c>boot.cmd</c>
    /// precedence) when upgrading an older card without <c>dtbs/selection.txt</c>.
    /// </summary>
    public static string MigrateLegacyForceFlag(Func<string, bool> hasRootFile)
    {
        foreach (var (flag, dtb) in LegacyForceFlags)
        {
            if (hasRootFile(flag)) return dtb;
        }
        return Auto;
    }
}
