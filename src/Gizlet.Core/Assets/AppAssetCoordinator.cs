using System.Collections.Concurrent;
using Gizlet.Core.Library;

namespace Gizlet.Core.Assets;

/// <summary>
/// Serializes per-app local asset preparation/launch against asset mutations (DLC install/remove,
/// manual bind, archive import, unbind) and guards against concurrent double-launches so:
/// <list type="bullet">
/// <item>Local asset preparation (ROM decompression, file-copy fallback, junction creation) runs off the UI thread.</item>
/// <item>Double-launching while preparation is in progress is suppressed cleanly.</item>
/// <item>Hosted DLC install re-checks <c>isProcessRunning</c> while holding the per-app gate BEFORE
/// detaching any local mount, and restores the mount while keeping the local binding intact if install fails.</item>
/// </list>
/// </summary>
public sealed class AppAssetCoordinator
{
    readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, byte> launching = new(StringComparer.Ordinal);

    SemaphoreSlim GateFor(string appId) => gates.GetOrAdd(appId, static _ => new SemaphoreSlim(1, 1));

    /// <summary>Whether <paramref name="appId"/> is currently preparing local assets or starting up.</summary>
    public bool IsLaunching(string appId) => launching.ContainsKey(appId);

    /// <summary>Whether any app is currently preparing local assets or starting up.</summary>
    public bool AnyLaunching => !launching.IsEmpty;

    /// <summary>Runs an asynchronous asset mutation exclusively for <paramref name="appId"/>.</summary>
    public async Task<T> RunExclusiveAsync<T>(string appId, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        ArgumentNullException.ThrowIfNull(action);
        var gate = GateFor(appId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await action(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Runs an asynchronous asset mutation exclusively for <paramref name="appId"/>.</summary>
    public async Task RunExclusiveAsync(string appId, Func<CancellationToken, Task> action, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        ArgumentNullException.ThrowIfNull(action);
        var gate = GateFor(appId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await action(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Attempts to run a quick synchronous asset mutation without blocking the caller;
    /// throws <see cref="GizletError.AppRunning"/> if a launch or another asset operation holds the app gate.
    /// </summary>
    public T TryRunExclusive<T>(string appId, Func<T> action)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        ArgumentNullException.ThrowIfNull(action);
        var gate = GateFor(appId);
        if (!gate.Wait(0)) throw new GizletException(GizletError.AppRunning, appId);
        try
        {
            return action();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Attempts to run a quick synchronous asset mutation without blocking the caller;
    /// throws <see cref="GizletError.AppRunning"/> if a launch or another asset operation holds the app gate.
    /// </summary>
    public void TryRunExclusive(string appId, Action action)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        ArgumentNullException.ThrowIfNull(action);
        var gate = GateFor(appId);
        if (!gate.Wait(0)) throw new GizletException(GizletError.AppRunning, appId);
        try
        {
            action();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Runs local asset preparation off the calling thread under the per-app gate and invokes
    /// <paramref name="startProcess"/> before releasing the gate so no concurrent DLC install/remove or
    /// unbind can touch mounts once the process has started. Returns <see langword="false"/> if a launch
    /// for <paramref name="app"/> is already in progress or the app is already running.
    /// </summary>
    public async Task<bool> PrepareAndStartAsync(
        InstalledApp app,
        DataLayout layout,
        AssetBindingsStore bindingsStore,
        AssetIndexStore indexStore,
        IAssetMounter mounter,
        Func<string, bool> isProcessRunning,
        Action<IReadOnlyList<BoundAssetEnv>> startProcess,
        Action? onLaunchingChanged = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(bindingsStore);
        ArgumentNullException.ThrowIfNull(indexStore);
        ArgumentNullException.ThrowIfNull(mounter);
        ArgumentNullException.ThrowIfNull(isProcessRunning);
        ArgumentNullException.ThrowIfNull(startProcess);

        if (!launching.TryAdd(app.Id, 0)) return false;
        onLaunchingChanged?.Invoke();
        try
        {
            var gate = GateFor(app.Id);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (isProcessRunning(app.Id)) return false;
                var boundAssets = await Task.Run(
                    () => AssetMountService.PrepareForLaunch(app, layout, bindingsStore, indexStore, mounter, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                if (isProcessRunning(app.Id)) return false;
                startProcess(boundAssets);
                return true;
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            launching.TryRemove(app.Id, out _);
            onLaunchingChanged?.Invoke();
        }
    }

    /// <summary>
    /// Installs a downloaded hosted DLC under the per-app gate: re-checks <paramref name="isProcessRunning"/>
    /// BEFORE detaching any local mount, detaches only the slot's local mount (preserving
    /// <c>asset-bindings.json</c>), invokes <paramref name="installAsset"/>, restores the local mount if
    /// installation fails or is rejected, and clears the ROM cache + local binding ONLY after install succeeds.
    /// </summary>
    public Task InstallHostedDlcAsync(
        InstalledApp app,
        string slotName,
        DataLayout layout,
        AssetBindingsStore bindingsStore,
        IAssetMounter mounter,
        Func<string, bool> isProcessRunning,
        Action<CancellationToken> installAsset,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentException.ThrowIfNullOrEmpty(slotName);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(bindingsStore);
        ArgumentNullException.ThrowIfNull(mounter);
        ArgumentNullException.ThrowIfNull(isProcessRunning);
        ArgumentNullException.ThrowIfNull(installAsset);

        return RunExclusiveAsync(app.Id, ct => Task.Run(() =>
        {
            if (isProcessRunning(app.Id)) throw new GizletException(GizletError.AppRunning, app.Id);
            var detached = AssetMountService.DetachMountForSlot(app.Directory, slotName, mounter);
            try
            {
                installAsset(ct);
            }
            catch
            {
                AssetMountService.RestoreMounts(app.Directory, detached, mounter);
                throw;
            }
            RomCache.ClearSlot(layout, app.Id, slotName);
            bindingsStore.RemoveBinding(app.Id, slotName);
        }, ct), cancellationToken);
    }
}
