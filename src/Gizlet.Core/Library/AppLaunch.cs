namespace Gizlet.Core.Library;

/// <summary>How an app starts, as on Gizlet OS: in its folder, with the Gizlet environment.</summary>
public static class AppLaunch
{
    /// <summary>
    /// <c>GIZLET_APP_ID</c>, <c>GIZLET_APP_DIR</c>, <c>GIZLET_SAVE_DIR</c> (its folder in the profile),
    /// <c>GIZLET_LANG</c> (the resolved profile language), <c>GIZLET_SWAP_AB</c>, <c>GIZLET_PROFILE</c>, and
    /// <c>GIZLET_INPUT_CONFIG</c> (the profile's key and controller mapping) when the profile has one.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Environment(InstalledApp app, string profileId, string saveDirectory, string language, string? inputConfig = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GIZLET_APP_ID"] = app.Id,
            ["GIZLET_APP_DIR"] = app.Directory,
            ["GIZLET_SAVE_DIR"] = saveDirectory,
            ["GIZLET_LANG"] = language,
            ["GIZLET_SWAP_AB"] = "0",
            ["GIZLET_PROFILE"] = profileId,
        };
        if (inputConfig is not null) environment["GIZLET_INPUT_CONFIG"] = inputConfig;
        return environment;
    }

    public static System.Diagnostics.ProcessStartInfo StartInfo(InstalledApp app, string profileId, string saveDirectory, string language, string? inputConfig = null)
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
        start.Environment.Remove(Sites.GizletSite.MirrorEnvVar);
        foreach (var (name, value) in Environment(app, profileId, saveDirectory, language, inputConfig)) start.Environment[name] = value;
        return start;
    }
}
