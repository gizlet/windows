using Gizlet.Core;
using Gizlet.Core.Assets;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
using Gizlet.Windows;

namespace Gizlet.Launcher.Services;

/// <summary>
/// Manages Schema 5 local asset slots, optional hosted DLCs, custom scan roots, and strictly
/// manual-trigger scanning for the Windows Launcher.
/// <para>
/// STRICT INVARIANT: NEVER starts any background disk scan on startup, drive insertion, or app
/// install. App install only consults the already-saved <c>asset-index.json</c> cache (0 disk
/// traversal); full disk / Steam / TF-card scanning runs ONLY when the user explicitly clicks
/// "Scan Disk / Steam / TF Card".
/// </para>
/// </summary>
sealed class LocalAssetsService
{
    readonly Launcher launcher;
    readonly AssetIndexStore indexStore;
    readonly AssetBindingsStore bindingsStore;
    readonly AssetScanSettingsStore settingsStore;
    readonly AssetRulesStore rulesStore;
    readonly AppAssetCoordinator coordinator = new();
    readonly SemaphoreSlim scanGate = new(1, 1);
    int activeOps;

    public LocalAssetsService(Launcher launcher)
    {
        this.launcher = launcher;
        indexStore = new AssetIndexStore(launcher.Layout.AssetIndex);
        bindingsStore = new AssetBindingsStore(launcher.Layout.AssetBindings);
        settingsStore = new AssetScanSettingsStore(launcher.Layout.AssetScanSettings);
        rulesStore = new AssetRulesStore(launcher.Layout.AssetRules);
    }

    public event EventHandler? Changed;

    public bool Scanning { get; private set; }
    public AssetScanProgress? ScanProgress { get; private set; }
    public AssetScanResult? LastScan { get; private set; }
    public bool IsLaunching(string appId) => coordinator.IsLaunching(appId);
    public bool AnyLaunching => coordinator.AnyLaunching;
    public bool Busy => Scanning || AnyLaunching || Volatile.Read(ref activeOps) > 0;

    public IReadOnlyList<string> CustomRoots => settingsStore.Read().CustomRoots;

    public void AddCustomRoot(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.Length == 2 && char.IsAsciiLetter(full[0]) && full[1] == ':') full += Path.DirectorySeparatorChar;
        if (PathSafety.IsForbiddenPath(full, allowNonSystemDriveRoot: true))
            throw new GizletException(GizletError.SensitivePathForbidden, full);
        if (PathSafety.IsReparsePointOrSymlink(full))
            throw new GizletException(GizletError.PackageLink, full);
        if (!Directory.Exists(full))
            throw new GizletException(GizletError.AssetSlotOffline, full);

