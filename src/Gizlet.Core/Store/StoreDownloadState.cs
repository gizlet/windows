namespace Gizlet.Core.Store;

/// <summary>Lifecycle stage of an active Store or handheld package download.</summary>
public enum StoreDownloadStage
{
    /// <summary>Querying the Store API for the package offer or inspecting cache state.</summary>
    Preparing,
    /// <summary>Streaming package (.gzl) and/or companion asset (.gzla) bytes from the Store.</summary>
    Downloading,
    /// <summary>Verifying SHA-256 checksums and archive manifest integrity locally.</summary>
    Verifying,
    /// <summary>Downloading and verifying missing shared runtimes required by a handheld package.</summary>
    PrefetchingRuntimes,
    /// <summary>Unpacking and swapping a desktop package into the local library.</summary>
    Installing,
    /// <summary>Cancellation has been requested and in-flight I/O is winding down.</summary>
    Cancelling,
}

/// <summary>Immutable point-in-time stage and transfer snapshot for UI rendering.</summary>
public readonly record struct StoreDownloadSnapshot(
    StoreDownloadStage Stage,
    TransferSnapshot Transfer,
    string? DetailName = null);

/// <summary>
/// Thread-safe state machine coordinating a Store or handheld download across preparation,
/// byte streaming (<see cref="TransferMeter"/>), local archive verification, shared-runtime
/// prefetching, installation, and cancellation.
/// </summary>
public sealed class StoreDownloadTracker(Func<TimeSpan>? clock = null)
{
    readonly Lock gate = new();
    StoreDownloadStage stage = StoreDownloadStage.Preparing;
    TransferMeter? meter;
    double? verifyFraction;
    string? detailName;

    public StoreDownloadStage Stage
    {
        get
        {
            lock (gate) return stage;
        }
    }

    public void BeginPreparing(string? detailName = null)
    {
        lock (gate)
        {
            stage = StoreDownloadStage.Preparing;
            meter = null;
            verifyFraction = null;
            this.detailName = detailName;
        }
    }

    public void BeginDownloading(long? totalBytes, int itemCount = 1, string? currentName = null)
    {
        lock (gate)
        {
            stage = StoreDownloadStage.Downloading;
            verifyFraction = null;
            detailName = currentName;
            var count = Math.Max(0, itemCount);
            meter = new TransferMeter(totalBytes, count, clock);
            if (count > 1) meter.BeginItem(1, currentName ?? "", count);
            else if (currentName is not null) meter.BeginItem(0, currentName, count);
        }
    }

    public void BeginItem(int index, string name, int? totalItems = null)
    {
        lock (gate)
        {
            detailName = name;
            if (meter is null) return;
            var effectiveCount = totalItems ?? meter.Snapshot().ItemCount;
            meter.BeginItem(effectiveCount > 1 ? index : 0, name, totalItems);
        }
    }

    public void SetTotalBytes(long? total)
    {
        lock (gate)
        {
            meter?.SetTotalBytes(total);
        }
    }

    public void AddTotalBytes(long deltaBytes)
    {
        if (deltaBytes == 0) return;
        lock (gate)
        {
            meter?.AdjustTotalBytes(deltaBytes);
        }
    }

    public void AdvanceBytes(long deltaBytes)
    {
        if (deltaBytes <= 0) return;
        lock (gate)
        {
            meter?.Advance(deltaBytes);
        }
    }

    public void BeginVerifying(string? detailName = null)
    {
        lock (gate)
        {
            stage = StoreDownloadStage.Verifying;
            meter = null;
            verifyFraction = 0;
            this.detailName = detailName;
        }
    }

    public void ReportVerifyProgress(double fraction)
    {
        if (!double.IsFinite(fraction)) return;
        var clamped = Math.Clamp(fraction, 0, 1);
        lock (gate)
        {
            if (stage != StoreDownloadStage.Verifying) return;
            verifyFraction = verifyFraction is { } current ? Math.Max(current, clamped) : clamped;
        }
    }

    public void BeginPrefetchingRuntimes(long? totalBytes, int runtimeCount, string? runtimeName = null)
    {
        lock (gate)
        {
            stage = StoreDownloadStage.PrefetchingRuntimes;
            verifyFraction = null;
            detailName = runtimeName;
            var count = Math.Max(0, runtimeCount);
            meter = new TransferMeter(totalBytes, count, clock);
            if (count > 1) meter.BeginItem(1, runtimeName ?? "", count);
            else if (runtimeName is not null) meter.BeginItem(0, runtimeName, count);
        }
    }

    public void BeginInstalling(string? detailName = null)
    {
        lock (gate)
        {
            stage = StoreDownloadStage.Installing;
            meter = null;
            verifyFraction = null;
            this.detailName = detailName;
        }
    }

    public void MarkCancelling()
    {
        lock (gate)
        {
            stage = StoreDownloadStage.Cancelling;
            meter = null;
            verifyFraction = null;
        }
    }

    public StoreDownloadSnapshot Snapshot()
    {
        lock (gate)
        {
            if (meter is not null)
            {
                return new StoreDownloadSnapshot(stage, meter.Snapshot(), detailName);
            }
            if (stage == StoreDownloadStage.Verifying && verifyFraction is { } vf)
            {
                var pct = vf >= 1.0 ? 100 : Math.Min(99, (int)Math.Floor(vf * 100));
                return new StoreDownloadSnapshot(
                    stage,
                    new TransferSnapshot(
                        BytesDone: 0,
                        TotalBytes: null,
                        ItemIndex: 0,
                        ItemCount: 0,
                        CurrentName: detailName ?? "",
                        Fraction: vf,
                        Percent: pct,
                        BytesPerSecond: null,
                        EstimatedRemaining: null),
                    detailName);
            }
            return new StoreDownloadSnapshot(
                stage,
                new TransferSnapshot(
                    BytesDone: 0,
                    TotalBytes: null,
                    ItemIndex: 0,
                    ItemCount: 0,
                    CurrentName: detailName ?? "",
                    Fraction: null,
                    Percent: null,
                    BytesPerSecond: null,
                    EstimatedRemaining: null),
                detailName);
        }
    }
}

/// <summary>Pure exception classification helpers for Store and handheld downloads.</summary>
public static class StoreDownloadErrors
{
    /// <summary>True only when the caller's own cancellation token requested cancellation.</summary>
    public static bool IsUserCancelled(Exception error, CancellationToken userToken)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error is OperationCanceledException && userToken.IsCancellationRequested;
    }

    /// <summary>True when a download or Store request timed out rather than being cancelled by the user.</summary>
    public static bool IsTimeout(Exception error, CancellationToken userToken)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error is GizletException { Error: GizletError.DownloadTimedOut }
            || error is TimeoutException
            || (error is OperationCanceledException && !userToken.IsCancellationRequested);
    }
}
