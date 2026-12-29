using Gizlet.Core.Assets;
using Gizlet.Core.Packages;

namespace Gizlet.Core;

/// <summary>
/// Where the Launcher keeps its data. <c>device/</c> is shared by every profile on this Windows
/// account: installed apps, Store records, caches and downloads. <c>profiles/&lt;id&gt;/</c> is one
/// profile's own: its settings and favourites, and each app's saves in <c>apps/&lt;app-id&gt;/</c>.
/// </summary>
public sealed class DataLayout(string root)
{
    static readonly Lock DefaultGate = new();
    static string? configuredDefaultRoot;
    static DataLayout? defaultLayout;

    /// <summary>The default per-user data directory (<c>%LOCALAPPDATA%\Gizlet</c> on Windows).</summary>
    public static string DefaultFallbackRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gizlet");

    /// <summary>Whether <c>GIZLET_PREFIX</c> is overriding the data folder for this process.</summary>
    public static bool HasEnvironmentOverride =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GIZLET_PREFIX"));

    /// <summary>
    /// Sets a persisted custom data root (such as from the Windows user registry) before <see cref="Default"/>
    /// is read. <c>GIZLET_PREFIX</c> always takes precedence.
    /// </summary>
    public static void ConfigureDefault(string? configuredRoot)
    {
        lock (DefaultGate)
        {
            configuredDefaultRoot = configuredRoot;
            defaultLayout = null;
        }
    }

    public static DataLayout Default
    {
        get
        {
            lock (DefaultGate)
            {
                return defaultLayout ??= new(ResolveRoot(
                    Environment.GetEnvironmentVariable("GIZLET_PREFIX"),
                    configuredDefaultRoot,
                    DefaultFallbackRoot));
            }
        }
    }

    /// <summary>
    /// Resolves the active data root in priority order: <c>GIZLET_PREFIX</c>, then a valid configured
    /// custom directory, then <paramref name="fallbackRoot"/>.
    /// </summary>
    public static string ResolveRoot(string? envPrefix, string? configuredRoot, string fallbackRoot)
    {
        if (!string.IsNullOrWhiteSpace(envPrefix)) return NormalizeDirectoryPath(envPrefix);
        if (IsUsableCustomRoot(configuredRoot)) return NormalizeDirectoryPath(configuredRoot!);
        return NormalizeDirectoryPath(fallbackRoot);
    }

