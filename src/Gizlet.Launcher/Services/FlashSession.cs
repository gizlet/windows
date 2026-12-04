using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Gizlet.Core;
using Gizlet.Core.Flash;
using Gizlet.Core.Signing;
using Gizlet.Windows;

namespace Gizlet.Launcher.Services;

/// <summary>
/// Writing a card from the unelevated Launcher: lists the card readers, prepares the image, then
/// starts the helper through UAC, once it is the one this build shipped (<see cref="HelperTrust"/>),
/// with what the user confirmed and follows its progress over a named pipe. The helper decides for
/// itself whether the write may go ahead.
/// </summary>
sealed class FlashSession
{
    public const string HelperName = "Gizlet.FlashHelper.exe";
    const int ErrorCancelled = 1223;

    readonly Launcher launcher;
    readonly SshPublicKey releaseKey = SshPublicKey.Parse(OsImages.ReleaseKey);
    readonly SemaphoreSlim releaseCheckLock = new(1, 1);
    CancellationTokenSource? releaseCheckCts;
    int releaseGeneration;
    bool releaseCheckStarted;

    public FlashSession(Launcher launcher)
    {
        this.launcher = launcher;
        Images = CreateImages();
    }

    OsImages CreateImages() => new(launcher.Http, releaseKey, launcher.Layout.Images, launcher.Site);

    public bool Busy { get; private set; }

    public OsImages Images { get; private set; }

    public IReadOnlyDictionary<string, OsRelease> Releases { get; private set; } = new Dictionary<string, OsRelease>();
    IReadOnlyDictionary<string, CardImage>? cached;
    public IReadOnlyDictionary<string, CardImage> Cached => cached ??= Images.CachedImages();
    public HashSet<string> Downloading { get; } = [];
    public Dictionary<string, string> Errors { get; } = [];
    public DateTimeOffset? CheckedAt { get; private set; }
    public bool CheckingRelease { get; private set; }
    public bool ReleaseCheckFailed { get; private set; }
    public event EventHandler? ReleaseChanged;

    public void ResetForSiteChange()
    {
        releaseGeneration++;
        Images = CreateImages();
        releaseCheckCts?.Cancel();
        Releases = new Dictionary<string, OsRelease>();
        CheckedAt = null;
        ReleaseCheckFailed = false;
        CheckingRelease = false;
        ReleaseChanged?.Invoke(this, EventArgs.Empty);
        if (releaseCheckStarted) _ = CheckReleaseAsync(forceAfterReset: true);
    }

    public Task CheckReleaseAsync() => CheckReleaseAsync(forceAfterReset: false);

    async Task CheckReleaseAsync(bool forceAfterReset)
    {
        releaseCheckStarted = true;
        var targetGeneration = releaseGeneration;
        if (forceAfterReset) await releaseCheckLock.WaitAsync();
        else if (!await releaseCheckLock.WaitAsync(0)) return;
        CancellationTokenSource? timeout = null;
        try
        {
            if (targetGeneration != releaseGeneration) return;
            var images = Images;
            CheckingRelease = true;
            ReleaseChanged?.Invoke(this, EventArgs.Empty);
            timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            releaseCheckCts = timeout;
            var latest = await images.LatestImagesAsync(timeout.Token);
            if (targetGeneration != releaseGeneration) return;
            Releases = latest;
            CheckedAt = DateTimeOffset.Now;
            ReleaseCheckFailed = false;
        }
        catch (OperationCanceledException) when (targetGeneration != releaseGeneration)
        {
        }
        catch (Exception error)
        {
            if (targetGeneration != releaseGeneration) return;
            ReleaseCheckFailed = true;
            App.Log(new InvalidOperationException("Could not check for Gizlet OS updates.", error));
        }
        finally
        {
            if (timeout is not null)
            {
                if (ReferenceEquals(releaseCheckCts, timeout)) releaseCheckCts = null;
                timeout.Dispose();
            }
            if (targetGeneration == releaseGeneration) CheckingRelease = false;
            ReleaseChanged?.Invoke(this, EventArgs.Empty);
            releaseCheckLock.Release();
        }
    }

    public bool HasDownload(string board) => Releases.TryGetValue(board, out var release)
        && (!Cached.TryGetValue(board, out var local) || Version.Parse(release.Tag[1..]) > Version.Parse(local.Tag![1..]));

