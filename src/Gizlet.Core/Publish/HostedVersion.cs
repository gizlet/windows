using System.Globalization;
using System.Text.RegularExpressions;

namespace Gizlet.Core.Publish;

/// <summary>
/// A hosted gizlet's next stable version, <c>X.Y.Z</c>. It only goes up: by itself after a stable
/// release (patch), or chosen in New version… as the next minor, the next major or a higher one.
/// </summary>
public readonly partial record struct HostedVersion(int Major, int Minor, int Patch) : IComparable<HostedVersion>
{
    [GeneratedRegex(@"^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$")]
    private static partial Regex Pattern();

    public static bool TryParse(string? text, out HostedVersion version)
    {
        version = default;
        if (text is null || Pattern().Match(text.Trim()) is not { Success: true } match) return false;
        version = new HostedVersion(Number(match, 1), Number(match, 2), Number(match, 3));
        return true;
    }

    public HostedVersion NextMinor => new(Major, Minor + 1, 0);
    public HostedVersion NextMajor => new(Major + 1, 0, 0);
    public HostedVersion NextPatch => new(Major, Minor, Patch + 1);

    public int CompareTo(HostedVersion other) =>
        Major != other.Major ? Major.CompareTo(other.Major) : Minor != other.Minor ? Minor.CompareTo(other.Minor) : Patch.CompareTo(other.Patch);

    public static bool operator <(HostedVersion left, HostedVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(HostedVersion left, HostedVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(HostedVersion left, HostedVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(HostedVersion left, HostedVersion right) => left.CompareTo(right) >= 0;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

    static int Number(Match match, int group) => int.Parse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture);
}
