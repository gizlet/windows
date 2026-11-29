using System.IO.Pipes;
using Gizlet.Core;
using Gizlet.Core.Flash;
using Gizlet.Windows;

namespace Gizlet.FlashHelper;

/// <summary>
/// Writes a Gizlet OS image over a whole card, elevated. The Launcher starts it with one argument,
/// an encoded <see cref="FlashRequest"/>, which it treats as untrusted: the disk is identified
/// again and must match what the user confirmed, must be a USB, SD or MMC disk holding no system
/// volume, no system partition and not the image itself; the image is hashed from the open,
/// write-locked file the write then reads. Progress goes to the Launcher's named pipe, one JSON
/// line each; when the pipe goes away before writing starts, nothing is written. It never touches
/// a filesystem, and it is compiled ahead of time into one executable, so everything it runs is
/// covered by its signature.
/// </summary>
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        FlashRequest request;
        try
        {
            if (args.Length != 1) return 2;
            request = FlashRequest.Decode(args[0]);
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
        {
            return 2;
        }
        using var pipe = FlashPipe.OpenClient(request.Pipe);
        try
        {
            pipe.Connect(10_000);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return 3;
        }
        using var writer = new StreamWriter(pipe, Utf8NoBom) { AutoFlush = true, NewLine = "\n" };
        using var cancel = new CancellationTokenSource();
        using var stopReading = new CancellationTokenSource();
        var report = new Reporter(writer, cancel);
        var watcher = WatchForCancelAsync(pipe, cancel, stopReading.Token);
        try
        {
            new Flasher(request, report).Run(cancel.Token);
            report.Send(new FlashEvent { Stage = FlashStage.Done });
            return 0;
        }
        catch (GizletException e)
        {
            report.Send(new FlashEvent { Stage = FlashStage.Failed, Error = e.Error, Detail = e.Detail });
            return 1;
        }
        catch (OperationCanceledException)
        {
            report.Send(new FlashEvent { Stage = FlashStage.Failed, Detail = "cancelled" });
            return 1;
        }
        catch (Exception e)
        {
            report.Send(new FlashEvent { Stage = FlashStage.Failed, Error = GizletError.DiskWriteFailed, Detail = e.Message });
            return 1;
        }
        finally
        {
            stopReading.Cancel();
            watcher.GetAwaiter().GetResult();
        }
    }

    static readonly System.Text.Encoding Utf8NoBom = new System.Text.UTF8Encoding(false);

    /// <summary>The Launcher writes <c>cancel</c>, or closes the pipe, to stop before the write begins.</summary>
    static async Task WatchForCancelAsync(NamedPipeClientStream pipe, CancellationTokenSource cancel, CancellationToken stopReading)
    {
        try
        {
            using var reader = new StreamReader(pipe, Utf8NoBom, false, 1024, leaveOpen: true);
            while (await reader.ReadLineAsync(stopReading).ConfigureAwait(false) is { } line)
            {
                if (line.Trim() == "cancel") break;
            }
        }
        catch (IOException)
        {
        }
        catch (OperationCanceledException) when (stopReading.IsCancellationRequested)
        {
            return;
        }
        cancel.Cancel();
    }
}

sealed class Reporter(StreamWriter writer, CancellationTokenSource cancel)
{
    readonly Lock gate = new();
    long lastTicks;

    public void Send(FlashEvent flashEvent)
    {
        lock (gate)
        {
            try
            {
                writer.WriteLine(flashEvent.ToLine());
            }
            catch (IOException)
            {
                cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public IProgress<(long Done, long Total)> Progress(FlashStage stage) => new Callback(p =>
    {
        var now = Environment.TickCount64;
        if (p.Done < p.Total && now - Interlocked.Read(ref lastTicks) < 200) return;
        Interlocked.Exchange(ref lastTicks, now);
        Send(new FlashEvent { Stage = stage, Done = p.Done, Total = p.Total });
    });

    sealed class Callback(Action<(long Done, long Total)> action) : IProgress<(long Done, long Total)>
    {
        public void Report((long Done, long Total) value) => action(value);
    }
}

sealed class Flasher(FlashRequest request, Reporter report)
{
    public void Run(CancellationToken cancellationToken)
    {
        report.Send(new FlashEvent { Stage = FlashStage.Checking });
        var image = OpenImage();
        using (image)
        {
            var disk = Identify(image.Name);
            var checking = report.Progress(FlashStage.Checking);
            CardPlan? erasePlan = null;
            if (request.KeepData)
                CardWriter.CheckImage(image, request.ImageSize, request.ImageSha256, disk.Size, checking, cancellationToken);
            else
                erasePlan = CardWriter.Prepare(image, request.ImageSize, request.ImageSha256, disk.Size, checking, cancellationToken);

            // The checks again, as late as possible: the card may have been swapped while the image was hashed.
            disk = Identify(image.Name);
            cancellationToken.ThrowIfCancellationRequested();
            using (var locked = LockedVolumes.Lock(disk.Volumes, TimeSpan.FromSeconds(10)))
            using (var device = RawDisk.Open(request.Disk.DevicePath))
            {
                // The handle that writes is the one checked: the confirmed device, unchanged.
                var facts = DiskEnumerator.Query(device.Handle) ?? throw new GizletException(GizletError.DiskChanged, "not a disk");
                var confirmed = request.Disk;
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
                var lockedVolumes = disk.Volumes.Select(v => v.GuidPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (DiskEnumerator.VolumesOf(facts.Number).Any(v => !lockedVolumes.Contains(v.GuidPath))) throw new GizletException(GizletError.DiskChanged, "a volume appeared");
                if (DiskEnumerator.HasSystemPartitions(device.Handle)) throw new GizletException(GizletError.DiskNotEligible, "holds an EFI, reserved or recovery partition");
                var plan = erasePlan ?? CardUpdate.Prepare(image, device);
                cancellationToken.ThrowIfCancellationRequested();
                // From here a stop would leave a broken card: the write runs to its end.
                CardWriter.Write(plan, image, device, report.Progress(FlashStage.Writing), CancellationToken.None);
                CardWriter.Verify(plan, image, device, report.Progress(FlashStage.Verifying), CancellationToken.None);
                try
                {
                    device.UpdateProperties();
                }
                catch (System.ComponentModel.Win32Exception)
                {
                }
            }
        }
    }

    /// <summary>The image, open so that nothing can change it until the write is done.</summary>
    FileStream OpenImage()
    {
        var path = request.ImagePath;
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) throw new GizletException(GizletError.ImageBadLayout, "image path must be a local file");
        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Attributes.HasFlag(FileAttributes.Directory))
        {
            throw new GizletException(GizletError.ImageBadLayout, "image is not a regular file");
        }
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        if (stream.Length != request.ImageSize)
        {
            stream.Dispose();
            throw new GizletException(GizletError.ImageBadChecksum, "image size changed");
        }
        return stream;
    }

    /// <summary>The disk the user confirmed, read again here; anything different is refused.</summary>
    DiskInfo Identify(string imagePath)
    {
        var disks = DiskEnumerator.List([imagePath, AppContext.BaseDirectory]);
        var disk = disks.FirstOrDefault(d => d.Number == request.Disk.Number);
        if (disk is null || !DiskIdentity.Of(disk).SameAs(request.Disk)) throw new GizletException(GizletError.DiskChanged, $"disk {request.Disk.Number}");
        if (DiskRules.Refusal(disk, request.ImageSize) is { } refusal) throw new GizletException(GizletError.DiskNotEligible, refusal);
        return disk;
    }
}
