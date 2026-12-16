using System.Runtime.ExceptionServices;
using Gizlet.Core.Store;

namespace Gizlet.Core.Publish;

public enum UploadStage
{
    Opening,
    Patching,
    Uploading,

    /// <summary>The site stopped answering; the upload goes on by itself once it does.</summary>
    Interrupted,
    Submitting,
    Checking,
}

/// <summary>Where an upload is, in bytes still to send, for the whole build and each platform.</summary>
public sealed record UploadProgress
{
    public UploadStage Stage { get; init; }
    public int? Build { get; init; }
    public string? Tag { get; init; }

    /// <summary>Bytes sent of those this gizlet did not have yet.</summary>
    public long Sent { get; init; }
    public long Total { get; init; }

    /// <summary>Each platform's packages: bytes sent of those to send. A platform with nothing to send is done.</summary>
    public IReadOnlyDictionary<string, (long Sent, long Total)> Platforms { get; init; } = new Dictionary<string, (long, long)>();

    /// <summary>Why it is <see cref="UploadStage.Interrupted"/>.</summary>
    public PublishException? Interruption { get; init; }

    public double Fraction => Total > 0 ? Math.Clamp((double)Sent / Total, 0, 1) : 1;

    public static double PlatformFraction((long Sent, long Total) platform) =>
        platform.Total > 0 ? Math.Clamp((double)platform.Sent / platform.Total, 0, 1) : 1;
}

/// <summary>How an upload ended: the build as the checks left it, and the state then.</summary>
public sealed record UploadResult(OpenedBuild Opened, HostedBuild Build, HostedState State);

/// <summary>
/// Uploads a scanned project through the 4-step zero-copy protocol:
/// 1. <c>POST H/builds</c> reserves build #N and returns <c>upload_token</c>.
/// 2. Zero-copy patches each <c>.gzl</c> to <c>opened.Version</c> via <see cref="PatchedZip"/> and
///    registers final SHA-256s via <c>PUT H/builds/{n}/packages</c>.
/// 3. Uploads missing blobs in 16 MiB parts concurrently (default 3 workers) with <c>upload_token</c>
///    and exponential backoff retries.
/// 4. Submits via <c>POST H/builds/{n}/submit</c> (retrying missing blobs on <c>409 incomplete</c>)
///    and polls <c>GET H/manage</c> until checks settle.
/// </summary>
public sealed class BuildUploader(Func<PublishClient> clientFactory, RepoKey key)
{
    public BuildUploader(PublishClient client, RepoKey key) : this(() => client, key) { }

    readonly Lock gate = new();
    TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>Maximum concurrent part uploads (default 3).</summary>
    public int MaxConcurrency { get; init; } = 3;

