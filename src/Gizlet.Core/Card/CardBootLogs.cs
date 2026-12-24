using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Gizlet.Core.Flash;

namespace Gizlet.Core.Card;

/// <summary>Boot stage classified from the files on a TF card's FAT boot partition(s).</summary>
public enum BootLogStage
{
    NoBootLog,
    UBootHalt,
    UBootOnly,
    LinuxBooted,
    StockCard,
}

/// <summary>Maximum dialog and inner content heights derived from the active viewport height (DIPs).</summary>
public sealed record BootLogDialogLayout(double DialogMaxHeight, double ContentMaxHeight);

/// <summary>Category of a diagnostic or hardware file discovered on a TF card volume.</summary>
public enum BootLogFileKind
{
    UBootLog,
    LinuxLog,
    LinuxLateLog,
    LinuxShutdownLog,
    EmmcDtb,
    EmmcBootConfig,
    OtherLog,
    DiagnosticSnapshot,
    StockDtb,
    StockBootConfig,
}

/// <summary>A mounted volume passed to <see cref="CardBootLogs"/> (never requires elevation).</summary>
public sealed record BootLogVolume(string RootPath, string? MountPoint, string? Label)
{
    public bool IsGizletBoot => string.Equals(Label, CardBootLogs.GizletBootLabel, StringComparison.OrdinalIgnoreCase);

    public static BootLogVolume From(DiskVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        return new BootLogVolume(volume.MountPoint ?? volume.GuidPath, volume.MountPoint, volume.Label);
    }
}

/// <summary>A log, boot configuration, or device-tree file found on a card volume.</summary>
public sealed record BootLogFile(
    string Name,
    string FullPath,
    string VolumeRoot,
    string? VolumeMountPoint,
    long Size,
    BootLogFileKind Kind,
    bool Openable,
    bool NeedsRedaction);

/// <summary>Parsed <c>uboot.log</c> (supports both legacy v1 <c>env export</c> and v2 structured reports).</summary>
public sealed record UBootLogData(
    int FormatVersion,
    IReadOnlyDictionary<string, string> TopFields,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Sections,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> SectionFields)
{
    public string? Stage => TopFields.GetValueOrDefault("gizlet_stage");
    public string? HwRev => TopFields.GetValueOrDefault("hwrev");
    public string? DtbName => TopFields.GetValueOrDefault("dtb_name");
    public string? Emmc => TopFields.GetValueOrDefault("gizlet_emmc");
    public string? LcdRst => TopFields.GetValueOrDefault("gizlet_lcd_rst");
    public string? SelectMode => TopFields.GetValueOrDefault("gizlet_select_mode");
    public string? SelectFile => TopFields.GetValueOrDefault("gizlet_select_file");
    public string? Selection => TopFields.GetValueOrDefault("gizlet_selection");
    public string? Dtb => TopFields.GetValueOrDefault("gizlet_dtb");
    public string? Diag => TopFields.GetValueOrDefault("gizlet_diag");
    public string? BootArgs => TopFields.GetValueOrDefault("bootargs");
}

/// <summary>Key diagnostics extracted from <c>gizlet.log</c>, optionally <c>gizlet-late.log</c> and <c>gizlet-shutdown.log</c>.</summary>
public sealed record LinuxLogData
{
    public string? OsVersion { get; init; }
    public string? MachineModel { get; init; }
    public string? DisplayModel { get; init; }
    public string? Uname { get; init; }
    public string? MemTotal { get; init; }
    public string? DsiProbe { get; init; }
    public string? DrmStatus { get; init; }
    public string? Backlight { get; init; }
    public string? Audio { get; init; }
    public string? Usb { get; init; }
    public IReadOnlyList<string> WifiPower { get; init; } = [];
    public IReadOnlyList<string> IwdErrors { get; init; } = [];
    public string? FailedUnits { get; init; }
    public string? DataReady { get; init; }
    public IReadOnlyList<string> DiagSummaryLines { get; init; } = [];
    public IReadOnlyList<string> KeyDmesgLines { get; init; } = [];
}

/// <summary>Active frequency overrides and board selection on <c>GIZLETBOOT</c>.</summary>
public sealed record BootLogOverrides(bool HasCustomFreq, string? FreqSummary, string? BoardSelection, IReadOnlyList<string> AllFlags)
{
    public static BootLogOverrides Empty { get; } = new(false, null, null, []);
}

/// <summary>Result of preparing a File Explorer-browsable folder for a card's boot logs.</summary>
public sealed record BootLogReveal(
    string DirectoryPath,
    string? SelectFilePath,
    bool IsTemporaryMirror,
    IReadOnlyDictionary<string, string> MirroredFiles);

/// <summary>Complete, read-only boot log inspection report for a TF card.</summary>
public sealed record BootLogReport
{
    public required bool IsGizletCard { get; init; }
    public required BootLogStage Stage { get; init; }
    public string StageCode => CardBootLogs.StageCode(Stage);
    public BootLogVolume? BootVolume { get; init; }
    public IReadOnlyList<BootLogVolume> Volumes { get; init; } = [];
    public IReadOnlyList<BootLogFile> Files { get; init; } = [];
    public UBootLogData? UBoot { get; init; }
    public LinuxLogData? Linux { get; init; }
    public bool HasLateLog { get; init; }
    public IReadOnlyList<FdtSummary> Dtbs { get; init; } = [];
    public string? StockBootConfigSummary { get; init; }
    public BootLogOverrides Overrides { get; init; } = BootLogOverrides.Empty;
    public required string Summary { get; init; }
    public bool IsDemo { get; init; }

    /// <summary>Optional in-memory file payloads (used by demo mode so export and reveal work without touching disks).</summary>
    public IReadOnlyDictionary<string, byte[]>? VirtualFiles { get; init; }
}

/// <summary>
/// Platform-independent TF card boot log inspection, redaction, summary formatting, <c>.zip</c>
/// bundle export, Explorer reveal preparation, and <c>GIZLETBOOT</c> diagnostic flag helpers.
/// Reads directly from mounted FAT/exFAT volumes with zero elevation and never touches partition 3.
/// </summary>
public static partial class CardBootLogs
{
    public const string GizletBootLabel = "GIZLETBOOT";
    public const string FreqConfigFileName = "freq.txt";
    /// <summary>Current and legacy frequency / diagnostic boot override files cleared when restoring defaults.</summary>
    public static IReadOnlyList<string> ResettableFreqFileNames { get; } =
    [
        "freq.txt",
        "diag-safe",
        "overclock-cpu",
        "overclock-gpu",
        "cpu-freq-dynamic",
        "cpu-freq-overclock",
        "gpu-freq-dynamic",
        "gpu-freq-overclock",
    ];
    public const string DtbsDirName = "dtbs";
    public const string SelectionFileName = "selection.txt";
    public const string BoardsManifestFileName = "boards.json";
    public const int MaxSummaryLength = 4000;
    public const int MaxBundleFileBytes = 2 * 1024 * 1024;
    public const int MaxBundleTotalBytes = 10 * 1024 * 1024;
    public const int MaxDiagnosticsFiles = 32;
    public const string DiagnosticsDirName = "diagnostics";
    public const int MaxLogReadBytes = 4 * 1024 * 1024;
    public const int MaxDmesgKeyLines = 20;
    public const string SummaryStart = "--- GIZLET BOOT LOG v2 ---";
    public const string SummaryEnd = "--- END GIZLET BOOT LOG ---";

    const int MaxRootExtraLogs = 64;
    const int MaxSummaryFilesListLength = 320;
    const int MaxStockDtbsPerDir = 16;
    const int MaxStockDtbsInspected = 8;
    const int MaxDiagSummaryLines = 64;

    public static IReadOnlyList<string> ClearableLogFiles { get; } = ["uboot.log", "gizlet.log", "gizlet-late.log", "gizlet-shutdown.log", "emmc-boot.txt"];

