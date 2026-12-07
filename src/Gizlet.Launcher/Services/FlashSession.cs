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

    bool writing;

    /// <summary>A card is being written: Launcher updates wait, and closing the window only hides it.</summary>
    /// <summary>A card is being written, or the open card's files are being copied or deleted.</summary>
    public bool Busy => writing || CardWriting || Card is { Session.Busy: true };

    /// <summary>The TF card page is writing an open card.</summary>
    public bool CardWriting { get; set; }

    /// <summary>The card open on the TF card page, closed with the Launcher; its unwritten changes are in its session.</summary>
    public OpenCard? Card { get; set; }

    /// <summary>
    /// Updates downloaded for the open card's changes (full paths), kept while a change names them. They
    /// outlive the TF card page, which is built again for another language, theme or profile.
    /// </summary>
    public HashSet<string> CardDownloads { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The board chosen on the TF card page for a card whose kernel has not said which handheld it is in,
    /// kept with the card's changes when the page is built again; it applies to that card only.
    /// </summary>
    public (CardDisk Card, string Board)? ChosenBoard { get; set; }

    /// <summary>The services confirmed on the TF card page, each for its exact package, for as long as the Launcher runs.</summary>
    public Core.Card.ServiceConsent Consent { get; } = new();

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

    /// <summary>
    /// For every downloaded image of the newest release, that release's Runtime and Launcher update
    /// for cards too (images downloaded by an earlier version lack it).
    /// </summary>
    public async Task EnsureSystemAsync()
    {
        foreach (var (board, image) in Cached)
        {
            if (!Releases.TryGetValue(board, out var release) || release.Tag != image.Tag || Images.CachedSystem(board, image.Tag) is not null) continue;
            try
            {
                await Images.DownloadSystemAsync(release);
            }
            catch (Exception e)
            {
                App.Log(new InvalidOperationException($"Could not download the system update of {board} {image.Tag}.", e));
            }
        }
        ReleaseChanged?.Invoke(this, EventArgs.Empty);
    }

    readonly Dictionary<string, IReadOnlyList<string>?> modelLists = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each downloaded image's board and the models its system may replace, each image read once.</summary>
    Dictionary<string, IReadOnlyList<string>?> BoardModels()
    {
        lock (modelLists)
        {
            return Cached.ToDictionary(pair => pair.Key, pair =>
            {
                if (!modelLists.TryGetValue(pair.Value.Path, out var models)) modelLists[pair.Value.Path] = models = UpdateModels.Read(pair.Value.Path);
                return models;
            }, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// The newest downloaded image that may update a card whose kernel reported <paramref name="machineModel"/>:
    /// the one whose update models list it, or else only <paramref name="chosenBoard"/>, a board the person chose
    /// among <see cref="BoardChoices"/>. The helper checks the models again before it writes.
    /// </summary>
    public (string Board, CardImage Image)? ImageFor(string? machineModel, string? chosenBoard) =>
        UpdateModels.Pick(BoardModels(), machineModel, chosenBoard) is { } board && Cached.TryGetValue(board, out var image) ? (board, image) : null;

    /// <summary>The boards to choose from for a card whose image <see cref="ImageFor"/> cannot tell by itself.</summary>
    public IReadOnlyList<string> BoardChoices(string? machineModel) => UpdateModels.Choices(BoardModels(), machineModel);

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
        writing = true;
        try
        {
            var (helper, pinned) = await PinnedHelperAsync(cancellationToken);
            using var held = pinned;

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
            writing = false;
        }
    }

    /// <summary>
    /// The helper beside the Launcher, open and denying writes, renames and deletes until it has
    /// connected (the file checked is the file elevated), once it is the one this build shipped.
    /// </summary>
    static async Task<(string Path, FileStream Pinned)> PinnedHelperAsync(CancellationToken cancellationToken)
    {
        var helper = Path.Combine(AppContext.BaseDirectory, HelperName);
        if (!File.Exists(helper)) throw new FileNotFoundException(helper);
        var pinned = new FileStream(helper, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(pinned, cancellationToken));
            var publisher = await Task.Run(() => Authenticode.SamePublisherAsSelf(helper), cancellationToken);
            if (!HelperTrust.Allows(publisher, Launcher.HelperSha256, actual, Launcher.Packaged)) throw new InvalidOperationException(S.HelperUntrusted);
            return (helper, pinned);
        }
        catch
        {
            await pinned.DisposeAsync();
            throw;
        }
    }

    static async Task HandOverAsync(string? name, uint helper)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await UserFiles.HandOverAsync(name ?? "", helper, timeout.Token);
        }
        catch (Exception e)
        {
            App.Log(new InvalidOperationException("Could not hand the card helper this user's identity.", e));
        }
    }

    /// <summary>
    /// Opens a Gizlet OS card for the TF card page: the helper is started once through UAC in card
    /// mode with the card's identity, checks it with the rules for a write, and runs the pinned
    /// gizlet-card on its data partition until the card is ejected or the Launcher closes.
    /// </summary>
    public static async Task<OpenCard> OpenCardAsync(CardDisk disk, Action asking, CancellationToken cancellationToken)
    {
        var (helper, pinned) = await PinnedHelperAsync(cancellationToken);
        var pipeName = Core.Card.CardHelperRequest.PipePrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var request = new Core.Card.CardHelperRequest { Disk = DiskIdentity.Of(disk.Disk), Pipe = pipeName, Language = S.Language };
        var pipe = FlashPipe.CreateServer(pipeName);
        Process? process = null;
        try
        {
            asking();
            try
            {
                process = Process.Start(new ProcessStartInfo(helper, $"{Core.Card.CardHelperRequest.Argument} {request.Encode()}") { UseShellExecute = true, Verb = "runas" })
                    ?? throw new GizletException(GizletError.DiskWriteFailed, "helper did not start");
            }
            catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
            {
                throw new OperationCanceledException(S.PermissionDenied, e);
            }
            App.Log("Card helper: started; waiting for connection.");
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    await pipe.WaitForConnectionAsync(connect.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException(S.HelperConnectionTimeout);
                }
            }
            await pinned.DisposeAsync();
            if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != (uint)process.Id)
            {
                throw new GizletException(GizletError.DiskWriteFailed, "another process answered on the pipe");
            }
            var reader = new StreamReader(pipe, new System.Text.UTF8Encoding(false), false, 4096, leaveOpen: true);
            var writer = new StreamWriter(pipe, new System.Text.UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            OpenCard? opened = null;
            var helperId = (uint)process.Id;
            // Given to the client before it reads, so the helper's one "ready" cannot go by unseen.
            void OnEvent(System.Text.Json.Nodes.JsonObject line)
            {
                switch (Core.Card.Nodes.Text(line["event"]))
                {
                    case "identify":
                        // The helper acts as this Launcher's user for the user's files: it asks on a pipe of its own.
                        _ = HandOverAsync(Core.Card.Nodes.Text(line["detail"]), helperId);
                        break;
                    case "ready":
                        ready.TrySetResult();
                        break;
                    case "failed":
                        var error = Enum.TryParse<GizletError>(Core.Card.Nodes.Text(line["error"]), out var parsed) ? parsed : GizletError.DiskNotEligible;
                        ready.TrySetException(new GizletException(error, Core.Card.Nodes.Text(line["detail"]) ?? ""));
                        break;
                    case "disk_changed":
                        App.Log("Card helper: the card was taken out or changed.");
                        opened?.RaiseDiskChanged();
                        break;
                }
            }
            var cardClient = new Core.Card.CardClient(reader, writer, OnEvent);
            _ = cardClient.Ended.ContinueWith(_ => ready.TrySetException(new Core.Card.CardToolException(Core.Card.CardToolException.Closed, "the card helper stopped")), TaskScheduler.Default);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            App.Log($"Card helper: disk {disk.Disk.Number} open.");
            var running = process;
            process = null;
            opened = new OpenCard(disk, cardClient, () =>
            {
                pipe.Dispose();
                running.Dispose();
            });
            return opened;
        }
        catch
        {
            await pinned.DisposeAsync();
            await pipe.DisposeAsync();
            process?.Dispose();
            throw;
        }
    }
}
