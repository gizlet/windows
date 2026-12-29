using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gizlet.Core.Store;

/// <summary>One configured runtime platform from <c>GET /api/v1/platforms</c>.</summary>
public sealed record StorePlatform
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public Dictionary<string, string> Names { get; init; } = new(StringComparer.Ordinal);
    public string Color { get; init; } = "#4f7bd9";
    public List<string> Aliases { get; init; } = [];
    [JsonPropertyName("folder_hints")]
    public List<string> FolderHints { get; init; } = [];
    [JsonPropertyName("sort_order")]
    public int SortOrder { get; init; } = 100;
    public bool Enabled { get; init; } = true;
    public bool System { get; init; }

    /// <summary>Localized display label for <paramref name="language"/>, falling back to <see cref="Name"/>.</summary>
    public string NameIn(string language)
    {
        if (!string.IsNullOrWhiteSpace(language))
        {
            if (Names.TryGetValue(language, out var exact) && !string.IsNullOrWhiteSpace(exact))
            {
                return exact;
            }
            var dash = language.IndexOfAny(['-', '_']);
            var primary = dash > 0 ? language[..dash] : language;
            foreach (var (key, value) in Names)
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                var kDash = key.IndexOfAny(['-', '_']);
                var kPrimary = kDash > 0 ? key[..kDash] : key;
                if (string.Equals(kPrimary, primary, StringComparison.OrdinalIgnoreCase))
                {
                    return value;
                }
            }
        }
        return Name;
    }
}

/// <summary>Outcome of syncing <c>GET /api/v1/platforms</c> with conditional <c>ETag</c>.</summary>
public enum StorePlatformSyncOutcome
{
    Updated,
    NotModified,
    Unsupported,
}

public sealed record StorePlatformSyncResult(StorePlatformSyncOutcome Outcome, StorePlatformCatalog? Catalog = null);

/// <summary>
/// Database-backed runtime platform catalog, cached at <c>device/store/platforms.json</c>
/// with a compiled-in 36-platform fallback matching <c>0036_platforms.sql</c>.
/// </summary>
public sealed record StorePlatformCatalog
{
    public const int CurrentSchema = 1;

    static StorePlatformCatalog? current;

    public int Schema { get; init; } = CurrentSchema;
    public string? Etag { get; init; }
    public List<StorePlatform> Platforms { get; init; } = [];

    /// <summary>Current active platform catalog snapshot shared by UI formatters and Store filters.</summary>
    public static StorePlatformCatalog Current => Volatile.Read(ref current) ?? BuiltIn;

    /// <summary>Replaces the active in-process platform catalog snapshot.</summary>
    public static StorePlatformCatalog SetCurrent(StorePlatformCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var normalized = Normalize(catalog.Platforms, catalog.Etag);
        Volatile.Write(ref current, normalized);
        return normalized;
    }

    /// <summary>Loads <c>device/store/platforms.json</c> into <see cref="Current"/>.</summary>
    public static StorePlatformCatalog LoadIntoCurrent(DataLayout layout) =>
        SetCurrent(Load(layout));

    /// <summary>Enabled platforms shown in Store filter bars, ordered by <c>(SortOrder, Id)</c>.</summary>
    [JsonIgnore]
    public IReadOnlyList<StorePlatform> Filterable =>
        Platforms.Where(p => p.Enabled).ToList();

    /// <summary>Resolves a canonical platform ID or any configured alias (case-insensitive).</summary>
    public StorePlatform? Resolve(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var needle = raw.Trim();
        foreach (var entry in Platforms)
        {
            if (string.Equals(entry.Id, needle, StringComparison.OrdinalIgnoreCase)) return entry;
        }
        foreach (var entry in Platforms)
        {
            if (entry.Aliases.Any(a => string.Equals(a, needle, StringComparison.OrdinalIgnoreCase))) return entry;
        }
        return null;
    }

    public string? CanonicalId(string? raw) => Resolve(raw)?.Id;

    public string DisplayName(string raw, string language) =>
        Resolve(raw)?.NameIn(language) ?? raw;

    public static StorePlatformCatalog Normalize(IEnumerable<StorePlatform> platforms, string? etag = null)
    {
        var sorted = platforms
            .Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .OrderBy(p => p.SortOrder)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .ToList();
        if (sorted.Count == 0) return BuiltIn;
        return new StorePlatformCatalog
        {
            Schema = CurrentSchema,
            Etag = string.IsNullOrWhiteSpace(etag) ? null : etag.Trim(),
            Platforms = sorted,
        };
    }

