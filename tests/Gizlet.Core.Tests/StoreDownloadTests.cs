using System.Net;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Card;
using Gizlet.Core.Packages;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

public sealed class StoreDownloadTests : IDisposable
{
    readonly TempDirectory temp = new();

    public void Dispose() => temp.Dispose();

    [Fact]
    public void TrackerTransitionsAcrossAllStagesWithTransferMetricsAndNoFakeVerifySpeed()
    {
        var now = TimeSpan.Zero;
        var tracker = new StoreDownloadTracker(() => now);

        // 1. Preparing: indeterminate, no bytes/speed.
        var prep = tracker.Snapshot();
        Assert.Equal(StoreDownloadStage.Preparing, prep.Stage);
        Assert.Null(prep.Transfer.Fraction);
        Assert.Null(prep.Transfer.Percent);
        Assert.Null(prep.Transfer.BytesPerSecond);

        // 2. Downloading split package (2 items): bytes, percent, sliding-window speed & ETA.
        tracker.BeginDownloading(totalBytes: 20_000, itemCount: 2, currentName: "code.gzl");
        now = TimeSpan.FromSeconds(1);
        tracker.AdvanceBytes(5_000);
        var dl1 = tracker.Snapshot();
        Assert.Equal(StoreDownloadStage.Downloading, dl1.Stage);
        Assert.Equal(1, dl1.Transfer.ItemIndex);
        Assert.Equal(2, dl1.Transfer.ItemCount);
        Assert.Equal(5_000, dl1.Transfer.BytesDone);
        Assert.Equal(20_000, dl1.Transfer.TotalBytes);
        Assert.Equal(25, dl1.Transfer.Percent);
        Assert.NotNull(dl1.Transfer.BytesPerSecond);
        Assert.InRange(dl1.Transfer.BytesPerSecond!.Value, 4_999, 5_001);
        Assert.NotNull(dl1.Transfer.EstimatedRemaining);
        Assert.InRange(dl1.Transfer.EstimatedRemaining!.Value.TotalSeconds, 2.99, 3.01);

        tracker.BeginItem(2, "assets-data.gzla", 2);
        now = TimeSpan.FromSeconds(2);
        tracker.AdvanceBytes(15_000);
        var dlDone = tracker.Snapshot();
        Assert.Equal(2, dlDone.Transfer.ItemIndex);
        Assert.Equal("assets-data.gzla", dlDone.DetailName);
        Assert.Equal(100, dlDone.Transfer.Percent);

        // 3. Verifying: monotonic 0..100% progress with speed/ETA and byte totals suppressed.
        tracker.BeginVerifying();
        tracker.ReportVerifyProgress(0.45);
        tracker.ReportVerifyProgress(0.20); // monotonic guard ignores regression
        var verify = tracker.Snapshot();
        Assert.Equal(StoreDownloadStage.Verifying, verify.Stage);
        Assert.Equal(45, verify.Transfer.Percent);
        Assert.Equal(0.45, verify.Transfer.Fraction);
        Assert.Null(verify.Transfer.TotalBytes);
        Assert.Null(verify.Transfer.BytesPerSecond);
        Assert.Null(verify.Transfer.EstimatedRemaining);

        tracker.ReportVerifyProgress(1.0);
        Assert.Equal(100, tracker.Snapshot().Transfer.Percent);

        // 4. PrefetchingRuntimes: supports dynamic total expansion for transitive runtime deps.
        tracker.BeginPrefetchingRuntimes(totalBytes: 10_000, runtimeCount: 1, runtimeName: "runtime-westonpack");
        now = TimeSpan.FromSeconds(3);
        tracker.AdvanceBytes(5_000);
        var rt1 = tracker.Snapshot();
        Assert.Equal(StoreDownloadStage.PrefetchingRuntimes, rt1.Stage);
        Assert.Equal("runtime-westonpack", rt1.DetailName);
        Assert.Equal(0, rt1.Transfer.ItemIndex); // hidden count pill when only 1 runtime
        Assert.Equal(50, rt1.Transfer.Percent);

        tracker.AddTotalBytes(10_000);
        tracker.BeginItem(2, "runtime-extra", totalItems: 2);
        now = TimeSpan.FromSeconds(4);
        tracker.AdvanceBytes(5_000);
        var rt2 = tracker.Snapshot();
        Assert.Equal(2, rt2.Transfer.ItemIndex);
        Assert.Equal(2, rt2.Transfer.ItemCount);
        Assert.Equal("runtime-extra", rt2.DetailName);
        Assert.Equal(20_000, rt2.Transfer.TotalBytes);
        Assert.Equal(50, rt2.Transfer.Percent);

        // 5. Cancelling clears determinate progress.
        tracker.MarkCancelling();
        var cancelling = tracker.Snapshot();
        Assert.Equal(StoreDownloadStage.Cancelling, cancelling.Stage);
        Assert.Null(cancelling.Transfer.Fraction);
        Assert.Null(cancelling.Transfer.BytesPerSecond);
    }

