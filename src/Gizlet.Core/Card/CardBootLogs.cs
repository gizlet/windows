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

/// <summary>Category of a diagnostic or hardware file discovered on a TF card volume.</summary>
public enum BootLogFileKind
{
    UBootLog,
    LinuxLog,
    LinuxLateLog,
    EmmcDtb,
    EmmcBootConfig,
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
    public string? Selection => TopFields.GetValueOrDefault("gizlet_selection");
    public string? Dtb => TopFields.GetValueOrDefault("gizlet_dtb");
    public string? Diag => TopFields.GetValueOrDefault("gizlet_diag");
    public string? BootArgs => TopFields.GetValueOrDefault("bootargs");
}

/// <summary>Key diagnostics extracted from <c>gizlet.log</c> and optionally <c>gizlet-late.log</c>.</summary>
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
    public string? FailedUnits { get; init; }
    public string? DataReady { get; init; }
    public IReadOnlyList<string> DiagSummaryLines { get; init; } = [];
    public IReadOnlyList<string> KeyDmesgLines { get; init; } = [];
}

/// <summary>Active diagnostic boot flags on <c>GIZLETBOOT</c>.</summary>
public sealed record BootLogOverrides(bool DiagSafe, string? ForceDtb, IReadOnlyList<string> AllFlags)
{
    public static BootLogOverrides Empty { get; } = new(false, null, []);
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
    public const string DiagSafeFileName = "diag-safe";
    public const int MaxSummaryLength = 4000;
    public const int MaxBundleFileBytes = 2 * 1024 * 1024;
    public const int MaxLogReadBytes = 4 * 1024 * 1024;
    public const int MaxDmesgKeyLines = 20;
    public const string SummaryStart = "--- GIZLET BOOT LOG v2 ---";
    public const string SummaryEnd = "--- END GIZLET BOOT LOG ---";

    const int MaxStockDtbsPerDir = 16;
    const int MaxStockDtbsInspected = 6;
    const int MaxDiagSummaryLines = 64;

    public static IReadOnlyList<string> KnownForceFlags { get; } =
    [
        "force-g80c",
        "force-r36s-v20",
        "force-r36s",
        "force-r36max-1024",
    ];

    public static IReadOnlyList<string> ClearableLogFiles { get; } = ["uboot.log", "gizlet.log", "gizlet-late.log"];