    /// <summary>Exponential backoff retries of a failed request before the upload counts as interrupted.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
    ];

    /// <summary>How often an interrupted upload tries again.</summary>
    public TimeSpan ResumeEvery { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan PollEvery { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How long to wait for the checks before giving up waiting (the build goes on).</summary>
    public TimeSpan CheckTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Called once the build is open, with its number.</summary>
    public Action<OpenedBuild>? Opened { get; init; }

    /// <summary>Called once the build is submitted: every blob is on the server.</summary>
    public Action<OpenedBuild>? Submitted { get; init; }

    /// <summary>An interrupted upload tries again now instead of at its next turn.</summary>
    public void ResumeNow()
    {
        lock (gate) resume.TrySetResult();
    }

    sealed record BlobSource(string FullPath, long SourceSize, DateTime Modified, long UploadSize, PatchedZip? Patched, IReadOnlyList<string> Platforms);

    public async Task<UploadResult> RunAsync(ProjectScan scan, IProgress<UploadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        if (!scan.Complete) throw new InvalidOperationException("the scan is missing files or packages");
        var report = progress ?? new Callback<UploadProgress>(_ => { });
        var progressGate = new Lock();
        var platforms = scan.Packages.Select(p => p.Platform).Distinct(StringComparer.Ordinal).ToDictionary(p => p, _ => (Sent: 0L, Total: 0L), StringComparer.Ordinal);
        long sent = 0;
        long total = 0;

        UploadProgress Snapshot(UploadStage stage, OpenedBuild? build, PublishException? why = null)
        {
            lock (progressGate)
            {
                return new UploadProgress
                {
                    Stage = stage,
                    Build = build?.Build,
                    Tag = build?.Tag,
                    Sent = sent,
                    Total = total,
                    Platforms = new Dictionary<string, (long, long)>(platforms, StringComparer.Ordinal),
                    Interruption = why,
                };
            }
        }

        // Step 1: Reserve build #N and receive per-build upload_token.
        report.Report(Snapshot(UploadStage.Opening, null));
        var opened = await PersistAsync(() => clientFactory().OpenBuildAsync(key, scan.Request(), cancellationToken),
            e => report.Report(Snapshot(UploadStage.Interrupted, null, e)), cancellationToken,
            retry: e => e.Unsent || e.Refused).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(opened.Tag)) throw new PublishException(201, PublishErrors.Server, "no tag in open-build answer");
        Opened?.Invoke(opened);
        if (string.IsNullOrEmpty(opened.UploadToken))
        {
            throw new PublishException(201, PublishErrors.Server, "no upload_token in open-build answer");
        }

        // Step 2: Zero-copy patch each .gzl package to opened.Version (and schema 4/5 resolved_assets subset) and register packages.
        report.Report(Snapshot(UploadStage.Patching, opened));
        var resolvedAssetsByName = opened.ResolvedAssets.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var tomlAssetsByName = scan.Toml.Assets.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var patchedPackages = new List<(ScannedPackage Package, PatchedZip Patched)>(scan.Packages.Count);
        foreach (var pkg in scan.Packages)
        {
            var info = new FileInfo(pkg.FullPath);
            if (!info.Exists || info.Length != pkg.Size || info.LastWriteTimeUtc != pkg.Modified)
            {
                throw new PublishException(0, PublishErrors.SourceChanged, $"{pkg.FullPath} changed");
            }
            List<Packages.ManifestAsset>? pkgResolvedAssets = null;
            if (pkg.Assets.Count > 0)
            {
                pkgResolvedAssets = new List<Packages.ManifestAsset>(pkg.Assets.Count);
                foreach (var assetName in pkg.Assets)
                {
                    var fallback = tomlAssetsByName.GetValueOrDefault(assetName);
                    if (resolvedAssetsByName.TryGetValue(assetName, out var resolved))
                    {
                        pkgResolvedAssets.Add(resolved.ToManifestAsset(fallback));
                    }
                    else if (fallback is { Download: false })
                    {
                        pkgResolvedAssets.Add(fallback.ToManifestAsset());
                    }
                    else
                    {
                        throw new PublishException(201, PublishErrors.Server, $"resolved_assets missing `{assetName}`");
                    }
                }
            }
            PatchedZip patched;
            try
            {
                patched = await Task.Run(() => PatchedZip.Open(pkg.FullPath, opened.Version, pkgResolvedAssets), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                throw new PublishException(0, PublishErrors.SourceChanged, e.Message, inner: e);
            }
            patchedPackages.Add((pkg, patched));
        }

        var packagePayload = patchedPackages
            .Select(p => new BuildPackage(p.Package.Target, p.Package.Tier, p.Patched.Size, p.Patched.Sha256))
            .ToList();

        var registered = await PersistAsync(
            () => clientFactory().RegisterPackagesAsync(key, opened.Build, packagePayload, opened.UploadToken, cancellationToken),
            e => report.Report(Snapshot(UploadStage.Interrupted, opened, e)), cancellationToken).ConfigureAwait(false);

        var partSize = registered.PartSize > 0 ? registered.PartSize : opened.PartSize;
        var missingBlobs = registered.Missing.DistinctBy(m => m.Sha256, StringComparer.Ordinal).ToList();
        if (partSize <= 0 && missingBlobs.Count > 0) throw new PublishException(200, PublishErrors.Server, "no part_size");

        // Index local sources by final uploaded SHA-256.
        var sources = new Dictionary<string, BlobSource>(StringComparer.Ordinal);
        foreach (var group in patchedPackages.GroupBy(p => p.Patched.Sha256, StringComparer.Ordinal))
        {
            var first = group.First();
            sources[group.Key] = new BlobSource(
                first.Package.FullPath,
                first.Package.Size,
                first.Package.Modified,
                first.Patched.Size,
                first.Patched,
                group.Select(p => p.Package.Platform).Distinct(StringComparer.Ordinal).ToList());
        }
        foreach (var file in scan.Files)
        {
            sources.TryAdd(file.Sha256, new BlobSource(file.FullPath, file.Size, file.Modified, file.Size, null, []));
        }
        foreach (var asset in scan.Assets)
        {
            if (asset.Download && asset.HasLocal)
            {
                sources.TryAdd(asset.LocalSha256!, new BlobSource(asset.LocalPath!, asset.LocalSize, asset.LocalModified, asset.LocalSize, null, []));
            }
        }

        lock (progressGate)
        {
            total = missingBlobs.Sum(m => m.Size);
            foreach (var blob in missingBlobs)
            {
                if (sources.TryGetValue(blob.Sha256, out var src))
                {
                    foreach (var platform in src.Platforms)
                    {
                        var p = platforms[platform];
                        platforms[platform] = (p.Sent, p.Total + blob.Size);
                    }
                }
            }
        }
        report.Report(Snapshot(UploadStage.Uploading, opened));

        async Task SendBlobsAsync(IReadOnlyList<MissingBlob> blobsToSend)
        {
            var work = new List<(MissingBlob Blob, BlobSource Source, int Part, long Offset, long Length)>();
            foreach (var blob in blobsToSend)
            {
                if (!sources.TryGetValue(blob.Sha256, out var src))
                {
                    throw new PublishException(0, PublishErrors.SourceChanged, $"{blob.Sha256} is not in the project");
                }
                if (src.UploadSize != blob.Size)
                {
                    throw new PublishException(0, PublishErrors.SourceChanged, $"{src.FullPath} is {src.UploadSize} bytes, not {blob.Size}");
                }
                var parts = Math.Max(1, blob.Parts);
                for (var part = 1; part <= parts; part++)
                {
                    var offset = (part - 1) * partSize;
                    var length = part < parts ? partSize : blob.Size - offset;
                    if (length <= 0 || offset + length > blob.Size)
                    {
                        throw new PublishException(200, PublishErrors.Server, $"{blob.Sha256} has no part {part} of {parts}");
                    }
                    work.Add((blob, src, part, offset, length));
                }
            }
            if (work.Count == 0) return;

            var concurrency = Math.Max(1, MaxConcurrency);
            using var pool = new SemaphoreSlim(concurrency, concurrency);
            using var failFast = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var errorGate = new Lock();
            Exception? firstError = null;
            var tasks = work.Select(async item =>
            {
                var acquired = false;
                try
                {
                    await pool.WaitAsync(failFast.Token).ConfigureAwait(false);
                    acquired = true;
                    long partSent = 0;
                    void Count(long bytes)
                    {
                        lock (progressGate)
                        {
                            partSent += bytes;
                            sent += bytes;
                            foreach (var platform in item.Source.Platforms)
                            {
                                var p = platforms[platform];
                                platforms[platform] = (p.Sent + bytes, p.Total);
                            }
                        }
                        report.Report(Snapshot(UploadStage.Uploading, opened));
                    }

                    await PersistAsync(async () =>
                    {
                        if (partSent != 0) Count(-partSent);
                        var file = new FileInfo(item.Source.FullPath);
                        if (!file.Exists || file.Length != item.Source.SourceSize
                            || (item.Source.Modified != default && file.LastWriteTimeUtc != item.Source.Modified))
                        {
                            throw new PublishException(0, PublishErrors.SourceChanged, $"{item.Source.FullPath} changed");
                        }
                        if (item.Source.Patched is { } patched)
                        {
                            return await clientFactory().UploadPatchedPartAsync(key, opened.Build, item.Blob.Sha256, item.Part,
                                patched, item.Offset, item.Length, opened.UploadToken, new Callback<long>(Count), failFast.Token).ConfigureAwait(false);
                        }
                        return await clientFactory().UploadPartAsync(key, opened.Build, item.Blob.Sha256, item.Part,
                            item.Source.FullPath, item.Offset, item.Length, opened.UploadToken, new Callback<long>(Count), failFast.Token).ConfigureAwait(false);
                    }, e => report.Report(Snapshot(UploadStage.Interrupted, opened, e)), failFast.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (failFast.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // Sibling worker already recorded a non-cancellation error and cancelled failFast.
                }
                catch (Exception e)
                {
                    lock (errorGate) firstError ??= e;
                    await failFast.CancelAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (acquired) pool.Release();
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (firstError is not null) ExceptionDispatchInfo.Capture(firstError).Throw();
            cancellationToken.ThrowIfCancellationRequested();
        }

        // Step 3: Upload missing blobs concurrently (3 workers by default).
        await SendBlobsAsync(missingBlobs).ConfigureAwait(false);

        // Step 4: Submit the build, re-uploading any blobs listed in 409 incomplete.
        report.Report(Snapshot(UploadStage.Submitting, opened));
        for (var round = 0; ; round++)
        {
            try
            {
                await PersistAsync(() => clientFactory().SubmitAsync(key, opened.Build, opened.UploadToken, cancellationToken),
                    e => report.Report(Snapshot(UploadStage.Interrupted, opened, e)), cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (PublishException e) when (e.Code == PublishErrors.Incomplete && round < 3)
            {
                var again = missingBlobs.Where(m => e.Missing.Contains(m.Sha256, StringComparer.Ordinal)).ToList();
                if (again.Count == 0)
                {
                    // Also handle blobs originally deduped that the server now reports missing.
                    again = e.Missing
                        .Where(sources.ContainsKey)
                        .Select(sha =>
                        {
                            var src = sources[sha];
                            var pCount = partSize > 0 ? (int)((src.UploadSize + partSize - 1) / partSize) : 1;
                            return new MissingBlob { Sha256 = sha, Size = src.UploadSize, Parts = Math.Max(1, pCount) };
                        })
                        .ToList();
                }
                if (again.Count == 0) throw;
                lock (progressGate)
                {
                    foreach (var blob in again)
                    {
                        sent = Math.Max(0, sent - blob.Size);
                        if (sources.TryGetValue(blob.Sha256, out var src))
                        {
                            foreach (var platform in src.Platforms)
                            {
                                var p = platforms[platform];
                                platforms[platform] = (Math.Max(0, p.Sent - blob.Size), Math.Max(p.Total, blob.Size));
                            }
                        }
                    }
                }
                await SendBlobsAsync(again).ConfigureAwait(false);
            }
        }
        Submitted?.Invoke(opened);

        report.Report(Snapshot(UploadStage.Checking, opened));
        var (build, state) = await HostedPolling.WaitAsync(clientFactory, key,
            s => s.Repo == key.ToString() ? s.Builds.FirstOrDefault(b => b.Tag == opened.Tag) : null,
            Delay, PollEvery, CheckTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new UploadResult(opened, build, state);
    }

    async Task<T> PersistAsync<T>(Func<Task<T>> step, Action<PublishException> interrupted, CancellationToken cancellationToken,
        Func<PublishException, bool>? retry = null)
    {
        var attempt = 0;
        while (true)
        {
            try
            {
                return await step().ConfigureAwait(false);
            }
            catch (PublishException e) when (e.Transient && (retry is null || retry(e)))
            {
                if (attempt < RetryDelays.Count)
                {
                    await Delay(RetryDelays[attempt++], cancellationToken).ConfigureAwait(false);
                    continue;
                }
                Task signal;
                lock (gate)
                {
                    if (resume.Task.IsCompleted)
                    {
                        resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    signal = resume.Task;
                }
                interrupted(e);
                await WaitToResumeAsync(signal, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    async Task WaitToResumeAsync(Task signal, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var wait = Delay(ResumeEvery, stop.Token);
        await Task.WhenAny(wait, signal).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }
}

/// <summary>Waits for a build of a gizlet to be ready or to fail its checks.</summary>
public static class HostedPolling
{
    public static Task<(HostedBuild Build, HostedState State)> WaitAsync(PublishClient client, RepoKey key,
        Func<HostedState, HostedBuild?> pick, Func<TimeSpan, CancellationToken, Task> delay, TimeSpan every, TimeSpan timeout,
        Action<HostedState>? seen = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        return WaitAsync(() => client, key, pick, delay, every, timeout, seen, cancellationToken);
    }

    public static async Task<(HostedBuild Build, HostedState State)> WaitAsync(Func<PublishClient> clientFactory, RepoKey key,
        Func<HostedState, HostedBuild?> pick, Func<TimeSpan, CancellationToken, Task> delay, TimeSpan every, TimeSpan timeout,
        Action<HostedState>? seen = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clientFactory);
        ArgumentNullException.ThrowIfNull(pick);
        ArgumentNullException.ThrowIfNull(delay);
        var waited = TimeSpan.Zero;
        while (true)
        {
            try
            {
                var state = await clientFactory().ManageAsync(key, cancellationToken).ConfigureAwait(false);
                seen?.Invoke(state);
                if (pick(state) is { IsSettled: true } build) return (build, state);
            }
            catch (PublishException e) when (e.Transient)
            {
            }
            if (waited >= timeout) throw new PublishException(0, PublishErrors.CheckTimeout, $"still checking after {timeout}");
            await delay(every, cancellationToken).ConfigureAwait(false);
            waited += every;
        }
    }
}

/// <summary>An <see cref="IProgress{T}"/> that reports at once, on the reporting thread.</summary>
public sealed class Callback<T>(Action<T> action) : IProgress<T>
{
    public void Report(T value) => action(value);
}