    [Fact]
    public void ErrorClassificationDistinguishesUserCancelFromTimeout()
    {
        using var active = new CancellationTokenSource();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var taskCancelled = new TaskCanceledException("HttpClient timeout");
        Assert.False(StoreDownloadErrors.IsUserCancelled(taskCancelled, active.Token));
        Assert.True(StoreDownloadErrors.IsTimeout(taskCancelled, active.Token));

        Assert.True(StoreDownloadErrors.IsUserCancelled(taskCancelled, cancelled.Token));
        Assert.False(StoreDownloadErrors.IsTimeout(taskCancelled, cancelled.Token));

        var timedOut = new GizletException(GizletError.DownloadTimedOut, "/assets/xfce.gzl");
        Assert.False(StoreDownloadErrors.IsUserCancelled(timedOut, active.Token));
        Assert.True(StoreDownloadErrors.IsTimeout(timedOut, active.Token));
    }

    [Fact]
    public async Task StoreClientDownloadTimesOutOnStalledBodyStreamAndDeletesTempFile()
    {
        var payload = new byte[128 * 1024];
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        var handler = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream(firstChunk: payload[..4096])),
        }));
        var client = new StoreClient(new HttpClient(handler), WindowsTarget.Current)
        {
            DownloadReadTimeout = TimeSpan.FromMilliseconds(120),
        };
        var package = new StorePackage
        {
            File = "xfce.gzl",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Size = payload.Length,
            Sha256 = sha,
            Url = new Uri("https://gizlet.io/assets/xfce.gzl"),
        };

        var dlDir = temp.Combine("dl-timeout");
        var bytesSeen = 0L;
        var error = await Assert.ThrowsAsync<GizletException>(() => client.DownloadPackageBytesAsync(
            package,
            dlDir,
            delta => Interlocked.Add(ref bytesSeen, delta),
            TestContext.Current.CancellationToken));

        Assert.Equal(GizletError.DownloadTimedOut, error.Error);
        Assert.Equal(4096, bytesSeen);
        Assert.Empty(Directory.GetFiles(dlDir));
    }

    [Fact]
    public async Task StoreClientDownloadMapsUserCancelAndTransportDropCleanly()
    {
        var payload = new byte[64 * 1024];
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        var package = new StorePackage
        {
            File = "xfce.gzl",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Size = payload.Length,
            Sha256 = sha,
            Url = new Uri("https://gizlet.io/assets/xfce.gzl"),
        };

        // 1. User cancellation stays OperationCanceledException (not DownloadTimedOut).
        using var userCts = new CancellationTokenSource();
        var stallHandler = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream(firstChunk: payload[..1024], onStall: () => userCts.Cancel())),
        }));
        var cancelClient = new StoreClient(new HttpClient(stallHandler), WindowsTarget.Current)
        {
            DownloadReadTimeout = TimeSpan.FromSeconds(10),
        };
        var cancelDir = temp.Combine("dl-cancel");
        var cancelEx = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelClient.DownloadPackageBytesAsync(
            package, cancelDir, _ => { }, userCts.Token));
        Assert.True(StoreDownloadErrors.IsUserCancelled(cancelEx, userCts.Token));
        Assert.Empty(Directory.GetFiles(cancelDir));

        // 2. Mid-stream transport IOException maps cleanly to GizletError.StoreUnavailable.
        var dropHandler = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new DroppingStream(payload[..2048])),
        }));
        var dropClient = new StoreClient(new HttpClient(dropHandler), WindowsTarget.Current);
        var dropDir = temp.Combine("dl-drop");
        var dropEx = await Assert.ThrowsAsync<GizletException>(() => dropClient.DownloadPackageBytesAsync(
            package, dropDir, _ => { }, TestContext.Current.CancellationToken));
        Assert.Equal(GizletError.StoreUnavailable, dropEx.Error);
        Assert.Empty(Directory.GetFiles(dropDir));
    }

    [Fact]
    public void HandheldPackageReadAndReadWithAssetsReportMonotonicVerifyProgress()
    {
        var dir = temp.Combine("verify-progress");
        var bigPayload = new byte[600 * 1024];
        RandomNumberGenerator.Fill(bigPayload);

        var single = new TestPackage
        {
            Id = "io.gizlet.xfce",
            Version = "0.1.1",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = "bin/launch",
            Machine = 0,
        };
        single.Files["desktop.sqfs"] = bigPayload;
        var singlePath = single.WriteTo(dir);

        var singleSamples = new List<double>();
        var singleProgress = new SyncProgress<double>(singleSamples.Add);
        var info = HandheldPackage.Read(singlePath, HandheldTarget.R36, singleProgress, TestContext.Current.CancellationToken);
        Assert.Equal("io.gizlet.xfce", info.Id);
        Assert.True(singleSamples.Count >= 3);
        Assert.Equal(1.0, singleSamples[^1]);
        for (var i = 1; i < singleSamples.Count; i++)
            Assert.True(singleSamples[i] >= singleSamples[i - 1], $"progress regressed at {i}: {singleSamples[i - 1]} -> {singleSamples[i]}");

        // Split package (.gzl + .gzla) reports monotonic progress across code + asset pack.
        var asset = new TestAssetPack { Id = "io.gizlet.splitprog", Name = "data", Mount = "assets" };
        asset.Files["blob.bin"] = bigPayload;
        var (assetPath, assetDecl) = asset.WriteTo(dir);
        var code = new TestPackage
        {
            Schema = 4,
            Id = "io.gizlet.splitprog",
            Version = "1.0.0",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = "bin/run",
            Machine = 0,
            Assets = [assetDecl],
        };
        var codePath = code.WriteTo(dir);

        var splitSamples = new List<double>();
        var splitProgress = new SyncProgress<double>(splitSamples.Add);
        var splitInfo = HandheldPackage.ReadWithAssets(
            codePath,
            [new AssetInput(assetDecl.Name, assetDecl.Mount, assetDecl.Size, assetDecl.Sha256, FilePath: assetPath)],
            HandheldTarget.R36,
            splitProgress,
            resolveSiblingAssets: false,
            TestContext.Current.CancellationToken);
        Assert.Equal("io.gizlet.splitprog", splitInfo.Id);
        Assert.True(splitSamples.Count >= 4);
        Assert.Equal(1.0, splitSamples[^1]);
        for (var i = 1; i < splitSamples.Count; i++)
            Assert.True(splitSamples[i] >= splitSamples[i - 1], $"split progress regressed at {i}: {splitSamples[i - 1]} -> {splitSamples[i]}");
    }

    [Fact]
    public async Task LegacyCachedRuntimeWithoutRecordedDepsStillResolvesTransitiveDependencies()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gizlet-legacy-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var layout = new DataLayout(dir);
            var cache = new HandheldCache(layout);

            // Build a valid runtime archive r1 whose manifest declares transitive dependency r2,
            // then cache it with RuntimeDeps = null to simulate an older cache record.
            var r1Pkg = new TestPackage
            {
                Schema = 3,
                Kind = "runtime",
                Id = "io.gizlet.runtime.r1",
                Version = "1.0.0",
                Target = HandheldTarget.Gnu,
                Tier = "lite",
                Entry = "",
                Rootfs = "rootfs.sqfs",
                Runtimes = ["io.gizlet.runtime.r2"],
                Machine = 0,
            };
            r1Pkg.Files["rootfs.sqfs"] = new byte[4096];
            var r1Path = r1Pkg.WriteTo(dir);
            var r1Bytes = File.ReadAllBytes(r1Path);
            var r1Sha = Convert.ToHexStringLower(SHA256.HashData(r1Bytes));
            cache.Add(r1Path, new CachedPackage
            {
                Id = "io.gizlet.runtime.r1",
                Kind = "runtime",
                Version = "1.0.0",
                Size = r1Bytes.Length,
                Sha256 = r1Sha,
                Repo = "github.com/gizlet/r1",
                Channel = "stable",
                File = PlanChange.PackageFile("io.gizlet.runtime.r1", "1.0.0", HandheldTarget.Gnu, "lite"),
                Target = HandheldTarget.Gnu,
                Tier = "lite",
                UnpackedBytes = r1Bytes.Length * 2,
                Name = "R1",
                RuntimeDeps = null, // Legacy cache entry without recorded RuntimeDeps.
            });

            // RuntimeResolver.Check does not open archives and reports 0 missing for legacy records.
            var check = RuntimeResolver.Check(["io.gizlet.runtime.r1"], [], cache, HandheldTarget.R36, onCard: null, staged: null, "en");
            Assert.Empty(check.Missing);

            // RuntimeResolver.ResolveAsync must inspect the archive and still fetch transitive r2.
            var fetched = new List<string>();
            var resolved = await RuntimeResolver.ResolveAsync(
                ["io.gizlet.runtime.r1"],
                [new StoreRuntimePackage { Id = "io.gizlet.runtime.r2", Repo = "github.com/gizlet/r2", Version = "1.0.0" }],
                cache,
                HandheldTarget.R36,
                onCard: null,
                staged: null,
                fetch: (spec, offer, _, _) =>
                {
                    fetched.Add(spec);
                    var r2Pkg = new TestPackage
                    {
                        Schema = 3,
                        Kind = "runtime",
                        Id = "io.gizlet.runtime.r2",
                        Version = "1.0.0",
                        Target = HandheldTarget.Gnu,
                        Tier = "lite",
                        Entry = "",
                        Rootfs = "base.sqfs",
                        Machine = 0,
                    };
                    r2Pkg.Files["base.sqfs"] = new byte[4096];
                    var r2Path = r2Pkg.WriteTo(dir);
                    var r2Bytes = File.ReadAllBytes(r2Path);
                    return Task.FromResult(cache.Add(r2Path, new CachedPackage
                    {
                        Id = "io.gizlet.runtime.r2",
                        Kind = "runtime",
                        Version = "1.0.0",
                        Size = r2Bytes.Length,
                        Sha256 = Convert.ToHexStringLower(SHA256.HashData(r2Bytes)),
                        Repo = "github.com/gizlet/r2",
                        Channel = "stable",
                        File = PlanChange.PackageFile("io.gizlet.runtime.r2", "1.0.0", HandheldTarget.Gnu, "lite"),
                        Target = HandheldTarget.Gnu,
                        Tier = "lite",
                        UnpackedBytes = r2Bytes.Length * 2,
                        Name = "R2",
                        RuntimeDeps = [],
                    }));
                },
                language: "en",
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(["io.gizlet.runtime.r2"], fetched);
            Assert.Equal(["io.gizlet.runtime.r2", "io.gizlet.runtime.r1"], resolved.Select(r => r.Id));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    sealed class StallingStream(byte[] firstChunk, Action? onStall = null) : Stream
    {
        bool sentFirst;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sentFirst)
            {
                sentFirst = true;
                var n = Math.Min(buffer.Length, firstChunk.Length);
                firstChunk.AsMemory(0, n).CopyTo(buffer);
                return n;
            }
            onStall?.Invoke();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    sealed class DroppingStream(byte[] firstChunk) : Stream
    {
        bool sentFirst;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sentFirst)
            {
                sentFirst = true;
                var n = Math.Min(buffer.Length, firstChunk.Length);
                firstChunk.AsMemory(0, n).CopyTo(buffer);
                return ValueTask.FromResult(n);
            }
            throw new IOException("connection reset by peer");
        }
    }
}
