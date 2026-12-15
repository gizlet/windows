using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gizlet.Core.Lan;

/// <summary>
/// <c>gizlet/lan</c>'s <c>gizlet-lan.exe</c> and WireGuard's WHQL-signed <c>wintun.dll</c>,
/// pinned at build time from <c>Directory.Build.props</c>. The Launcher ships both beside itself;
/// only the elevated Native AOT helper (<c>Gizlet.FlashHelper.exe --lan</c>) stages them into an
/// admin-only folder, checks both SHA-256 digests against these compiled constants, and launches
/// <c>gizlet-lan.exe</c>.
/// </summary>
public static partial class LanTool
{
    public const string FileName = "gizlet-lan.exe";
    public const string WintunFileName = "wintun.dll";
    public const string PipeName = "gizlet-lan";
    public const string FullPipePath = @"\\.\pipe\gizlet-lan";
    public const int DefaultDashboardPort = 7780;

    /// <summary>Whether <paramref name="sha256"/> matches the pinned <c>gizlet-lan.exe</c> build.</summary>
    public static bool AllowsDaemon(string sha256) =>
        Sha256.Length == 64 && string.Equals(sha256, Sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="sha256"/> matches the pinned <c>wintun.dll</c> build.</summary>
    public static bool AllowsWintun(string sha256) =>
        WintunSha256.Length == 64 && string.Equals(sha256, WintunSha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>Validates a Windows SID string passed to <c>--allow-sid</c>.</summary>
    public static bool IsValidSid(string? sid) =>
        !string.IsNullOrEmpty(sid)
        && sid.StartsWith("S-1-", StringComparison.Ordinal)
        && sid.Length <= 128
        && sid.All(c => char.IsAsciiDigit(c) || c == '-' || c == 'S');

    /// <summary>Builds the exact argument vector for the staged <c>gizlet-lan.exe</c> process.</summary>
    public static IReadOnlyList<string> ServeArguments(string allowSid, string wintunPath, int dashboardPort = DefaultDashboardPort)
    {
        if (!IsValidSid(allowSid)) throw new ArgumentException("Invalid Windows SID", nameof(allowSid));
        if (string.IsNullOrWhiteSpace(wintunPath)) throw new ArgumentException("Missing wintun path", nameof(wintunPath));
        if (dashboardPort is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(dashboardPort));
        return [
            "serve",
            "--pipe", FullPipePath,
            "--allow-sid", allowSid,
            "--wintun-path", wintunPath,
            "--dashboard-port", dashboardPort.ToString(CultureInfo.InvariantCulture),
        ];
    }
}

/// <summary>
/// What the unelevated Launcher passes to <c>Gizlet.FlashHelper.exe --lan &lt;encoded&gt;</c>.
/// Treated as untrusted by the helper.
/// </summary>
public sealed record LanHelperRequest
{
    public int Schema { get; init; } = 1;
    public string Pipe { get; init; } = "";
    public int DashboardPort { get; init; } = LanTool.DefaultDashboardPort;

    public const string Argument = "--lan";
    public const string PipePrefix = "gizlet-lan-ctl-";

    public string Encode() => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this, LanJson.Default.LanHelperRequest))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static LanHelperRequest Decode(string text)
    {
        if (text.Length > 4096) throw new FormatException("Request too long");
        var base64 = text.Replace('-', '+').Replace('_', '/');
        base64 += new string('=', (4 - base64.Length % 4) % 4);
        var request = JsonSerializer.Deserialize(Convert.FromBase64String(base64), LanJson.Default.LanHelperRequest)
            ?? throw new FormatException("Empty request");
        if (request.Schema != 1) throw new FormatException($"Request schema {request.Schema}");
        if (!request.Pipe.StartsWith(PipePrefix, StringComparison.Ordinal) || request.Pipe.Length > 64 || !request.Pipe.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            throw new FormatException("Bad pipe name");
        }
        if (request.DashboardPort is < 1024 or > 65535) throw new FormatException("Bad dashboard port");
        return request;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LanHelperRequest))]
internal sealed partial class LanJson : JsonSerializerContext;