    static readonly HashSet<string> ExcludedExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup.ini",
        "authorized_keys",
        "image",
        "boot.scr",
        "features",
        "freq.txt",
        "diag-safe",
        "overclock-cpu",
        "overclock-gpu",
        "cpu-freq-dynamic",
        "cpu-freq-overclock",
        "gpu-freq-dynamic",
        "gpu-freq-overclock",
    };

    static readonly string[] ExcludedExtensions = [".key", ".pem", ".p12", ".pfx"];
    static readonly string[] RootExtraLogExtensions = [".log", ".txt"];
    static readonly string[] DiagnosticSnapshotExtensions = [".log", ".txt", ".json", ".ini", ".csv"];
    static readonly string[] HaltStages = ["low-battery", "load-failed", "booti-returned"];
    static readonly string[] SingleValueKeys = ["model=", "bootargs=", "gpio0_safe=", "gpio2_map=", "gpio3_map=", "panel="];
    static readonly string[] StockDtbSubdirs = ["dtb", "boot"];
    static readonly string[] StockBootConfigPaths = ["boot.ini", "extlinux/extlinux.conf", "boot/extlinux/extlinux.conf"];
    static readonly string[] DmesgKeyPatterns =
    [
        "Machine model:",
        "panel-generic-dsi",
        "display ID",
        "rockchip-drm",
        "dw-mipi-dsi",
        "rk808",
        "rk817",
        "rk809",
        "saradc",
        "dwmmc",
        "mmc busy",
        "mmc0:",
        "mmc1:",
        "joypad",
        "Gamepad",
        "simple-audio-card",
        "es8316",
        "rk817-codec",
        "usb ",
        "dwc2",
        "rtl8",
        "aic8800",
        "brcm",
        "cfg80211",
        "mac80211",
        "wlan",
        "rfkill",
        "firmware",
        "bluetooth",
        "iwd",
        "Oops",
        "BUG:",
        "Kernel panic",
        "WARNING:",
        "failed",
        "error",
        "timeout",
    ];

    /// <summary>Returns <see langword="true"/> when <paramref name="fileName"/> (basename) must never be listed, exported, previewed, or deleted.</summary>
    public static bool IsExcludedFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName is "." or "..") return true;
        if (fileName.IndexOfAny(['/', '\\', '\0']) >= 0) return true;
        if (fileName.StartsWith('.')) return true;
        if (ExcludedExactNames.Contains(fileName)) return true;
        if (fileName.StartsWith("force-", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var ext in ExcludedExtensions)
        {
            if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Returns <see langword="true"/> when a root filename on <c>GIZLETBOOT</c> is an <c>emmc-*.dtb</c> dump.</summary>
    public static bool IsEmmcDtbFileName(string fileName) =>
        !IsExcludedFileName(fileName)
        && fileName.StartsWith("emmc-", StringComparison.OrdinalIgnoreCase)
        && fileName.EndsWith(".dtb", StringComparison.OrdinalIgnoreCase)
        && fileName.Length > "emmc-.dtb".Length;

    /// <summary>Returns <see langword="true"/> when a root filename on <c>GIZLETBOOT</c> is eligible for <see cref="ClearOldLogs"/>.</summary>
    public static bool IsClearableRootFileName(string fileName) =>
        !IsExcludedFileName(fileName)
        && (fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("emmc-boot.txt", StringComparison.OrdinalIgnoreCase)
            || IsEmmcDtbFileName(fileName));

    static bool IsAllowedRootExtraLogName(string fileName)
    {
        if (IsExcludedFileName(fileName)) return false;
        foreach (var ext in RootExtraLogExtensions)
        {
            if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static bool IsAllowedDiagnosticSnapshotName(string fileName)
    {
        if (IsExcludedFileName(fileName)) return false;
        foreach (var ext in DiagnosticSnapshotExtensions)
        {
            if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static readonly EnumerationOptions SafeTopLevelOptions = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
    };

    [GeneratedRegex(@"(--passphrase(?:[ \t]+|=))(?!\[hidden\]|\[REDACTED\]|[ \t])[^\r\n]*", RegexOptions.IgnoreCase)]
    private static partial Regex PassphraseRegex();

    [GeneratedRegex(@"(ssh-password(?:[ \t]+|=))(?!\[hidden\]|\[REDACTED\]|[ \t])[^\r\n]*", RegexOptions.IgnoreCase)]
    private static partial Regex SshPasswordRegex();

    [GeneratedRegex(@"(\biwctl\b[^\r\n]*?\bconnect[ \t]+)(?!\[REDACTED\]|[ \t])[^\r\n]*", RegexOptions.IgnoreCase)]
    private static partial Regex IwctlConnectRegex();

    [GeneratedRegex(@"(""[A-Za-z0-9_.-]*(?:psk|passphrase|password|passwd|wpa_passphrase|wifi_pass|secret|token)""\s*:\s*"")(?!\[hidden\]""|\[REDACTED\]"")(?:\\.|[^""\\\r\n])*""", RegexOptions.IgnoreCase)]
    private static partial Regex JsonSecretKeyValueRegex();

    [GeneratedRegex(@"(""(?:e?ssid|network_name)""\s*:\s*"")(?!\[REDACTED\]"")(?:\\.|[^""\\\r\n])*""", RegexOptions.IgnoreCase)]
    private static partial Regex JsonSsidKeyValueRegex();

    [GeneratedRegex(@"(\b(?:psk|wifi_psk|passphrase|wpa_passphrase|wifi_passphrase|password|boot_password|ssh_password|passwd|wifi_pass|secret|token|auth_token)\s*[=:]\s*)(?!\[hidden\]|\[REDACTED\])(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s,;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretKeyValueRegex();

    [GeneratedRegex(@"(\b(?:ssid|essid|network_name)\s*[=:]\s*)(?!\[REDACTED\])(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s,;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SsidKeyValueRegex();

    [GeneratedRegex(@"(\b(?:Connected to(?: network)?|station\s+\S+\s+connect)\s+)(?!\[REDACTED\])(?:""[^""\r\n]*""|'[^'\r\n]*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectedNetworkRegex();

    [GeneratedRegex(@"(\bConnected[ \t]+network(?>[ \t]*:[ \t]*|[ \t]+))(?!\[hidden\]|\[REDACTED\])[^\r\n]+", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectedNetworkValueRegex();

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b")]
    private static partial Regex MacRegex();

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:/\d{1,2})?\b")]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{1,4}:){7}[0-9A-Fa-f]{1,4}(?:%[A-Za-z0-9_.-]+)?(?:/\d{1,3})?\b")]
    private static partial Regex Ipv6FullRegex();

    [GeneratedRegex(@"(?<![0-9A-Fa-f:])(?:(?:[0-9A-Fa-f]{1,4}:){1,6}:(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4})*)?|::(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4})*))(?:%[A-Za-z0-9_.-]+)?(?:/\d{1,3})?(?![0-9A-Fa-f:])")]
    private static partial Regex Ipv6CompressedRegex();

    [GeneratedRegex(@"([A-Za-z]:[\\/]Users[\\/])(?!\[USER\])[^\\/\s""'<>|]+", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"(?<!:)(/Users/)(?!\[USER\])[^/\s""'<>|]+")]
    private static partial Regex UnixUserPathRegex();

    [GeneratedRegex(@"([A-Za-z0-9_./-]+\.dtb)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DtbReferenceRegex();

    /// <summary>The wire/UI code for <paramref name="stage"/>.</summary>
    public static string StageCode(BootLogStage stage) => stage switch
    {
        BootLogStage.NoBootLog => "STAGE_0_NO_BOOT_LOG",
        BootLogStage.UBootHalt => "STAGE_1_UBOOT_HALT",
        BootLogStage.UBootOnly => "STAGE_1_UBOOT_ONLY",
        BootLogStage.LinuxBooted => "STAGE_2_LINUX_BOOTED",
        BootLogStage.StockCard => "STOCK_CARD",
        _ => "STAGE_0_NO_BOOT_LOG",
    };

    /// <summary>Inspects all accessible FAT/exFAT volumes of <paramref name="disk"/> without elevation.</summary>
    public static BootLogReport Inspect(DiskInfo disk, string clientApp)
    {
        ArgumentNullException.ThrowIfNull(disk);
        var volumes = disk.Volumes
            .Where(v => !string.IsNullOrWhiteSpace(v.MountPoint ?? v.GuidPath))
            .Select(BootLogVolume.From)
            .ToList();
        return Inspect(volumes, clientApp);
    }

    /// <summary>Inspects one or more mounted volume roots without elevation.</summary>
    public static BootLogReport Inspect(IReadOnlyList<BootLogVolume> volumes, string clientApp)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        var gizletBoot = volumes.FirstOrDefault(v => v.IsGizletBoot);
        return gizletBoot is not null
            ? InspectGizletCard(gizletBoot, volumes, clientApp)
            : InspectStockCard(volumes, clientApp);
    }

    static BootLogReport InspectGizletCard(BootLogVolume bootVolume, IReadOnlyList<BootLogVolume> allVolumes, string clientApp)
    {
        var files = new List<BootLogFile>();
        var claimedRoot = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dtbs = new List<FdtSummary>();
        UBootLogData? uboot = null;
        string? gizletLogText = null;
        string? gizletLateText = null;
        string? gizletShutdownText = null;

        BootLogFile? AddCore(string name, BootLogFileKind kind)
        {
            if (TryFindFile(bootVolume, name, kind, openable: true, needsRedaction: true) is not { } file) return null;
            claimedRoot.Add(file.Name);
            files.Add(file);
            return file;
        }

        // P0: Core boot logs and eMMC boot config (all redacted on export/mirror).
        if (AddCore("uboot.log", BootLogFileKind.UBootLog) is { } ubootFile)
        {
            if (TryReadTextSafe(bootVolume.RootPath, ubootFile.FullPath, MaxBundleFileBytes) is { } text)
            {
                uboot = ParseUBootLog(text);
            }
        }

        if (AddCore("gizlet.log", BootLogFileKind.LinuxLog) is { } linuxFile)
        {
            gizletLogText = TryReadTextSafe(bootVolume.RootPath, linuxFile.FullPath, MaxLogReadBytes);
        }

        var hasLate = false;
        if (AddCore("gizlet-late.log", BootLogFileKind.LinuxLateLog) is { } lateFile)
        {
            hasLate = true;
            gizletLateText = TryReadTextSafe(bootVolume.RootPath, lateFile.FullPath, MaxLogReadBytes);
        }

        if (AddCore("gizlet-shutdown.log", BootLogFileKind.LinuxShutdownLog) is { } shutdownFile)
        {
            gizletShutdownText = TryReadTextSafe(bootVolume.RootPath, shutdownFile.FullPath, MaxLogReadBytes);
        }

        _ = AddCore("emmc-boot.txt", BootLogFileKind.EmmcBootConfig);

        // Enumerate remaining root regular files once.
        var rootCandidates = EnumerateSafeFiles(bootVolume, subDir: "");

        // P1: emmc-*.dtb (case-insensitive, sorted by name).
        foreach (var candidate in rootCandidates
            .Where(c => !claimedRoot.Contains(c.BaseName) && IsEmmcDtbFileName(c.BaseName))
            .OrderBy(c => c.BaseName, StringComparer.OrdinalIgnoreCase))
        {
            claimedRoot.Add(candidate.BaseName);
            var dtbFile = new BootLogFile(
                Name: candidate.RelativeName,
                FullPath: candidate.FullPath,
                VolumeRoot: bootVolume.RootPath,
                VolumeMountPoint: bootVolume.MountPoint,
                Size: candidate.Size,
                Kind: BootLogFileKind.EmmcDtb,
                Openable: false,
                NeedsRedaction: false);
            files.Add(dtbFile);
            if (FdtInspector.InspectFile(dtbFile.FullPath, dtbFile.Name) is { } dtbSummary)
            {
                dtbs.Add(dtbSummary);
            }
        }

        // P2: Additional root *.log / *.txt files (newest first, explicit exclusions applied).
        foreach (var candidate in rootCandidates
            .Where(c => !claimedRoot.Contains(c.BaseName) && IsAllowedRootExtraLogName(c.BaseName))
            .OrderByDescending(c => c.LastWriteUtc)
            .ThenBy(c => c.RelativeName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxRootExtraLogs))
        {
            files.Add(new BootLogFile(
                Name: candidate.RelativeName,
                FullPath: candidate.FullPath,
                VolumeRoot: bootVolume.RootPath,
                VolumeMountPoint: bootVolume.MountPoint,
                Size: candidate.Size,
                Kind: BootLogFileKind.OtherLog,
                Openable: true,
                NeedsRedaction: true));
        }

        // P3: diagnostics/ depth-1 text snapshots (newest first, max 32 files, no recursion, no reparse points).
        foreach (var candidate in EnumerateSafeFiles(bootVolume, subDir: DiagnosticsDirName)
            .Where(c => IsAllowedDiagnosticSnapshotName(c.BaseName))
            .OrderByDescending(c => c.LastWriteUtc)
            .ThenBy(c => c.RelativeName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxDiagnosticsFiles))
        {
            files.Add(new BootLogFile(
                Name: candidate.RelativeName,
                FullPath: candidate.FullPath,
                VolumeRoot: bootVolume.RootPath,
                VolumeMountPoint: bootVolume.MountPoint,
                Size: candidate.Size,
                Kind: BootLogFileKind.DiagnosticSnapshot,
                Openable: true,
                NeedsRedaction: true));
        }

        var linux = (gizletLogText is not null || gizletLateText is not null || gizletShutdownText is not null)
            ? ParseLinuxLog(gizletLogText ?? "", gizletLateText, gizletShutdownText)
            : null;
        var hasUBoot = files.Any(f => f.Kind == BootLogFileKind.UBootLog);
        var hasLinux = files.Any(f => f.Kind == BootLogFileKind.LinuxLog);
        var stage = ClassifyStage(isGizletCard: true, hasUBoot, uboot, hasLinux);
        var overrides = ReadOverrides(bootVolume);

        var summary = FormatSummary(
            clientApp: clientApp,
            isGizletCard: true,
            stage: stage,
            overrides: overrides,
            uboot: uboot,
            linux: linux,
            hasLateLog: hasLate,
            dtbs: dtbs,
            stockBootConfigSummary: null,
            files: files);

        return new BootLogReport
        {
            IsGizletCard = true,
            Stage = stage,
            BootVolume = bootVolume,
            Volumes = allVolumes,
            Files = files,
            UBoot = uboot,
            Linux = linux,
            HasLateLog = hasLate,
            Dtbs = dtbs,
            Overrides = overrides,
            Summary = summary,
        };
    }

    sealed record DiscoveredFile(string BaseName, string RelativeName, string FullPath, long Size, DateTime LastWriteUtc);

    static List<DiscoveredFile> EnumerateSafeFiles(BootLogVolume volume, string subDir)
    {
        var results = new List<DiscoveredFile>();
        if (string.IsNullOrWhiteSpace(volume.RootPath) || !Directory.Exists(volume.RootPath)) return results;

        string searchDir;
        string actualPrefix;
        if (subDir.Length == 0)
        {
            searchDir = volume.RootPath;
            actualPrefix = "";
        }
        else
        {
            if (!TryFindSubdirectorySafe(volume.RootPath, subDir, out searchDir, out actualPrefix))
            {
                return results;
            }
        }

        try
        {
            foreach (var fullPath in Directory.EnumerateFiles(searchDir, "*", SafeTopLevelOptions))
            {
                var baseName = Path.GetFileName(fullPath);
                if (string.IsNullOrEmpty(baseName) || baseName.StartsWith('.')) continue;
                var relName = actualPrefix.Length == 0 ? baseName : $"{actualPrefix}/{baseName}";
                if (!TryResolveSafeFile(volume.RootPath, relName, out var safeFull)) continue;
                var info = new FileInfo(safeFull);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) continue;
                results.Add(new DiscoveredFile(baseName, relName, safeFull, info.Length, info.LastWriteTimeUtc));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
        return results;
    }

    static BootLogReport InspectStockCard(IReadOnlyList<BootLogVolume> volumes, string clientApp)
    {
        var ordered = volumes
            .OrderByDescending(v => StockVolumePriority(v.Label))
            .Take(4)
            .ToList();

        var configFiles = new List<BootLogFile>();
        var dtbFiles = new List<BootLogFile>();
        var seenDtbPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var configuredDtbRefs = new List<(BootLogVolume Volume, string Reference)>();
        string? bootCfgSummary = null;
        string? primaryDtbName = null;
        BootLogVolume? primaryVolume = ordered.Count > 0 ? ordered[0] : null;

        // 1. Read boot configuration files first so the explicitly selected DTB is always included
        // even on cards with more than MaxStockDtbsPerDir DTB files.
        foreach (var volume in ordered)
        {
            if (string.IsNullOrWhiteSpace(volume.RootPath) || !Directory.Exists(volume.RootPath)) continue;

            foreach (var cfgRel in StockBootConfigPaths)
            {
                if (TryFindFile(volume, cfgRel, BootLogFileKind.StockBootConfig, openable: true, needsRedaction: true) is { } cfgFile)
                {
                    configFiles.Add(cfgFile);
                    if (TryReadTextSafe(volume.RootPath, cfgFile.FullPath, 256 * 1024) is { } cfgText)
                    {
                        var dtbRef = ExtractStockDtbReference(cfgText);
                        if (dtbRef is not null)
                        {
                            configuredDtbRefs.Add((volume, dtbRef));
                            primaryDtbName ??= Path.GetFileName(dtbRef);
                            bootCfgSummary ??= $"{cfgFile.Name} -> dtb={dtbRef}";
                        }
                        else
                        {
                            bootCfgSummary ??= cfgFile.Name;
                        }
                    }
                    if (primaryVolume is null || !configFiles.Any(f => f.VolumeRoot == primaryVolume.RootPath))
                    {
                        primaryVolume = volume;
                    }
                }
            }
        }

        // 2. Explicitly resolve and include DTBs referenced by boot configs before applying discovery caps.
        foreach (var (cfgVol, dtbRef) in configuredDtbRefs)
        {
            ResolveConfiguredStockDtb(cfgVol, dtbRef, dtbFiles, seenDtbPaths);
            foreach (var otherVol in ordered)
            {
                if (otherVol == cfgVol) continue;
                ResolveConfiguredStockDtb(otherVol, dtbRef, dtbFiles, seenDtbPaths);
            }
        }

        // 3. Discover additional candidate DTBs up to MaxStockDtbsPerDir per directory.
        foreach (var volume in ordered)
        {
            if (string.IsNullOrWhiteSpace(volume.RootPath) || !Directory.Exists(volume.RootPath)) continue;

            DiscoverStockDtbs(volume, "", dtbFiles, seenDtbPaths);
            foreach (var sub in StockDtbSubdirs)
            {
                DiscoverStockDtbs(volume, sub, dtbFiles, seenDtbPaths);
            }
        }

        // Prioritize the DTB named in boot.ini / extlinux.conf first.
        if (primaryDtbName is not null)
        {
            dtbFiles.Sort((a, b) =>
            {
                var aMatch = string.Equals(Path.GetFileName(a.Name), primaryDtbName, StringComparison.OrdinalIgnoreCase);
                var bMatch = string.Equals(Path.GetFileName(b.Name), primaryDtbName, StringComparison.OrdinalIgnoreCase);
                if (aMatch != bMatch) return aMatch ? -1 : 1;
                return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });
        }

        // Put DTB files before boot config files in the list.
        var allFiles = new List<BootLogFile>(dtbFiles.Count + configFiles.Count);
        allFiles.AddRange(dtbFiles);
        allFiles.AddRange(configFiles);

        if (allFiles.Count > 0)
        {
            var firstVolRoot = allFiles[0].VolumeRoot;
            primaryVolume = ordered.FirstOrDefault(v => string.Equals(v.RootPath, firstVolRoot, StringComparison.OrdinalIgnoreCase)) ?? primaryVolume;
        }

        var dtbs = new List<FdtSummary>();
        foreach (var dtbFile in dtbFiles)
        {
            if (dtbs.Count >= MaxStockDtbsInspected) break;
            if (FdtInspector.InspectFile(dtbFile.FullPath, dtbFile.Name) is { } summary)
            {
                dtbs.Add(summary);
            }
        }

        var summaryText = FormatSummary(
            clientApp: clientApp,
            isGizletCard: false,
            stage: BootLogStage.StockCard,
            overrides: BootLogOverrides.Empty,
            uboot: null,
            linux: null,
            hasLateLog: false,
            dtbs: dtbs,
            stockBootConfigSummary: bootCfgSummary,
            files: allFiles);

        return new BootLogReport
        {
            IsGizletCard = false,
            Stage = BootLogStage.StockCard,
            BootVolume = primaryVolume,
            Volumes = ordered,
            Files = allFiles,
            Dtbs = dtbs,
            StockBootConfigSummary = bootCfgSummary,
            Overrides = BootLogOverrides.Empty,
            Summary = summaryText,
        };
    }

    static int StockVolumePriority(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return 0;
        if (label.Equals("BOOT", StringComparison.OrdinalIgnoreCase)) return 3;
        if (label.Contains("BOOT", StringComparison.OrdinalIgnoreCase)) return 2;
        if (label.Equals("EASYROMS", StringComparison.OrdinalIgnoreCase) || label.Equals("ROMS", StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }

    static void ResolveConfiguredStockDtb(BootLogVolume volume, string dtbRef, List<BootLogFile> target, HashSet<string> seenPaths)
    {
        if (string.IsNullOrWhiteSpace(volume.RootPath) || !Directory.Exists(volume.RootPath)) return;
        var trimmed = dtbRef.Replace('\\', '/').TrimStart('/');
        if (trimmed.Length == 0) return;

        var candidates = new List<string> { trimmed };
        var fileName = Path.GetFileName(trimmed);
        if (!string.IsNullOrEmpty(fileName) && !string.Equals(fileName, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(fileName);
        }
        if (!string.IsNullOrEmpty(fileName))
        {
            foreach (var sub in StockDtbSubdirs)
            {
                candidates.Add($"{sub}/{fileName}");
            }
        }

        foreach (var candidate in candidates)
        {
            if (TryFindFile(volume, candidate, BootLogFileKind.StockDtb, openable: false, needsRedaction: false) is { } file
                && seenPaths.Add(file.FullPath))
            {
                target.Add(file);
                return;
            }
        }
    }

    static void DiscoverStockDtbs(BootLogVolume volume, string subDir, List<BootLogFile> target, HashSet<string> seenPaths)
    {
        string searchDir;
        if (subDir.Length == 0)
        {
            searchDir = volume.RootPath;
        }
        else if (!TryResolveSafePath(volume.RootPath, subDir, out searchDir) || !Directory.Exists(searchDir))
        {
            return;
        }

        try
        {
            var added = 0;
            foreach (var fullPath in Directory.EnumerateFiles(searchDir, "*.dtb", SafeTopLevelOptions)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (added >= MaxStockDtbsPerDir) break;
                var fileName = Path.GetFileName(fullPath);
                if (fileName.StartsWith("._", StringComparison.Ordinal)) continue;
                var relName = subDir.Length == 0 ? fileName : $"{subDir}/{fileName}";
                if (TryFindFile(volume, relName, BootLogFileKind.StockDtb, openable: false, needsRedaction: false) is { } file)
                {
                    if (seenPaths.Add(file.FullPath))
                    {
                        target.Add(file);
                        added++;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
    }

    static string? ExtractStockDtbReference(string configText)
    {
        foreach (var rawLine in configText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var match = DtbReferenceRegex().Match(line);
            if (match.Success) return match.Groups[1].Value;
        }
        return null;
    }

    /// <summary>Classifies the boot stage from card type and available U-Boot/Linux logs.</summary>
    public static BootLogStage ClassifyStage(bool isGizletCard, bool hasUBootLog, UBootLogData? uboot, bool hasLinuxLog)
    {
        if (!isGizletCard) return BootLogStage.StockCard;
        if (!hasUBootLog && !hasLinuxLog) return BootLogStage.NoBootLog;
        if (hasLinuxLog) return BootLogStage.LinuxBooted;
        var stage = uboot?.Stage;
        if (!string.IsNullOrWhiteSpace(stage) && HaltStages.Any(h => string.Equals(h, stage, StringComparison.OrdinalIgnoreCase)))
        {
            return BootLogStage.UBootHalt;
        }
        return BootLogStage.UBootOnly;
    }

    /// <summary>Parses both <c>uboot.log v1</c> (<c>env export</c>) and <c>uboot.log v2</c> (<c>[soc]</c>, <c>[pmic]</c>, ...).</summary>
    public static UBootLogData ParseUBootLog(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var topFields = new Dictionary<string, string>(StringComparer.Ordinal);
        var sections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var sectionFields = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var version = 1;
        string? currentSection = null;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('#'))
            {
                if (line.Contains("UBOOT LOG v2", StringComparison.OrdinalIgnoreCase)) version = 2;
                continue;
            }
            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
            {
                currentSection = line[1..^1].Trim();
                version = 2;
                sections.TryAdd(currentSection, []);
                sectionFields.TryAdd(currentSection, new Dictionary<string, string>(StringComparer.Ordinal));
                continue;
            }

            if (currentSection is null)
            {
                var eq = line.IndexOf('=');
                if (eq > 0)
                {
                    var key = line[..eq].Trim();
                    var val = line[(eq + 1)..].Trim();
                    if (key.Length > 0) topFields[key] = val;
                }
            }
            else
            {
                sections[currentSection].Add(line);
                ParseSectionLineFields(line, sectionFields[currentSection]);
            }
        }

        var readOnlySections = sections.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<string>)kvp.Value,
            StringComparer.OrdinalIgnoreCase);
        var readOnlySectionFields = sectionFields.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyDictionary<string, string>)kvp.Value,
            StringComparer.OrdinalIgnoreCase);

        return new UBootLogData(version, topFields, readOnlySections, readOnlySectionFields);
    }

    static void ParseSectionLineFields(string line, Dictionary<string, string> target)
    {
        foreach (var singleKey in SingleValueKeys)
        {
            if (line.StartsWith(singleKey, StringComparison.Ordinal))
            {
                var key = singleKey[..^1];
                target[key] = line[singleKey.Length..].Trim();
                return;
            }
        }
        foreach (var token in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = token.IndexOf('=');
            if (eq > 0)
            {
                var key = token[..eq];
                var val = token[(eq + 1)..];
                target[key] = val;
            }
        }
    }

    /// <summary>Parses <c>gizlet.log</c> and optional <c>gizlet-late.log</c> / <c>gizlet-shutdown.log</c> into a concise, redacted summary.</summary>
    public static LinuxLogData ParseLinuxLog(string gizletLogText, string? lateLogText = null, string? shutdownLogText = null)
    {
        ArgumentNullException.ThrowIfNull(gizletLogText);
        string? osVersion = null;
        string? machineModel = BootInfo.ModelFrom(gizletLogText);
        string? uname = null;
        string? memTotal = null;
        string? dsiProbe = null;
        string? drmStatus = null;
        string? drmEnabled = null;
        string? backlight = null;
        string? audio = null;
        string? usb = null;
        string? failedUnits = null;
        string? dataReady = null;
        var diagSummaryLines = new List<string>();
        var bootDmesgLines = new List<string>();
        var lateDmesgLines = new List<string>();
        var shutdownDmesgLines = new List<string>();
        var wifiPower = new List<string>();
        var iwdErrors = new List<string>();
        var failedList = new List<string>();

        var section = "";
        foreach (var rawLine in gizletLogText.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            if (trimmed.StartsWith("== ", StringComparison.Ordinal))
            {
                section = trimmed[3..].Trim();
                continue;
            }

            if (section.Equals("Gizlet OS diag summary", StringComparison.OrdinalIgnoreCase))
            {
                var redactedLine = Redact(trimmed);
                if (diagSummaryLines.Count < MaxDiagSummaryLines) diagSummaryLines.Add(redactedLine);
                var eq = redactedLine.IndexOf('=');
                if (eq > 0)
                {
                    var key = redactedLine[..eq].Trim();
                    var val = redactedLine[(eq + 1)..].Trim();
                    switch (key)
                    {
                        case "os_version": osVersion = val; break;
                        case "machine_model" or "model": machineModel ??= val; break;
                        case "mem_total": memTotal = val; break;
                        case "dsi_probe": dsiProbe = val; break;
                        case "drm": drmStatus = val; break;
                        case "backlight": backlight = val; break;
                        case "audio": audio = val; break;
                        case "usb": usb = val; break;
                        case "failed_units": failedUnits = val; break;
                    }
                }
            }
            else if (section.Equals("Gizlet OS boot log", StringComparison.OrdinalIgnoreCase))
            {
                if (uname is null && trimmed.StartsWith("Linux ", StringComparison.Ordinal))
                {
                    uname = Redact(trimmed);
                }
            }
            else if (section.Equals("Gizlet OS services", StringComparison.OrdinalIgnoreCase))
            {
                if (trimmed.Equals("data mounts ready", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Equals("data mounts unavailable", StringComparison.OrdinalIgnoreCase))
                {
                    dataReady = trimmed;
                }
                else if (trimmed.Contains(" loaded failed ", StringComparison.OrdinalIgnoreCase))
                {
                    var unit = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                    if (unit.Length > 0 && !failedList.Contains(unit)) failedList.Add(unit);
                }
            }
            else if (section.Equals("display and input", StringComparison.OrdinalIgnoreCase))
            {
                if (trimmed.Contains("/drm/", StringComparison.Ordinal) && trimmed.Contains("/status:", StringComparison.Ordinal))
                {
                    var idx = trimmed.IndexOf("/status:", StringComparison.Ordinal);
                    var conn = ExtractConnectorName(trimmed[..idx]);
                    var val = trimmed[(idx + "/status:".Length)..].Trim();
                    drmStatus = conn is not null ? $"{conn}:{val}" : val;
                }
                else if (trimmed.Contains("/drm/", StringComparison.Ordinal) && trimmed.Contains("/enabled:", StringComparison.Ordinal))
                {
                    var idx = trimmed.IndexOf("/enabled:", StringComparison.Ordinal);
                    drmEnabled = trimmed[(idx + "/enabled:".Length)..].Trim();
                }
                else if (trimmed.Contains("/backlight/", StringComparison.Ordinal) && trimmed.Contains("/brightness:", StringComparison.Ordinal))
                {
                    var idx = trimmed.IndexOf("/brightness:", StringComparison.Ordinal);
                    backlight = trimmed[(idx + "/brightness:".Length)..].Trim();
                }
            }
            else if (section.Equals("dmesg", StringComparison.OrdinalIgnoreCase))
            {
                bootDmesgLines.Add(trimmed);
            }
        }

        if (drmStatus is not null && drmEnabled is not null && !drmStatus.Contains('('))
        {
            drmStatus = $"{drmStatus}({drmEnabled})";
        }

        // Supplement audio / USB / regulators / unit logs / failed units / late dmesg from gizlet-late.log.
        if (!string.IsNullOrWhiteSpace(lateLogText))
        {
            ParseLateLogSupplements(lateLogText, ref audio, ref usb, failedList, wifiPower, iwdErrors, lateDmesgLines);
        }

        if (!string.IsNullOrWhiteSpace(shutdownLogText))
        {
            ParseShutdownLogSupplements(shutdownLogText, failedList, iwdErrors, shutdownDmesgLines);
        }

        // Prefer gizlet-late.log dmesg (captures post-boot USB / Wi-Fi / firmware events), falling back to gizlet.log or gizlet-shutdown.log.
        var primaryDmesg = lateDmesgLines.Count > 0
            ? lateDmesgLines
            : (bootDmesgLines.Count > 0 ? bootDmesgLines : shutdownDmesgLines);
        foreach (var source in new[] { primaryDmesg, bootDmesgLines })
        {
            foreach (var trimmed in source)
            {
                if (machineModel is null && trimmed.Contains("] Machine model: ", StringComparison.Ordinal))
                {
                    var idx = trimmed.IndexOf("] Machine model: ", StringComparison.Ordinal);
                    var parsedModel = trimmed[(idx + "] Machine model: ".Length)..].Trim();
                    if (parsedModel.Length > 0) machineModel = parsedModel;
                }
                if (dsiProbe is null && (trimmed.Contains("display ID", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("panel-generic-dsi", StringComparison.OrdinalIgnoreCase)))
                {
                    var colon = trimmed.IndexOf("panel-generic-dsi", StringComparison.OrdinalIgnoreCase);
                    dsiProbe = Redact(colon >= 0 ? trimmed[colon..] : trimmed);
                }
            }
            if (machineModel is not null && dsiProbe is not null) break;
        }

        var dmesgKey = new List<string>();
        var dmesgSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trimmed in primaryDmesg)
        {
            if (dmesgKey.Count >= MaxDmesgKeyLines) break;
            if (!IsKeyDmesgLine(trimmed)) continue;
            var redacted = Redact(trimmed);
            if (redacted.Length > 180) redacted = string.Concat(redacted.AsSpan(0, 177), "...");
            if (dmesgSeen.Add(redacted)) dmesgKey.Add(redacted);
        }

        if (failedList.Count > 0)
        {
            var mergedFailed = new List<string>();
            if (!string.IsNullOrWhiteSpace(failedUnits) && !failedUnits.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var item in failedUnits.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!mergedFailed.Contains(item, StringComparer.Ordinal)) mergedFailed.Add(item);
                }
            }
            foreach (var unit in failedList)
            {
                if (!mergedFailed.Contains(unit, StringComparer.Ordinal)) mergedFailed.Add(unit);
            }
            if (mergedFailed.Count > 0) failedUnits = string.Join(',', mergedFailed);
        }

        // Keep diagSummaryLines consistent when gizlet-late.log supersedes early values.
        for (var i = 0; i < diagSummaryLines.Count; i++)
        {
            var eq = diagSummaryLines[i].IndexOf('=');
            if (eq <= 0) continue;
            var key = diagSummaryLines[i][..eq].Trim();
            var val = diagSummaryLines[i][(eq + 1)..].Trim();
            if (key == "usb" && !string.IsNullOrWhiteSpace(usb) && !usb.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                diagSummaryLines[i] = $"usb={usb}";
            }
            else if (key == "audio" && val.Equals("none", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(audio))
            {
                diagSummaryLines[i] = $"audio={audio}";
            }
            else if (key == "failed_units" && !string.IsNullOrWhiteSpace(failedUnits) && !failedUnits.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                diagSummaryLines[i] = $"failed_units={failedUnits}";
            }
        }

        return new LinuxLogData
        {
            OsVersion = osVersion,
            MachineModel = machineModel is not null ? Redact(machineModel) : null,
            DisplayModel = BootInfo.Display(machineModel),
            Uname = uname,
            MemTotal = memTotal,
            DsiProbe = dsiProbe,
            DrmStatus = drmStatus,
            Backlight = backlight,
            Audio = audio,
            Usb = usb,
            WifiPower = wifiPower,
            IwdErrors = iwdErrors,
            FailedUnits = failedUnits,
            DataReady = dataReady,
            DiagSummaryLines = diagSummaryLines,
            KeyDmesgLines = dmesgKey,
        };
    }

    static string? ExtractConnectorName(string path)
    {
        var slash = path.LastIndexOf('/');
        if (slash < 0 || slash + 1 >= path.Length) return null;
        var name = path[(slash + 1)..];
        // Strip card0- prefix (e.g. card0-DSI-1 -> DSI-1).
        var dash = name.IndexOf('-');
        return dash > 0 && name.StartsWith("card", StringComparison.OrdinalIgnoreCase) ? name[(dash + 1)..] : name;
    }

    static bool IsKeyDmesgLine(string line)
    {
        foreach (var pattern in DmesgKeyPatterns)
        {
            if (line.Contains(pattern, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static void ParseLateLogSupplements(
        string lateLogText,
        ref string? audio,
        ref string? usb,
        List<string> failedList,
        List<string> wifiPower,
        List<string> iwdErrors,
        List<string> lateDmesgLines)
    {
        var section = "";
        var usbDevices = new List<string>();
        var soundCards = new List<string>();

        foreach (var rawLine in lateLogText.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.StartsWith("== ", StringComparison.Ordinal))
            {
                section = trimmed[3..].Trim();
                continue;
            }
            if (section.Equals("sound cards", StringComparison.OrdinalIgnoreCase))
            {
                // Format: " 0 [G80C           ]: simple-card - G80C"
                if (trimmed.Length > 0 && char.IsAsciiDigit(trimmed[0]) && trimmed.Contains('['))
                {
                    var open = trimmed.IndexOf('[');
                    var close = trimmed.IndexOf(']', open + 1);
                    if (open > 0 && close > open)
                    {
                        var idx = trimmed[..open].Trim();
                        var cardName = trimmed[(open + 1)..close].Trim();
                        soundCards.Add($"card{idx}:{cardName}");
                    }
                }
            }
            else if (section.Equals("usb devices", StringComparison.OrdinalIgnoreCase))
            {
                // Format: "1-1: 0bda:8179 speed=480 Realtek 802.11n NIC"
                if (trimmed.Contains("1d6b:000", StringComparison.OrdinalIgnoreCase)) continue;
                var colon = trimmed.IndexOf(':');
                if (colon > 0 && colon + 1 < trimmed.Length)
                {
                    var rest = trimmed[(colon + 1)..].Trim();
                    var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0 && parts[0].Length == 9 && parts[0][4] == ':')
                    {
                        var tail = string.Join(' ', parts.Skip(1).Where(t => !t.StartsWith("speed=", StringComparison.OrdinalIgnoreCase)).Take(3));
                        var summary = tail.Length == 0 ? parts[0] : $"{parts[0]}({tail})";
                        usbDevices.Add(Redact(summary));
                    }
                }
            }
            else if (section.Equals("regulators", StringComparison.OrdinalIgnoreCase))
            {
                ParseWifiPowerRegulatorLine(trimmed, wifiPower);
            }
            else if (section.Equals("unit logs", StringComparison.OrdinalIgnoreCase))
            {
                ParseIwdUnitErrorLine(trimmed, iwdErrors);
            }
            else if (section.Equals("failed units", StringComparison.OrdinalIgnoreCase))
            {
                if (trimmed.Contains(" loaded failed ", StringComparison.OrdinalIgnoreCase))
                {
                    var unit = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                    if (unit.Length > 0 && !failedList.Contains(unit)) failedList.Add(unit);
                }
            }
            else if (section.Equals("dmesg", StringComparison.OrdinalIgnoreCase))
            {
                lateDmesgLines.Add(trimmed);
            }
        }

        if ((audio is null || audio.Equals("none", StringComparison.OrdinalIgnoreCase)) && soundCards.Count > 0)
        {
            audio = string.Join(',', soundCards.Distinct(StringComparer.OrdinalIgnoreCase));
        }
        if (usbDevices.Count > 0)
        {
            usb = string.Join(',', usbDevices.Distinct(StringComparer.OrdinalIgnoreCase));
        }
        else if (usb is null)
        {
            usb = "none";
        }
    }

    static void ParseShutdownLogSupplements(
        string shutdownLogText,
        List<string> failedList,
        List<string> iwdErrors,
        List<string> shutdownDmesgLines)
    {
        var section = "";
        foreach (var rawLine in shutdownLogText.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.StartsWith("== ", StringComparison.Ordinal))
            {
                section = trimmed[3..].Trim();
                continue;
            }
            if (section.Equals("unit logs", StringComparison.OrdinalIgnoreCase))
            {
                ParseIwdUnitErrorLine(trimmed, iwdErrors);
            }
            else if (section.Equals("failed units", StringComparison.OrdinalIgnoreCase))
            {
                if (trimmed.Contains(" loaded failed ", StringComparison.OrdinalIgnoreCase))
                {
                    var unit = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                    if (unit.Length > 0 && !failedList.Contains(unit)) failedList.Add(unit);
                }
            }
            else if (section.Equals("dmesg", StringComparison.OrdinalIgnoreCase))
            {
                shutdownDmesgLines.Add(trimmed);
            }
        }
    }

    static void ParseWifiPowerRegulatorLine(string line, List<string> target)
    {
        // Format: "vcc_wifi: state=enabled uV=3300000 users=1"
        var colon = line.IndexOf(':');
        if (colon <= 0) return;
        var name = line[..colon].Trim();
        if (name.Length == 0) return;
        var relevant = name.Equals("vcc_wifi", StringComparison.OrdinalIgnoreCase)
            || name.Equals("otg_switch", StringComparison.OrdinalIgnoreCase)
            || name.Equals("vcc_host", StringComparison.OrdinalIgnoreCase)
            || name.Contains("wifi", StringComparison.OrdinalIgnoreCase)
            || name.Contains("vbus", StringComparison.OrdinalIgnoreCase)
            || name.Contains("otg_switch", StringComparison.OrdinalIgnoreCase);
        if (!relevant) return;

        string? state = null;
        int? microvolts = null;
        foreach (var token in line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith("state=", StringComparison.Ordinal))
            {
                var val = token["state=".Length..];
                if (val.Length > 0) state = val;
            }
            else if (token.StartsWith("uV=", StringComparison.Ordinal)
                && int.TryParse(token.AsSpan("uV=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var uv)
                && uv > 0)
            {
                microvolts = uv;
            }
        }
        var st = state ?? "unknown";
        var formatted = microvolts is { } mv
            ? string.Create(CultureInfo.InvariantCulture, $"{name}:{st}({mv / 1000}mV)")
            : $"{name}:{st}";
        if (!target.Contains(formatted, StringComparer.Ordinal))
        {
            target.Add(formatted);
        }
    }

    static readonly string[] IwdErrorSignals =
    [
        "fail", "error", "unable", "could not", "cannot", "denied",
        "timeout", "no wireless", "exited", "rfkill", "crash",
        "segfault", "not found", "unsupported", "refused", "abort",
    ];

    static void ParseIwdUnitErrorLine(string line, List<string> target)
    {
        if (target.Count >= 3) return;
        var mentionsIwd = line.Contains("iwd[", StringComparison.OrdinalIgnoreCase)
            || line.Contains("iwd.service", StringComparison.OrdinalIgnoreCase)
            || line.Contains("iwd:", StringComparison.OrdinalIgnoreCase);
        if (!mentionsIwd) return;
        var isError = false;
        foreach (var sig in IwdErrorSignals)
        {
            if (line.Contains(sig, StringComparison.OrdinalIgnoreCase))
            {
                isError = true;
                break;
            }
        }
        if (!isError) return;

        var concise = line;
        if (concise.StartsWith('['))
        {
            var close = concise.IndexOf(']');
            if (close > 0 && close + 1 < concise.Length)
            {
                concise = concise[(close + 1)..].Trim();
            }
        }
        concise = Redact(concise);
        if (concise.Length > 120) concise = concise[..120];
        if (concise.Length > 0 && !target.Contains(concise, StringComparer.Ordinal))
        {
            target.Add(concise);
        }
    }

    /// <summary>
    /// Redacts public IPv4 (preserving private/local IPv4 ranges for LAN debugging), IPv6, MAC addresses,
    /// credentials (<c>--passphrase</c>, <c>ssh-password</c>, <c>psk=</c>, passwords/tokens), Wi-Fi SSIDs,
    /// and Windows/macOS user profile paths (<c>C:\Users\&lt;name&gt;</c>, <c>/Users/&lt;name&gt;</c>).
    /// </summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var result = PassphraseRegex().Replace(text, "$1[REDACTED]");
        result = SshPasswordRegex().Replace(result, "$1[REDACTED]");
        result = JsonSecretKeyValueRegex().Replace(result, "$1[REDACTED]\"");
        result = JsonSsidKeyValueRegex().Replace(result, "$1[REDACTED]\"");
        result = SecretKeyValueRegex().Replace(result, "$1[REDACTED]");
        result = SsidKeyValueRegex().Replace(result, "$1[REDACTED]");
        result = IwctlConnectRegex().Replace(result, "$1[REDACTED]");
        result = ConnectedNetworkRegex().Replace(result, "$1[REDACTED]");
        result = ConnectedNetworkValueRegex().Replace(result, "$1[REDACTED]");
        result = MacRegex().Replace(result, "[MAC]");
        result = Ipv6FullRegex().Replace(result, "[IPv6]");
        result = Ipv6CompressedRegex().Replace(result, "[IPv6]");
        result = Ipv4Regex().Replace(result, static match => IsPrivateOrLocalIpv4(match.ValueSpan) ? match.Value : "[IPv4]");
        result = WindowsUserPathRegex().Replace(result, "$1[USER]");
        result = UnixUserPathRegex().Replace(result, "$1[USER]");
        return result;
    }

    static bool IsPrivateOrLocalIpv4(ReadOnlySpan<char> token)
    {
        var slash = token.IndexOf('/');
        var addr = slash >= 0 ? token[..slash] : token;
        var dot1 = addr.IndexOf('.');
        if (dot1 <= 0) return false;
        var rest1 = addr[(dot1 + 1)..];
        var dot2 = rest1.IndexOf('.');
        if (dot2 <= 0) return false;
        var rest2 = rest1[(dot2 + 1)..];
        var dot3 = rest2.IndexOf('.');
        if (dot3 <= 0) return false;

        if (!byte.TryParse(addr[..dot1], NumberStyles.None, CultureInfo.InvariantCulture, out var a)
            || !byte.TryParse(rest1[..dot2], NumberStyles.None, CultureInfo.InvariantCulture, out var b)
            || !byte.TryParse(rest2[..dot3], NumberStyles.None, CultureInfo.InvariantCulture, out var c)
            || !byte.TryParse(rest2[(dot3 + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var d))
        {
            return false;
        }

        return (a == 0 && b == 0 && c == 0 && d == 0)
            || a == 10
            || (a == 100 && b is >= 64 and <= 127)
            || a == 127
            || (a == 169 && b == 254)
            || (a == 172 && b is >= 16 and <= 31)
            || (a == 192 && b == 168);
    }

    static string RedactFileText(string text, string fileName, string? csvHeaderOverride = null)
    {
        var redacted = fileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
            ? RedactCsvSensitiveColumns(text, csvHeaderOverride)
            : text;
        return Redact(redacted);
    }

    static readonly string[] SensitiveCsvHeaderKeywords =
    [
        "psk", "passphrase", "password", "passwd", "wifi_pass", "secret", "token", "ssid", "network_name",
    ];

    static string RedactCsvSensitiveColumns(string csv, string? headerOverride = null)
    {
        if (string.IsNullOrEmpty(csv)) return csv;
        var lines = csv.Split('\n');
        var dataStartIndex = 0;
        HashSet<int>? sensitiveCols = null;

        void CollectSensitiveColumns(string headerRow)
        {
            var headerCells = ParseCsvRow(headerRow);
            for (var col = 0; col < headerCells.Count; col++)
            {
                var name = headerCells[col].Trim().TrimStart('\uFEFF');
                foreach (var kw in SensitiveCsvHeaderKeywords)
                {
                    if (name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        sensitiveCols ??= [];
                        sensitiveCols.Add(col);
                        break;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(headerOverride))
        {
            CollectSensitiveColumns(headerOverride.TrimEnd('\r'));
            dataStartIndex = 0;
        }
        else
        {
            var headerIndex = -1;
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].TrimEnd('\r');
                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                headerIndex = i;
                CollectSensitiveColumns(trimmed);
                break;
            }
            if (headerIndex < 0) return csv;
            dataStartIndex = headerIndex + 1;
        }

        if (sensitiveCols is null) return csv;

        for (var i = dataStartIndex; i < lines.Length; i++)
        {
            var hasCr = lines[i].EndsWith('\r');
            var raw = hasCr ? lines[i][..^1] : lines[i];
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var cells = ParseCsvRow(raw);
            var changed = false;
            for (var col = 0; col < cells.Count; col++)
            {
                if (sensitiveCols.Contains(col) && !string.IsNullOrWhiteSpace(cells[col]))
                {
                    cells[col] = "[REDACTED]";
                    changed = true;
                }
            }
            if (changed)
            {
                lines[i] = string.Join(',', cells.Select(EscapeCsvCell)) + (hasCr ? "\r" : "");
            }
        }
        return string.Join('\n', lines);
    }

    static List<string> ParseCsvRow(string line)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == ',')
            {
                cells.Add(current.ToString());
                current.Clear();
            }
            else if (c == '"' && current.Length == 0)
            {
                inQuotes = true;
            }
            else
            {
                current.Append(c);
            }
        }
        cells.Add(current.ToString());
        return cells;
    }

    static string EscapeCsvCell(string value) =>
        value.IndexOfAny([',', '"', '\r', '\n']) >= 0
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;

    /// <summary>Formats a <c>--- GIZLET BOOT LOG v2 ---</c> summary strictly within 4,000 characters and fully redacted.</summary>
    public static string FormatSummary(
        string clientApp,
        bool isGizletCard,
        BootLogStage stage,
        BootLogOverrides overrides,
        UBootLogData? uboot,
        LinuxLogData? linux,
        bool hasLateLog,
        IReadOnlyList<FdtSummary> dtbs,
        string? stockBootConfigSummary,
        IReadOnlyList<BootLogFile>? files = null)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(dtbs);

        var headerLines = new List<string>
        {
            SummaryStart,
            "[client]",
            $"app={Redact(clientApp)}",
            "[card]",
            $"kind={(isGizletCard ? "gizlet-os" : "stock-card")}",
            $"stage={StageCode(stage)}",
            $"overrides={(overrides.AllFlags.Count > 0 ? string.Join(',', overrides.AllFlags) : "none")}",
        };
        if (!string.IsNullOrWhiteSpace(overrides.BoardSelection))
        {
            headerLines.Add($"board_selection={Redact(overrides.BoardSelection)}");
        }
        if (files is not null)
        {
            headerLines.Add($"files={FormatSummaryFilesList(files)}");
        }

        var ubootLines = new List<string>();
        var linuxLines = new List<string>();
        var dmesgLines = new List<string>();
        var stockLines = new List<string>();

        if (isGizletCard)
        {
            ubootLines.Add("[uboot]");
            if (uboot is null)
            {
                ubootLines.Add("uboot.log=MISSING");
            }
            else
            {
                BuildUBootSummaryLines(uboot, dtbs, ubootLines);
            }

            linuxLines.Add("[linux]");
            if (linux is null)
            {
                linuxLines.Add(stage switch
                {
                    BootLogStage.UBootHalt => $"gizlet.log=MISSING (halted in U-Boot: {uboot?.Stage ?? "unknown"})",
                    BootLogStage.UBootOnly => "gizlet.log=MISSING (kernel stalled before save-boot-log)",
                    _ => "gizlet.log=MISSING",
                });
            }
            else
            {
                BuildLinuxSummaryLines(linux, hasLateLog, linuxLines);
            }

            dmesgLines.Add("[dmesg_key]");
            if (linux is { KeyDmesgLines.Count: > 0 })
            {
                foreach (var line in linux.KeyDmesgLines.Take(MaxDmesgKeyLines))
                {
                    dmesgLines.Add(line);
                }
            }
            else
            {
                dmesgLines.Add(stage switch
                {
                    BootLogStage.NoBootLog => "(no logs written to GIZLETBOOT; fault occurred before U-Boot)",
                    BootLogStage.UBootHalt => "(halted in U-Boot before Linux; charge battery >= 3.6V or check boot files)",
                    BootLogStage.UBootOnly => "(open folder to share emmc-*.dtb, or restore default clocks if customized and boot once more)",
                    _ => "(none)",
                });
            }
        }
        else
        {
            stockLines.Add("[stock_dtb]");
            if (!string.IsNullOrWhiteSpace(stockBootConfigSummary))
            {
                stockLines.Add($"boot_cfg={Redact(stockBootConfigSummary)}");
            }
            if (dtbs.Count == 0)
            {
                stockLines.Add("dtbs=NONE (no readable FDT v17 .dtb files found)");
            }
            else
            {
                for (var i = 0; i < dtbs.Count; i++)
                {
                    stockLines.AddRange(dtbs[i].FormatStockLines(i));
                }
            }
        }

        // Assemble and enforce strict <= 4000 char budget, trimming lowest-priority lines first.
        var body = AssembleTrimmedBody(headerLines, ubootLines, linuxLines, dmesgLines, stockLines);
        return FinalizeSummary(body);
    }

    static string FormatSummaryFilesList(IReadOnlyList<BootLogFile> files)
    {
        if (files.Count == 0) return "none";
        var shown = new List<string>();
        var used = 0;
        for (var i = 0; i < files.Count; i++)
        {
            var name = files[i].Name;
            var added = shown.Count == 0 ? name.Length : 1 + name.Length;
            if (shown.Count > 0 && used + added > MaxSummaryFilesListLength)
            {
                var remaining = files.Count - i;
                return string.Create(CultureInfo.InvariantCulture, $"{string.Join(',', shown)},+{remaining} more");
            }
            if (shown.Count == 0 && name.Length > MaxSummaryFilesListLength)
            {
                var truncated = name[..MaxSummaryFilesListLength];
                var remaining = files.Count - 1;
                return remaining > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{truncated},+{remaining} more")
                    : truncated;
            }
            shown.Add(name);
            used += added;
        }
        return string.Join(',', shown);
    }

    static void BuildUBootSummaryLines(UBootLogData uboot, IReadOnlyList<FdtSummary> dtbs, List<string> target)
    {
        if (!string.IsNullOrEmpty(uboot.Stage)) target.Add($"gizlet_stage={uboot.Stage}");

        var hwLine = JoinPresent(
            ("hwrev", uboot.HwRev),
            ("gizlet_emmc", uboot.Emmc),
            ("gizlet_lcd_rst", uboot.LcdRst));
        if (hwLine.Length > 0) target.Add(hwLine);

        var selLine = JoinPresent(
            ("gizlet_select_mode", uboot.SelectMode),
            ("gizlet_select_file", uboot.SelectFile),
            ("gizlet_selection", uboot.Selection),
            ("gizlet_dtb", uboot.Dtb),
            ("dtb_name", string.IsNullOrEmpty(uboot.Dtb) ? uboot.DtbName : null));
        if (selLine.Length > 0) target.Add(selLine);

        if (uboot.FormatVersion < 2)
        {
            if (!string.IsNullOrEmpty(uboot.Diag)) target.Add($"gizlet_diag={uboot.Diag}");
            if (!string.IsNullOrEmpty(uboot.BootArgs)) target.Add($"bootargs={uboot.BootArgs}");
        }
        else
        {
            AppendJoinedSection(uboot, "soc", target);
            AppendJoinedSection(uboot, "pmic", target);
            AppendJoinedSection(uboot, "adc", target);
            if (uboot.Sections.TryGetValue("emmc", out var emmcLines) && emmcLines.Count > 0)
            {
                var joined = string.Join(' ', emmcLines);
                if (joined.StartsWith("present=", StringComparison.Ordinal))
                {
                    joined = string.Concat("emmc=", joined.AsSpan("present=".Length));
                }
                target.Add(joined);
            }

            if (uboot.Sections.TryGetValue("gpio", out var gpioLines))
            {
                foreach (var line in gpioLines)
                {
                    if (line.StartsWith("rst=", StringComparison.Ordinal)) target.Add($"gpio_key={line}");
                    else target.Add(line);
                }
            }

            if (uboot.Sections.TryGetValue("emmc_dtb", out var emmcDtbLines) && emmcDtbLines.Count > 0)
            {
                target.Add("emmc_dtb=" + string.Join(' ', emmcDtbLines));
            }
        }

        // Append parsed FdtInspector details for emmc-*.dtb files present on GIZLETBOOT.
        for (var i = 0; i < dtbs.Count; i++)
        {
            target.Add(string.Create(CultureInfo.InvariantCulture, $"emmc_dtb[{i}]={dtbs[i].FormatCompactLine()}"));
        }
    }

    static void AppendJoinedSection(UBootLogData uboot, string sectionName, List<string> target)
    {
        if (uboot.Sections.TryGetValue(sectionName, out var lines) && lines.Count > 0)
        {
            target.Add(string.Join(' ', lines));
        }
    }

    static string JoinPresent(params ReadOnlySpan<(string Key, string? Value)> pairs)
    {
        var parts = new List<string>(pairs.Length);
        foreach (var (key, value) in pairs)
        {
            if (!string.IsNullOrEmpty(value)) parts.Add($"{key}={value}");
        }
        return string.Join(' ', parts);
    }

    static void BuildLinuxSummaryLines(LinuxLogData linux, bool hasLateLog, List<string> target)
    {
        var emittedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in linux.DiagSummaryLines)
        {
            target.Add(line);
            var eq = line.IndexOf('=');
            if (eq > 0) emittedKeys.Add(line[..eq].Trim());
        }

        void AddIfMissing(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || !emittedKeys.Add(key)) return;
            target.Add($"{key}={value}");
        }

        AddIfMissing("os_version", linux.OsVersion);
        AddIfMissing("machine_model", linux.MachineModel);
        AddIfMissing("mem_total", linux.MemTotal);
        AddIfMissing("uname", linux.Uname);
        AddIfMissing("dsi_probe", linux.DsiProbe);

        if (!emittedKeys.Contains("drm") && (!string.IsNullOrWhiteSpace(linux.DrmStatus) || !string.IsNullOrWhiteSpace(linux.Backlight)))
        {
            var drmLine = JoinPresent(("drm", linux.DrmStatus), ("backlight", linux.Backlight));
            if (drmLine.Length > 0) target.Add(drmLine);
        }

        if (!emittedKeys.Contains("audio") && !emittedKeys.Contains("usb") && !emittedKeys.Contains("failed_units"))
        {
            var sysLine = JoinPresent(
                ("audio", linux.Audio),
                ("usb", linux.Usb),
                ("failed_units", linux.FailedUnits ?? (hasLateLog ? "none" : null)));
            if (sysLine.Length > 0) target.Add(sysLine);
        }
        else
        {
            AddIfMissing("audio", linux.Audio);
            AddIfMissing("usb", linux.Usb);
            AddIfMissing("failed_units", linux.FailedUnits);
        }

        if (!string.IsNullOrWhiteSpace(linux.DataReady)) target.Add($"data={linux.DataReady}");
        if (linux.WifiPower.Count > 0) target.Add($"wifi_power={string.Join(',', linux.WifiPower)}");
        if (linux.IwdErrors.Count > 0) target.Add($"iwd_err={string.Join("; ", linux.IwdErrors)}");
    }

    static string AssembleTrimmedBody(
        List<string> headerLines,
        List<string> ubootLines,
        List<string> linuxLines,
        List<string> dmesgLines,
        List<string> stockLines)
    {
        var maxBodyLength = MaxSummaryLength - SummaryEnd.Length - 1; // 1 for '\n' before SummaryEnd.

        static int RedactAndMeasure(List<string> lines)
        {
            var chars = 0;
            for (var i = 0; i < lines.Count; i++)
            {
                var redacted = Redact(lines[i]);
                lines[i] = redacted;
                chars += redacted.Length;
            }
            return chars;
        }

        var lineCount = headerLines.Count + ubootLines.Count + linuxLines.Count + dmesgLines.Count + stockLines.Count;
        var charCount = RedactAndMeasure(headerLines)
            + RedactAndMeasure(ubootLines)
            + RedactAndMeasure(linuxLines)
            + RedactAndMeasure(dmesgLines)
            + RedactAndMeasure(stockLines);

        int TotalLength() => lineCount == 0 ? 0 : charCount + lineCount - 1;

        void PopTail(List<string> group)
        {
            var removed = group[^1];
            group.RemoveAt(group.Count - 1);
            charCount -= removed.Length;
            lineCount--;
        }

        string JoinAll()
        {
            var sb = new StringBuilder(TotalLength());
            void AppendGroup(List<string> group)
            {
                foreach (var line in group)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(line);
                }
            }
            AppendGroup(headerLines);
            AppendGroup(ubootLines);
            AppendGroup(linuxLines);
            AppendGroup(dmesgLines);
            AppendGroup(stockLines);
            return sb.ToString();
        }

        if (TotalLength() <= maxBodyLength) return JoinAll();

        // 1. Trim [dmesg_key] from the bottom first.
        var trimmedDmesg = false;
        while (dmesgLines.Count > 2 && TotalLength() > maxBodyLength)
        {
            PopTail(dmesgLines);
            trimmedDmesg = true;
        }
        if (trimmedDmesg && dmesgLines.Count >= 2)
        {
            const string marker = "...(truncated)";
            if (TotalLength() + 1 + marker.Length <= maxBodyLength)
            {
                dmesgLines.Add(marker);
                charCount += marker.Length;
                lineCount++;
                return JoinAll();
            }
            if (TotalLength() <= maxBodyLength) return JoinAll();
        }

        // 2. Trim [stock_dtb] trailing lines if many DTBs were present.
        while (stockLines.Count > 4 && TotalLength() > maxBodyLength)
        {
            PopTail(stockLines);
        }

        // 3. Trim verbose [linux] / [uboot] tail lines if still over budget.
        while (linuxLines.Count > 3 && TotalLength() > maxBodyLength)
        {
            PopTail(linuxLines);
        }
        while (ubootLines.Count > 4 && TotalLength() > maxBodyLength)
        {
            PopTail(ubootLines);
        }

        return JoinAll();
    }

    static string FinalizeSummary(string body)
    {
        var maxBodyLength = MaxSummaryLength - SummaryEnd.Length - 1;
        if (body.Length > maxBodyLength)
        {
            var marker = "\n...(truncated)";
            var cut = Math.Max(0, maxBodyLength - marker.Length);
            var trimmed = body[..cut];
            var lastNl = trimmed.LastIndexOf('\n');
            if (lastNl > SummaryStart.Length) trimmed = trimmed[..lastNl];
            body = trimmed + marker;
            if (body.Length > maxBodyLength) body = body[..maxBodyLength];
        }
        return $"{body}\n{SummaryEnd}";
    }

    /// <summary>
    /// Exports a <c>.zip</c> diagnostic bundle containing <c>summary.txt</c> plus discovered log/DTB/snapshot
    /// files (max 2 MiB tail per text file, all text files redacted, total uncompressed payload capped at 10 MiB).
    /// </summary>
    public static void ExportZipBundle(BootLogReport report, string destinationPath)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("Destination path is empty.", nameof(destinationPath));

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var (summaryBytes, fileEntries) = CollectBudgetedPayloads(report);

        var tempPath = string.Create(CultureInfo.InvariantCulture, $"{destinationPath}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
            {
                WriteZipEntry(archive, "summary.txt", summaryBytes);
                foreach (var entry in fileEntries)
                {
                    WriteZipEntry(archive, entry.EntryName, entry.Data);
                }
            }
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    sealed record BudgetedPayload(string EntryName, string DisplayName, BootLogFile File, byte[] Data);

    static (byte[] SummaryBytes, List<BudgetedPayload> Entries) CollectBudgetedPayloads(BootLogReport report)
    {
        var initialSummaryBytes = Encoding.UTF8.GetByteCount(report.Summary);
        var entries = new List<BudgetedPayload>();
        var skippedNames = new List<string>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "summary.txt" };
        var usedFileBytes = 0;
        var budgetExhausted = false;

        foreach (var file in report.Files)
        {
            if (budgetExhausted)
            {
                skippedNames.Add(file.Name);
                continue;
            }

            var data = ReadExportPayload(report, file);
            if (data is null) continue;

            if (initialSummaryBytes + usedFileBytes + data.Length > MaxBundleTotalBytes)
            {
                budgetExhausted = true;
                skippedNames.Add(file.Name);
                continue;
            }

            var entryName = UniqueZipEntryName(NormalizeZipPath(file.Name), usedNames);
            entries.Add(new BudgetedPayload(entryName, file.Name, file, data));
            usedFileBytes += data.Length;
        }

        var summaryBytes = BuildBundleSummaryBytes(report.Summary, skippedNames);
        while (summaryBytes.Length + usedFileBytes > MaxBundleTotalBytes && entries.Count > 0)
        {
            var dropped = entries[^1];
            entries.RemoveAt(entries.Count - 1);
            usedFileBytes -= dropped.Data.Length;
            skippedNames.Insert(0, dropped.DisplayName);
            summaryBytes = BuildBundleSummaryBytes(report.Summary, skippedNames);
        }

        return (summaryBytes, entries);
    }

    static byte[] BuildBundleSummaryBytes(string baseSummary, List<string> skippedNames)
    {
        if (skippedNames.Count == 0) return Encoding.UTF8.GetBytes(baseSummary);
        var skippedLine = "bundle_skipped=" + Redact(string.Join(',', skippedNames));
        string text;
        if (baseSummary.EndsWith($"\n{SummaryEnd}", StringComparison.Ordinal))
        {
            var body = baseSummary[..^(SummaryEnd.Length + 1)];
            text = $"{body}\n{skippedLine}\n{SummaryEnd}";
        }
        else
        {
            text = $"{baseSummary}\n{skippedLine}";
        }
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>
    /// Prepares a File Explorer-browsable folder for <paramref name="report"/>.
    /// If the volume has a drive-letter <c>MountPoint</c>, returns it directly; if the volume only
    /// has a <c>\\?\Volume{GUID}\</c> path (or is a demo card), mirrors the read-only files (all text
    /// files redacted and subject to the 10 MiB total budget) into <c>%TEMP%\GizletBootLogs\&lt;timestamp&gt;\</c>.
    /// </summary>
    public static BootLogReveal PrepareRevealDirectory(BootLogReport report, BootLogFile? focusFile = null, string? tempBaseDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(report);

        var targetMount = focusFile?.VolumeMountPoint ?? report.BootVolume?.MountPoint;
        if (!report.IsDemo && IsBrowsableMountPoint(targetMount))
        {
            string? selectPath = null;
            if (focusFile is not null && IsSafeInsideRoot(focusFile.VolumeRoot, focusFile.FullPath))
            {
                selectPath = focusFile.FullPath;
            }
            else if (report.Files.Count > 0 && IsSafeInsideRoot(report.Files[0].VolumeRoot, report.Files[0].FullPath))
            {
                selectPath = report.Files[0].FullPath;
            }
            return new BootLogReveal(targetMount!, selectPath, IsTemporaryMirror: false, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        var baseTemp = string.IsNullOrWhiteSpace(tempBaseDirectory) ? Path.GetTempPath() : tempBaseDirectory;
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var stamp = string.Create(CultureInfo.InvariantCulture, $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{suffix}");
        var mirrorDir = Path.Combine(baseTemp, "GizletBootLogs", stamp);
        Directory.CreateDirectory(mirrorDir);

        var (summaryBytes, budgetedEntries) = CollectBudgetedPayloads(report);
        var summaryPath = Path.Combine(mirrorDir, "summary.txt");
        File.WriteAllBytes(summaryPath, summaryBytes);

        var mirrored = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usedRelative = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "summary.txt" };
        string? firstMirrored = null;
        string? focusMirrored = null;

        foreach (var entry in budgetedEntries)
        {
            var safeRel = SafeMirrorRelativePath(entry.File.Name, usedRelative);
            var dest = Path.Combine(mirrorDir, safeRel);
            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
            File.WriteAllBytes(dest, entry.Data);
            mirrored[entry.File.Name] = dest;
            firstMirrored ??= dest;
            if (focusFile is not null && string.Equals(entry.File.Name, focusFile.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.File.FullPath, focusFile.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                focusMirrored = dest;
            }
        }

        return new BootLogReveal(mirrorDir, focusMirrored ?? firstMirrored ?? summaryPath, IsTemporaryMirror: true, mirrored);
    }

    static bool IsBrowsableMountPoint(string? mountPoint) =>
        !string.IsNullOrWhiteSpace(mountPoint)
        && !mountPoint.StartsWith(@"\\?\", StringComparison.Ordinal)
        && Directory.Exists(mountPoint);

    static byte[]? ReadExportPayload(BootLogReport report, BootLogFile file)
    {
        if (report.VirtualFiles is not null && report.VirtualFiles.TryGetValue(file.Name, out var virtualBytes))
        {
            if (file.NeedsRedaction)
            {
                var redacted = RedactFileText(Encoding.UTF8.GetString(virtualBytes), file.Name);
                return TrimBytesToLimit(Encoding.UTF8.GetBytes(redacted), MaxBundleFileBytes);
            }
            return virtualBytes.Length <= MaxBundleFileBytes ? virtualBytes : null;
        }

        if (string.IsNullOrWhiteSpace(file.VolumeRoot) || string.IsNullOrWhiteSpace(file.FullPath)) return null;
        if (!IsSafeInsideRoot(file.VolumeRoot, file.FullPath)) return null;

        try
        {
            var info = new FileInfo(file.FullPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) return null;

            if (file.NeedsRedaction)
            {
                var isCsv = file.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
                var text = TryReadTailTextSafe(file.VolumeRoot, file.FullPath, MaxBundleFileBytes + 65_536, preserveHeaderLine: isCsv, out var csvHeader);
                if (text is null) return null;
                var redactedBodyBytes = Encoding.UTF8.GetBytes(RedactFileText(text, file.Name, csvHeader));
                if (!string.IsNullOrEmpty(csvHeader))
                {
                    var headerPrefix = Encoding.UTF8.GetBytes(Redact(csvHeader) + "\n");
                    if (headerPrefix.Length < MaxBundleFileBytes / 4)
                    {
                        var bodyLimit = MaxBundleFileBytes - headerPrefix.Length;
                        var trimmedTail = TrimBytesToLimit(redactedBodyBytes, bodyLimit);
                        if (redactedBodyBytes.Length > bodyLimit)
                        {
                            var nl = Array.IndexOf(trimmedTail, (byte)'\n');
                            if (nl >= 0 && nl + 1 < trimmedTail.Length)
                            {
                                trimmedTail = trimmedTail[(nl + 1)..];
                            }
                        }
                        var combined = new byte[headerPrefix.Length + trimmedTail.Length];
                        headerPrefix.CopyTo(combined, 0);
                        trimmedTail.CopyTo(combined, headerPrefix.Length);
                        return combined;
                    }
                }
                return TrimBytesToLimit(redactedBodyBytes, MaxBundleFileBytes);
            }

            if (info.Length > MaxBundleFileBytes) return null;
            using var stream = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var bytes = new byte[info.Length];
            var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return read == bytes.Length ? bytes : bytes[..read];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    static byte[] TrimBytesToLimit(byte[] bytes, int maxBytes)
    {
        if (bytes.Length <= maxBytes) return bytes;
        // Keep the tail of oversized text logs (where dmesg and latest errors live) without splitting UTF-8 lead bytes.
        var start = bytes.Length - maxBytes;
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80) start++;
        return bytes[start..];
    }

    static void WriteZipEntry(ZipArchive archive, string entryName, byte[] data)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var output = entry.Open();
        output.Write(data, 0, data.Length);
    }

    static string NormalizeZipPath(string relativeName)
    {
        var parts = relativeName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var clean = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part is "." or "..") continue;
            clean.Add(HostNames.ForWindows(part));
        }
        return clean.Count > 0 ? string.Join('/', clean) : "file";
    }

    static string UniqueZipEntryName(string candidate, HashSet<string> used)
    {
        if (used.Add(candidate)) return candidate;
        var slash = candidate.LastIndexOf('/');
        var dir = slash >= 0 ? candidate[..(slash + 1)] : "";
        var name = slash >= 0 ? candidate[(slash + 1)..] : candidate;
        var dot = name.LastIndexOf('.');
        var (stem, ext) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        for (var n = 2; ; n++)
        {
            var next = string.Create(CultureInfo.InvariantCulture, $"{dir}{stem}-{n}{ext}");
            if (used.Add(next)) return next;
        }
    }

    static string SafeMirrorRelativePath(string relativeName, HashSet<string> used)
    {
        var normalized = UniqueZipEntryName(NormalizeZipPath(relativeName), used);
        return normalized.Replace('/', Path.DirectorySeparatorChar);
    }

    // ---------- Diagnostic boot options & board selection (Gizlet cards ONLY)

    /// <summary>
    /// Parses <c>GIZLETBOOT/freq.txt</c> into a compact summary such as <c>"cpu=816-1296, gpu=200-480"</c>,
    /// or <see langword="null"/> when no valid min/max pairs are present.
    /// </summary>
    public static string? TryParseFreqSummary(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var trimmed = text.StartsWith('\uFEFF') ? text[1..] : text;
        var vals = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var rawLine in trimmed.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim().ToLowerInvariant();
            var rawVal = line[(eq + 1)..].Trim();
            if (key is not ("cpu_min" or "cpu_max" or "gpu_min" or "gpu_max")) continue;
            var allDigits = rawVal.Length is > 0 and <= 5 && rawVal.All(c => c is >= '0' and <= '9');
            if (allDigits && uint.TryParse(rawVal, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            {
                vals[key] = parsed;
            }
            else
            {
                vals.Remove(key);
            }
        }
        var parts = new List<string>(2);
        if (vals.TryGetValue("cpu_min", out var cmin) && vals.TryGetValue("cpu_max", out var cmax) && cmin <= cmax)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"cpu={cmin}-{cmax}"));
        }
        if (vals.TryGetValue("gpu_min", out var gmin) && vals.TryGetValue("gpu_max", out var gmax) && gmin <= gmax)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"gpu={gmin}-{gmax}"));
        }
        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    /// <summary>Reads active frequency overrides (<c>freq.txt</c> and legacy flags) and <c>dtbs/selection.txt</c> from <c>GIZLETBOOT</c>.</summary>
    public static BootLogOverrides ReadOverrides(BootLogVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        if (!volume.IsGizletBoot || string.IsNullOrWhiteSpace(volume.RootPath) || !Directory.Exists(volume.RootPath))
        {
            return BootLogOverrides.Empty;
        }

        var flags = new List<string>();
        string? freqSummary = null;
        if (TryResolveSafeFile(volume.RootPath, FreqConfigFileName, out var freqPath))
        {
            if (TryReadTextSafe(volume.RootPath, freqPath, 4096) is { } text)
            {
                freqSummary = TryParseFreqSummary(text);
            }
            flags.Add(freqSummary is not null
                ? $"{FreqConfigFileName}({freqSummary.Replace(", ", ",", StringComparison.Ordinal)})"
                : FreqConfigFileName);
        }
        foreach (var legacy in ResettableFreqFileNames)
        {
            if (string.Equals(legacy, FreqConfigFileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (TryResolveSafeFile(volume.RootPath, legacy, out _))
            {
                flags.Add(legacy);
            }
        }

        string? boardSelection = null;
        if (ReadBoardConfig(volume) is { } config)
        {
            boardSelection = config.InvalidToken is not null ? $"invalid:{config.InvalidToken}" : config.Selection;
        }

        return new BootLogOverrides(flags.Count > 0, freqSummary, boardSelection, flags);
    }

    /// <summary>
    /// Reads <c>GIZLETBOOT/dtbs/</c> board catalog, available <c>*.dtb</c> files, and <c>selection.txt</c>
    /// without elevation. Returns <see langword="null"/> for older OS cards lacking <c>dtbs/</c>.
    /// </summary>
    public static CardBoardConfig? ReadBoardConfig(BootLogVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        if (!volume.IsGizletBoot || string.IsNullOrWhiteSpace(volume.RootPath) || !Directory.Exists(volume.RootPath))
        {
            return null;
        }
        if (!TryFindSubdirectorySafe(volume.RootPath, DtbsDirName, out var dtbsDir, out var actualDtbsName))
        {
            return null;
        }

        var available = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var path in Directory.EnumerateFiles(dtbsDir, "*.dtb", SafeTopLevelOptions))
            {
                var name = Path.GetFileName(path);
                if (!BoardSelection.IsValidDtbFileName(name)) continue;
                var rel = $"{actualDtbsName}/{name}";
                if (!TryResolveSafeFile(volume.RootPath, rel, out _)) continue;
                available.Add(name.ToLowerInvariant());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
        }

        BoardCatalog? catalog = null;
        if (TryResolveSafeFile(volume.RootPath, $"{actualDtbsName}/{BoardsManifestFileName}", out var boardsPath)
            && TryReadTextSafe(volume.RootPath, boardsPath, 256 << 10) is { } boardsText)
        {
            catalog = BoardCatalog.TryParse(Encoding.UTF8.GetBytes(boardsText));
        }

        var fallbackSelection = catalog?.DefaultSelection ?? BoardSelection.Auto;
        var hasSelectionFile = TryResolveSafeFile(volume.RootPath, $"{actualDtbsName}/{SelectionFileName}", out var selPath);
        var selection = fallbackSelection;
        string? invalidToken = null;
        if (hasSelectionFile && TryReadTextSafe(volume.RootPath, selPath, 4096) is { } selText)
        {
            if (BoardSelection.FirstActiveToken(selText) is null)
            {
                selection = fallbackSelection;
            }
            else if (BoardSelection.TryParse(selText, out var parsed))
            {
                selection = parsed;
            }
            else
            {
                selection = fallbackSelection;
                invalidToken = BoardSelection.FirstActiveToken(selText) ?? "bad";
            }
        }

        var config = new CardBoardConfig(selection, invalidToken, catalog, available.ToList(), hasSelectionFile);
        return config.SupportsSelection ? config : null;
    }

    /// <summary>
    /// Removes <c>freq.txt</c> and any legacy frequency / <c>diag-safe</c> override files from a <c>GIZLETBOOT</c>
    /// volume so the handheld boots in its default safest fixed-clock state. Refuses non-Gizlet volumes and symlinks/reparse points.
    /// Returns the filenames that were removed.
    /// </summary>
    public static IReadOnlyList<string> ResetFreqConfig(BootLogVolume volume)
    {
        EnsureGizletBootWritable(volume);
        var toDelete = new List<(string Name, string Path)>();
        foreach (var name in ResettableFreqFileNames)
        {
            if (!TryResolveSafePath(volume.RootPath, name, out var path))
            {
                var rawPath = Path.Combine(volume.RootPath, name);
                if (IsReparsePointOrLink(rawPath))
                {
                    throw new IOException($"Refused reparse point or symbolic link: {name}");
                }
                throw new InvalidOperationException($"Refused unsafe path on GIZLETBOOT: {name}");
            }
            if (Directory.Exists(path) || File.Exists(path) || IsReparsePointOrLink(path))
            {
                EnsureNotLinkOrDirectory(path);
                toDelete.Add((name, path));
            }
        }
        var removed = new List<string>(toDelete.Count);
        foreach (var (name, path) in toDelete)
        {
            File.Delete(path);
            removed.Add(name);
        }
        return removed;
    }

    /// <summary>
    /// Writes <c>GIZLETBOOT/dtbs/selection.txt</c> (<c>"auto\n"</c> or <c>"&lt;file&gt;.dtb\n"</c>).
    /// Refuses non-Gizlet volumes, invalid filenames, missing <c>dtbs/</c>, and reparse points.
    /// </summary>
    public static void SetBoardSelection(BootLogVolume volume, string selection)
    {
        EnsureGizletBootWritable(volume);
        var payload = BoardSelection.FormatBytes(selection);
        if (!TryFindSubdirectorySafe(volume.RootPath, DtbsDirName, out var dtbsDir, out var actualDtbsName))
        {
            throw new DirectoryNotFoundException("Missing dtbs/ directory on GIZLETBOOT.");
        }
        if (!TryResolveSafePath(volume.RootPath, $"{actualDtbsName}/{SelectionFileName}", out var target))
        {
            throw new InvalidOperationException("Refused unsafe selection.txt path on GIZLETBOOT.");
        }
        EnsureNotLinkOrDirectory(target);
        File.WriteAllBytes(target, payload);
    }

    /// <summary>
    /// Deletes old diagnostic log/dump files (root <c>*.log</c>, <c>emmc-*.dtb</c>, <c>emmc-boot.txt</c>,
    /// and regular files inside <c>diagnostics/</c>) from <c>GIZLETBOOT</c>. Refuses non-Gizlet volumes
    /// and never follows symlinks/reparse points or removes protected files.
    /// </summary>
    public static void ClearOldLogs(BootLogVolume volume)
    {
        EnsureGizletBootWritable(volume);

        // 1. Delete clearable root files (skipping symlinks/reparse points and excluded/system files).
        try
        {
            foreach (var existing in Directory.EnumerateFiles(volume.RootPath, "*", SafeTopLevelOptions).ToList())
            {
                var name = Path.GetFileName(existing);
                if (!IsClearableRootFileName(name)) continue;
                if (!TryResolveSafeFile(volume.RootPath, name, out var safePath)) continue;
                EnsureNotLinkOrDirectory(safePath);
                File.Delete(safePath);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
        }

        // 2. Clean regular non-excluded files inside diagnostics/ (depth=1 only, never follow reparse points).
        if (TryFindSubdirectorySafe(volume.RootPath, DiagnosticsDirName, out var diagDir, out var actualDiagName))
        {
            try
            {
                foreach (var existing in Directory.EnumerateFiles(diagDir, "*", SafeTopLevelOptions).ToList())
                {
                    var name = Path.GetFileName(existing);
                    if (IsExcludedFileName(name)) continue;
                    var rel = $"{actualDiagName}/{name}";
                    if (!TryResolveSafeFile(volume.RootPath, rel, out var safePath)) continue;
                    EnsureNotLinkOrDirectory(safePath);
                    File.Delete(safePath);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
            {
            }

            try
            {
                if (!Directory.EnumerateFileSystemEntries(diagDir).Any())
                {
                    Directory.Delete(diagDir, recursive: false);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }
    }

    static void EnsureGizletBootWritable(BootLogVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        if (!volume.IsGizletBoot)
        {
            throw new InvalidOperationException("Refused write: target volume is not GIZLETBOOT (stock cards are strictly read-only).");
        }
        if (string.IsNullOrWhiteSpace(volume.RootPath) || !Directory.Exists(volume.RootPath))
        {
            throw new DirectoryNotFoundException("GIZLETBOOT volume is not accessible.");
        }
    }

    static void EnsureNotLinkOrDirectory(string path)
    {
        if (Directory.Exists(path)) throw new IOException($"Path is a directory: {path}");
        var info = new FileInfo(path);
        if (info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0))
        {
            throw new IOException($"Refused reparse point or symbolic link: {path}");
        }
    }

    // ---------- Safe path & file reading helpers (anti-symlink / anti-traversal)

    static BootLogFile? TryFindFile(BootLogVolume volume, string relativePath, BootLogFileKind kind, bool openable, bool needsRedaction)
    {
        if (!TryResolveSafeFile(volume.RootPath, relativePath, out var fullPath)) return null;
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) return null;
            return new BootLogFile(
                Name: relativePath.Replace('\\', '/'),
                FullPath: fullPath,
                VolumeRoot: volume.RootPath,
                VolumeMountPoint: volume.MountPoint,
                Size: info.Length,
                Kind: kind,
                Openable: openable,
                NeedsRedaction: needsRedaction);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    static string? TryReadTextSafe(string volumeRoot, string fullPath, int maxBytes)
    {
        if (!IsSafeInsideRoot(volumeRoot, fullPath)) return null;
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) return null;
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var toRead = (int)Math.Min(info.Length, maxBytes);
            var buffer = new byte[toRead];
            var read = stream.ReadAtLeast(buffer, toRead, throwOnEndOfStream: false);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    static string? TryReadTailTextSafe(string volumeRoot, string fullPath, int maxBytes, bool preserveHeaderLine, out string? headerLine)
    {
        headerLine = null;
        if (!IsSafeInsideRoot(volumeRoot, fullPath)) return null;
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) return null;
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var length = stream.Length;
            var trimmedHead = length > maxBytes;
            if (trimmedHead)
            {
                if (preserveHeaderLine)
                {
                    // Read the original CSV header row before seeking to the tail so column-based redaction stays intact.
                    var headLen = (int)Math.Min(length, 16_384);
                    var headBuf = new byte[headLen];
                    var headRead = stream.ReadAtLeast(headBuf, headLen, throwOnEndOfStream: false);
                    var headText = Encoding.UTF8.GetString(headBuf, 0, headRead);
                    foreach (var rawLine in headText.Split('\n'))
                    {
                        var candidate = rawLine.TrimEnd('\r');
                        if (!string.IsNullOrWhiteSpace(candidate))
                        {
                            headerLine = candidate;
                            break;
                        }
                    }
                }
                stream.Seek(length - maxBytes, SeekOrigin.Begin);
            }
            var toRead = (int)Math.Min(length, maxBytes);
            var buffer = new byte[toRead];
            var read = stream.ReadAtLeast(buffer, toRead, throwOnEndOfStream: false);
            var start = 0;
            if (trimmedHead)
            {
                // Drop any partial first line when seeking mid-file so redaction never misses a split token.
                var nl = Array.IndexOf(buffer, (byte)'\n', 0, Math.Min(read, 65_536));
                if (nl >= 0 && nl + 1 < read)
                {
                    start = nl + 1;
                }
                else
                {
                    // Advance past UTF-8 continuation bytes (10xxxxxx) so we never split a multi-byte character.
                    while (start < read && (buffer[start] & 0xC0) == 0x80) start++;
                }
            }
            return Encoding.UTF8.GetString(buffer, start, read - start);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    static bool TryFindSubdirectorySafe(string volumeRoot, string subDirName, out string resolvedPath, out string actualName)
    {
        resolvedPath = "";
        actualName = "";
        if (string.IsNullOrWhiteSpace(volumeRoot) || string.IsNullOrWhiteSpace(subDirName) || !Directory.Exists(volumeRoot))
        {
            return false;
        }
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(volumeRoot, "*", SafeTopLevelOptions))
            {
                var name = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.Equals(name, subDirName, StringComparison.OrdinalIgnoreCase)) continue;
                if (!TryResolveSafePath(volumeRoot, name, out var candidate)) return false;
                if (!Directory.Exists(candidate) || IsReparsePointOrLink(candidate)) return false;
                resolvedPath = candidate;
                actualName = name;
                return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
        return false;
    }

    internal static bool TryResolveSafeFile(string volumeRoot, string relativePath, out string resolvedPath)
    {
        if (!TryResolveSafePath(volumeRoot, relativePath, out resolvedPath)) return false;
        try
        {
            var info = new FileInfo(resolvedPath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
            {
                resolvedPath = "";
                return false;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            resolvedPath = "";
            return false;
        }
    }

    internal static bool TryResolveSafePath(string volumeRoot, string relativePath, out string resolvedPath)
    {
        resolvedPath = "";
        if (string.IsNullOrWhiteSpace(volumeRoot) || string.IsNullOrWhiteSpace(relativePath)) return false;
        if (Path.IsPathRooted(relativePath)) return false;

        var segments = relativePath.Replace('\\', '/').Split('/');
        if (segments.Length == 0) return false;

        string normalizedRoot;
        try
        {
            normalizedRoot = NormalizeRootPrefix(volumeRoot);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var current = normalizedRoot;
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..") return false;
            foreach (var c in segment)
            {
                if (c < 0x20 || c is ':' or '*' or '?' or '"' or '<' or '>' or '|') return false;
            }
            current = Path.Combine(current, segment);
            if (IsReparsePointOrLink(current)) return false;
        }

        string fullCandidate;
        try
        {
            fullCandidate = Path.GetFullPath(current);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullCandidate.StartsWith(normalizedRoot, comparison) || fullCandidate.Length <= normalizedRoot.Length)
        {
            return false;
        }

        resolvedPath = fullCandidate;
        return true;
    }

    internal static bool IsSafeInsideRoot(string volumeRoot, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(volumeRoot) || string.IsNullOrWhiteSpace(candidatePath)) return false;
        try
        {
            var normalizedRoot = NormalizeRootPrefix(volumeRoot);
            var fullCandidate = Path.GetFullPath(candidatePath);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!fullCandidate.StartsWith(normalizedRoot, comparison) || fullCandidate.Length <= normalizedRoot.Length)
            {
                return false;
            }
            var relative = fullCandidate[normalizedRoot.Length..];
            return TryResolveSafePath(volumeRoot, relative, out _);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            return false;
        }
    }

    static string NormalizeRootPrefix(string volumeRoot)
    {
        var full = Path.GetFullPath(volumeRoot);
        if (!full.EndsWith(Path.DirectorySeparatorChar) && !full.EndsWith(Path.AltDirectorySeparatorChar))
        {
            full += Path.DirectorySeparatorChar;
        }
        return full;
    }

    /// <summary>
    /// Computes outer <c>ContentDialog</c> and inner content max heights (in DIPs) so the dialog stays
    /// within the viewport and keeps its title, notices, and primary action buttons unclipped.
    /// </summary>
    public static BootLogDialogLayout ComputeDialogLayout(double viewportHeight)
    {
        const double defaultViewportHeight = 720;
        const double maxDialogHeight = 820;
        const double chromeHeight = 200;
        const double minContentHeight = 120;
        var safeHeight = double.IsFinite(viewportHeight) && viewportHeight > 0 ? viewportHeight : defaultViewportHeight;
        var outerMargin = safeHeight <= 700 ? 24 : 48;
        var dialogMaxHeight = Math.Min(maxDialogHeight, Math.Max(chromeHeight + minContentHeight, safeHeight - outerMargin));
        var contentMaxHeight = Math.Max(minContentHeight, dialogMaxHeight - chromeHeight);
        return new BootLogDialogLayout(dialogMaxHeight, contentMaxHeight);
    }

    static bool IsReparsePointOrLink(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            if (fileInfo.LinkTarget is not null) return true;
            if (fileInfo.Exists && (fileInfo.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget is not null) return true;
            if (dirInfo.Exists && (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            return true;
        }
    }
}
