using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
using Gizlet.Windows;

namespace Gizlet.FlashHelper;

/// <summary>
/// Writing an image to the confirmed card, for both modes: the disk is identified again and must
/// match what the user confirmed and the rules (<see cref="DiskRules"/>); the image is hashed from
/// the open, write-locked file the write then reads; every volume is locked and dismounted, the
/// open disk checked once more, then the image written and read back.
/// </summary>
static class ImageWrite
{
    public static CardPlan Run(DiskIdentity confirmed, FileStream image, long imageSize, string imageSha256, bool keepData,
        Action<FlashStage> stage, Func<FlashStage, IProgress<(long Done, long Total)>> progress, string? boardSelection = null, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        stage(FlashStage.Checking);
        var disk = Identify(confirmed, [image.Name, AppContext.BaseDirectory], imageSize);
        var checking = progress(FlashStage.Checking);
        CardPlan? erasePlan = null;
        if (keepData)
            CardWriter.CheckImage(image, imageSize, imageSha256, disk.Size, checking, cancellationToken);
        else
            erasePlan = CardWriter.Prepare(image, imageSize, imageSha256, disk.Size, checking, boardSelection, cancellationToken);

        // The checks again, as late as possible: the card may have been swapped while the image was hashed.
        disk = Identify(confirmed, [image.Name, AppContext.BaseDirectory], imageSize);
        cancellationToken.ThrowIfCancellationRequested();
        CardPlan plan;
        AdminFolder? backupFolder = null;
        try
        {
            using (var device = RawDisk.Open(confirmed.DevicePath))
            {
                var ejected = false;
                using (var locked = LockedVolumes.Lock(disk.Volumes, TimeSpan.FromSeconds(10)))
                {
                    plan = WriteAndVerifyOnLockedDisk(
                        device,
                        confirmed,
                        locked.VolumeGuids,
                        image,
                        erasePlan,
                        keepData,
                        stage,
                        progress,
                        boardSelection,
                        ref backupFolder,
                        onBeforeWrite: null,
                        lockSummary: locked.FormatSummary(),
                        log: log,
                        cancellationToken: cancellationToken);
                    if (!keepData)
                    {
                        // Eject while volumes remain locked/dismounted so Windows does not immediately mount
                        // the freshly written partitions and write System Volume Information onto them.
                        ejected = EjectAttempts.Run(() => SameOpenCard(device, confirmed), device.Eject, () => Thread.Sleep(250), attempts: 3) == EjectOutcome.Ejected;
                    }
                }
                if (!ejected)
                {
                    TryUpdateProperties(device);
                }
            }
            if (plan.PreservedBootFiles.Count > 0)
            {
                RestorePreservedBootFiles(confirmed, plan.PreservedBootFiles, [image.Name, AppContext.BaseDirectory], backupFolder);
            }
            return plan;
        }
        finally
        {
            backupFolder?.Dispose();
        }
    }

    /// <summary>
    /// Verifies <paramref name="device"/> against <paramref name="confirmed"/> and <paramref name="lockedVolumeGuids"/>,
    /// clears stale partition objects on a full erase, writes the plan, and reads every written byte back.
    /// </summary>
    public static CardPlan WriteAndVerifyOnLockedDisk(
        RawDisk device,
        DiskIdentity confirmed,
        IReadOnlySet<string> lockedVolumeGuids,
        FileStream image,
        CardPlan? erasePlan,
        bool keepData,
        Action<FlashStage> stage,
        Func<FlashStage, IProgress<(long Done, long Total)>> progress,
        string? boardSelection,
        ref AdminFolder? backupFolder,
        Action? onBeforeWrite,
        string? lockSummary = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        CheckOpenDisk(device, confirmed, lockedVolumeGuids);
        var plan = erasePlan ?? CardUpdate.Prepare(image, device, boardSelection);
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.PreservedBootFiles.Count > 0)
        {
            try
            {
                backupFolder = AdminFolder.CreateBootBackup();
                BootVolumeWriter.SaveRecoveryBackup(backupFolder, plan.PreservedBootFiles);
            }
            catch (Exception e)
            {
                backupFolder?.Dispose();
                backupFolder = null;
                throw new GizletException(GizletError.CardUpdateBootFiles, $"could not save recovery backup before updating: {e.Message}", e);
            }
        }
        int? deleteLayoutError = null;
        // From here a stop would leave a broken card: the write runs to its end.
        try
        {
            onBeforeWrite?.Invoke();
            if (!keepData)
            {
                // Best-effort: remove stale Windows partition objects on the disk before writing the new image.
                // Runs strictly after CheckOpenDisk confirmed the target holds no system partitions.
                deleteLayoutError = device.DeleteDriveLayout();
                if (deleteLayoutError == 0)
                {
                    TryUpdateProperties(device);
                }
            }
            log?.Invoke($"disk {confirmed.Number} ready (keep_data={keepData}): locks=[{lockSummary ?? "unknown"}]{(deleteLayoutError is { } rc ? $", delete_layout={rc}" : "")}");
            stage(FlashStage.Writing);
            CardWriter.Write(plan, image, device, progress(FlashStage.Writing), CancellationToken.None);
            stage(FlashStage.Verifying);
            CardWriter.Verify(plan, image, device, progress(FlashStage.Verifying), CancellationToken.None);
            return plan;
        }
        catch (GizletException e) when (backupFolder is not null)
        {
            backupFolder.Keep();
            throw new GizletException(e.Error, $"{e.Detail} (backup saved at {backupFolder.Path})", e) { Offset = e.Offset };
        }
        catch (Exception e) when (backupFolder is not null)
        {
            backupFolder.Keep();
            var diag = FormatDiagnostics(lockSummary, deleteLayoutError);
            throw new GizletException(GizletError.DiskWriteFailed, $"{FormatWriteError(e)}{diag} (backup saved at {backupFolder.Path})", e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            var diag = FormatDiagnostics(lockSummary, deleteLayoutError);
            throw new GizletException(GizletError.DiskWriteFailed, $"{FormatWriteError(e)}{diag}", e);
        }
    }

