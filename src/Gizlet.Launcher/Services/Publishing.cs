using System.Security.Cryptography;
using System.Text;
using Gizlet.Core;
using Gizlet.Core.Library;
using Gizlet.Core.Publish;
using Gizlet.Core.Store;
using Gizlet.Windows;
using Microsoft.UI.Dispatching;

namespace Gizlet.Launcher.Services;

enum PublishJobKind
{
    Upload,
    Stable,
}

/// <summary>An upload and its checks, or a stable release and its checks: one at a time.</summary>
sealed class PublishJob(PublishJobKind kind, RepoKey key, string name)
{
    public PublishJobKind Kind { get; } = kind;
    public RepoKey Key { get; } = key;
    public string Name { get; } = name;

    /// <summary>The build uploaded, or the dev build a stable release is made from.</summary>
    public int? Build { get; set; }

    /// <summary>The tag it makes: <c>v0.2.0-dev.9</c>, or <c>v0.2.0</c>.</summary>
    public string? Tag { get; set; }

    /// <summary>An upload's latest progress, set from any thread.</summary>
    public volatile UploadProgress? Progress;

    public BuildUploader? Uploader { get; set; }
    public CancellationTokenSource Cancellation { get; } = new();

    public bool Checking => Kind == PublishJobKind.Stable || Progress?.Stage is UploadStage.Checking;
}

/// <summary>A message for the publish page and, when the window is away, a Windows notification.</summary>
sealed record PublishNotice(string Text, bool Failed, RepoKey Key, bool Ready);

/// <summary>
/// Account, managed projects and the single background transfer. Expansion belongs to the list,
/// while scans belong to the upload dialog. Neither controls which project a job operates on.
/// </summary>
sealed class Publishing
{
    readonly Launcher launcher;
    readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    readonly AccountTokenStore tokens;
    readonly PublishSettingsStore settingsStore;
    readonly ProjectScanner scanner = new();
    readonly HostedSelection selection = new();
    PublishSettings settings;
    string? token;
    CancellationTokenSource? signIn;
    readonly Dictionary<RepoKey, Task<HostedState?>> fetching = [];
    readonly Dictionary<RepoKey, string> errors = [];
    long listRequest;
    int progressQueued;

    public Publishing(Launcher launcher)
    {
        this.launcher = launcher;
        tokens = new AccountTokenStore(launcher.Layout.AccountToken, new Dpapi());
        settingsStore = new PublishSettingsStore(launcher.Layout.PublishSettings);
        settings = settingsStore.Read();
        token = tokens.Read();
    }

    /// <summary>Anything shown changed: the page builds itself again.</summary>
    public event EventHandler? Changed;

    /// <summary>Only the running upload's progress changed.</summary>
    public event EventHandler? Progressed;

    /// <summary>A build is ready or failed, or a stable release is live or failed.</summary>
    public event EventHandler<PublishNotice>? Noticed;

    // --- The account ---------------------------------------------------------------------------

    public bool SignedIn => token is not null;
    internal string? SessionToken => token;
    public GizletAccount? Account { get; private set; }

    /// <summary>The code to confirm in the browser while signing in.</summary>
    public DeviceAuthorization? Pending { get; private set; }

    /// <summary>Why the last sign-in ended without one, or the sign-in was dropped.</summary>
    public string? AccountMessage { get; private set; }

    public string Host => launcher.Site.Host;

    PublishClient Client() => new(launcher.Http, launcher.Site, token);

    /// <summary>The account's gizlet.io client, for the handhelds; its token never goes to a handheld.</summary>
    public PublishClient AccountClient() => Client();

    /// <summary>Which sign-in a request is made in: hand it back with the answer to <see cref="TokenRefused"/>.</summary>
    public long Session => selection.Session;

    /// <summary>
    /// An answer that the account's token is no longer good signs out, saying so, when it is about the
    /// sign-in <paramref name="session"/> the request was made in; true when it was that answer.
    /// </summary>
    public bool TokenRefused(PublishException e, long session) => Expired(e, session);

