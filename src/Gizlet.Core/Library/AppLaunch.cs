using System.Text.Json.Nodes;
using Gizlet.Core.Assets;

namespace Gizlet.Core.Library;

/// <summary>How an app starts, as on Gizlet OS: in its folder, with the Gizlet environment.</summary>
public static class AppLaunch
{
    public const string AssetsJsonEnvVar = "GIZLET_ASSETS_JSON";

    /// <summary>
    /// Prepares the app's data folders and returns its environment, including
    /// <c>GIZLET_APP_ID</c>, <c>GIZLET_APP_DIR</c>, <c>GIZLET_SHARED_DIR</c> (all profiles),
    /// <c>GIZLET_SAVE_DIR</c> (its folder in the current profile),
    /// <c>GIZLET_LANG</c> (the resolved profile language), <c>GIZLET_SWAP_AB</c>, <c>GIZLET_PROFILE</c>,
    /// <c>GIZLET_INPUT_CONFIG</c> (when the profile has one), and for Schema 5 asset slots
    /// <c>GIZLET_ASSETS_JSON</c> plus <c>GIZLET_ASSET_&lt;UPPER_SNAKE_NAME&gt;_PATH</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Environment(
        InstalledApp app,
        string profileId,
        DataLayout layout,
        string language,
        string? inputConfig = null,
        IReadOnlyList<BoundAssetEnv>? boundAssets = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(layout);
        var saveDirectory = layout.Saves(profileId, app.Id);
        var sharedDirectory = layout.PrepareSharedDirectory(app.Id);
        Directory.CreateDirectory(saveDirectory);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIZLET_APP_ID"] = app.Id,
            ["GIZLET_APP_DIR"] = app.Directory,
            ["GIZLET_SHARED_DIR"] = sharedDirectory,
            ["GIZLET_SAVE_DIR"] = saveDirectory,
            ["GIZLET_LANG"] = language,
            ["GIZLET_SWAP_AB"] = "0",
            ["GIZLET_PROFILE"] = profileId,
        };
        if (inputConfig is not null) environment["GIZLET_INPUT_CONFIG"] = inputConfig;
        if (boundAssets is { Count: > 0 })
        {
            var array = new JsonArray();
            foreach (var asset in boundAssets)
            {
                array.Add(new JsonObject
                {
                    ["name"] = asset.Name,
                    ["kind"] = asset.Kind,
                    ["mount"] = asset.Mount,
                    ["path"] = asset.Path,
                    ["mode"] = asset.Mode,
                });
                environment[AssetMountService.AssetEnvVarName(asset.Name)] = asset.Path;
            }
            environment[AssetsJsonEnvVar] = array.ToJsonString();
        }
        return environment;
    }

    public static System.Diagnostics.ProcessStartInfo StartInfo(
        InstalledApp app,
        string profileId,
        DataLayout layout,
        string language,
        string? inputConfig = null,
        IReadOnlyList<BoundAssetEnv>? boundAssets = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        var start = new System.Diagnostics.ProcessStartInfo(app.EntryPath) { WorkingDirectory = app.Directory, UseShellExecute = false };
        if (app.Manifest.Entry?.EndsWith(".wasm", StringComparison.Ordinal) == true)
        {
            start.FileName = Path.Combine(AppContext.BaseDirectory, "gizlet-game-host.exe");
            start.WorkingDirectory = AppContext.BaseDirectory;
            start.ArgumentList.Add(app.EntryPath);
        }
        start.Environment.Remove("GIZLET_INPUT_CONFIG");
        start.Environment.Remove(AssetsJsonEnvVar);
        start.Environment.Remove(Sites.GizletSite.MirrorEnvVar);
        start.Environment.Remove(Sites.StunClient.StunServersEnvVar);
        foreach (var (name, value) in Environment(app, profileId, layout, language, inputConfig, boundAssets)) start.Environment[name] = value;
        return start;
    }
}
