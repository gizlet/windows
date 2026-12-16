using System.IO.Compression;
using System.Text;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Assets;

/// <summary>
/// Platform-specific mounter for local asset slots inside <c>&lt;pkg_dir&gt;/&lt;mount&gt;</c>.
/// Implementations MUST never delete or modify source files/directories on unbind, update, or uninstall.
/// </summary>
public interface IAssetMounter
{
    void MountDirectory(string mountPath, string sourceDirectory);
    void MountFile(string mountPath, string sourceFile, out bool isCopy);
    void UnmountDirectory(string mountPath);
    void UnmountFile(string mountPath, bool wasCopy);
}

/// <summary>
/// Cross-platform fallback mounter (used by Core unit tests on macOS/Linux). Uses symlinks for
/// directories and symlinks with read-only copy fallback for single files, and unlinks without
/// ever touching source paths.
/// </summary>
public sealed class DefaultAssetMounter : IAssetMounter
{
    public static DefaultAssetMounter Instance { get; } = new();

    public void MountDirectory(string mountPath, string sourceDirectory)
    {
        EnsureParent(mountPath);
        if (Directory.Exists(mountPath))
        {
            if (!PathSafety.IsReparsePointOrSymlink(mountPath))
                throw new GizletException(GizletError.PackageBadAsset, $"Mount path already exists as a real directory: {mountPath}");
            Directory.Delete(mountPath, recursive: false);
        }
        else if (File.Exists(mountPath))
        {
            if (!PathSafety.IsReparsePointOrSymlink(mountPath))
                throw new GizletException(GizletError.PackageBadAsset, $"Mount path already exists as a real file: {mountPath}");
            File.Delete(mountPath);
        }
        Directory.CreateSymbolicLink(mountPath, sourceDirectory);
    }

    public void MountFile(string mountPath, string sourceFile, out bool isCopy)
    {
        EnsureParent(mountPath);
        if (File.Exists(mountPath))
        {
            if (PathSafety.IsReparsePointOrSymlink(mountPath))
            {
                File.Delete(mountPath);
            }
            else
            {
                var attrs = File.GetAttributes(mountPath);
                if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(mountPath, attrs & ~FileAttributes.ReadOnly);
                File.Delete(mountPath);
            }
        }
        else if (Directory.Exists(mountPath))
        {
            throw new GizletException(GizletError.PackageBadAsset, $"Mount path already exists as a directory: {mountPath}");
        }

        try
        {
            File.CreateSymbolicLink(mountPath, sourceFile);
            isCopy = false;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            File.Copy(sourceFile, mountPath, overwrite: true);
            try { File.SetAttributes(mountPath, File.GetAttributes(mountPath) | FileAttributes.ReadOnly); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            isCopy = true;
        }
    }

    public void UnmountDirectory(string mountPath)
    {
        if (!Directory.Exists(mountPath)) return;
        if (!PathSafety.IsReparsePointOrSymlink(mountPath)) return;
        Directory.Delete(mountPath, recursive: false);
    }

    public void UnmountFile(string mountPath, bool wasCopy)
    {
        if (!File.Exists(mountPath)) return;
        if (PathSafety.IsReparsePointOrSymlink(mountPath))
        {
            File.Delete(mountPath);
            return;
        }
        if (wasCopy)
        {
            var attrs = File.GetAttributes(mountPath);
            if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(mountPath, attrs & ~FileAttributes.ReadOnly);
            File.Delete(mountPath);
        }
    }

    static void EnsureParent(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
    }
}

/// <summary>
/// Resolves Schema 5 asset slot states (0 disk traversal), manages manual bindings and safe unbinding,
/// prepares read-only ROM cache + local mounts at launch time, and formats launch environment entries.
/// </summary>
public static class AssetMountService
{
    internal sealed record LocalMountRecord(string SlotName, string Mount, string Kind, bool IsCopy, string SourcePath);
    sealed record LocalMountsState(List<LocalMountRecord> Mounts);