    static string FormatDiagnostics(string? lockSummary, int? deleteLayoutError)
    {
        if (string.IsNullOrWhiteSpace(lockSummary) && deleteLayoutError is null) return "";
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(lockSummary)) parts.Add($"locks: {lockSummary}");
        if (deleteLayoutError is { } rc) parts.Add($"delete_layout={rc}");
        return $" [{string.Join("; ", parts)}]";
    }

    public static void RestorePreservedBootFiles(DiskIdentity confirmed, IReadOnlyList<PreservedBootFile> files, IEnumerable<string> protectedPaths, AdminFolder? backupFolder)
    {
        try
        {
            BootVolumeWriter.RestorePreservedBootFiles(confirmed, files, protectedPaths);
        }
        catch (Exception e)
        {
            var names = string.Join(", ", files.Select(f => f.Name));
            backupFolder?.Keep();
            var backupHint = backupFolder is not null ? $" (backup saved at {backupFolder.Path})" : "";
            throw new GizletException(GizletError.CardUpdateBootFilesRestoreFailed, $"{names}: {e.Message}{backupHint}", e);
        }
    }

    public static void TryUpdateProperties(RawDisk device)
    {
        try
        {
            device.UpdateProperties();
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    public static string FormatWriteError(Exception e) =>
        e is System.ComponentModel.Win32Exception w && !w.Message.Contains("Win32 ", StringComparison.Ordinal)
            ? $"{w.Message} (Win32 {w.NativeErrorCode})"
            : e.Message;

    static bool SameOpenCard(RawDisk device, DiskIdentity confirmed) =>
        device.MediaChangeCount() == confirmed.MediaChangeCount
        && DiskEnumerator.ArrivalOf(confirmed.DevicePath) == confirmed.ArrivedAt;

    /// <summary>The disk the user confirmed, read again here; anything different is refused.</summary>
    public static DiskInfo Identify(DiskIdentity confirmed, IEnumerable<string> protectedPaths, long imageBytes, bool volumesLocked = false)
    {
        var disks = DiskEnumerator.List(protectedPaths, queryFileSystemInfo: !volumesLocked);
        var disk = disks.FirstOrDefault(d => d.Number == confirmed.Number);
        var matches = disk is not null && (volumesLocked ? DiskIdentity.Of(disk).SameMedia(confirmed) : DiskIdentity.Of(disk).SameAs(confirmed));
        if (disk is null || !matches) throw new GizletException(GizletError.DiskChanged, $"disk {confirmed.Number}");
        if (DiskRules.Refusal(disk, imageBytes) is { } refusal) throw new GizletException(GizletError.DiskNotEligible, refusal);
        return disk;
    }

    /// <summary>The handle that writes is the one checked: the confirmed device, unchanged, holding no system partition.</summary>
    public static void CheckOpenDisk(RawDisk device, DiskIdentity confirmed, DiskInfo disk) =>
        CheckOpenDisk(device, confirmed, disk.Volumes.Select(v => v.GuidPath).ToHashSet(StringComparer.OrdinalIgnoreCase));

    /// <summary>The handle that writes is the one checked: the confirmed device, unchanged, holding no system partition or unlocked volume.</summary>
    public static void CheckOpenDisk(RawDisk device, DiskIdentity confirmed, IReadOnlySet<string> knownVolumeGuids)
    {
        var facts = DiskEnumerator.Query(device.Handle) ?? throw new GizletException(GizletError.DiskChanged, "not a disk");
        if (facts.Number != confirmed.Number || facts.Size != confirmed.Size || facts.Bus != confirmed.Bus
            || facts.Vendor != confirmed.Vendor || facts.Product != confirmed.Product || facts.Serial != confirmed.Serial
            || device.Length != confirmed.Size)
        {
            throw new GizletException(GizletError.DiskChanged, "another device");
        }
        if (facts.MediaChangeCount is null || facts.MediaChangeCount != confirmed.MediaChangeCount) throw new GizletException(GizletError.DiskChanged, "card taken out or put in");
        // A reader plugged in again may count from scratch: its arrival time moves instead.
        // Checked while the handle is open, so a later reconnect invalidates the handle itself.
        if (confirmed.ArrivedAt is null || DiskEnumerator.ArrivalOf(confirmed.DevicePath) != confirmed.ArrivedAt) throw new GizletException(GizletError.DiskChanged, "reader plugged in again");
        if (!DiskRules.IsSupportedBus(facts.Bus)) throw new GizletException(GizletError.DiskNotEligible, "unsupported bus");
        if (!facts.RemovableMedia) throw new GizletException(GizletError.DiskNotEligible, "fixed disk");
        if (DiskEnumerator.VolumesOf(facts.Number).Any(v => !knownVolumeGuids.Contains(v.GuidPath))) throw new GizletException(GizletError.DiskChanged, "a volume appeared");
        if (DiskEnumerator.HasSystemPartitions(device.Handle)) throw new GizletException(GizletError.DiskNotEligible, "holds an EFI, reserved or recovery partition");
    }
}