    public async Task SignInAsync()
    {
        if (signIn is not null || token is not null) return;
        var cancel = new CancellationTokenSource();
        signIn = cancel;
        AccountMessage = null;
        Raise();
        try
        {
            var got = await DeviceSignIn.RunAsync(new PublishClient(launcher.Http, launcher.Site), authorization => OnUi(() =>
            {
                if (signIn != cancel || cancel.IsCancellationRequested) return;
                Pending = authorization;
                OpenVerification();
                Raise();
            }), cancellationToken: cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            tokens.Write(got);
            token = got;
            Pending = null;
            Account = null;
            selection.Reset();
            App.Log($"Signed in to {launcher.Site.Host}.");
            // Reads the account and its hosted gizlets; a failure there shows with Try again.
            _ = RefreshAsync();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
        catch (PublishException e)
        {
            if (!Expired(e, selection.Session)) AccountMessage = S.PublishError(e, host: Host);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            App.Log(e);
            AccountMessage = S.TokenNotSaved(e.Message);
        }
        finally
        {
            Pending = null;
            if (signIn == cancel) signIn = null;
            cancel.Dispose();
            Raise();
        }
    }

    /// <summary>The page to confirm the code on, in the default browser: the active site's own.</summary>
    public void OpenVerification()
    {
        if ((Pending?.VerificationUriComplete ?? Pending?.VerificationUri) is { } url) OpenSiteUrl(url);
    }

    public void CancelSignIn() => signIn?.Cancel();

    bool accountLoading;

    /// <summary>Reads the signed-in account when it is not known yet, once at a time; quiet when it fails.</summary>
    public async Task LoadAccountAsync()
    {
        if (token is null || Account is not null || accountLoading) return;
        accountLoading = true;
        var session = selection.Session;
        try
        {
            var account = await Client().MeAsync();
            if (session != selection.Session) return;
            Account = account;
            Raise();
        }
        catch (PublishException e)
        {
            Expired(e, session);
        }
        finally
        {
            accountLoading = false;
        }
        // Signed out and in again while it was asked: the new sign-in's account, then.
        if (session != selection.Session && token is not null && Account is null) _ = LoadAccountAsync();
    }

    /// <summary>Forgets the token; an upload running stops.</summary>
    public void SignOut(string? why = null)
    {
        signIn?.Cancel();
        Job?.Cancellation.Cancel();
        Job = null;
        try
        {
            tokens.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            App.Log(e);
        }
        token = null;
        Account = null;
        listRequest++;
        Loading = false;
        selection.Reset();
        fetching.Clear();
        errors.Clear();
        Tab = "builds";
        LoadError = null;
        Notice = null;
        AccountMessage = why;
        Raise();
    }

    /// <summary>
    /// An answer that the account token is no longer good signs out, saying so, when it is about the
    /// sign-in in use. A 401 from a per-build <c>upload_token</c> never signs out the account.
    /// </summary>
    /// <param name="session">The <see cref="HostedSelection.Session"/> the request was made in.</param>
    bool Expired(PublishException e, long session)
    {
        if (e.UploadTokenAuth) return false;
        if (e.Code != PublishErrors.Unauthorized && e.Status != 401) return false;
        if (token is not null && session == selection.Session) SignOut(S.SessionExpired);
        return true;
    }

    // --- The project list and the independently expanded row ------------------------------------

    public IReadOnlyList<HostedSummary>? Gizlets => selection.Gizlets;
    public RepoKey? Selected => selection.Key;
    public HostedState? State => selection.State;
    public bool Loading { get; private set; }
    public string? LoadError { get; private set; }
    public string Tab { get; set; } = "builds";

    public IReadOnlyList<HostedSummary> Search(string text) => selection.Search(text);
    public HostedState? Details(RepoKey key) => selection.Details(key);
    public string? ErrorFor(RepoKey key) => errors.GetValueOrDefault(key);
    public bool HasProject(RepoKey key) => selection.Summary(key) is not null;

    public Task OpenedAsync() => token is not null && !Loading ? RefreshAsync() : Task.CompletedTask;

    public async Task RefreshAsync()
    {
        if (token is null) return;
        var request = ++listRequest;
        var session = Session;
        Loading = true;
        LoadError = null;
        Raise();
        try
        {
            var client = Client();
            var account = Account ?? await client.MeAsync();
            if (request != listRequest) return;
            var gizlets = await client.ListManagedAsync();
            if (request != listRequest) return;
            Account = account;
            ReplaceList(gizlets);
        }
        catch (PublishException e)
        {
            if (request == listRequest && !Expired(e, session)) LoadError = S.PublishError(e, host: Host);
        }
        finally
        {
            if (request == listRequest)
            {
                Loading = false;
                Raise();
            }
        }
    }

    void ReplaceList(IEnumerable<HostedSummary> list)
    {
        selection.Load(list);
        fetching.Clear();
        errors.Clear();
        if (Selected is { } key) _ = RefreshStateAsync(key);
    }

    public void Expand(RepoKey? key)
    {
        if (key == Selected || key is not null && !HasProject(key)) return;
        selection.Select(key);
        Tab = "builds";
        if (key is not null && State is null) _ = RefreshStateAsync(key, refresh: errors.ContainsKey(key));
        Raise();
    }

    /// <summary>Visible rows share a request with expansion or upload. They never select or scan.</summary>
    public Task<HostedState?> ReadStateAsync(RepoKey key, bool refresh = false)
    {
        if (token is null || !HasProject(key)) return Task.FromResult<HostedState?>(null);
        if (!refresh)
        {
            if (Details(key) is { } known) return Task.FromResult<HostedState?>(known);
            if (fetching.TryGetValue(key, out var pending)) return pending;
        }
        errors.Remove(key);
        return fetching[key] = ReadAsync(selection.Ask(key), Client());
    }

    async Task<HostedState?> ReadAsync(SelectionTicket ticket, PublishClient client)
    {
        var key = ticket.Key;
        try
        {
            var state = await client.ManageAsync(key);
            if (selection.Apply(ticket, state)) errors.Remove(key);
            else if (selection.IsCurrent(ticket)) errors[key] = S.WrongProject;
        }
        catch (PublishException e)
        {
            if (!Expired(e, ticket.Session) && selection.IsCurrent(ticket)) errors[key] = S.PublishError(e, host: Host);
        }
        return ticket.Session == Session ? Details(key) : null;
    }

    public async Task RefreshStateAsync(RepoKey key, bool refresh = true)
    {
        var session = Session;
        await ReadStateAsync(key, refresh);
        if (Session == session) Raise();
    }

    // --- The upload dialog -----------------------------------------------------------------------

    public string? Folder(RepoKey key) => settings.Project(key)?.Folder is { Length: > 0 } folder ? folder : null;

    public async Task<UploadPreview> ScanAsync(RepoKey key, HostedState state, string folder, CancellationToken cancellationToken)
    {
        var session = Session;
        var client = Client();
        if (!HasProject(key) || !state.CanManage || state.Repo != key.ToString()) throw new InvalidOperationException();
        folder = Path.GetFullPath(folder);
        if (Folder(key) != folder) settings = settingsStore.UpdateProject(key, p => p with { Folder = folder });
        var text = await Task.Run(() => GizletToml.Read(folder), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var toml = await client.InspectAsync(text, cancellationToken);
        var assetReuse = settings.Project(key)?.AssetReuse;
        var scan = await Task.Run(() => scanner.ScanAsync(folder, text, toml, progress: null,
            reusableArt: state.ReusableArtPaths, reusableAssets: state.LatestReusableAssets,
            assetReuseChoices: assetReuse, cancellationToken: cancellationToken), cancellationToken);
        return new UploadPreview(session, state, scan, settings.Project(key)?.Uploaded);
    }

    /// <summary>Persists a per-asset reuse toggle for <paramref name="key"/> in <c>publish.json</c>.</summary>
    public void SetAssetReuse(RepoKey key, string assetName, bool reuse)
    {
        settings = settingsStore.UpdateProject(key, p =>
        {
            var next = p.AssetReuse is not null
                ? new Dictionary<string, bool>(p.AssetReuse, StringComparer.Ordinal)
                : new Dictionary<string, bool>(StringComparer.Ordinal);
            next[assetName] = reuse;
            return p with { AssetReuse = next };
        });
    }

    /// <summary>Reads a folder's gizlet.toml as the server reads it, for a new gizlet.</summary>
    public async Task<(string Text, TomlInspection Toml)> InspectAsync(string folder)
    {
        var text = await Task.Run(() => GizletToml.Read(folder));
        return (text, await Client().InspectAsync(text));
    }

    /// <summary>
    /// Creates a hosted gizlet from a project, remembers its folder and refreshes the list; with
    /// <paramref name="writeHosted"/>, writes its key into the project's gizlet.toml. Returns what to
    /// say: created, or created but gizlet.toml left as it was.
    /// </summary>
    public async Task<string> CreateAsync(string folder, TomlInspection toml, string slug, bool writeHosted)
    {
        var session = Session;
        var created = await Signed(() => Client().CreateAsync(slug, toml.Id, toml.Name, toml.Version));
        if (session != Session) return "";
        var key = RepoKey.TryParse(created.Repo, out var parsed) && parsed.IsHosted ? parsed : RepoKey.Hosted(Account?.Handle ?? created.Owner, slug);
        settings = settingsStore.UpdateProject(key, p => p with { Folder = folder });
        string message;
        try
        {
            if (writeHosted) await Task.Run(() => GizletToml.WriteHosted(folder, key));
            message = S.Created(key.ToString(), writeHosted);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            App.Log(e);
            message = S.HostedNotWritten(key.ToString(), e.Message);
        }
        if (session != Session) return "";
        var summary = new HostedSummary { Repo = key.ToString(), Owner = key.Owner, Slug = key.Name, Id = created.Id, Name = created.Name, Version = created.Version };
        ReplaceList([summary, .. Gizlets ?? []]);
        selection.Apply(selection.Ask(key), created);
        _ = RefreshAsync();
        return message;
    }

    // --- Builds, stable releases and versions --------------------------------------------------

    public PublishJob? Job { get; private set; }

    /// <summary>An upload or a check runs: closing the window only hides it.</summary>
    public bool Busy => Job is not null;

    /// <summary>The last build ready or failed, or stable release live or failed, until put away.</summary>
    public PublishNotice? Notice { get; private set; }

    public void DismissNotice()
    {
        Notice = null;
        Raise();
    }

    public bool StartUpload(RepoKey key, UploadPreview preview)
    {
        if (Job is not null || token is null || !selection.CanUpload(key, preview)
            || !string.Equals(Folder(key), preview.Scan.Folder, StringComparison.OrdinalIgnoreCase)) return false;
        _ = UploadAsync(key, preview.Project.Name, preview.Scan);
        return true;
    }

    /// <summary>Uploads the scanned folder as a new build, then waits for its checks.</summary>
    async Task UploadAsync(RepoKey key, string name, ProjectScan scan)
    {
        var job = new PublishJob(PublishJobKind.Upload, key, name);
        var fingerprint = scan.Fingerprint;
        var session = selection.Session;
        var capturedToken = token;
        PublishClient ActiveClient() => new(launcher.Http, launcher.Site, capturedToken);
        job.Uploader = new BuildUploader(ActiveClient, key)
        {
            Opened = opened => OnUi(() =>
            {
                if (session != Session || Job != job) return;
                job.Build = opened.Build;
                job.Tag = opened.Tag;
                Raise();
            }),
            Submitted = opened => OnUi(() =>
            {
                if (session != Session || Job != job) return;
                settings = settingsStore.UpdateProject(key, p => p with { Uploaded = new UploadedBuild(opened.Build, fingerprint, opened.Version.Split('-', 2)[0], opened.Tag) });
                Raise();
                _ = RefreshStateAsync(key);
            }),
        };
        Job = job;
        Notice = null;
        Raise();
        try
        {
            var result = await job.Uploader.RunAsync(scan, new Callback<UploadProgress>(progress => OnProgress(job, progress)), job.Cancellation.Token);
            if (session != Session || Job != job || !selection.Apply(selection.Ask(key), result.State)) return;
            errors.Remove(key);
            var ready = result.Build.Status == HostedBuild.Ready;
            var text = ready ? S.BuildReady(result.Build.Build, result.Build.Tag)
                : S.BuildFailed(result.Build.Build, result.Build.Tag, result.Build.ErrorText);
            Notify(new PublishNotice($"{job.Name} — {text}", !ready, key, ready));
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
        }
        catch (PublishException e)
        {
            App.Log($"Upload of {key} stopped: {e.Message}");
            if (!Expired(e, session) && session == selection.Session)
            {
                var shown = e.UploadTokenAuth && e.Status == 401
                    ? new PublishException(410, PublishErrors.BuildExpired, e.Detail, uploadTokenAuth: true)
                    : e;
                Notice = new PublishNotice($"{job.Name} — {S.PublishError(shown, host: Host)}", true, key, false);
            }
        }
        finally
        {
            if (Job == job) Job = null;
            job.Cancellation.Dispose();
            Raise();
        }
        if (session == Session && HasProject(key)) await RefreshStateAsync(key);
    }

    /// <summary>
    /// Synchronously points the <c>stable</c> channel at any ready release of <paramref name="key"/>
    /// (or rolls back to <c>previous_stable</c>), returning immediately on <c>200 OK</c>.
    /// </summary>
    public async Task SetStableAsync(RepoKey key, HostedBuild build)
    {
        if (Job is not null || !selection.Shows(key, build) || State is not { CanManage: true } state
            || !state.WithPointers(state.Builds.First(b => b.Tag == build.Tag)).CanSetStable) return;
        var job = new PublishJob(PublishJobKind.Stable, key, state.Name) { Build = build.Build, Tag = build.Tag };
        var session = selection.Session;
        Job = job;
        Notice = null;
        Raise();
        try
        {
            var capturedToken = token;
            var release = await new PublishClient(launcher.Http, launcher.Site, capturedToken).SetStableAsync(key, build.Tag, job.Cancellation.Token);
            if (session != selection.Session) return;
            var resolved = release.ResolvedTag;
            if (resolved.Length > 0)
            {
                selection.Update(key, current => current with
                {
                    StableTag = resolved,
                    Stable = resolved,
                    PreviousStableTag = release.PreviousStable,
                });
            }
            var message = build.IsPreviousStable ? S.StableRolledBack(resolved) : S.StableSwitched(resolved);
            Notify(new PublishNotice($"{job.Name} — {message}", false, key, true));
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
        }
        catch (PublishException e)
        {
            if (!Expired(e, session) && session == Session) Notice = new PublishNotice($"{job.Name} — {S.PublishError(e, host: Host)}", true, key, false);
        }
        finally
        {
            if (Job == job) Job = null;
            job.Cancellation.Dispose();
            Raise();
        }
        if (session == Session && HasProject(key)) await RefreshStateAsync(key);
    }

    /// <summary>Failed builds and releases put away with Got it.</summary>
    public bool IsDismissed(HostedBuild build) => Selected is not null && settings.Project(Selected)?.Dismissed.Contains(build.Tag) == true;

    public void Dismiss(RepoKey key, HostedBuild build)
    {
        if (!selection.Shows(key, build)) return;
        settings = settingsStore.UpdateProject(key, p => p with { Dismissed = [.. p.Dismissed.Where(t => t != build.Tag).TakeLast(19), build.Tag] });
        Raise();
    }

    /// <summary>Test the selected Windows package, even when the channel has moved on.</summary>
    public async Task<(string Text, bool Installed)> InstallHereAsync(RepoKey key, HostedBuild build, ReleaseChannel channel)
    {
        if (!selection.Shows(key, build) || build.Status != HostedBuild.Ready || State is not { IsRuntime: false, IsService: false } state) return ("", false);
        var session = Session;
        try
        {
            var store = launcher.Store;
            var package = await store.WindowsReleaseAsync(state.Repo, build.Tag);
            if (session != Session) return ("", false);
            var origin = new AppOrigin(state.Repo, state.RepositoryId > 0 ? state.RepositoryId : null, build.Tag);
            var app = await launcher.InstallFromStoreAsync(package, origin, state.Name, channel);
            if (app.Origin is { } installed && installed.UpdateChannel != channel) await launcher.SetChannelAsync(app.Id, channel);
            return (S.InstalledBuild(build.Tag, channel), true);
        }
        catch (OperationCanceledException)
        {
            return ("", false);
        }
        catch (Exception e) when (e is GizletException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            if (session == Session) _ = RefreshStateAsync(key);
            return (S.Error(e), false);
        }
    }

    // --- GitHub and deleting -------------------------------------------------------------------

    public Task<GithubRepos> GithubReposAsync(string? query) => Signed(() => Client().GithubReposAsync(query));

    public async Task BindAsync(RepoKey key, string repo)
    {
        if (key != Selected || State is not { CanManage: true, IsHosted: true }) return;
        var session = Session;
        var bound = await Signed(() => Client().BindAsync(key, repo));
        if (session == Session && selection.Update(key, s => s with { Github = bound })) Raise();
    }

    public async Task UnbindAsync(RepoKey key)
    {
        if (key != Selected || State is not { CanManage: true, IsHosted: true }) return;
        var session = Session;
        await Signed(async () =>
        {
            await Client().UnbindAsync(key);
            return true;
        });
        if (session == Session && selection.Update(key, s => s with { Github = null })) Raise();
    }

    public async Task DeleteAsync(RepoKey key, string confirm)
    {
        if (key != Selected || State is not { CanManage: true, IsHosted: true } state || state.Slug != confirm || Job?.Key == key) return;
        var session = Session;
        await Signed(async () =>
        {
            await Client().DeleteAsync(key, confirm);
            return true;
        });
        if (session != Session) return;
        settings = settingsStore.Update(s => s with
        {
            Selected = null,
            Projects = s.Projects.Where(p => p.Key != key.ToString()).ToDictionary(StringComparer.Ordinal),
        });
        ReplaceList((Gizlets ?? []).Where(g => g.Repo != key.ToString()));
        Notice = new PublishNotice(S.Deleted(key.ToString()), false, key, false);
        await RefreshAsync();
    }

    // --- Links -----------------------------------------------------------------------------------

    /// <summary>Minimum Gizlet ID length permitted for this account (default 6).</summary>
    public int LinkMinLength => Account?.EffectiveLinkMinLength ?? GizletLinkValidation.DefaultMinLength;

    /// <summary>Checks availability of a candidate Gizlet ID for <paramref name="repo"/> (defaulting to the selected gizlet).</summary>
    public Task<GizletLinkAvailability> CheckLinkAsync(string id, string? repo = null, CancellationToken cancellationToken = default) =>
        Client().CheckLinkAsync(id, repo ?? Selected?.ToString(), cancellationToken);

    /// <summary>Assigns or updates the custom Gizlet ID for <paramref name="key"/>.</summary>
    public async Task<GizletLinkInfo?> SaveLinkAsync(RepoKey key, string id)
    {
        var session = selection.Session;
        if (key != Selected || State?.CanManage != true) return null;
        var saved = await Signed(() => Client().SetLinkAsync(key, id));
        if (session != selection.Session) return null;
        selection.Update(key, s => s with { ShortLink = saved.Id, GizletId = saved.Id, ShortUrl = saved.Url });
        Raise();
        return saved;
    }

    /// <summary>Removes the custom Gizlet ID from <paramref name="key"/>.</summary>
    public async Task<bool> RemoveLinkAsync(RepoKey key)
    {
        if (key != Selected || State?.CanManage != true) return false;
        var session = selection.Session;
        await Signed(async () =>
        {
            await Client().RemoveLinkAsync(key);
            return true;
        });
        if (session != selection.Session) return false;
        selection.Update(key, s => s with { ShortLink = null, GizletId = null, ShortUrl = null });
        Raise();
        return true;
    }

    /// <summary>The short link on the active site, else the page: what <c>Copy short link</c> and <c>Copy install link</c> copy.</summary>
    public string? ShortLinkText(HostedState? state) => state is null ? null
        : state.EffectiveGizletId is { Length: > 0 } link && link.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? $"{launcher.Site.OriginText}/{link}"
        : state.ShareUrl?.ToString();

    /// <summary>
    /// Opens a page of the active site, or of an official site, in the default browser: the page
    /// links in answers start with https and are rewritten to the mirror in use.
    /// </summary>
    public void OpenSiteUrl(Uri url)
    {
        if (launcher.Site.IsSameOrigin(url) || url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && launcher.Site.Mirrors.IsOfficial(url.Host))
        {
            Launcher.OpenUrl(url);
        }
    }

    /// <summary>The active site's page for linking a GitHub sign-in to the account.</summary>
    public void OpenAccountProfile() => Launcher.OpenUrl(new Uri($"{launcher.Site.OriginText}/account#profile"));

    /// <summary>The tray icon's tooltip while something runs.</summary>
    public string? TrayText => Job switch
    {
        null => null,
        { Kind: PublishJobKind.Upload, Progress.Stage: UploadStage.Interrupted } job => S.TrayInterrupted(job.Name),
        { Checking: true } job => S.TrayChecking(job.Name, job.Tag ?? ""),
        { } job => S.TrayUploading(job.Name, job.Build, job.Progress?.Fraction ?? 0),
    };

    // --- Plumbing ----------------------------------------------------------------------------------

    /// <summary>Runs a request for the page, which shows its error; a token no longer good signs out first.</summary>
    async Task<T> Signed<T>(Func<Task<T>> request)
    {
        var session = selection.Session;
        try
        {
            return await request();
        }
        catch (PublishException e)
        {
            Expired(e, session);
            throw;
        }
    }

    void Notify(PublishNotice notice)
    {
        Notice = notice;
        Noticed?.Invoke(this, notice);
    }

    void OnProgress(PublishJob job, UploadProgress progress)
    {
        var stageChanged = job.Progress?.Stage != progress.Stage;
        job.Progress = progress;
        if (stageChanged)
        {
            OnUi(Raise);
            return;
        }
        if (Interlocked.Exchange(ref progressQueued, 1) == 1) return;
        dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            Volatile.Write(ref progressQueued, 0);
            Progressed?.Invoke(this, EventArgs.Empty);
        });
    }

    void Raise() => OnUi(() => Changed?.Invoke(this, EventArgs.Empty));

    void OnUi(Action action)
    {
        if (dispatcher.HasThreadAccess) action();
        else dispatcher.TryEnqueue(() => action());
    }
}
