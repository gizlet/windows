namespace Gizlet.Core.Lan;

/// <summary>
/// Helpers for handheld remote log sources (<c>GET /api/logs</c>), clear-history checkpoints,
/// and lightweight device status change detection.
/// </summary>
public static class HandheldLogs
{
    public const string AllUnit = "*";
    public const string SessionUnit = "session";
    public const string PowerUnit = "gizlet-power.service";
    public const string RemoteUnit = "gizlet-remote.service";
    public const string AiUnit = "gizlet-ai.service";
    public const int DefaultLines = 500;

    /// <summary>The canonical <c>unit</c> query value: <c>*</c> when blank.</summary>
    public static string NormalizeUnit(string? unit)
    {
        var trimmed = unit?.Trim();
        return string.IsNullOrEmpty(trimmed) ? AllUnit : trimmed;
    }

    /// <summary>The relative <c>/api/logs</c> request URI for downloading the last <paramref name="lines"/> lines of <paramref name="unit"/>.</summary>
    public static string QueryString(string? unit, int lines = DefaultLines) =>
        $"api/logs?unit={Uri.EscapeDataString(NormalizeUnit(unit))}&download=1&lines={Math.Clamp(lines, 1, 20000)}";

    /// <summary>The systemd unit name for a handheld background service.</summary>
    public static string ServiceUnit(HandheldProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return program.Unit is { Length: > 0 } unit ? unit : $"gizlet-service-{program.Id}.service";
    }

    /// <summary>
    /// Returns only the lines in <paramref name="current"/> that arrived after <paramref name="clearedSnapshot"/>.
    /// Uses longest suffix-prefix overlap so sliding journal windows and repeated lines work cleanly, while
    /// treating a shorter snapshot (such as <c>/run/gizlet-session.log</c> truncating on restart) or a full
    /// rollover as fresh output.
    /// </summary>
    public static string AfterCheckpoint(string? clearedSnapshot, string current)
    {
        ArgumentNullException.ThrowIfNull(current);
        var curr = SplitLines(current);
        if (clearedSnapshot is null) return string.Join('\n', curr);
        var prev = SplitLines(clearedSnapshot);
        if (prev.Length == 0 || curr.Length == 0) return string.Join('\n', curr);
        if (curr.Length < prev.Length) return string.Join('\n', curr);

        var maxOverlap = Math.Min(prev.Length, curr.Length);
        for (var k = maxOverlap; k >= 1; k--)
        {
            var prevStart = prev.Length - k;
            var match = true;
            for (var i = 0; i < k; i++)
            {
                if (!string.Equals(prev[prevStart + i], curr[i], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                return k == curr.Length ? "" : string.Join('\n', curr[k..]);
            }
        }
        return string.Join('\n', curr);
    }

    /// <summary>Whether battery or storage telemetry changed between two <c>/api/info</c> snapshots.</summary>
    public static bool StatusChanged(HandheldSystem? previous, HandheldSystem? next)
    {
        if (ReferenceEquals(previous, next)) return false;
        if (previous is null || next is null) return true;
        if (previous.Battery != next.Battery) return true;
        if (previous.Storage.Count != next.Storage.Count) return true;
        for (var i = 0; i < previous.Storage.Count; i++)
        {
            if (previous.Storage[i] != next.Storage[i]) return true;
        }
        return false;
    }

    static string[] SplitLines(string text)
    {
        if (text.Length == 0) return [];
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (normalized.EndsWith('\n')) normalized = normalized[..^1];
        return normalized.Length == 0 ? [] : normalized.Split('\n');
    }
}
