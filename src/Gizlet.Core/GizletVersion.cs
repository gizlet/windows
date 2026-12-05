namespace Gizlet.Core;

/// <summary>
/// Gizlet release versions, ordered as the Store's <c>compareVersions</c> (gizlet/gizlet
/// <c>src/schema.ts</c>) orders them: any number of numeric core parts, then SemVer prerelease
/// precedence, so <c>1.2.3 &lt; 1.2.4-rc.2 &lt; 1.2.4-rc.10 &lt; 1.2.4</c>. <see cref="SemVersion"/>
/// is only for the Launcher's own releases.
/// </summary>
public static class GizletVersion
{
    /// <summary>
    /// Negative, zero or positive as <paramref name="a"/> is lower than, equal to or higher than
    /// <paramref name="b"/>. A leading <c>v</c> and build metadata (<c>+…</c>) are ignored; missing
    /// core parts count as 0, and a core part counts as its leading digits (none: 0).
    /// </summary>
    public static int Compare(string a, string b)
    {
        var (aCore, aPre) = Split(a);
        var (bCore, bPre) = Split(b);
        var aParts = aCore.Split('.');
        var bParts = bCore.Split('.');
        for (var i = 0; i < Math.Max(aParts.Length, bParts.Length); i++)
        {
            var d = CompareDigits(i < aParts.Length ? LeadingDigits(aParts[i]) : "", i < bParts.Length ? LeadingDigits(bParts[i]) : "");
            if (d != 0) return d;
        }
        // A release ranks above its prereleases.
        if (aPre is null || bPre is null) return aPre is null && bPre is null ? 0 : aPre is null ? 1 : -1;
        var p = aPre.Split('.');
        var q = bPre.Split('.');
        for (var i = 0; i < Math.Max(p.Length, q.Length); i++)
        {
            if (i >= p.Length || i >= q.Length) return i >= p.Length ? -1 : 1;
            if (string.Equals(p[i], q[i], StringComparison.Ordinal)) continue;
            var pn = IsNumeric(p[i]);
            var qn = IsNumeric(q[i]);
            // Numeric identifiers compare as numbers and rank below alphanumeric ones.
            if (pn && qn)
            {
                var d = CompareDigits(p[i], q[i]);
                return d != 0 ? d : Math.Sign(string.CompareOrdinal(p[i], q[i]));
            }
            if (pn != qn) return pn ? -1 : 1;
            return Math.Sign(string.CompareOrdinal(p[i], q[i]));
        }
        return 0;
    }

    /// <summary>Whether the version has a prerelease part (after <c>-</c>, before any <c>+build</c>): a development release.</summary>
    public static bool IsPrerelease(string version) => Split(version).Prerelease is not null;

    static (string Core, string? Prerelease) Split(string version)
    {
        var s = version.StartsWith('v') ? version[1..] : version;
        var plus = s.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-', StringComparison.Ordinal);
        return dash < 0 ? (s, null) : (s[..dash], s[(dash + 1)..]);
    }

    /// <summary>The digits a core part starts with, as <c>Number.parseInt</c> reads them (leading white space skipped).</summary>
    static string LeadingDigits(string part)
    {
        var start = 0;
        while (start < part.Length && char.IsWhiteSpace(part[start])) start++;
        var end = start;
        while (end < part.Length && char.IsAsciiDigit(part[end])) end++;
        return part[start..end];
    }

    static bool IsNumeric(string identifier) => identifier.Length > 0 && identifier.All(char.IsAsciiDigit);

    /// <summary>Compares two runs of ASCII digits as numbers of any size; an empty run is 0.</summary>
    static int CompareDigits(string a, string b)
    {
        a = a.TrimStart('0');
        b = b.TrimStart('0');
        if (a.Length != b.Length) return a.Length < b.Length ? -1 : 1;
        return Math.Sign(string.CompareOrdinal(a, b));
    }
}
