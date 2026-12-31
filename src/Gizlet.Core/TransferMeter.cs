using System.Diagnostics;

namespace Gizlet.Core;

/// <summary>Point-in-time transfer progress, throughput, and ETA snapshot for UI rendering.</summary>
public readonly record struct TransferSnapshot(
    long BytesDone,
    long? TotalBytes,
    int ItemIndex,
    int ItemCount,
    string CurrentName,
    double? Fraction,
    int? Percent,
    double? BytesPerSecond,
    TimeSpan? EstimatedRemaining);

/// <summary>
/// Tracks multi-item file transfer progress with a sliding-window throughput estimate and ETA.
/// Supports pausing the transfer clock (for example while waiting on a user conflict dialog)
/// and deterministic clock injection for unit tests.
/// </summary>
public sealed class TransferMeter
{
    /// <summary>Sliding window length over which transfer rate is averaged.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    /// <summary>Minimum active elapsed time before throughput and ETA are surfaced.</summary>
    public static readonly TimeSpan Warmup = TimeSpan.FromMilliseconds(800);

    static readonly TimeSpan MaxEta = TimeSpan.FromDays(99);

    readonly Func<TimeSpan> clock;
    readonly Lock gate = new();
    readonly List<(TimeSpan At, long Bytes)> samples = [];

    TimeSpan startedAt;
    TimeSpan pausedTotal;
    TimeSpan? pausedAt;
    long bytesDone;
    long? totalBytes;
    int itemIndex;
    int completedItems;
    int itemCount;
    string currentName = "";

    public TransferMeter(long? totalBytes = null, int itemCount = 0, Func<TimeSpan>? clock = null)
    {
        this.clock = clock ?? DefaultClock;
        this.totalBytes = totalBytes is >= 0 ? totalBytes : null;
        this.itemCount = Math.Max(0, itemCount);
        startedAt = this.clock();
        samples.Add((TimeSpan.Zero, 0));
    }

    static TimeSpan DefaultClock() => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

    TimeSpan EffectiveElapsedUnlocked()
    {
        var now = clock();
        var activePause = pausedAt is { } paused && now > paused ? now - paused : TimeSpan.Zero;
        var elapsed = now - startedAt - pausedTotal - activePause;
        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    void RecordSampleUnlocked(TimeSpan at, long bytes)
    {
        if (samples.Count > 0 && at <= samples[^1].At)
        {
            samples[^1] = (samples[^1].At, Math.Max(samples[^1].Bytes, bytes));
        }
        else
        {
            samples.Add((at, bytes));
        }
        PruneUnlocked(at);
    }

    void PruneUnlocked(TimeSpan now)
    {
        // Keep the oldest sample inside the window plus one anchor just before it when available,
        // so the denominator spans close to the full window instead of collapsing to the newest tick.
        while (samples.Count > 2 && now - samples[1].At >= Window)
        {
            samples.RemoveAt(0);
        }
    }

    /// <summary>Begins transferring 1-based item <paramref name="index"/> named <paramref name="name"/>.</summary>
    public void BeginItem(int index, string name, int? totalItems = null)
    {
        lock (gate)
        {
            if (totalItems is { } count) itemCount = Math.Max(0, count);
            itemIndex = Math.Max(0, index);
            currentName = name ?? "";
        }
    }

    /// <summary>Marks one item completed (used for zero-byte batch fallback progress).</summary>
    public void CompleteItem()
    {
        lock (gate)
        {
            completedItems++;
            if (itemCount > 0 && completedItems > itemCount) completedItems = itemCount;
        }
    }

    /// <summary>Sets or clears the known total byte count.</summary>
    public void SetTotalBytes(long? total)
    {
        lock (gate)
        {
            totalBytes = total is >= 0 ? total : null;
        }
    }

    /// <summary>Adjusts the known total byte count (for example when a conflicting file is skipped).</summary>
    public void AdjustTotalBytes(long delta)
    {
        lock (gate)
        {
            if (totalBytes is not { } current) return;
            totalBytes = Math.Max(0, current + delta);
        }
    }

    /// <summary>Advances transferred bytes by a non-negative <paramref name="deltaBytes"/>.</summary>
    public void Advance(long deltaBytes)
    {
        if (deltaBytes <= 0) return;
        lock (gate)
        {
            bytesDone += deltaBytes;
            RecordSampleUnlocked(EffectiveElapsedUnlocked(), bytesDone);
        }
    }

    /// <summary>Sets transferred bytes monotonically to at least <paramref name="bytes"/>.</summary>
    public void SetBytesDone(long bytes)
    {
        if (bytes < 0) return;
        lock (gate)
        {
            if (bytes <= bytesDone) return;
            bytesDone = bytes;
            RecordSampleUnlocked(EffectiveElapsedUnlocked(), bytesDone);
        }
    }

    /// <summary>Freezes elapsed time (for example while waiting for user input on a conflict dialog).</summary>
    public void Pause()
    {
        lock (gate)
        {
            pausedAt ??= clock();
        }
    }

    /// <summary>Resumes elapsed time after <see cref="Pause"/>.</summary>
    public void Resume()
    {
        lock (gate)
        {
            if (pausedAt is not { } paused) return;
            var now = clock();
            if (now > paused) pausedTotal += now - paused;
            pausedAt = null;
        }
    }

    /// <summary>Captures an immutable progress, throughput, and ETA snapshot.</summary>
    public TransferSnapshot Snapshot()
    {
        lock (gate)
        {
            var now = EffectiveElapsedUnlocked();
            PruneUnlocked(now);

            var clampedDone = totalBytes is { } total ? Math.Min(bytesDone, total) : bytesDone;
            double? fraction;
            int? percent;
            if (totalBytes is > 0 and { } knownTotal)
            {
                fraction = Math.Clamp((double)clampedDone / knownTotal, 0, 1);
                percent = clampedDone < knownTotal
                    ? Math.Min(99, (int)Math.Floor(fraction.Value * 100))
                    : 100;
            }
            else if (totalBytes == 0 && itemCount > 0)
            {
                fraction = Math.Clamp((double)completedItems / itemCount, 0, 1);
                percent = completedItems < itemCount
                    ? Math.Min(99, (int)Math.Floor(fraction.Value * 100))
                    : 100;
            }
            else
            {
                fraction = null;
                percent = null;
            }

            double? speed = null;
            if (now >= Warmup && samples.Count > 0)
            {
                var anchor = samples[0];
                var dt = (now - anchor.At).TotalSeconds;
                var dBytes = bytesDone - anchor.Bytes;
                if (dt >= Warmup.TotalSeconds && dBytes > 0)
                {
                    speed = dBytes / dt;
                }
            }

            TimeSpan? eta = null;
            if (totalBytes is > 0 and { } targetTotal && clampedDone < targetTotal && speed is > 0 and { } bps)
            {
                var seconds = (targetTotal - clampedDone) / bps;
                if (double.IsFinite(seconds) && seconds >= 0 && seconds <= MaxEta.TotalSeconds)
                {
                    eta = TimeSpan.FromSeconds(seconds);
                }
            }

            return new TransferSnapshot(
                BytesDone: clampedDone,
                TotalBytes: totalBytes,
                ItemIndex: itemIndex,
                ItemCount: itemCount,
                CurrentName: currentName,
                Fraction: fraction,
                Percent: percent,
                BytesPerSecond: speed,
                EstimatedRemaining: eta);
        }
    }
}
