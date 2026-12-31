namespace Gizlet.Core.Tests;

public class TransferMeterTests
{
    [Fact]
    public void WarmupSuppressesSpeedAndEtaThenComputesAccurateRate()
    {
        var now = TimeSpan.Zero;
        var meter = new TransferMeter(totalBytes: 10_000, itemCount: 2, clock: () => now);
        meter.BeginItem(1, "alpha.bin");

        now = TimeSpan.FromMilliseconds(500);
        meter.Advance(2_500);
        var early = meter.Snapshot();
        Assert.Equal(2_500, early.BytesDone);
        Assert.Equal(10_000, early.TotalBytes);
        Assert.Equal(25, early.Percent);
        Assert.Null(early.BytesPerSecond);
        Assert.Null(early.EstimatedRemaining);

        now = TimeSpan.FromSeconds(1);
        meter.Advance(2_500);
        var steady = meter.Snapshot();
        Assert.Equal(5_000, steady.BytesDone);
        Assert.Equal(50, steady.Percent);
        Assert.NotNull(steady.BytesPerSecond);
        Assert.InRange(steady.BytesPerSecond!.Value, 4_999, 5_001);
        Assert.NotNull(steady.EstimatedRemaining);
        Assert.InRange(steady.EstimatedRemaining!.Value.TotalSeconds, 0.99, 1.01);
    }

    [Fact]
    public void SlidingWindowTracksRecentThroughputChanges()
    {
        var now = TimeSpan.Zero;
        var meter = new TransferMeter(totalBytes: 100_000, itemCount: 1, clock: () => now);

        // Initial slow phase: 1 KB/s for 6 seconds.
        for (var s = 1; s <= 6; s++)
        {
            now = TimeSpan.FromSeconds(s);
            meter.Advance(1_000);
        }
        var slow = meter.Snapshot();
        Assert.NotNull(slow.BytesPerSecond);
        Assert.InRange(slow.BytesPerSecond!.Value, 950, 1_050);

        // Speed ramps up to 10 KB/s for 6 seconds; window should shed the old 1 KB/s phase.
        for (var s = 7; s <= 12; s++)
        {
            now = TimeSpan.FromSeconds(s);
            meter.Advance(10_000);
        }
        var fast = meter.Snapshot();
        Assert.NotNull(fast.BytesPerSecond);
        Assert.InRange(fast.BytesPerSecond!.Value, 9_500, 10_500);
    }

    [Fact]
    public void PauseAndResumeExcludeDialogWaitTimeFromSpeedAndEta()
    {
        var now = TimeSpan.Zero;
        var meter = new TransferMeter(totalBytes: 10_000, itemCount: 2, clock: () => now);

        now = TimeSpan.FromSeconds(1);
        meter.Advance(2_000);

        // User takes 60 seconds to answer a conflict prompt.
        meter.Pause();
        now = TimeSpan.FromSeconds(61);
        var whilePaused = meter.Snapshot();
        Assert.NotNull(whilePaused.BytesPerSecond);
        Assert.InRange(whilePaused.BytesPerSecond!.Value, 1_999, 2_001);

        meter.Resume();
        now = TimeSpan.FromSeconds(62);
        meter.Advance(2_000);

        var resumed = meter.Snapshot();
        // Effective elapsed time is 2 seconds (4,000 bytes -> 2,000 B/s, remaining 6,000 bytes -> 3s).
        Assert.NotNull(resumed.BytesPerSecond);
        Assert.InRange(resumed.BytesPerSecond!.Value, 1_999, 2_001);
        Assert.NotNull(resumed.EstimatedRemaining);
        Assert.InRange(resumed.EstimatedRemaining!.Value.TotalSeconds, 2.99, 3.01);
    }

    [Fact]
    public void PercentNeverReachesHundredBeforeExactCompletion()
    {
        var now = TimeSpan.Zero;
        var meter = new TransferMeter(totalBytes: 1_000, itemCount: 1, clock: () => now);

        now = TimeSpan.FromSeconds(1);
        meter.Advance(999);
        var almost = meter.Snapshot();
        Assert.Equal(99, almost.Percent);
        Assert.NotNull(almost.EstimatedRemaining);

        meter.Advance(1);
        var done = meter.Snapshot();
        Assert.Equal(100, done.Percent);
        Assert.Equal(1.0, done.Fraction);
        Assert.Null(done.EstimatedRemaining);
    }

    [Fact]
    public void AdjustTotalBytesRecalculatesProgressWhenSkippingConflicts()
    {
        var now = TimeSpan.FromSeconds(1);
        var meter = new TransferMeter(totalBytes: 10_000, itemCount: 2, clock: () => now);
        meter.Advance(5_000);
        Assert.Equal(50, meter.Snapshot().Percent);

        // Second 5,000-byte file skipped due to conflict.
        meter.AdjustTotalBytes(-5_000);
        var snap = meter.Snapshot();
        Assert.Equal(5_000, snap.TotalBytes);
        Assert.Equal(5_000, snap.BytesDone);
        Assert.Equal(100, snap.Percent);
        Assert.Null(snap.EstimatedRemaining);
    }

    [Fact]
    public void ZeroByteBatchUsesCompletedItemCountForProgress()
    {
        var now = TimeSpan.Zero;
        var meter = new TransferMeter(totalBytes: 0, itemCount: 4, clock: () => now);
        meter.BeginItem(1, "a.empty");
        Assert.Equal(0, meter.Snapshot().Percent);

        meter.CompleteItem();
        meter.CompleteItem();
        var halfway = meter.Snapshot();
        Assert.Equal(50, halfway.Percent);
        Assert.Equal(0.5, halfway.Fraction);

        meter.CompleteItem();
        meter.CompleteItem();
        Assert.Equal(100, meter.Snapshot().Percent);
    }

    [Fact]
    public void UnknownTotalKeepsFractionNullWhileStillReportingSpeedAndMonotonicBytes()
    {
        var now = TimeSpan.Zero;
        var meter = new TransferMeter(totalBytes: null, itemCount: 1, clock: () => now);

        now = TimeSpan.FromSeconds(2);
        meter.SetBytesDone(8_000);
        meter.SetBytesDone(4_000); // Regression ignored.
        var snap = meter.Snapshot();
        Assert.Equal(8_000, snap.BytesDone);
        Assert.Null(snap.TotalBytes);
        Assert.Null(snap.Fraction);
        Assert.Null(snap.Percent);
        Assert.Null(snap.EstimatedRemaining);
        Assert.NotNull(snap.BytesPerSecond);
        Assert.InRange(snap.BytesPerSecond!.Value, 3_999, 4_001);
    }
}
