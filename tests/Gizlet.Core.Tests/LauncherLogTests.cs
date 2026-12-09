using Gizlet.Core.Diagnostics;

namespace Gizlet.Core.Tests;

public class LauncherLogTests
{
    static readonly DateTimeOffset FixedTime = new(2026, 12, 9, 7, 15, 30, TimeSpan.Zero);

    [Fact]
    public void FormatsOperationalErrorsAsSingleCompactLines()
    {
        var inner = new IOException("No route\r\n   to host");
        var outer = new HttpRequestException("Connection failed\nsecond line", inner);
        var formatted = LauncherLogStore.FormatError(outer);

        Assert.Equal("HttpRequestException: Connection failed second line -> IOException: No route to host", formatted);
        Assert.DoesNotContain("\n", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("\r", formatted, StringComparison.Ordinal);

        var gizlet = LauncherLogStore.FormatError(new GizletException(GizletError.StoreUnavailable, "HTTP 503\nretry"));
        Assert.Equal("StoreUnavailable: HTTP 503 retry", gizlet);
        Assert.DoesNotContain("\n", gizlet, StringComparison.Ordinal);
    }

    [Fact]
    public void WritesUtcSecondTimestampSingleLineAndCapsEntryLength()
    {
        using var temp = new TempDirectory();
        var logPath = temp.Combine("device", "launcher.log");
        var store = new LauncherLogStore(logPath, clock: () => FixedTime.ToOffset(TimeSpan.FromHours(8)));

        var written = store.Write("line1\r\n   line2\t" + new string('x', 3000));
        Assert.True(written);

        var content = store.Read();
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.StartsWith("2026-12-09T07:15:30Z line1 line2 ", lines[0], StringComparison.Ordinal);
        var space = lines[0].IndexOf(' ', StringComparison.Ordinal);
        Assert.Equal(LauncherLogStore.MaxEntryChars, lines[0].Length - space - 1);
    }

    [Fact]
    public void CompactsWithHysteresisBackToRetainedBytes()
    {
        using var temp = new TempDirectory();
        var logPath = temp.Combine("device", "launcher.log");
        var store = new LauncherLogStore(logPath, retainedBytes: 200, compactThresholdBytes: 360, clock: () => FixedTime);

        // Each entry is 65 bytes: 5 entries = 325 bytes (above 200 retained, below 360 threshold).
        for (var i = 1; i <= 5; i++)
        {
            store.Write($"entry-{i} " + new string('a', 35));
        }
        var sizeBeforeThreshold = new FileInfo(logPath).Length;
        Assert.InRange(sizeBeforeThreshold, 201, 360);

        // Entry 6 reaches 390 bytes (> 360) and compacts immediately to <= 200 bytes (195 bytes).
        store.Write("entry-6 " + new string('a', 35));
        var sizeAfterCompact = new FileInfo(logPath).Length;
        Assert.InRange(sizeAfterCompact, 1, 200);

        var text = store.Read();
        Assert.DoesNotContain("entry-1", text, StringComparison.Ordinal);
        Assert.Contains("entry-6", text, StringComparison.Ordinal);

        // Entry 7 grows back over 200 (260 bytes) without triggering another compaction.
        store.Write("entry-7 " + new string('a', 35));
        var sizeAfterNextAppend = new FileInfo(logPath).Length;
        Assert.InRange(sizeAfterNextAppend, 201, 360);
        Assert.Contains("entry-7", store.Read(), StringComparison.Ordinal);
    }

    [Fact]
    public void ClearRemovesCurrentAndLegacyRotatedLogs()
    {
        using var temp = new TempDirectory();
        var logPath = temp.Combine("device", "launcher.log");
        var oldPath = logPath + ".old";
        var store = new LauncherLogStore(logPath, clock: () => FixedTime);

        store.Write("hello");
        File.WriteAllText(oldPath, "old log");
        Assert.True(File.Exists(logPath));
        Assert.True(File.Exists(oldPath));

        store.Clear();
        Assert.False(File.Exists(logPath));
        Assert.False(File.Exists(oldPath));
        Assert.Equal("", store.Read());
    }

    [Fact]
    public void WriteCrashPreservesStackTraceWithinCap()
    {
        using var temp = new TempDirectory();
        var logPath = temp.Combine("device", "launcher.log");
        var store = new LauncherLogStore(logPath, clock: () => FixedTime);

        var hugeTrace = "System.Exception: boom\n   at Foo.Bar()\n" + new string('z', LauncherLogStore.MaxCrashChars + 500);
        store.WriteCrash("Unhandled UI exception", hugeTrace);

        var text = store.Read();
        Assert.Contains("2026-12-09T07:15:30Z Unhandled UI exception: System.Exception: boom", text, StringComparison.Ordinal);
        Assert.Contains("at Foo.Bar()", text, StringComparison.Ordinal);
        Assert.True(text.Length <= LauncherLogStore.MaxCrashChars + 32);
    }

    [Fact]
    public void RepeatErrorGateDeduplicatesBackgroundFailuresAndSignalsRecoveryOnce()
    {
        var gate = new RepeatErrorGate();

        Assert.True(gate.ShouldLogFailure("HttpRequestException: offline"));
        Assert.False(gate.ShouldLogFailure("HttpRequestException: offline"));
        Assert.True(gate.ShouldLogFailure("HttpRequestException: offline", manual: true));
        Assert.True(gate.ShouldLogFailure("HttpRequestException: HTTP 503"));
        Assert.False(gate.ShouldLogFailure("HttpRequestException: HTTP 503"));

        Assert.True(gate.RecordSuccess());
        Assert.False(gate.RecordSuccess());

        Assert.True(gate.ShouldLogFailure("HttpRequestException: HTTP 503"));
        gate.Reset();
        Assert.True(gate.ShouldLogFailure("HttpRequestException: HTTP 503"));
    }
}
