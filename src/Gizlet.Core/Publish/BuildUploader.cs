using Gizlet.Core.Store;

namespace Gizlet.Core.Publish;

public enum UploadStage
{
    Opening,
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
/// Uploads a scanned project as a new build of a hosted gizlet: opens the build, sends only the
/// blobs the gizlet has not stored (each in the server's <c>part_size</c> parts), submits it and
/// waits for its checks. A part that fails is sent again; when the site stops answering the
/// upload waits and goes on by itself (or at <see cref="ResumeNow"/>), as the parts already sent
/// are kept for 24 hours. Parts and the submit may be sent twice, as the API answers them the
/// same; opening a build may not, as each one opened takes a build number and a turn of the daily
/// quota, so it is sent again only when it never reached the server.
/// </summary>
public sealed class BuildUploader(Func<PublishClient> clientFactory, RepoKey key)
{
    public BuildUploader(PublishClient client, RepoKey key) : this(() => client, key) { }

    readonly Lock gate = new();
    TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>Quick retries of a failed request before the upload counts as interrupted.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8)];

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

    public async Task<UploadResult> RunAsync(ProjectScan scan, IProgress<UploadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        if (!scan.Complete) throw new InvalidOperationException("the scan is missing files or packages");
        var report = progress ?? new Callback<UploadProgress>(_ => { });
        var platforms = scan.Packages.Select(p => p.Platform).Distinct().ToDictionary(p => p, _ => (Sent: 0L, Total: 0L));
        UploadProgress Snapshot(UploadStage stage, OpenedBuild? build, long sent, long total, PublishException? why = null) => new()
        {
            Stage = stage,
            Build = build?.Build,
            Tag = build?.Tag,
            Sent = sent,
            Total = total,
            Platforms = new Dictionary<string, (long, long)>(platforms.Select(p => KeyValuePair.Create(p.Key, (p.Value.Sent, p.Value.Total)))),
            Interruption = why,
        };

        report.Report(Snapshot(UploadStage.Opening, null, 0, 0));
        // An open whose answer was lost may have made a build whose missing blobs only that answer
        // lists: it is not sent again blindly, and the upload stops so it can be started afresh.
        var opened = await PersistAsync(() => clientFactory().OpenBuildAsync(key, scan.Request(), cancellationToken),
            e => report.Report(Snapshot(UploadStage.Interrupted, null, 0, 0, e)), cancellationToken,
            retry: e => e.Unsent || e.Refused).ConfigureAwait(false);
        Opened?.Invoke(opened);
        if (opened.PartSize <= 0 && opened.Missing.Count > 0) throw new PublishException(201, PublishErrors.Server, "no part_size");

        long sent = 0;
        var total = opened.Missing.Sum(m => m.Size);
        foreach (var blob in opened.Missing)
        {
            foreach (var platform in Owners(scan, blob.Sha256))
            {
                var p = platforms[platform];
                platforms[platform] = (p.Sent, p.Total + blob.Size);
            }
        }
        report.Report(Snapshot(UploadStage.Uploading, opened, sent, total));

        async Task SendAsync(MissingBlob blob)
        {
            var source = Source(scan, blob.Sha256) ?? throw new PublishException(0, PublishErrors.SourceChanged, $"{blob.Sha256} is not in the project");
            if (source.Size != blob.Size) throw new PublishException(0, PublishErrors.SourceChanged, $"{source.Path} is {source.Size} bytes, not {blob.Size}");
            var owners = Owners(scan, blob.Sha256).ToList();
            var parts = Math.Max(1, blob.Parts);
            for (var part = 1; part <= parts; part++)
            {
                var offset = (part - 1) * opened.PartSize;
                var length = part < parts ? opened.PartSize : blob.Size - offset;
                if (length <= 0 || offset + length > blob.Size) throw new PublishException(201, PublishErrors.Server, $"{blob.Sha256} has no part {part} of {parts}");
                long partSent = 0;
                void Count(long bytes)
                {
                    partSent += bytes;
                    sent += bytes;
                    foreach (var platform in owners)
                    {
                        var p = platforms[platform];
                        platforms[platform] = (p.Sent + bytes, p.Total);
                    }
                    report.Report(Snapshot(UploadStage.Uploading, opened, sent, total));
                }
                var thisPart = part;
                await PersistAsync(async () =>
                {
                    // What a failed attempt sent is sent again.
                    Count(-partSent);
                    var file = new FileInfo(source.Path);
                    if (!file.Exists || file.Length != blob.Size) throw new PublishException(0, PublishErrors.SourceChanged, $"{source.Path} changed");
                    return await clientFactory().UploadPartAsync(key, blob.Sha256, thisPart, source.Path, offset, length, new Callback<long>(Count), cancellationToken).ConfigureAwait(false);
                }, e => report.Report(Snapshot(UploadStage.Interrupted, opened, sent, total, e)), cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var blob in opened.Missing) await SendAsync(blob).ConfigureAwait(false);

        report.Report(Snapshot(UploadStage.Submitting, opened, sent, total));
        for (var round = 0; ; round++)
        {
            try
            {
                await PersistAsync(() => clientFactory().SubmitAsync(key, opened.Build, cancellationToken),
                    e => report.Report(Snapshot(UploadStage.Interrupted, opened, sent, total, e)), cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (PublishException e) when (e.Code == PublishErrors.Incomplete && round < 3)
            {
                // Parts the server lost or never got: send those blobs again, whole.
                var again = opened.Missing.Where(m => e.Missing.Contains(m.Sha256, StringComparer.Ordinal)).ToList();
                if (again.Count == 0) throw;
                foreach (var blob in again) await SendAsync(blob).ConfigureAwait(false);
            }
        }
        Submitted?.Invoke(opened);

        report.Report(Snapshot(UploadStage.Checking, opened, sent, total));
        var (build, state) = await HostedPolling.WaitAsync(clientFactory, key,
            s => s.Builds.FirstOrDefault(b => !b.IsStable && (b.Build == opened.Build || b.Tag == opened.Tag)),
            Delay, PollEvery, CheckTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new UploadResult(opened, build, state);
    }

    /// <summary>
    /// Runs <paramref name="step"/> until it works: a failure that may pass (and that
    /// <paramref name="retry"/> allows, when given) is tried again after the <see cref="RetryDelays"/>,
    /// then every <see cref="ResumeEvery"/> (reported through <paramref name="interrupted"/>) until it
    /// answers; any other failure ends the upload.
    /// </summary>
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
                // A new signal before saying so, so a ResumeNow answering it is never lost.
                Task signal;
                lock (gate)
                {
                    resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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

    /// <summary>The local file with this sha256: a store file or a package.</summary>
    static (string Path, long Size)? Source(ProjectScan scan, string sha256)
    {
        if (scan.Packages.FirstOrDefault(p => p.Sha256 == sha256) is { } package) return (package.FullPath, package.Size);
        if (scan.Files.FirstOrDefault(f => f.Sha256 == sha256) is { } file) return (file.FullPath, file.Size);
        return null;
    }

    /// <summary>The platforms whose packages are this blob; none for a store file.</summary>
    static IEnumerable<string> Owners(ProjectScan scan, string sha256) =>
        scan.Packages.Where(p => p.Sha256 == sha256).Select(p => p.Platform).Distinct();
}

/// <summary>Waits for a build or release of a hosted gizlet to be ready or to fail its checks.</summary>
public static class HostedPolling
{
    /// <summary>
    /// Asks for the state every <paramref name="every"/> until <paramref name="pick"/> finds the entry
    /// ready or failed. A request that fails is asked again at the next turn. Throws
    /// <see cref="PublishErrors.CheckTimeout"/> after <paramref name="timeout"/>.
    /// </summary>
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
                var state = await clientFactory().BuildsAsync(key, cancellationToken).ConfigureAwait(false);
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