        settingsStore.Update(s =>
        {
            if (s.CustomRoots.Contains(full, StringComparer.OrdinalIgnoreCase)) return s;
            return s with { CustomRoots = [.. s.CustomRoots, full] };
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void RemoveCustomRoot(string path)
    {
        settingsStore.Update(s => s with
        {
            CustomRoots = s.CustomRoots.Where(r => !string.Equals(r, path, StringComparison.OrdinalIgnoreCase)).ToList(),
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Reconciles local <c>device/store/asset-rules.json</c> (schema 2) against currently installed
    /// apps (preserving <c>external</c> entries and removing legacy metadata files) and prunes stale
    /// <c>asset-index.json</c> entries for apps that are neither installed nor present in the rules.
    /// 100% offline; performs zero user-storage traversal.
    /// </summary>
    public AssetRulesSyncResult SyncRules()
    {
        var (sync, _, pruned) = ReconcileRulesCore();
        if (sync.Written || sync.RemovedLegacyMetadata || pruned > 0)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        return sync;
    }

    /// <summary>
    /// Returns uninstalled apps whose cached scan matches hit a <c>schema: 2</c> entry in
    /// <c>asset-rules.json</c> with a non-empty <c>repo</c>. Zero network and zero disk traversal.
    /// </summary>
    public IReadOnlyList<MatchedUninstalledAsset> MatchedUninstalled()
    {
        var installedIds = launcher.Library.List().Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        return AssetScanner.FindMatchedUninstalled(rulesStore.Read(), indexStore.Read(), installedIds);
    }

    /// <summary>Notifies listeners that installed apps or cached local-asset matches changed.</summary>
    public void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// User-triggered manual scan across Steam libraries, ready removable drives (TF cards in a card
    /// reader), and user-added custom folders. 100% offline: reconciles local <c>schema: 2</c>
    /// <c>asset-rules.json</c> against installed apps first, prunes stale <c>asset-index.json</c>
    /// entries, compiles <see cref="CompiledRuleTree"/> once, and binds new auto matches without ever
    /// overwriting <c>manual</c> or <c>unpacked</c> bindings.
    /// </summary>
    public async Task<AssetScanResult> ScanManualAsync(IProgress<AssetScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await scanGate.WaitAsync(cancellationToken);
        Scanning = true;
        ScanProgress = null;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            var custom = settingsStore.Read().CustomRoots;
            var removable = WindowsVolumeResolver.EnumerateRemovableDriveRoots();
            var scanRoots = custom.Concat(removable).ToList();
            var steamRoots = WindowsSteamLocator.DiscoverSteamRoots();

            var forward = new Progress<AssetScanProgress>(p =>
            {
                ScanProgress = p;
                progress?.Report(p);
                Changed?.Invoke(this, EventArgs.Empty);
            });

            var result = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (sync, installedApps, _) = ReconcileRulesCore();
                var installedManifests = installedApps.Select(a => a.Manifest).ToList();
                return AssetScanner.ScanManual(
                    scanRoots,
                    steamRoots,
                    sync.Catalog,
                    installedManifests,
                    indexStore,
                    bindingsStore,
                    WindowsVolumeResolver.Instance,
                    forward,
                    cancellationToken);
            }, cancellationToken);

            LastScan = result;
            return result;
        }
        finally
        {
            Scanning = false;
            Changed?.Invoke(this, EventArgs.Empty);
            launcher.RaiseAppsChanged();
            scanGate.Release();
        }
    }

    (AssetRulesSyncResult Sync, IReadOnlyList<InstalledApp> InstalledApps, int Pruned) ReconcileRulesCore()
    {
        var installedApps = launcher.Library.List();
        var sync = rulesStore.SyncLocalRules(installedApps);
        var installedIds = installedApps.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var ruleIds = AssetRulesStore.AppIdsOf(sync.Catalog);
        var pruned = indexStore.PruneStaleApps(installedIds, ruleIds);
        return (sync, installedApps, pruned);
    }

    /// <summary>
    /// Zero-traversal install hook: reads only the already-saved <c>asset-index.json</c> cache and
    /// creates <c>auto</c> bindings for newly installed apps without overwriting <c>manual</c> or
    /// <c>unpacked</c> entries.
    /// </summary>
    public void ApplyCachedMatchesOnInstall(InstalledApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!app.Manifest.IsSplit) return;
        AssetScanner.ApplyCachedMatches(app.Manifest, indexStore.Read(), bindingsStore);
    }

    /// <summary>Resolves all Schema 5 slots for <paramref name="app"/> with zero directory traversal.</summary>
    public IReadOnlyList<ResolvedAssetSlot> ResolveSlots(InstalledApp app) =>
        AssetMountService.ResolveSlots(app, bindingsStore, indexStore);

    public AssetBinding BindManual(InstalledApp app, ManifestAsset slot, string selectedPath)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (launcher.Runner.IsRunning(app.Id)) throw new GizletException(GizletError.AppRunning, app.Id);
        var binding = coordinator.TryRunExclusive(app.Id, () =>
        {
            if (launcher.Runner.IsRunning(app.Id)) throw new GizletException(GizletError.AppRunning, app.Id);
            return AssetMountService.BindManual(app, slot, selectedPath, bindingsStore, WindowsVolumeResolver.Instance);
        });
        Changed?.Invoke(this, EventArgs.Empty);
        launcher.RaiseAppsChanged();
        return binding;
    }

    public async Task<AssetBinding> ImportArchiveAsync(InstalledApp app, ManifestAsset slot, string sourcePath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(slot);
        if (launcher.Runner.IsRunning(app.Id)) throw new GizletException(GizletError.AppRunning, app.Id);
        Interlocked.Increment(ref activeOps);
        try
        {
            var binding = await coordinator.RunExclusiveAsync(app.Id, ct => Task.Run(() =>
            {
                if (launcher.Runner.IsProcessRunning(app.Id)) throw new GizletException(GizletError.AppRunning, app.Id);
                var imported = AssetImport.ImportArchive(launcher.Layout, app.Id, slot, sourcePath, ct);
                bindingsStore.SetBinding(app.Id, slot.Name, imported);
                return imported;
            }, ct), cancellationToken);
            Changed?.Invoke(this, EventArgs.Empty);
            launcher.RaiseAppsChanged();
            return binding;
        }
        finally
        {
            Interlocked.Decrement(ref activeOps);
        }
    }

