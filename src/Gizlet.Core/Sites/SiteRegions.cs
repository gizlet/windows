using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;

namespace Gizlet.Core.Sites;

public sealed record SiteRegion(string Code, string ChineseName, string EnglishName);

/// <summary>
/// Known ISO/CLDR territory codes from <c>territories.tsv</c>, matching gizlet/os's region list.
/// </summary>
public static class SiteRegions
{
    static readonly Lazy<Catalog> Data = new(Load);
    static readonly ConcurrentDictionary<(string Code, string Language), string> LocalizedCache = new();

    public static IReadOnlyList<SiteRegion> All => Data.Value.All;

    public static bool IsKnown(string? code) => code is not null && Data.Value.ByCode.ContainsKey(code);

    public static string? NormalizeCode(string? code) =>
        code is not null && Data.Value.ByCode.TryGetValue(code, out var region) ? region.Code : null;

    /// <summary>The region's localized display name for <paramref name="language"/> (<c>en</c>, <c>zh-CN</c>, <c>ja</c>, <c>zh-TW</c>).</summary>
    public static string DisplayName(string code, string language)
    {
        var lower = code.ToLowerInvariant();
        var upper = lower.ToUpperInvariant();
        Data.Value.ByCode.TryGetValue(lower, out var known);
        if (string.Equals(language, "zh-CN", StringComparison.OrdinalIgnoreCase) && known is not null) return known.ChineseName;
        if (string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) && known is not null) return known.EnglishName;
        return LocalizedCache.GetOrAdd((upper, language), static key =>
        {
            if (LocalizedFromRuntime(key.Code, key.Language) is { } localized) return localized;
            return Data.Value.ByCode.TryGetValue(key.Code, out var fallback) ? fallback.EnglishName : key.Code;
        });
    }

    /// <summary>Formatted as <c>CN · 中国</c> (or just <c>CN</c> when no name is known).</summary>
    public static string Label(string code, string language)
    {
        var upper = code.ToUpperInvariant();
        var name = DisplayName(code, language);
        return string.Equals(name, upper, StringComparison.OrdinalIgnoreCase) ? upper : $"{upper} · {name}";
    }

    static string? LocalizedFromRuntime(string upperCode, string language)
    {
        CultureInfo culture;
        try
        {
            culture = CultureInfo.GetCultureInfo(language);
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = culture;
            var display = new RegionInfo(upperCode).DisplayName;
            return !string.IsNullOrWhiteSpace(display) && !string.Equals(display, upperCode, StringComparison.OrdinalIgnoreCase)
                ? display
                : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    static Catalog Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Gizlet.Core.Sites.territories.tsv")
            ?? throw new InvalidOperationException("Missing embedded resource Gizlet.Core.Sites.territories.tsv");
        using var reader = new StreamReader(stream);
        var all = new List<SiteRegion>();
        var byCode = new Dictionary<string, SiteRegion>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split('\t');
            if (parts.Length != 3) continue;
            var code = parts[0].Trim().ToLowerInvariant();
            var chinese = parts[1].Trim();
            var english = parts[2].Trim();
            var region = new SiteRegion(code, chinese, english);
            all.Add(region);
            byCode[code] = region;
        }
        all.Sort((left, right) => string.CompareOrdinal(left.Code, right.Code));
        return new Catalog(all, byCode);
    }

    sealed record Catalog(
        IReadOnlyList<SiteRegion> All,
        Dictionary<string, SiteRegion> ByCode);
}