    /// <summary>
    /// Whether <paramref name="rawPath"/> is a fully qualified local non-root directory path that is
    /// safe to store as a custom data root (not relative, not UNC/device, not a drive root or system folder).
    /// </summary>
    public static bool IsUsableCustomRoot(
        string? rawPath,
        string? userProfileOverride = null,
        string? windowsDirOverride = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        var trimmed = rawPath.Trim();
        if (trimmed.Contains('\0', StringComparison.Ordinal)) return false;
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal)) return false;
        if (PathSafety.IsForbiddenPath(trimmed, allowNonSystemDriveRoot: false, userProfileOverride, windowsDirOverride)) return false;
        if (!Path.IsPathFullyQualified(trimmed)) return false;
        try
        {
            var full = NormalizeDirectoryPath(trimmed);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal)) return false;
            return !PathSafety.IsForbiddenPath(full, allowNonSystemDriveRoot: false, userProfileOverride, windowsDirOverride);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Returns the canonical full directory path without a trailing separator (except roots).</summary>
    public static string NormalizeDirectoryPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path.Trim());
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, PathComparison)) return full;
        return Path.TrimEndingDirectorySeparator(full);
    }

    internal static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string Root { get; } = NormalizeDirectoryPath(root);
    public string Device => Path.Combine(Root, "device");
    public string Apps => Path.Combine(Device, "apps");
    public string Store => Path.Combine(Device, "store");
    public string Cache => Path.Combine(Device, "cache");
    public string Downloads => Path.Combine(Device, "downloads");
    public string Updates => Path.Combine(Device, "updates");
    public string Images => Path.Combine(Device, "images");
    public string Settings => Path.Combine(Device, "settings");
    public string Mirrors => Path.Combine(Settings, "mirrors.txt");
    public string SiteLocation => Path.Combine(Settings, "site-location.json");
    public string SitePreferences => Path.Combine(Settings, "site.json");
    public string DeviceSettings => Path.Combine(Device, "settings.json");

    /// <summary>The gizlet.io sign-in's token, encrypted for this Windows user (DPAPI); gone when signed out.</summary>
    public string AccountToken => Path.Combine(Device, "account.token");

    /// <summary>The publish console's settings on this PC: each hosted gizlet's project folder.</summary>
    public string PublishSettings => Path.Combine(Settings, "publish.json");
    /// <summary>Manual local-asset scan settings (custom roots), stored outside every app directory.</summary>
    public string AssetScanSettings => Path.Combine(Settings, "asset-scan.json");

    /// <summary>Each Virtual LAN's subnet number on this PC, kept from the first time it hosted the LAN.</summary>
    public string LanSettings => Path.Combine(Settings, "lan.json");
    public string Origins => Path.Combine(Store, "origins.json");
    /// <summary>Cached DB-configured platform catalog (<c>device/store/platforms.json</c>).</summary>
    public string Platforms => Path.Combine(Store, "platforms.json");
    /// <summary>Local Schema 2 asset detection rules (<c>device/store/asset-rules.json</c>), maintained offline from installed apps and preserved external entries.</summary>
    public string AssetRules => Path.Combine(Store, "asset-rules.json");
    /// <summary>Volume-keyed local asset index (<c>device/store/asset-index.json</c>), preserved across updates.</summary>
    public string AssetIndex => Path.Combine(Store, "asset-index.json");
    /// <summary>Persistent local asset slot bindings (<c>device/store/asset-bindings.json</c>), preserved across updates.</summary>
    public string AssetBindings => Path.Combine(Store, "asset-bindings.json");
    /// <summary>User-imported unpacked assets (<c>device/user-assets/&lt;id&gt;/&lt;name&gt;/</c>), outside app directories.</summary>
    public string UserAssets => Path.Combine(Device, "user-assets");
    public string Profiles => Path.Combine(Root, "profiles");

    public string App(string id) => Path.Combine(Apps, CheckId(id));

    /// <summary>Directory for a user-imported unpacked asset archive (<c>device/user-assets/&lt;id&gt;/&lt;name&gt;</c>).</summary>
    public string UserAsset(string appId, string assetName)
    {
        CheckId(appId);
        if (!PackageManifest.IsValidAssetName(assetName)) throw new ArgumentException($"Not an asset name: {assetName}", nameof(assetName));
        var safeName = PackageReader.AssetMetaBaseName(assetName);
        return Path.Combine(UserAssets, appId, safeName);
    }

    /// <summary>Read-only cache directory for extracted <c>.zip</c> single-file ROMs (<c>device/cache/apps/&lt;id&gt;/rom-cache</c>).</summary>
    public string RomCache(string appId) => Path.Combine(Cache, "apps", CheckId(appId), "rom-cache");

    /// <summary>An app's writable content shared by every profile (<c>GIZLET_SHARED_DIR</c>).</summary>
    public string PrepareSharedDirectory(string appId)
    {
        CheckId(appId);
        // Check each directory before creating its child. A junction or symbolic link
        // must never redirect an app's content into another app or a profile.
        var path = Root;
        foreach (var part in new[] { "device", "shared", appId })
        {
            path = Path.Combine(path, part);
            var directory = Directory.CreateDirectory(path);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0 || directory.LinkTarget is not null)
                throw new GizletException(GizletError.AppDataLink, path);
        }
        return path;
    }

    public string Profile(string profileId) => Path.Combine(Profiles, CheckProfileId(profileId));

    public string ProfileSettings(string profileId) => Path.Combine(Profile(profileId), "settings.json");

    /// <summary>A profile's key and controller mapping, present only while it differs from the defaults.</summary>
    public string ProfileInput(string profileId) => Path.Combine(Profile(profileId), "input.json");

    /// <summary>An app's saves in a profile (<c>GIZLET_SAVE_DIR</c>).</summary>
    public string Saves(string profileId, string appId) => Path.Combine(Profile(profileId), "apps", CheckId(appId));

    static string CheckId(string id) =>
        PackageManifest.IsValidId(id) ? id : throw new ArgumentException($"Not an app id: {id}", nameof(id));

    internal static string CheckProfileId(string id) =>
        id.Length == 12 && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
            ? id
            : throw new ArgumentException($"Not a profile id: {id}", nameof(id));
}
