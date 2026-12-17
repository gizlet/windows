using Gizlet.Core.Packages;

namespace Gizlet.Core;

/// <summary>
/// Where the Launcher keeps its data. <c>device/</c> is shared by every profile on this Windows
/// account: installed apps, Store records, caches and downloads. <c>profiles/&lt;id&gt;/</c> is one
/// profile's own: its settings and favourites, and each app's saves in <c>apps/&lt;app-id&gt;/</c>.
/// </summary>
public sealed class DataLayout(string root)
{
    public static DataLayout Default { get; } = new(
        Environment.GetEnvironmentVariable("GIZLET_PREFIX") is { Length: > 0 } prefix
            ? prefix
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gizlet"));

    public string Root { get; } = Path.GetFullPath(root);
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
    /// <summary>Cached <c>GET /api/v1/asset-rules.json</c> snapshot, stored outside every app directory.</summary>
    public string AssetRulesCache => Path.Combine(Store, "asset-rules.json");
    /// <summary>HTTP ETag metadata for <see cref="AssetRulesCache"/>.</summary>
    public string AssetRulesMeta => Path.Combine(Store, "asset-rules.meta.json");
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