    /// <summary>
    /// Converts a manifest asset slot name (e.g. <c>hd-textures</c>, <c>bgm.hq</c>) into its
    /// environment variable name <c>GIZLET_ASSET_&lt;UPPER_SNAKE_NAME&gt;_PATH</c>.
    /// </summary>
    public static string AssetEnvVarName(string slotName)
    {
        ArgumentException.ThrowIfNullOrEmpty(slotName);
        var sb = new StringBuilder(slotName.Length + 20);
        sb.Append("GIZLET_ASSET_");
        foreach (var c in slotName)
        {
            sb.Append(c is '-' or '.' ? '_' : char.ToUpperInvariant(c));
        }
        sb.Append("_PATH");
        return sb.ToString();
    }

    /// <summary>
    /// Resolves every slot declared by <paramref name="app"/> with zero directory traversal: inspects
    /// installed hosted packs (<c>.gizlet/assets/*.CHECKSUMS</c>), persisted <c>asset-bindings.json</c>,
    /// and cached <c>asset-index.json</c> (performing only direct path existence checks).
    /// </summary>
    public static IReadOnlyList<ResolvedAssetSlot> ResolveSlots(
        InstalledApp app,
        AssetBindingsStore bindingsStore,
        AssetIndexStore indexStore)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(bindingsStore);
        ArgumentNullException.ThrowIfNull(indexStore);

        if (!app.Manifest.IsSplit) return [];
        var installedHosted = app.InstalledHostedAssets();
        var bindings = bindingsStore.ForApp(app.Id);
        var index = indexStore.Read();
        var results = new List<ResolvedAssetSlot>(app.Manifest.Assets.Count);

        foreach (var slot in app.Manifest.Assets)
        {
            if (slot.Download && installedHosted.Contains(slot.Name))
            {
                var eff = slot.Mount.Length > 0 ? PackagePath.Resolve(app.Directory, slot.Mount) : app.Directory;
                results.Add(new ResolvedAssetSlot(slot, AssetSlotStatus.Hosted, Binding: null, EffectivePath: eff));
                continue;
            }

            if (bindings.TryGetValue(slot.Name, out var binding))
            {
                if (AssetBindingMode.IsUnbound(binding.Mode))
                {
                    results.Add(new ResolvedAssetSlot(slot, AssetSlotStatus.Missing, Binding: null, EffectivePath: null));
                    continue;
                }
                if (!string.IsNullOrEmpty(binding.Path))
                {
                    var online = IsTargetOnline(slot.IsFile, binding.Path);
                    var status = online
                        ? binding.Mode switch
                        {
                            AssetBindingMode.Manual => AssetSlotStatus.Manual,
                            AssetBindingMode.Unpacked => AssetSlotStatus.Unpacked,
                            _ => AssetSlotStatus.Auto,
                        }
                        : AssetSlotStatus.Offline;
                    results.Add(new ResolvedAssetSlot(slot, status, binding, binding.Path));
                    continue;
                }
            }

            var cached = AssetScanner.FindBestCachedMatch(index, app.Id, slot);
            if (cached is { } hit)
            {
                var online = IsTargetOnline(slot.IsFile, hit.Match.Path);
                var synthetic = new AssetBinding
                {
                    Mode = AssetBindingMode.Auto,
                    Kind = slot.Kind,
                    Volume = hit.VolumeKey,
                    Path = hit.Match.Path,
                    ZipEntry = hit.Match.ZipEntry,
                };
                results.Add(new ResolvedAssetSlot(
                    slot,
                    online ? AssetSlotStatus.Auto : AssetSlotStatus.Offline,
                    synthetic,
                    hit.Match.Path));
                continue;
            }

            results.Add(new ResolvedAssetSlot(slot, AssetSlotStatus.Missing, Binding: null, EffectivePath: null));
        }

        return results;
    }