    public void Unbind(InstalledApp app, string slotName)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (launcher.Runner.IsRunning(app.Id)) throw new GizletException(GizletError.AppRunning, app.Id);
        coordinator.TryRunExclusive(app.Id, () =>
        {
            if (launcher.Runner.IsRunning(app.Id)) throw new GizletException(GizletError.AppRunning, app.Id);
            AssetMountService.Unbind(launcher.Layout, app, slotName, bindingsStore, WindowsAssetMounter.Instance);
        });
        Changed?.Invoke(this, EventArgs.Empty);
        launcher.RaiseAppsChanged();
    }

    /// <summary>
    /// Downloads and installs a single hosted DLC pack for <paramref name="app"/>. If the Store has
    /// already garbage-collected the old version's <c>.gzla</c> (different version/SHA-256 or 404),
    /// throws <see cref="GizletError.AssetVersionOutdated"/> so the UI prompts updating the base app first.
    /// </summary>
    public async Task DownloadDlcAsync(InstalledApp app, ManifestAsset slot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(slot);
        if (!slot.Download) throw new GizletException(GizletError.PackageBadAsset, $"Slot '{slot.Name}' is not hosted.");
        if (launcher.Runner.IsRunning(app.Id)) throw new GizletException(GizletError.AppRunning, app.Id);
        if (app.Origin is not { } origin) throw new GizletException(GizletError.StoreNoPackage, app.Id);

        string? downloaded = null;
        Interlocked.Increment(ref activeOps);
        try
        {
            Core.Store.StoreInstall offer;
            try
            {
                offer = await launcher.Store.InstallForTargetAsync(origin.Repo, app.Manifest.Target, origin.UpdateChannel, cancellationToken);
            }
            catch (GizletException e) when (e.Error == GizletError.StoreNoPackage)
            {
                throw new GizletException(GizletError.AssetVersionOutdated, slot.Name, e);
            }

            var storeAsset = offer.Package?.Assets.FirstOrDefault(a =>
                a.Download
                && string.Equals(a.Name, slot.Name, StringComparison.Ordinal)
                && string.Equals(a.Mount, slot.Mount, StringComparison.Ordinal)
                && a.Size == slot.Size
                && string.Equals(a.Sha256, slot.Sha256, StringComparison.OrdinalIgnoreCase));
            if (storeAsset is null || storeAsset.Url is null)
                throw new GizletException(GizletError.AssetVersionOutdated, slot.Name);

            try
            {
                downloaded = await launcher.Store.DownloadAssetAsync(storeAsset, launcher.Layout.Downloads, progress: null, cancellationToken);
            }
            catch (GizletException e) when (e.Error == GizletError.StoreNoPackage)
            {
                throw new GizletException(GizletError.AssetVersionOutdated, slot.Name, e);
            }

            // Serialize with app launch under the per-app gate: re-check IsProcessRunning BEFORE
            // detaching any local mount, and restore the mount + keep local bindings if install fails.
            await coordinator.InstallHostedDlcAsync(
                app,
                slot.Name,
                launcher.Layout,
                bindingsStore,
                WindowsAssetMounter.Instance,
                launcher.Runner.IsProcessRunning,
                ct => launcher.Library.InstallAsset(app.Id, slot.Name, downloaded, launcher.Runner.IsProcessRunning, ct),
                cancellationToken);
            Changed?.Invoke(this, EventArgs.Empty);
            launcher.RaiseAppsChanged();
        }
        finally
        {
            Interlocked.Decrement(ref activeOps);
            if (downloaded is not null)
            {
                try { File.Delete(downloaded); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public async Task RemoveDlcAsync(InstalledApp app, string slotName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (launcher.Runner.IsRunning(app.Id)) throw new GizletException(GizletError.AppRunning, app.Id);
        Interlocked.Increment(ref activeOps);
        try
        {
            await coordinator.RunExclusiveAsync(
                app.Id,
                ct => Task.Run(() => launcher.Library.RemoveAsset(app.Id, slotName, launcher.Runner.IsProcessRunning), ct),
                cancellationToken);
            Changed?.Invoke(this, EventArgs.Empty);
            launcher.RaiseAppsChanged();
        }
        finally
        {
            Interlocked.Decrement(ref activeOps);
        }
    }

    public Task<bool> PrepareAndStartAsync(
        InstalledApp app,
        Func<string, bool> isProcessRunning,
        Action<IReadOnlyList<BoundAssetEnv>> startProcess,
        Action? onLaunchingChanged = null,
        CancellationToken cancellationToken = default) =>
        coordinator.PrepareAndStartAsync(
            app,
            launcher.Layout,
            bindingsStore,
            indexStore,
            WindowsAssetMounter.Instance,
            isProcessRunning,
            startProcess,
            onLaunchingChanged,
            cancellationToken);

    public static void UnmountForApp(string appDirectory) =>
        AssetMountService.UnmountAllForApp(appDirectory, WindowsAssetMounter.Instance);
}