    static readonly string[] EmmcDtbNames = ["emmc-0.dtb", "emmc-1.dtb", "emmc-2.dtb", "emmc-3.dtb"];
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
        "Oops",
        "BUG:",
        "Kernel panic",
        "WARNING:",
        "failed",
        "error",
        "timeout",
    ];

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

    [GeneratedRegex(@"(\b(?:psk|passphrase|password|passwd|wpa_passphrase|secret|token)\s*[=:]\s*)(?!\[hidden\]|\[REDACTED\])(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s,;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretKeyValueRegex();

    [GeneratedRegex(@"(\b(?:ssid|essid|network_name)\s*[=:]\s*)(?!\[REDACTED\])(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s,;]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SsidKeyValueRegex();

    [GeneratedRegex(@"(\b(?:Connected to(?: network)?|station\s+\S+\s+connect)\s+)(?!\[REDACTED\])(?:""[^""\r\n]*""|'[^'\r\n]*'|\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectedNetworkRegex();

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
        var dtbs = new List<FdtSummary>();
        UBootLogData? uboot = null;
        string? gizletLogText = null;
        string? gizletLateText = null;

        // 1. uboot.log (redact on export/mirror because legacy `env export` logs can carry ethaddr/ipaddr/tokens)
        if (TryFindFile(bootVolume, "uboot.log", BootLogFileKind.UBootLog, openable: true, needsRedaction: true) is { } ubootFile)
        {
            files.Add(ubootFile);
            if (TryReadTextSafe(bootVolume.RootPath, ubootFile.FullPath, MaxBundleFileBytes) is { } text)
            {
                uboot = ParseUBootLog(text);
            }
        }

        // 2. emmc-0.dtb .. emmc-3.dtb
        foreach (var dtbName in EmmcDtbNames)
        {
            if (TryFindFile(bootVolume, dtbName, BootLogFileKind.EmmcDtb, openable: false, needsRedaction: false) is { } dtbFile)
            {
                files.Add(dtbFile);
                if (FdtInspector.InspectFile(dtbFile.FullPath, dtbFile.Name) is { } dtbSummary)
                {
                    dtbs.Add(dtbSummary);
                }
            }
        }

        // 3. emmc-boot.txt
        if (TryFindFile(bootVolume, "emmc-boot.txt", BootLogFileKind.EmmcBootConfig, openable: true, needsRedaction: false) is { } emmcBoot)
        {
            files.Add(emmcBoot);
        }

        // 4. gizlet.log
        if (TryFindFile(bootVolume, "gizlet.log", BootLogFileKind.LinuxLog, openable: true, needsRedaction: true) is { } linuxFile)
        {
            files.Add(linuxFile);
            gizletLogText = TryReadTextSafe(bootVolume.RootPath, linuxFile.FullPath, MaxLogReadBytes);
        }

        // 5. gizlet-late.log
        var hasLate = false;
        if (TryFindFile(bootVolume, "gizlet-late.log", BootLogFileKind.LinuxLateLog, openable: true, needsRedaction: true) is { } lateFile)
        {
            files.Add(lateFile);
            hasLate = true;
            gizletLateText = TryReadTextSafe(bootVolume.RootPath, lateFile.FullPath, MaxLogReadBytes);
        }

        var linux = gizletLogText is not null ? ParseLinuxLog(gizletLogText, gizletLateText) : null;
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
            stockBootConfigSummary: null);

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
                if (TryFindFile(volume, cfgRel, BootLogFileKind.StockBootConfig, openable: true, needsRedaction: false) is { } cfgFile)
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
            stockBootConfigSummary: bootCfgSummary);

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

    /// <summary>Parses <c>gizlet.log</c> and optional <c>gizlet-late.log</c> into a concise, redacted summary.</summary>
    public static LinuxLogData ParseLinuxLog(string gizletLogText, string? lateLogText = null)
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
        var dmesgKey = new List<string>();
        var dmesgSeen = new HashSet<string>(StringComparer.Ordinal);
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
                if (dsiProbe is null && (trimmed.Contains("display ID", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("panel-generic-dsi", StringComparison.OrdinalIgnoreCase)))
                {
                    var colon = trimmed.IndexOf("panel-generic-dsi", StringComparison.OrdinalIgnoreCase);
                    dsiProbe = Redact(colon >= 0 ? trimmed[colon..] : trimmed);
                }

                if (dmesgKey.Count < MaxDmesgKeyLines && IsKeyDmesgLine(trimmed))
                {
                    var redacted = Redact(trimmed);
                    if (redacted.Length > 180) redacted = string.Concat(redacted.AsSpan(0, 177), "...");
                    if (dmesgSeen.Add(redacted)) dmesgKey.Add(redacted);
                }
            }
        }

        if (drmStatus is not null && drmEnabled is not null && !drmStatus.Contains('('))
        {
            drmStatus = $"{drmStatus}({drmEnabled})";
        }

        // Supplement audio / USB / failed units from gizlet-late.log when available.
        if (!string.IsNullOrWhiteSpace(lateLogText))
        {
            ParseLateLogSupplements(lateLogText, ref audio, ref usb, failedList);
        }

        if (failedUnits is null && failedList.Count > 0)
        {
            failedUnits = string.Join(',', failedList);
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

    static void ParseLateLogSupplements(string lateLogText, ref string? audio, ref string? usb, List<string> failedList)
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
                    if (parts.Length > 0 && parts[0].Contains(':'))
                    {
                        usbDevices.Add(Redact(parts[0]));
                    }
                }
            }
            else if (section.Equals("failed units", StringComparison.OrdinalIgnoreCase))
            {
                if (trimmed.Contains(" loaded failed ", StringComparison.OrdinalIgnoreCase))
                {
                    var unit = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                    if (unit.Length > 0 && !failedList.Contains(unit)) failedList.Add(unit);
                }
            }
        }

        if (audio is null && soundCards.Count > 0) audio = string.Join(',', soundCards);
        if (usb is null) usb = usbDevices.Count > 0 ? string.Join(',', usbDevices.Distinct(StringComparer.OrdinalIgnoreCase)) : "none";
    }

    /// <summary>
    /// Redacts IPv4, IPv6, MAC addresses, credentials (<c>--passphrase</c>, <c>ssh-password</c>, <c>psk=</c>,
    /// passwords/tokens), Wi-Fi SSIDs, and Windows/macOS user profile paths (<c>C:\Users\&lt;name&gt;</c>, <c>/Users/&lt;name&gt;</c>).
    /// </summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var result = PassphraseRegex().Replace(text, "$1[REDACTED]");
        result = SshPasswordRegex().Replace(result, "$1[REDACTED]");
        result = SecretKeyValueRegex().Replace(result, "$1[REDACTED]");
        result = SsidKeyValueRegex().Replace(result, "$1[REDACTED]");
        result = IwctlConnectRegex().Replace(result, "$1[REDACTED]");
        result = ConnectedNetworkRegex().Replace(result, "$1[REDACTED]");
        result = MacRegex().Replace(result, "[MAC]");
        result = Ipv6FullRegex().Replace(result, "[IPv6]");
        result = Ipv6CompressedRegex().Replace(result, "[IPv6]");
        result = Ipv4Regex().Replace(result, "[IPv4]");
        result = WindowsUserPathRegex().Replace(result, "$1[USER]");
        result = UnixUserPathRegex().Replace(result, "$1[USER]");
        return result;
    }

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
        string? stockBootConfigSummary)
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
                    BootLogStage.UBootOnly => "(open folder to share emmc-*.dtb, or enable diag-safe and boot once more)",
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

    static void BuildUBootSummaryLines(UBootLogData uboot, IReadOnlyList<FdtSummary> dtbs, List<string> target)
    {
        if (!string.IsNullOrEmpty(uboot.Stage)) target.Add($"gizlet_stage={uboot.Stage}");

        var hwLine = JoinPresent(
            ("hwrev", uboot.HwRev),
            ("gizlet_emmc", uboot.Emmc),
            ("gizlet_lcd_rst", uboot.LcdRst));
        if (hwLine.Length > 0) target.Add(hwLine);

        var selLine = JoinPresent(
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
    /// Exports a <c>.zip</c> diagnostic bundle containing <c>summary.txt</c> plus discovered log/DTB/config
    /// files (max 2 MiB per file, with <c>uboot.log</c>, <c>gizlet.log</c>, and <c>gizlet-late.log</c> redacted).
    /// </summary>
    public static void ExportZipBundle(BootLogReport report, string destinationPath)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("Destination path is empty.", nameof(destinationPath));

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tempPath = string.Create(CultureInfo.InvariantCulture, $"{destinationPath}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
            {
                WriteZipEntry(archive, "summary.txt", Encoding.UTF8.GetBytes(report.Summary));

                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "summary.txt" };
                foreach (var file in report.Files)
                {
                    var data = ReadExportPayload(report, file);
                    if (data is null) continue;
                    var entryName = UniqueZipEntryName(NormalizeZipPath(file.Name), usedNames);
                    WriteZipEntry(archive, entryName, data);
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

    /// <summary>
    /// Prepares a File Explorer-browsable folder for <paramref name="report"/>.
    /// If the volume has a drive-letter <c>MountPoint</c>, returns it directly; if the volume only
    /// has a <c>\\?\Volume{GUID}\</c> path (or is a demo card), mirrors the read-only files (with
    /// <c>gizlet.log</c> / <c>gizlet-late.log</c> redacted) into <c>%TEMP%\GizletBootLogs\&lt;timestamp&gt;\</c>.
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

        var summaryPath = Path.Combine(mirrorDir, "summary.txt");
        File.WriteAllText(summaryPath, report.Summary, Encoding.UTF8);

        var mirrored = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usedRelative = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "summary.txt" };
        string? firstMirrored = null;
        string? focusMirrored = null;

        foreach (var file in report.Files)
        {
            var data = ReadExportPayload(report, file);
            if (data is null) continue;
            var safeRel = SafeMirrorRelativePath(file.Name, usedRelative);
            var dest = Path.Combine(mirrorDir, safeRel);
            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
            File.WriteAllBytes(dest, data);
            mirrored[file.Name] = dest;
            firstMirrored ??= dest;
            if (focusFile is not null && string.Equals(file.Name, focusFile.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(file.FullPath, focusFile.FullPath, StringComparison.OrdinalIgnoreCase))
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
                var redacted = Redact(Encoding.UTF8.GetString(virtualBytes));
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
                var text = TryReadTextSafe(file.VolumeRoot, file.FullPath, MaxLogReadBytes);
                if (text is null) return null;
                var redactedBytes = Encoding.UTF8.GetBytes(Redact(text));
                return TrimBytesToLimit(redactedBytes, MaxBundleFileBytes);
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

    // ---------- Diagnostic boot options (Gizlet cards ONLY)

    /// <summary>Reads active <c>diag-safe</c> and <c>force-*</c> flag files from <c>GIZLETBOOT</c>.</summary>
    public static BootLogOverrides ReadOverrides(BootLogVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        if (!volume.IsGizletBoot || string.IsNullOrWhiteSpace(volume.RootPath) || !Directory.Exists(volume.RootPath))
        {
            return BootLogOverrides.Empty;
        }

        var diagSafe = TryResolveSafeFile(volume.RootPath, DiagSafeFileName, out _);
        var flags = new List<string>();
        if (diagSafe) flags.Add(DiagSafeFileName);

        string? forceDtb = null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(volume.RootPath, "force-*", SafeTopLevelOptions).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(path);
                if (!IsValidForceFlagName(name)) continue;
                if (!IsSafeInsideRoot(volume.RootPath, path)) continue;
                forceDtb ??= name;
                flags.Add(name);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
        }

        return new BootLogOverrides(diagSafe, forceDtb, flags);
    }

    /// <summary>Creates or removes <c>diag-safe</c> on a <c>GIZLETBOOT</c> volume. Refuses non-Gizlet volumes.</summary>
    public static void SetDiagSafe(BootLogVolume volume, bool enabled)
    {
        EnsureGizletBootWritable(volume);
        if (!TryResolveSafePath(volume.RootPath, DiagSafeFileName, out var path))
        {
            throw new InvalidOperationException("Refused unsafe path on GIZLETBOOT.");
        }
        if (enabled)
        {
            EnsureNotLinkOrDirectory(path);
            File.WriteAllBytes(path, []);
        }
        else if (File.Exists(path))
        {
            EnsureNotLinkOrDirectory(path);
            File.Delete(path);
        }
    }

    /// <summary>
    /// Sets a single <c>force-*</c> override file on <c>GIZLETBOOT</c>, or clears all <c>force-*</c> flags
    /// when <paramref name="flagName"/> is null or empty. Refuses non-Gizlet volumes.
    /// </summary>
    public static void SetForceFlag(BootLogVolume volume, string? flagName)
    {
        EnsureGizletBootWritable(volume);
        if (!string.IsNullOrEmpty(flagName) && !IsValidForceFlagName(flagName))
        {
            throw new ArgumentException($"Invalid force flag name: {flagName}", nameof(flagName));
        }

        // Remove any existing force-* regular files first so only one override is active.
        foreach (var existing in Directory.EnumerateFiles(volume.RootPath, "force-*", SafeTopLevelOptions).ToList())
        {
            var name = Path.GetFileName(existing);
            if (!IsValidForceFlagName(name)) continue;
            if (!IsSafeInsideRoot(volume.RootPath, existing)) continue;
            EnsureNotLinkOrDirectory(existing);
            File.Delete(existing);
        }

        if (!string.IsNullOrEmpty(flagName))
        {
            if (!TryResolveSafePath(volume.RootPath, flagName, out var target))
            {
                throw new InvalidOperationException("Refused unsafe force flag path on GIZLETBOOT.");
            }
            EnsureNotLinkOrDirectory(target);
            File.WriteAllBytes(target, []);
        }
    }

    /// <summary>Deletes old log files (<c>uboot.log</c>, <c>gizlet.log</c>, <c>gizlet-late.log</c>) from <c>GIZLETBOOT</c>. Refuses non-Gizlet volumes.</summary>
    public static void ClearOldLogs(BootLogVolume volume)
    {
        EnsureGizletBootWritable(volume);
        foreach (var name in ClearableLogFiles)
        {
            if (!TryResolveSafePath(volume.RootPath, name, out var path)) continue;
            if (!File.Exists(path)) continue;
            EnsureNotLinkOrDirectory(path);
            File.Delete(path);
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

    public static bool IsValidForceFlagName(string name)
    {
        if (!name.StartsWith("force-", StringComparison.Ordinal) || name.Length <= "force-".Length) return false;
        if (!InboxNames.IsWindowsName(name)) return false;
        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return false;
        }
        return true;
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