    /// <summary>Loads <c>device/store/platforms.json</c>, falling back to <see cref="BuiltIn"/>.</summary>
    public static StorePlatformCatalog Load(DataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        try
        {
            if (!File.Exists(layout.Platforms)) return BuiltIn;
            var json = File.ReadAllText(layout.Platforms);
            var decoded = JsonSerializer.Deserialize<StorePlatformCatalog>(json, JsonFile.Options);
            if (decoded is null || decoded.Schema != CurrentSchema || decoded.Platforms.Count == 0)
            {
                return BuiltIn;
            }
            return Normalize(decoded.Platforms, decoded.Etag);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return BuiltIn;
        }
    }

    /// <summary>Atomically writes this catalog to <c>device/store/platforms.json</c>.</summary>
    public void Save(DataLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        JsonFile.Write(layout.Platforms, this with { Schema = CurrentSchema });
    }

    static StorePlatform Entry(
        string id,
        string name,
        string color,
        int sortOrder,
        bool enabled = true,
        bool system = false,
        Dictionary<string, string>? names = null,
        string[]? aliases = null,
        string[]? folderHints = null) => new()
        {
            Id = id,
            Name = name,
            Names = names ?? new(StringComparer.Ordinal),
            Color = color,
            Aliases = aliases is null ? [] : [.. aliases],
            FolderHints = folderHints is null ? [] : [.. folderHints],
            SortOrder = sortOrder,
            Enabled = enabled,
            System = system,
        };