    /// <summary>
    /// Manually binds <paramref name="slot"/> to a user-selected directory or file (including a
    /// single-ROM <c>.zip</c>), rejecting forbidden sensitive paths and symlinks/reparse points.
    /// </summary>
    public static AssetBinding BindManual(
        InstalledApp app,
        ManifestAsset slot,
        string selectedPath,
        AssetBindingsStore bindingsStore,
        IVolumeResolver? volumeResolver = null,
        string? zipEntry = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentException.ThrowIfNullOrWhiteSpace(selectedPath);
        ArgumentNullException.ThrowIfNull(bindingsStore);

        if (PathSafety.IsForbiddenPath(selectedPath, allowNonSystemDriveRoot: false))
            throw new GizletException(GizletError.SensitivePathForbidden, selectedPath);

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedPath));
        if (PathSafety.IsReparsePointOrSymlink(full))
            throw new GizletException(GizletError.PackageLink, full);

        string? resolvedZipEntry = zipEntry;
        if (slot.IsFile)
        {
            if (!File.Exists(full))
                throw new GizletException(GizletError.AssetSlotOffline, full);

            var targetsZipDirectly = slot.Detect.Any(r => r.Extensions?.Contains(".zip", StringComparer.OrdinalIgnoreCase) == true);
            if (!targetsZipDirectly
                && string.Equals(Path.GetExtension(full), ".zip", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrEmpty(resolvedZipEntry))
            {
                resolvedZipEntry = PickSingleZipRomEntry(full, slot);
            }
        }
        else
        {
            if (!Directory.Exists(full))
                throw new GizletException(GizletError.AssetSlotOffline, full);
        }

        var (volKey, _) = (volumeResolver ?? PathVolumeResolver.Instance).Resolve(full);
        var binding = new AssetBinding
        {
            Mode = AssetBindingMode.Manual,
            Kind = slot.Kind,
            Volume = volKey,
            Path = full,
            ZipEntry = resolvedZipEntry,
        };
        bindingsStore.SetBinding(app.Id, slot.Name, binding);
        return binding;
    }

    /// <summary>
    /// Unbinds a local asset slot: safely unlinks any mounted junction/symlink/cache copy under
    /// <c>&lt;pkg_dir&gt;</c>, records an explicit <c>unbound</c> state in <c>asset-bindings.json</c>
    /// (unless <paramref name="suppressAuto"/> is <see langword="false"/>) so cached
    /// <c>asset-index.json</c> matches do not immediately re-bind it, and (only for <c>unpacked</c>
    /// bindings) cleans <c>device/user-assets/&lt;id&gt;/&lt;name&gt;</c>. Never deletes or modifies
    /// external source disk files.
    /// </summary>
    public static void Unbind(
        DataLayout layout,
        InstalledApp app,
        string slotName,
        AssetBindingsStore bindingsStore,
        IAssetMounter mounter,
        bool deleteUnpackedFiles = true,
        bool suppressAuto = true)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(bindingsStore);
        ArgumentNullException.ThrowIfNull(mounter);

        var existingBindings = bindingsStore.ForApp(app.Id);
        existingBindings.TryGetValue(slotName, out var existing);

        var tracked = ReadMounts(app.Directory);
        var remaining = new List<LocalMountRecord>(tracked.Count);
        foreach (var rec in tracked)
        {
            if (string.Equals(rec.SlotName, slotName, StringComparison.Ordinal))
            {
                SafeUnmountRecord(app.Directory, rec, mounter);
            }
            else
            {
                remaining.Add(rec);
            }
        }
        WriteMounts(app.Directory, remaining);

        RomCache.ClearSlot(layout, app.Id, slotName);
        if (suppressAuto)
        {
            var slotKind = app.Manifest.Assets.FirstOrDefault(a => string.Equals(a.Name, slotName, StringComparison.Ordinal))?.Kind
                ?? existing?.Kind
                ?? AssetKind.Dir;
            bindingsStore.SetBinding(app.Id, slotName, new AssetBinding
            {
                Mode = AssetBindingMode.Unbound,
                Kind = slotKind,
                Path = "",
            });
        }
        else
        {
            bindingsStore.RemoveBinding(app.Id, slotName);
        }

        if (deleteUnpackedFiles && string.Equals(existing?.Mode, AssetBindingMode.Unpacked, StringComparison.Ordinal))
        {
            AssetImport.DeleteUnpackedAsset(layout, app.Id, slotName);
        }
    }

    /// <summary>
    /// Safely unmounts all tracked local junctions/symlinks/cache copies created inside
    /// <paramref name="appDirectory"/> without ever touching source files on disk.
    /// </summary>
    public static void UnmountAllForApp(string appDirectory, IAssetMounter mounter)
    {
        ArgumentNullException.ThrowIfNull(mounter);
        if (!Directory.Exists(appDirectory)) return;
        var tracked = ReadMounts(appDirectory);
        foreach (var rec in tracked) SafeUnmountRecord(appDirectory, rec, mounter);
        WriteMounts(appDirectory, []);
    }

    internal static List<LocalMountRecord> DetachMountForSlot(string appDirectory, string slotName, IAssetMounter mounter)
    {
        var tracked = ReadMounts(appDirectory);
        var detached = new List<LocalMountRecord>();
        var remaining = new List<LocalMountRecord>(tracked.Count);
        foreach (var rec in tracked)
        {
            if (string.Equals(rec.SlotName, slotName, StringComparison.Ordinal))
            {
                SafeUnmountRecord(appDirectory, rec, mounter);
                detached.Add(rec);
            }
            else
            {
                remaining.Add(rec);
            }
        }
        if (detached.Count > 0) WriteMounts(appDirectory, remaining);
        return detached;
    }

    internal static void RestoreMounts(string appDirectory, List<LocalMountRecord> detached, IAssetMounter mounter)
    {
        if (detached.Count == 0) return;
        var tracked = ReadMounts(appDirectory);
        var restoredAny = false;
        foreach (var rec in detached)
        {
            if (string.IsNullOrEmpty(rec.Mount) || !PackagePath.IsValid(rec.Mount)) continue;
            if (PathSafety.IsForbiddenPath(rec.SourcePath, allowNonSystemDriveRoot: false)
                || PathSafety.IsReparsePointOrSymlink(rec.SourcePath))
            {
                continue;
            }
            var isFile = string.Equals(rec.Kind, AssetKind.File, StringComparison.Ordinal);
            if (!(isFile ? File.Exists(rec.SourcePath) : Directory.Exists(rec.SourcePath))) continue;
            try
            {
                var mountPath = PackagePath.Resolve(appDirectory, rec.Mount);
                if (isFile)
                {
                    mounter.MountFile(mountPath, rec.SourcePath, out var isCopy);
                    tracked.Add(rec with { IsCopy = isCopy });
                }
                else
                {
                    mounter.MountDirectory(mountPath, rec.SourcePath);
                    tracked.Add(rec);
                }
                restoredAny = true;
            }
            catch (Exception e) when (e is GizletException or IOException or UnauthorizedAccessException)
            {
            }
        }
        if (restoredAny) WriteMounts(appDirectory, tracked);
    }

    /// <summary>
    /// Validates required slots, unpacks any <c>.zip</c> ROM entries to the read-only ROM cache,
    /// mounts local slots into <c>&lt;pkg_dir&gt;/&lt;mount&gt;</c> when <c>mount</c> is non-empty, and returns
    /// the active slot list to export as <c>GIZLET_ASSETS_JSON</c> and <c>GIZLET_ASSET_*_PATH</c>.
    /// </summary>
    public static IReadOnlyList<BoundAssetEnv> PrepareForLaunch(
        InstalledApp app,
        DataLayout layout,
        AssetBindingsStore bindingsStore,
        AssetIndexStore indexStore,
        IAssetMounter mounter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(bindingsStore);
        ArgumentNullException.ThrowIfNull(indexStore);
        ArgumentNullException.ThrowIfNull(mounter);

        if (!app.Manifest.IsSplit) return [];

        var resolved = ResolveSlots(app, bindingsStore, indexStore);
        foreach (var item in resolved)
        {
            if (!item.Slot.Required) continue;
            if (item.Status == AssetSlotStatus.Missing)
                throw new GizletException(GizletError.AssetSlotMissing, item.Slot.Name);
            if (item.Status == AssetSlotStatus.Offline)
                throw new GizletException(GizletError.AssetSlotOffline, item.Slot.Name);
        }

        var prevMounts = ReadMounts(app.Directory);
        var prevBySlot = prevMounts.ToDictionary(m => m.SlotName, StringComparer.Ordinal);
        var nextMounts = new List<LocalMountRecord>();
        var activeSlots = new HashSet<string>(StringComparer.Ordinal);
        var envList = new List<BoundAssetEnv>(resolved.Count);
        var mountedThisAttempt = new List<(LocalMountRecord NewRec, LocalMountRecord? ReplacedPrev, bool WasExistingSame)>();

        try
        {
            foreach (var item in resolved)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!item.IsReady) continue;

                var slot = item.Slot;
                if (item.Status == AssetSlotStatus.Hosted)
                {
                    var hostedPath = slot.Mount.Length > 0 ? PackagePath.Resolve(app.Directory, slot.Mount) : app.Directory;
                    envList.Add(new BoundAssetEnv(slot.Name, slot.Kind, slot.Mount, hostedPath, AssetBindingMode.Hosted));
                    continue;
                }

                var binding = item.Binding!;
                if (PathSafety.IsForbiddenPath(binding.Path, allowNonSystemDriveRoot: false))
                    throw new GizletException(GizletError.SensitivePathForbidden, binding.Path);
                if (PathSafety.IsReparsePointOrSymlink(binding.Path))
                    throw new GizletException(GizletError.PackageLink, binding.Path);

                var resolvedSource = slot.IsFile && !string.IsNullOrEmpty(binding.ZipEntry)
                    ? RomCache.PrepareZipEntry(layout, app.Id, slot.Name, binding.Path, binding.ZipEntry, cancellationToken)
                    : binding.Path;

                string effectivePath;
                if (slot.Mount.Length > 0)
                {
                    var mountPath = PackagePath.Resolve(app.Directory, slot.Mount);
                    var isCopy = false;
                    var hasPrev = prevBySlot.TryGetValue(slot.Name, out var oldRec);
                    var replacedPrev = hasPrev
                        && (!string.Equals(oldRec!.Mount, slot.Mount, StringComparison.Ordinal)
                            || !string.Equals(oldRec.SourcePath, resolvedSource, StringComparison.OrdinalIgnoreCase));
                    if (replacedPrev)
                    {
                        SafeUnmountRecord(app.Directory, oldRec!, mounter);
                    }

                    if (slot.IsFile)
                    {
                        mounter.MountFile(mountPath, resolvedSource, out isCopy);
                    }
                    else
                    {
                        mounter.MountDirectory(mountPath, resolvedSource);
                    }
                    var newRec = new LocalMountRecord(slot.Name, slot.Mount, slot.Kind, isCopy, resolvedSource);
                    mountedThisAttempt.Add((newRec, replacedPrev ? oldRec : null, hasPrev && !replacedPrev));
                    nextMounts.Add(newRec);
                    activeSlots.Add(slot.Name);
                    effectivePath = mountPath;
                }
                else
                {
                    effectivePath = resolvedSource;
                }

                envList.Add(new BoundAssetEnv(slot.Name, slot.Kind, slot.Mount, effectivePath, binding.Mode));
            }
        }
        catch
        {
            // Roll back any fresh or replaced mounts created before the failure so no orphan mounts remain.
            var restoredPrev = new List<LocalMountRecord>();
            var droppedPrevSlots = new HashSet<string>(StringComparer.Ordinal);
            for (var i = mountedThisAttempt.Count - 1; i >= 0; i--)
            {
                var (newRec, replacedPrev, wasExistingSame) = mountedThisAttempt[i];
                if (wasExistingSame) continue;
                SafeUnmountRecord(app.Directory, newRec, mounter);
                if (replacedPrev is not null)
                {
                    droppedPrevSlots.Add(replacedPrev.SlotName);
                    restoredPrev.Add(replacedPrev);
                }
            }
            if (droppedPrevSlots.Count > 0)
            {
                WriteMounts(app.Directory, prevMounts.Where(m => !droppedPrevSlots.Contains(m.SlotName)).ToList());
                RestoreMounts(app.Directory, restoredPrev, mounter);
            }
            throw;
        }

        // Unmount any stale mounts from previously bound slots that are no longer locally mounted.
        foreach (var oldRec in prevMounts)
        {
            if (!activeSlots.Contains(oldRec.SlotName))
            {
                SafeUnmountRecord(app.Directory, oldRec, mounter);
            }
        }
        WriteMounts(app.Directory, nextMounts);
        return envList;
    }

    static bool IsTargetOnline(bool isFile, string path)
    {
        if (PathSafety.IsForbiddenPath(path, allowNonSystemDriveRoot: false)) return false;
        if (!(isFile ? File.Exists(path) : Directory.Exists(path))) return false;
        return !PathSafety.IsReparsePointOrSymlink(path);
    }

    static string PickSingleZipRomEntry(string zipPath, ManifestAsset slot)
    {
        var allowedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in slot.Detect)
        {
            if (rule.Extensions is null) continue;
            foreach (var e in rule.Extensions) allowedExts.Add(e.ToLowerInvariant());
        }

        try
        {
            using var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, Encoding.UTF8);
            ZipArchiveEntry? found = null;
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue;
                var mode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (mode == 0xA000) throw new GizletException(GizletError.PackageLink, entry.FullName);
                if (entry.IsEncrypted) throw new GizletException(GizletError.PackageEncrypted, entry.FullName);
                var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                if (ext == ".zip") throw new GizletException(GizletError.PackageBadAsset, "Nested .zip archives are not supported.");
                if (allowedExts.Count > 0 && !allowedExts.Contains(ext)) continue;
                if (entry.Length <= 0 || entry.Length > RomCache.MaxCachedRomBytes)
                    throw new GizletException(GizletError.PackageTooLarge, $"Zip entry '{entry.FullName}' exceeds 64 MiB limit.");
                if (found is not null)
                    throw new GizletException(GizletError.PackageBadAsset, "Zip archive contains multiple matching files.");
                found = entry;
            }
            if (found is null)
                throw new GizletException(GizletError.PackageBadAsset, "Zip archive does not contain a matching ROM entry.");
            return found.FullName;
        }
        catch (InvalidDataException e)
        {
            throw new GizletException(GizletError.PackageUnreadable, e.Message, e);
        }
    }

    static string MountsFilePath(string appDirectory) => Path.Combine(appDirectory, ".gizlet", "local-mounts.json");

    static List<LocalMountRecord> ReadMounts(string appDirectory)
    {
        var state = JsonFile.Read<LocalMountsState>(MountsFilePath(appDirectory));
        return state?.Mounts ?? [];
    }

    static void WriteMounts(string appDirectory, List<LocalMountRecord> mounts)
    {
        var path = MountsFilePath(appDirectory);
        if (mounts.Count == 0)
        {
            if (File.Exists(path))
            {
                try { File.Delete(path); } catch (IOException) { }
            }
            return;
        }
        JsonFile.Write(path, new LocalMountsState(mounts));
    }

    static void SafeUnmountRecord(string appDirectory, LocalMountRecord rec, IAssetMounter mounter)
    {
        if (string.IsNullOrEmpty(rec.Mount) || !PackagePath.IsValid(rec.Mount)) return;
        string mountPath;
        try
        {
            mountPath = PackagePath.Resolve(appDirectory, rec.Mount);
        }
        catch (GizletException)
        {
            return;
        }
        try
        {
            if (string.Equals(rec.Kind, AssetKind.File, StringComparison.Ordinal))
                mounter.UnmountFile(mountPath, rec.IsCopy);
            else
                mounter.UnmountDirectory(mountPath);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
