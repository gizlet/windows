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
/// a filesystem itself, and it is compiled ahead of time into one executable, so everything it runs
/// is covered by its signature. With <c>--card</c> it opens a card for the TF card page instead
/// (<see cref="CardMode"/>), running only the pinned gizlet-card.
/// </summary>
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == Core.Card.CardHelperRequest.Argument) return CardMode.Run(args[1]);
        if (args.Length == 2 && args[0] == Core.Lan.LanHelperRequest.Argument) return LanMode.Run(args[1]);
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
            report.Send(new FlashEvent { Stage = FlashStage.Failed, Error = e.Error, Detail = e.Detail, Offset = e.Offset });
            return 1;
        }
        catch (OperationCanceledException)
        {
            report.Send(new FlashEvent { Stage = FlashStage.Failed, Detail = "cancelled" });
            return 1;
        }
        catch (Exception e)
        {
            report.Send(new FlashEvent { Stage = FlashStage.Failed, Error = GizletError.DiskWriteFailed, Detail = ImageWrite.FormatWriteError(e) });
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
        using var image = OpenImage();
        ImageWrite.Run(request.Disk, image, request.ImageSize, request.ImageSha256, request.KeepData,
            stage =>
            {
                if (stage == FlashStage.Checking) report.Send(new FlashEvent { Stage = stage });
            },
            report.Progress, request.BoardSelection, cancellationToken);
    }

    /// <summary>The image, open so that nothing can change it until the write is done.</summary>
    FileStream OpenImage() => Images.Open(request.ImagePath, request.ImageSize);
}

static class Images
{
    /// <summary>A local image file, open and denying writes, of the size the Launcher named.</summary>
    public static FileStream Open(string path, long size)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) throw new GizletException(GizletError.ImageBadLayout, "image path must be a local file");
        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Attributes.HasFlag(FileAttributes.Directory))
        {
            throw new GizletException(GizletError.ImageBadLayout, "image is not a regular file");
        }
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        if (stream.Length != size)
        {
            stream.Dispose();
            throw new GizletException(GizletError.ImageBadChecksum, "image size changed");
        }
        return stream;
    }
}