    public async Task DownloadAsync(string board)
    {
        if (!HasDownload(board) || !Downloading.Add(board)) return;
        var images = Images;
        var release = Releases[board];
        Errors.Remove(board);
        ReleaseChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            await images.DownloadAsync(release);
            cached = Images.CachedImages();
        }
        catch (Exception error)
        {
            Errors[board] = S.Error(error);
            App.Log(error);
        }
        finally
        {
            Downloading.Remove(board);
            ReleaseChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Card readers: USB, SD and MMC disks that hold no system volume, smallest first.</summary>
    public static Task<IReadOnlyList<DiskInfo>> CardsAsync() => Task.Run<IReadOnlyList<DiskInfo>>(() =>
        DiskEnumerator.List([AppContext.BaseDirectory, DataLayout.Default.Root])
            .Where(d => DiskRules.Refusal(d) is null)
            .OrderBy(d => d.Size)
            .ThenBy(d => d.Number)
            .ToList());

    /// <summary>
    /// Writes and verifies <paramref name="image"/> on <paramref name="confirmed"/>.
    /// Updates and closing the window wait for the helper to finish.
    /// </summary>
    public async Task WriteAsync(DiskIdentity confirmed, CardImage image, bool keepData, Action<FlashEvent> progress, Action asking, CancellationToken cancellationToken)
    {
        if (Busy) throw new InvalidOperationException("busy");
        Busy = true;
        try
        {
            var helper = Path.Combine(AppContext.BaseDirectory, HelperName);
            if (!File.Exists(helper)) throw new FileNotFoundException(helper);
            // Held open, denying writes, renames and deletes, until the helper has connected: the
            // file checked is the file elevated.
            using var pinned = new FileStream(helper, FileMode.Open, FileAccess.Read, FileShare.Read);
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(pinned, cancellationToken));
            var publisher = await Task.Run(() => Authenticode.SamePublisherAsSelf(helper), cancellationToken);
            if (!HelperTrust.Allows(publisher, Launcher.HelperSha256, actual, Launcher.Packaged)) throw new InvalidOperationException(S.HelperUntrusted);

            var pipeName = "gizlet-flash-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
            var request = new FlashRequest
            {
                Schema = keepData ? 2 : 1,
                KeepData = keepData,
                Disk = confirmed,
                ImagePath = image.Path,
                ImageSize = image.Size,
                ImageSha256 = image.Sha256,
                Pipe = pipeName,
                Language = S.Language,
            };
            await using var pipe = FlashPipe.CreateServer(pipeName);
            asking();
            Process process;
            try
            {
                process = Process.Start(new ProcessStartInfo(helper, request.Encode()) { UseShellExecute = true, Verb = "runas" })
                    ?? throw new GizletException(GizletError.DiskWriteFailed, "helper did not start");
            }
            catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
            {
                throw new OperationCanceledException(S.PermissionDenied, e);
            }
            using (process)
            {
                App.Log("Flash helper: started; waiting for connection.");
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connect.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await pipe.WaitForConnectionAsync(connect.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    App.Log("Flash helper: did not connect within 30 seconds.");
                    throw new InvalidOperationException(S.HelperConnectionTimeout);
                }
                // Only the helper this Launcher started may report: its process, whoever it runs as.
                if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != (uint)process.Id)
                {
                    throw new GizletException(GizletError.DiskWriteFailed, "another process answered on the pipe");
                }
                App.Log("Flash helper: connected.");
                using var reader = new StreamReader(pipe, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                await using var stop = cancellationToken.Register(() =>
                {
                    try
                    {
                        writer.WriteLine("cancel");
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException)
                    {
                    }
                });
                FlashEvent? last = null;
                while (await reader.ReadLineAsync(CancellationToken.None) is { } line)
                {
                    if (FlashEvent.FromLine(line) is not { } flashEvent) continue;
                    if (last?.Stage != flashEvent.Stage) App.Log($"Flash helper: {flashEvent.Stage}.");
                    last = flashEvent;
                    progress(flashEvent);
                    if (flashEvent.Stage is FlashStage.Done or FlashStage.Failed) break;
                }
                await process.WaitForExitAsync(CancellationToken.None);
                switch (last)
                {
                    case { Stage: FlashStage.Done } when process.ExitCode == 0:
                        break;
                    case { Stage: FlashStage.Failed, Error: { } error }:
                        throw new GizletException(error, last.Detail ?? "");
                    case { Stage: FlashStage.Failed }:
                        throw new OperationCanceledException(S.NothingWritten);
                    default:
                        throw new GizletException(GizletError.DiskWriteFailed, $"helper exited with {process.ExitCode}");
                }
            }
        }
        finally
        {
            Busy = false;
        }
    }

}
