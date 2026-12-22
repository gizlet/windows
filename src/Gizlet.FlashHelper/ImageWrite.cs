using Gizlet.Core;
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
        Action<FlashStage> stage, Func<FlashStage, IProgress<(long Done, long Total)>> progress, string? boardSelection = null, CancellationToken cancellationToken = default)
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
            using (var locked = LockedVolumes.Lock(disk.Volumes, TimeSpan.FromSeconds(10)))
            using (var device = RawDisk.Open(confirmed.DevicePath))
            {
                CheckOpenDisk(device, confirmed, disk);
                plan = erasePlan ?? CardUpdate.Prepare(image, device, boardSelection);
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
                // From here a stop would leave a broken card: the write runs to its end.
                try
                {
                    stage(FlashStage.Writing);
                    CardWriter.Write(plan, image, device, progress(FlashStage.Writing), CancellationToken.None);
                    stage(FlashStage.Verifying);
                    CardWriter.Verify(plan, image, device, progress(FlashStage.Verifying), CancellationToken.None);
                }
                catch (GizletException e) when (backupFolder is not null)
                {
                    backupFolder.Keep();
                    throw new GizletException(e.Error, $"{e.Detail} (backup saved at {backupFolder.Path})", e) { Offset = e.Offset };
                }
                catch (Exception e) when (backupFolder is not null)
                {
                    backupFolder.Keep();
                    throw new GizletException(GizletError.DiskWriteFailed, $"{e.Message} (backup saved at {backupFolder.Path})", e);
                }
                try
                {
                    device.UpdateProperties();
                }
                catch (System.ComponentModel.Win32Exception)
                {
                }
            }
            if (plan.PreservedBootFiles.Count > 0)
            {
                try
                {
                    BootVolumeWriter.RestorePreservedBootFiles(confirmed, plan.PreservedBootFiles, [image.Name, AppContext.BaseDirectory]);
                }
                catch (Exception e)
                {
                    var names = string.Join(", ", plan.PreservedBootFiles.Select(f => f.Name));
                    backupFolder?.Keep();
                    var backupHint = backupFolder is not null ? $" (backup saved at {backupFolder.Path})" : "";
                    throw new GizletException(GizletError.CardUpdateBootFilesRestoreFailed, $"{names}: {e.Message}{backupHint}", e);
                }
            }
            return plan;
        }
        finally
        {
            backupFolder?.Dispose();
        }
    }

    /// <summary>The disk the user confirmed, read again here; anything different is refused.</summary>
    public static DiskInfo Identify(DiskIdentity confirmed, IEnumerable<string> protectedPaths, long imageBytes)
    {
        var disks = DiskEnumerator.List(protectedPaths);
        var disk = disks.FirstOrDefault(d => d.Number == confirmed.Number);
        if (disk is null || !DiskIdentity.Of(disk).SameAs(confirmed)) throw new GizletException(GizletError.DiskChanged, $"disk {confirmed.Number}");
        if (DiskRules.Refusal(disk, imageBytes) is { } refusal) throw new GizletException(GizletError.DiskNotEligible, refusal);
        return disk;
    }

    /// <summary>The handle that writes is the one checked: the confirmed device, unchanged, holding no system partition.</summary>
    public static void CheckOpenDisk(RawDisk device, DiskIdentity confirmed, DiskInfo disk)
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
        if (!facts.RemovableMedia) throw new GizletException(GizletError.DiskNotEligible, "fixed disk");
        var known = disk.Volumes.Select(v => v.GuidPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (DiskEnumerator.VolumesOf(facts.Number).Any(v => !known.Contains(v.GuidPath))) throw new GizletException(GizletError.DiskChanged, "a volume appeared");
        if (DiskEnumerator.HasSystemPartitions(device.Handle)) throw new GizletException(GizletError.DiskNotEligible, "holds an EFI, reserved or recovery partition");
    }
}