    /// <summary>Compiled-in 36-platform fallback matching <c>migrations/pg/0036_platforms.sql</c>.</summary>
    public static StorePlatformCatalog BuiltIn { get; } = Normalize(
    [
        Entry("native", "Native", "#16a2a0", 10, enabled: true, system: true, names: new(StringComparer.Ordinal) { ["en"] = "Native", ["zh-CN"] = "原生", ["zh-TW"] = "原生", ["ja"] = "ネイティブ" }),
        Entry("port", "Port", "#8b5294", 20, enabled: true, system: true, names: new(StringComparer.Ordinal) { ["en"] = "Port", ["zh-CN"] = "移植", ["zh-TW"] = "移植", ["ja"] = "移植" }, aliases: ["ports"]),
        Entry("portmaster", "PortMaster", "#6e6e6e", 30, enabled: false),
        Entry("nes", "NES", "#d9484d", 40, aliases: ["fc", "famicom", "红白机", "紅白機"], folderHints: ["nes", "fc", "famicom"]),
        Entry("snes", "SNES", "#5b5fe0", 50, aliases: ["sfc", "超任"], folderHints: ["snes", "sfc", "super"]),
        Entry("gb", "GB", "#5f8f2b", 60, aliases: ["gbc", "gameboy", "gameboycolor"], folderHints: ["/gb/", "gbc", "gameboy"]),
        Entry("gba", "GBA", "#4b42c9", 70, aliases: ["gameboyadvance"], folderHints: ["gba"]),
        Entry("pce", "PCE", "#d63b72", 80, aliases: ["pcengine", "pc-engine"], folderHints: ["pce", "pcengine", "tg16"]),
        Entry("wswan", "WonderSwan", "#1ca3d8", 90, aliases: ["wonderswan", "wsc", "wonderswancolor"], folderHints: ["wswan", "wonderswan", "/ws/"]),
        Entry("psp", "PSP", "#2a66c9", 100, aliases: ["playstationportable"], folderHints: ["psp"]),
        Entry("dc", "DC", "#e86f1c", 110, aliases: ["dreamcast"], folderHints: ["dc", "dreamcast"]),
        Entry("naomi", "NAOMI", "#4a628a", 120, aliases: ["naomi2"], folderHints: ["naomi"]),
        Entry("atomiswave", "Atomiswave", "#e09a14", 130, folderHints: ["atomiswave"]),
        Entry("fbneo", "FBNeo", "#d9534f", 140, aliases: ["cps1", "cps2", "cps3", "arcade", "varcade", "fba", "fbalpha", "finalburn", "finalburnneo"], folderHints: ["fbneo", "fba", "fbalpha", "finalburn", "/cps/", "cps1", "cps2", "cps3", "arcade"]),
        Entry("neogeo", "Neo Geo", "#c89b2b", 150, aliases: ["neo-geo", "neogeoaes", "neogeomvs"], folderHints: ["neogeo", "neo-geo", "neogeomvs", "neogeoaes", "arcade", "fbneo", "fba"]),
        Entry("mame", "MAME", "#2b85c9", 160, aliases: ["mame2003", "mame2003plus", "mame2003-plus"], folderHints: ["mame", "arcade"]),
        Entry("md", "MD", "#2f5ec4", 170, aliases: ["megadrive", "mega-drive", "genesis", "sega-genesis", "gen"], folderHints: ["/md/", "megadrive", "mega-drive", "genesis", "/gen/", "/smd/"]),
        Entry("sms", "SMS", "#c43c3c", 180, aliases: ["mastersystem", "master-system"], folderHints: ["sms", "mastersystem", "master-system"]),
        Entry("gg", "GG", "#3b72b8", 190, aliases: ["gamegear", "game-gear"], folderHints: ["/gg/", "gamegear", "game-gear"]),
        Entry("sega32x", "32X", "#a8385c", 200, aliases: ["32x", "sega-32x"], folderHints: ["sega32x", "32x", "sega-32x"]),
        Entry("segacd", "Sega CD", "#3668a8", 210, aliases: ["megacd", "mega-cd", "sega-cd"], folderHints: ["segacd", "sega-cd", "megacd", "mega-cd", "/scd/"]),
        Entry("saturn", "Saturn", "#5c6f9c", 220, aliases: ["segasaturn", "sega-saturn"], folderHints: ["saturn"]),
        Entry("psx", "PSX", "#4568c7", 230, aliases: ["ps1", "ps", "psone", "playstation"], folderHints: ["psx", "ps1", "psone", "playstation"]),
        Entry("n64", "N64", "#2b9158", 240, aliases: ["nintendo64", "nintendo-64"], folderHints: ["n64", "nintendo64", "nintendo-64"]),
        Entry("nds", "NDS", "#6b7c93", 250, aliases: ["ds", "nintendods", "nintendo-ds"], folderHints: ["nds", "/ds/", "nintendods", "nintendo-ds"]),
        Entry("atari2600", "Atari 2600", "#c76d2b", 260, aliases: ["atari-2600", "a2600", "2600"], folderHints: ["atari2600", "atari-2600", "a2600", "2600"]),
        Entry("lynx", "Lynx", "#c25438", 270, aliases: ["atarilynx", "atari-lynx"], folderHints: ["lynx", "atarilynx", "atari-lynx"]),
        Entry("ngp", "NGP", "#2e88a6", 280, aliases: ["ngpc", "neogeopocket", "neogeo-pocket"], folderHints: ["ngp", "ngpc", "neogeopocket", "neogeo-pocket"]),
        Entry("msx", "MSX", "#4c78a8", 290, aliases: ["msx1", "msx2", "msx2+"], folderHints: ["msx"]),
        Entry("vb", "Virtual Boy", "#c92a35", 300, aliases: ["virtualboy", "virtual-boy"], folderHints: ["/vb/", "virtualboy", "virtual-boy"]),
        Entry("gw", "G&W", "#9c7a3c", 310, aliases: ["gameandwatch", "game-and-watch", "gamewatch"], folderHints: ["/gw/", "gameandwatch", "game-and-watch", "gamewatch"]),
        Entry("pico8", "PICO-8", "#d9387a", 320, aliases: ["pico-8"], folderHints: ["pico8", "pico-8", "/pico/"]),
        Entry("dos", "DOS", "#526e8c", 330, aliases: ["dosbox", "msdos", "ms-dos"], folderHints: ["/dos/", "dosbox", "msdos", "ms-dos", "/pc/"]),
        Entry("j2me", "J2ME", "#d46a28", 340, aliases: ["java", "java2me", "freej2me"], folderHints: ["j2me", "java2me", "freej2me", "/java/"]),
        Entry("openbor", "OpenBOR", "#8c4ab8", 350, aliases: ["open-bor"], folderHints: ["openbor", "open-bor", "/bor/"]),
        Entry("easyrpg", "EasyRPG", "#36966b", 360, aliases: ["easy-rpg", "rpgmaker", "rpg2000", "rpg2003"], folderHints: ["easyrpg", "easy-rpg", "rpgmaker", "rpg2000", "rpg2003"]),
    ]);
}
