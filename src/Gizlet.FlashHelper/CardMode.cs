using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
using Gizlet.Windows;

namespace Gizlet.FlashHelper;

/// <summary>
/// Card mode: one UAC prompt opens a Gizlet OS card for the TF card page until it is ejected. The
/// helper identifies the disk again as for a write, copies gizlet-card.exe into a folder only
/// administrators can write and runs it only when its SHA-256 is the one pinned at build time
/// (<see cref="CardTool.Sha256"/>), as <c>gizlet-card --handle &lt;N&gt; --offset &lt;partition 3&gt; serve</c>:
/// N is an inherited copy of the helper's own handle to the disk it identified and checks, opened by
/// the confirmed reader's device path once, so gizlet-card never opens a card swapped in meanwhile;
/// the card's volumes are locked and dismounted for as long as it runs, and the offset is read from
/// the card's own partition table. Requests from the
/// Launcher are checked (<see cref="CardRelay"/>) and relayed over the same named pipe as writes;
/// paths on this PC are read and written as the signed-in user, never as administrator. A card
/// taken out, put back or swapped stops gizlet-card at once. The same helper writes a system
/// update or a whole image (<c>system</c>, <c>write</c>) before the inbox is staged.
/// </summary>
static class CardMode
{
    static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    public static int Run(string encoded)
    {
        CardHelperRequest request;
        try
        {
            request = CardHelperRequest.Decode(encoded);
        }
        catch (Exception e) when (e is FormatException or JsonException)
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
        var output = new Lines(new StreamWriter(pipe, Utf8NoBom, 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" });
        CardHost host;
        try
        {
            host = CardHost.Start(request, pipe, output);
        }
        catch (GizletException e)
        {
            output.Send(CardRelay.Event("failed", e.Detail, e.Error));
            return 1;
        }
        catch (Exception e)
        {
            output.Send(CardRelay.Event("failed", e.Message, GizletError.DiskNotEligible));
            return 1;
        }
        using (host)
        {
            output.Send(CardRelay.Event("ready"));
            using var input = new StreamReader(pipe, Utf8NoBom, false, 4096, leaveOpen: true);
            host.Serve(input);
        }
        return 0;
    }
}

/// <summary>Lines to the Launcher, from any thread; a closed pipe only ends them.</summary>
sealed class Lines(StreamWriter writer)
{
    readonly Lock gate = new();

    public void Send(string line)
    {
        lock (gate)
        {
            try
            {
                writer.WriteLine(line);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
            }
        }
    }
}

sealed class CardHost : IDisposable
{
    readonly Lines output;
    readonly UserFiles user;
    readonly AdminFolder folder;
    readonly RawDisk disk;
    readonly string tool;
    readonly Lock gate = new();
    readonly AbortSignal aborts = new();
    readonly CardWatchdog cardWatchdog;
    readonly Timer watchdog;
    readonly StringBuilder errors = new();
    DiskIdentity confirmed;
    Process? process;
    LockedVolumes? locks;
    CancellationTokenSource? imageWrite;
    /// <summary>gizlet-card has a request: what an abort stops by ending it. Set and read under <see cref="gate"/>.</summary>
    bool exchanging;
    bool partitionTableDirty;
    int watching;
    volatile bool diskChanged;

    CardHost(DiskIdentity confirmed, Lines output, UserFiles user, AdminFolder folder, RawDisk disk, string tool)
    {
        this.confirmed = confirmed;
        this.output = output;
        this.user = user;
        this.folder = folder;
        this.disk = disk;
        this.tool = tool;
        cardWatchdog = new CardWatchdog(confirmed.MediaChangeCount, confirmed.ArrivedAt);
        watchdog = new Timer(_ => Watch(), null, 1000, 1000);
    }

    public static CardHost Start(CardHelperRequest request, NamedPipeClientStream pipe, Lines output)
    {
        // The Launcher's identity, for the user's files: handed over on a pipe, whichever account approved UAC.
        var user = UserFiles.FromLauncher(pipe.SafePipeHandle, name => output.Send(CardRelay.Event("identify", name)), TimeSpan.FromSeconds(30));
        RawDisk? disk = null;
        AdminFolder? folder = null;
        try
        {
            // The same rules as a write: the confirmed card, a USB, SD or MMC reader's, holding no system volume.
            var info = ImageWrite.Identify(request.Disk, [AppContext.BaseDirectory], 0);
            disk = RawDisk.Open(request.Disk.DevicePath);
            ImageWrite.CheckOpenDisk(disk, request.Disk, info);
            folder = AdminFolder.Create();
            var tool = Path.Combine(folder.Path, CardTool.FileName);
            var shipped = Path.Combine(AppContext.BaseDirectory, CardTool.FileName);
            if (!File.Exists(shipped)) throw new GizletException(GizletError.CardToolMissing, "gizlet-card is not shipped with this build");
            File.Copy(shipped, tool);
            // The copy, which nobody but administrators can change, is what is checked and run.
            using (var check = new FileStream(tool, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!CardTool.Allows(Convert.ToHexStringLower(SHA256.HashData(check)))) throw new GizletException(GizletError.CardToolMissing, "gizlet-card is not the pinned build");
            }
            return new CardHost(request.Disk, output, user, folder, disk, tool);
        }
        catch
        {
            disk?.Dispose();
            folder?.Dispose();
            user.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Answers the Launcher's requests, one at a time, until the pipe closes. An <c>abort</c> stops every
    /// request read before it (<see cref="AbortSignal"/>): the one running, copying files or waiting.
    /// </summary>
    public void Serve(StreamReader input)
    {
        using var queue = new BlockingCollection<(string Line, CancellationToken Stop)>();
        var reader = new Thread(() =>
        {
            try
            {
                while (input.ReadLine() is { } line)
                {
                    // Stopping cannot wait for the request it stops.
                    if (line.Contains("\"abort\"", StringComparison.Ordinal) && IsAbort(line)) Abort();
                    else queue.Add((line, aborts.Token));
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
            }
            finally
            {
                queue.CompleteAdding();
            }
        }) { IsBackground = true };
        reader.Start();
        foreach (var (line, stop) in queue.GetConsumingEnumerable()) Handle(line, stop);
        StopTool();
    }

    static bool IsAbort(string line)
    {
        try
        {
            return CardRelay.Parse(line).Op == "abort";
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Stops what runs and what waits: gizlet-card is ended only while it has a request, so an abort
    /// while the helper copies files leaves the card as gizlet-card's last request left it.
    /// </summary>
    void Abort()
    {
        lock (gate)
        {
            aborts.Abort();
            imageWrite?.Cancel();
            if (exchanging) Kill();
        }
    }

    void Handle(string line, CancellationToken stop)
    {
        CardRelay.Request request;
        try
        {
            request = CardRelay.Parse(line);
        }
        catch (FormatException e)
        {
            output.Send(CardRelay.Error(0, CardToolException.Invalid, e.Message));
            return;
        }
        if (diskChanged)
        {
            output.Send(CardRelay.Error(request.Id, CardToolException.DiskChanged, "the card was taken out or changed"));
            return;
        }
        try
        {
            stop.ThrowIfCancellationRequested();
            if (request.ForTool) Relay(request, stop);
            else Helper(request, stop);
        }
        catch (CardToolException e)
        {
            output.Send(CardRelay.Error(request.Id, e.Code, e.Message, offset: e.Offset));
        }
        catch (GizletException e)
        {
            output.Send(CardRelay.Error(request.Id, CardToolException.Write, e.Detail, e.Error, e.Offset));
        }
        catch (OperationCanceledException)
        {
            output.Send(CardRelay.Error(request.Id, CardToolException.Interrupted, "stopped"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            output.Send(CardRelay.Error(request.Id, diskChanged ? CardToolException.DiskChanged : CardToolException.Io, ImageWrite.FormatWriteError(e)));
        }
    }

    /// <summary>
    /// A gizlet-card request, with every path on this PC swapped for a copy made as the user. Stopped
    /// (<paramref name="stop"/>) while it copies, it never reaches gizlet-card.
    /// </summary>
    void Relay(CardRelay.Request request, CancellationToken stop)
    {
        var body = (JsonObject)request.Body.DeepClone();
        var copies = new List<AdminFolder.Slot>();
        string? exportFrom = null, exportTo = null;
        // Every path built from the request is a slot of the administrators' folder: a plain name, checked to stay in it.
        AdminFolder.Slot Slot(string name)
        {
            if (!InboxNames.IsWindowsName(name)) throw new CardToolException(CardToolException.Invalid, "not a plain file name");
            var slot = folder.NewSlot(name);
            copies.Add(slot);
            return slot;
        }
        IReadOnlyList<string> skipped = [];
        try
        {
            switch (request.Op)
            {
                case "put":
                {
                    var source = request.Text("src")!;
                    var staged = Slot(Path.GetFileName(source)).Path;
                    var copied = user.CopyIn(source, staged, done => output.Send(CardRelay.Progress(request.Id, done, 0, "preparing")), stop);
                    skipped = copied.Skipped;
                    body["src"] = staged;
                    break;
                }
                case "get":
                {
                    exportTo = request.Text("dest")!;
                    var target = exportTo;
                    if (user.AsUser(() => File.Exists(target) || Directory.Exists(target))) throw new CardToolException(CardToolException.Exists, $"{target} exists");
                    exportFrom = Slot(Path.GetFileName(exportTo)).Path;
                    body["dest"] = exportFrom;
                    break;
                }
                case "stage":
                {
                    // Entries without src keep what the card's inbox has: nothing to copy.
                    foreach (var file in body["files"]!.AsArray().OfType<JsonObject>().Where(f => f["src"] is not null))
                    {
                        var name = Nodes.Text(file["name"])!;
                        if (!InboxNames.IsValid(name)) throw new CardToolException(CardToolException.Invalid, "not an inbox name");
                        var staged = Slot(name).Path;
                        try
                        {
                            user.CopyInChecked(Nodes.Text(file["src"])!, staged, Nodes.Number(file["size"])!.Value, Nodes.Text(file["sha256"])!, cancellationToken: stop);
                        }
                        catch (InvalidDataException e)
                        {
                            throw new CardToolException(CardToolException.Checksum, e.Message);
                        }
                        file["src"] = staged;
                    }
                    foreach (var dir in body["dirs"]!.AsArray().OfType<JsonObject>().Where(d => d["src"] is not null))
                    {
                        var name = Nodes.Text(dir["name"])!;
                        if (!InboxNames.IsValid(name)) throw new CardToolException(CardToolException.Invalid, "not an inbox name");
                        var staged = Slot(name).Path;
                        user.CopyIn(Nodes.Text(dir["src"])!, staged, cancellationToken: stop);
                        dir["src"] = staged;
                    }
                    break;
                }
                case "install":
                {
                    // Stage host src files (main .gzl and any host-backed .gzla assets) as the user into the
                    // administrators' folder, checking size & SHA-256 as they are copied; pass inbox and
                    // reuse-only asset entries straight through without touching host files.
                    CardRelay.StageInstallBody(body, (slotName, src, size, sha256) =>
                    {
                        var staged = Slot(slotName).Path;
                        try
                        {
                            user.CopyInChecked(src, staged, size, sha256, cancellationToken: stop);
                        }
                        catch (InvalidDataException e)
                        {
                            throw new CardToolException(CardToolException.Checksum, e.Message);
                        }
                        return staged;
                    });
                    break;
                }
                case "asset_add":
                {
                    CardRelay.StageAssetAddBody(body, (slotName, src, size, sha256) =>
                    {
                        var staged = Slot(slotName).Path;
                        try
                        {
                            user.CopyInChecked(src, staged, size, sha256, cancellationToken: stop);
                        }
                        catch (InvalidDataException e)
                        {
                            throw new CardToolException(CardToolException.Checksum, e.Message);
                        }
                        return staged;
                    });
                    break;
                }
            }
            var answer = Exchange(request.Id, body, stop);
            if (answer["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var success) && success)
            {
                if (exportFrom is not null && exportTo is not null && (File.Exists(exportFrom) || Directory.Exists(exportFrom)))
                {
                    user.CopyOut(exportFrom, exportTo, done => output.Send(CardRelay.Progress(request.Id, done, 0, "copying")), stop);
                }
                // Links the copy as the user left out are skipped as gizlet-card skips them.
                if (skipped.Count > 0 && answer["result"] is JsonObject result)
                {
                    if (result["skipped"] is not JsonArray list)
                    {
                        list = [];
                        result["skipped"] = list;
                    }
                    foreach (var path in skipped) list.Add((JsonNode)new JsonObject { ["path"] = path, ["reason"] = "link" });
                }
            }
            output.Send(answer.ToJsonString());
            if (request.Op == "close") StopTool();
        }
        finally
        {
            foreach (var copy in copies) folder.Remove(copy);
        }
    }

    /// <summary>Sends one request to gizlet-card and relays its progress; returns its result line.</summary>
    JsonObject Exchange(long id, JsonObject body, CancellationToken stop)
    {
        var running = EnsureTool();
        // The card is checked again on each side of every request, so a card swapped in the reader
        // meanwhile gets no further request and its answer is not taken.
        CheckCard();
        // Stopped before it is sent, it is never sent; an abort from then on ends gizlet-card.
        lock (gate)
        {
            stop.ThrowIfCancellationRequested();
            exchanging = true;
        }
        try
        {
            return Send(running, id, body, stop);
        }
        finally
        {
            lock (gate) exchanging = false;
        }
    }

    JsonObject Send(Process running, long id, JsonObject body, CancellationToken stop)
    {
        running.StandardInput.WriteLine(body.ToJsonString());
        running.StandardInput.Flush();
        while (running.StandardOutput.ReadLine() is { } line)
        {
            JsonObject? message;
            try
            {
                message = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }
            if (message is null || Nodes.Number(message["id"]) != id) continue;
            if (message["progress"] is JsonObject) output.Send(message.ToJsonString());
            else if (message["ok"] is not null)
            {
                CheckCard();
                return message;
            }
        }
        Kill();
        stop.ThrowIfCancellationRequested();
        string detail;
        lock (errors) detail = errors.ToString().Trim();
        throw new CardToolException(diskChanged ? CardToolException.DiskChanged : CardToolException.Io, $"gizlet-card stopped {detail}".Trim());
    }

    /// <summary>gizlet-card, started on the card's data partition when it is not running.</summary>
    Process EnsureTool()
    {
        lock (gate)
        {
            if (process is { HasExited: false }) return process;
            process?.Dispose();
            process = null;
            CheckCard();
            HoldVolumes();
            var mbr = new byte[disk.SectorSize];
            disk.Read(0, mbr);
            var offset = CardUpdate.DataOffset(mbr, disk.Length);
            // The disk as opened and checked here, handed down rather than opened again by its path. The
            // copy exists only while gizlet-card starts, under the gate: the helper starts no other process.
            using var inherited = disk.Inheritable();
            var start = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                WorkingDirectory = folder.Path,
            };
            foreach (var argument in CardTool.ServeArguments(inherited.DangerousGetHandle(), offset)) start.ArgumentList.Add(argument);
            var started = Process.Start(start) ?? throw new CardToolException(CardToolException.Io, "gizlet-card did not start");
            started.StandardInput.NewLine = "\n";
            started.StandardInput.AutoFlush = true;
            started.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (errors)
                {
                    errors.AppendLine(e.Data);
                    if (errors.Length > 4096) errors.Remove(0, errors.Length - 4096);
                }
            };
            started.BeginErrorReadLine();
            process = started;
            return started;
        }
    }

    /// <summary>
    /// Locks and dismounts every volume of the card, held while gizlet-card runs or while an image
    /// is written, so no filesystem driver of Windows has its partitions mounted while raw sectors
    /// are written. A volume that cannot be locked or dismounted refuses the request.
    /// </summary>
    void HoldVolumes()
    {
        var current = DiskEnumerator.VolumesOf(confirmed.Number);
        if (locks is null)
        {
            locks = LockedVolumes.Lock(current, TimeSpan.FromSeconds(10));
        }
        else
        {
            locks.LockAdditional(current, TimeSpan.FromSeconds(10));
        }
        CheckCard();
    }

    void ReleaseVolumes()
    {
        locks?.Dispose();
        locks = null;
    }

    /// <summary>
    /// Whether the reader still holds the confirmed card (<see cref="CheckCard"/>), without throwing; false too
    /// when the reader cannot be asked.
    /// </summary>
    bool SameCard()
    {
        try
        {
            CheckCard();
            return true;
        }
        catch (Exception e) when (e is CardToolException or IOException or System.ComponentModel.Win32Exception or ObjectDisposedException)
        {
            diskChanged = true;
            return false;
        }
    }

    /// <summary>The card is the one confirmed, still in the reader.</summary>
    void CheckCard()
    {
        if (diskChanged || DiskEnumerator.ArrivalOf(confirmed.DevicePath) != confirmed.ArrivedAt)
        {
            diskChanged = true;
            Kill();
            throw new CardToolException(CardToolException.DiskChanged, "the card was taken out or changed");
        }
        var (count, error) = disk.QueryMediaChangeCount();
        if (count is null && !CardWatchdog.IsDefiniteMediaLossError(error))
        {
            Thread.Sleep(100);
            if (DiskEnumerator.ArrivalOf(confirmed.DevicePath) != confirmed.ArrivedAt)
            {
                diskChanged = true;
                Kill();
                throw new CardToolException(CardToolException.DiskChanged, "the card was taken out or changed");
            }
            (count, _) = disk.QueryMediaChangeCount();
        }
        if (count != confirmed.MediaChangeCount)
        {
            // gizlet-card stops at once: the watchdog no longer looks once this is set.
            diskChanged = true;
            Kill();
            throw new CardToolException(CardToolException.DiskChanged, "the card was taken out or changed");
        }
    }

    void Watch()
    {
        if (diskChanged || Interlocked.Exchange(ref watching, 1) != 0) return;
        try
        {
            if (diskChanged) return;
            var arrived = DiskEnumerator.ArrivalOf(confirmed.DevicePath);
            if (arrived != confirmed.ArrivedAt)
            {
                TripDiskChanged();
                return;
            }
            // Query via an independent access=0 handle so periodic checks never block on the
            // synchronous write handle during heavy sector I/O.
            var (count, error) = RawDisk.QueryMediaChangeCount(confirmed.DevicePath);
            arrived = DiskEnumerator.ArrivalOf(confirmed.DevicePath);
            if (cardWatchdog.Observe(count, error, arrived)) return;
            TripDiskChanged();
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or ObjectDisposedException)
        {
            TripDiskChanged();
        }
        finally
        {
            Volatile.Write(ref watching, 0);
        }
    }

    void TripDiskChanged()
    {
        // Another card in the same reader must never get this one's writes.
        diskChanged = true;
        lock (gate)
        {
            imageWrite?.Cancel();
            Kill();
        }
        output.Send(CardRelay.Event("disk_changed"));
    }

    /// <summary>The helper's own operations.</summary>
    void Helper(CardRelay.Request request, CancellationToken stop)
    {
        switch (request.Op)
        {
            case "system" or "write":
                StopTool();
                CardPlan writtenPlan;
                using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    lock (gate) imageWrite = cancel;
                    try
                    {
                        var path = request.Text("image_path")!;
                        var size = request.Number("image_size")!.Value;
                        using var image = user.AsUser(() => Images.Open(path, size));
                        writtenPlan = WriteImageOnCard(
                            image,
                            size,
                            request.Text("image_sha256")!,
                            keepData: request.Op == "system",
                            request.Id,
                            request.Text("board_selection"),
                            cancel.Token);
                    }
                    finally
                    {
                        lock (gate) imageWrite = null;
                    }
                }
                var writeResult = new JsonObject();
                if (writtenPlan.UserDataFreeBytes is { } userFree) writeResult["user_data_free_bytes"] = userFree;
                if (writtenPlan.UserDataTotalBytes is { } userTotal) writeResult["user_data_total_bytes"] = userTotal;
                if (writtenPlan.PreservedBootFiles.Count > 0)
                {
                    var restored = new JsonArray();
                    foreach (var file in writtenPlan.PreservedBootFiles) restored.Add((JsonNode)JsonValue.Create(file.Name));
                    writeResult["restored_boot_files"] = restored;
                }
                output.Send(CardRelay.Ok(request.Id, writeResult));
                break;
            case "eject":
                StopTool();
                var ejected = false;
                try
                {
                    lock (gate) HoldVolumes();
                    // A reader busy for a moment refuses the eject: tried again for about two seconds, the card
                    // checked to be the confirmed one before every try, so a card swapped in is never ejected.
                    ejected = EjectAttempts.Run(SameCard, disk.Eject, () => Thread.Sleep(500), attempts: 5) == EjectOutcome.Ejected;
                    if (ejected) partitionTableDirty = false;
                }
                catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or CardToolException)
                {
                }
                finally
                {
                    lock (gate) ReleaseVolumes();
                    if (!ejected && partitionTableDirty && !diskChanged)
                    {
                        ImageWrite.TryUpdateProperties(disk);
                        partitionTableDirty = false;
                    }
                }
                // Not ejected is an error: the Launcher keeps the card open to try again.
                if (!ejected) throw new CardToolException(diskChanged ? CardToolException.DiskChanged : CardToolException.NotEjected, "Windows could not eject the card");
                output.Send(CardRelay.Ok(request.Id, new JsonObject { ["ejected"] = true }));
                break;
        }
    }

    CardPlan WriteImageOnCard(FileStream image, long size, string sha256, bool keepData, long requestId, string? boardSelection, CancellationToken cancellationToken)
    {
        string[] protectedPaths = [image.Name, AppContext.BaseDirectory];
        var checking = new Progress(output, requestId, FlashStage.Checking.ToString().ToLowerInvariant());
        bool volumesLocked;
        lock (gate) volumesLocked = locks is not null;
        var info = ImageWrite.Identify(confirmed, protectedPaths, size, volumesLocked);
        CardPlan? erasePlan = null;
        if (keepData)
            CardWriter.CheckImage(image, size, sha256, info.Size, checking, cancellationToken);
        else
            erasePlan = CardWriter.Prepare(image, size, sha256, info.Size, checking, boardSelection, cancellationToken);

        // The checks again, as late as possible: the card may have been swapped while the image was hashed.
        lock (gate) volumesLocked = locks is not null;
        _ = ImageWrite.Identify(confirmed, protectedPaths, size, volumesLocked);
        cancellationToken.ThrowIfCancellationRequested();

        AdminFolder? backupFolder = null;
        try
        {
            IReadOnlySet<string> lockedGuids;
            string lockSummary;
            lock (gate)
            {
                HoldVolumes();
                lockedGuids = locks!.VolumeGuids;
                lockSummary = locks.FormatSummary();
            }
            var plan = ImageWrite.WriteAndVerifyOnLockedDisk(
                disk,
                confirmed,
                lockedGuids,
                image,
                erasePlan,
                keepData,
                _ => { },
                stage => new Progress(output, requestId, stage.ToString().ToLowerInvariant()),
                boardSelection,
                ref backupFolder,
                onBeforeWrite: () => partitionTableDirty = true,
                lockSummary: lockSummary,
                log: msg => output.Send(CardRelay.Event("log", msg)),
                cancellationToken: cancellationToken);

            if (plan.PreservedBootFiles.Count > 0)
            {
                // Restoring preserved boot files needs Windows to mount GIZLETBOOT briefly.
                lock (gate) ReleaseVolumes();
                ImageWrite.TryUpdateProperties(disk);
                partitionTableDirty = false;
                ImageWrite.RestorePreservedBootFiles(confirmed, plan.PreservedBootFiles, protectedPaths, backupFolder);
                Rebaseline();
            }
            return plan;
        }
        finally
        {
            backupFolder?.Dispose();
        }
    }

    /// <summary>After an image write, the card's volumes are new: the same disk and card, read again.</summary>
    void Rebaseline()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var now = DiskEnumerator.List([AppContext.BaseDirectory]).FirstOrDefault(d => d.Number == confirmed.Number);
            if (now is not null && now.MediaChangeCount == confirmed.MediaChangeCount && now.ArrivedAt == confirmed.ArrivedAt
                && now.Serial == confirmed.Serial && now.Size == confirmed.Size && string.Equals(now.DevicePath, confirmed.DevicePath, StringComparison.OrdinalIgnoreCase))
            {
                confirmed = DiskIdentity.Of(now);
                if (now.Volumes.Count > 0) return;
            }
            Thread.Sleep(250);
        }
    }

    sealed class Progress(Lines output, long id, string name) : IProgress<(long Done, long Total)>
    {
        long last;

        public void Report((long Done, long Total) value)
        {
            var now = Environment.TickCount64;
            if (value.Done < value.Total && now - last < 200) return;
            last = now;
            output.Send(CardRelay.Progress(id, value.Done, value.Total, name));
        }
    }

    /// <summary>Ends gizlet-card: end of input makes it close the filesystem, which sets the valid flag again.</summary>
    void StopTool()
    {
        Process? running;
        lock (gate) running = process;
        if (running is null) return;
        try
        {
            if (!running.HasExited)
            {
                running.StandardInput.Close();
                if (!running.WaitForExit(TimeSpan.FromMinutes(5))) running.Kill();
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
        lock (gate)
        {
            if (process == running) process = null;
        }
        running.Dispose();
    }

    void Kill()
    {
        try
        {
            if (process is { HasExited: false } running) running.Kill();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    public void Dispose()
    {
        watchdog.Dispose();
        StopTool();
        aborts.Dispose();
        lock (gate) ReleaseVolumes();
        if (partitionTableDirty && !diskChanged)
        {
            ImageWrite.TryUpdateProperties(disk);
            partitionTableDirty = false;
        }
        disk.Dispose();
        folder.Dispose();
        user.Dispose();
    }
}
