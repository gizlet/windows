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
/// The publish console's state, kept while pages are built again: the gizlet.io sign-in (device flow,
/// <c>gizlet-desktop</c>, its token DPAPI-encrypted in <c>device/account.token</c>), the account's
/// hosted gizlets and the one shown, its project folder on this PC and what was found there, and the
/// upload or stable release running, which goes on while the window is closed. Requests go to the
/// active site, as the Store's do.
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
    CancellationTokenSource? scanCancel;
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
                Pending = authorization;
                OpenVerification();
                Raise();
            }), cancellationToken: cancel.Token);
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
        Gizlets = null;
        selection.Reset();
        Scan = null;
        ScanMessage = null;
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

    // --- The hosted gizlets --------------------------------------------------------------------

    /// <summary>The account's hosted gizlets; null until read.</summary>
    public IReadOnlyList<HostedSummary>? Gizlets { get; private set; }
    /// <summary>The hosted gizlet shown; answers about another, or from before signing in again, are dropped.</summary>
    public RepoKey? Selected => selection.Key;
    public HostedState? State => selection.State;
    public bool Loading { get; private set; }
    public string? LoadError { get; private set; }

    /// <summary>The tab shown: <c>builds</c>, <c>github</c> or <c>settings</c>.</summary>
    public string Tab { get; set; } = "builds";

    public HostedSummary? Summary => Selected is null ? null : Gizlets?.FirstOrDefault(g => g.Repo == Selected.ToString());

    /// <summary>The page was opened: read what has not been read yet.</summary>
    public Task OpenedAsync() => token is not null && (Gizlets is null || Account is null) && !Loading ? RefreshAsync() : Task.CompletedTask;

    /// <summary>Reads the account, its hosted gizlets and the shown one's state again.</summary>
    public async Task RefreshAsync()
    {
        if (token is null || Loading) return;
        Loading = true;
        Raise();
        var session = selection.Session;
        try
        {
            var client = Client();
            var account = Account ?? await client.MeAsync();
            var gizlets = await client.ListManagedAsync();
            // Signed out, or in again, meanwhile: this answer is the old sign-in's, and is dropped below.
            if (session != selection.Session) throw new OperationCanceledException();
            Account = account;
            Gizlets = gizlets;
            var keys = gizlets.Select(g => g.Repo).ToList();
            var pick = Selected?.ToString() is { } shown && keys.Contains(shown) ? shown
                : settings.Selected is { } remembered && keys.Contains(remembered) ? remembered
                : keys.FirstOrDefault();
            var key = RepoKey.TryParse(pick, out var parsed) ? parsed : null;
            if (key != Selected)
            {
                Scan = null;
                ScanMessage = null;
            }
            selection.Select(key);
            if (key is not null)
            {
                var ticket = selection.Ask(key);
                selection.Apply(ticket, await client.ManageAsync(key));
            }
            LoadError = null;
        }
        catch (OperationCanceledException) when (session != selection.Session)
        {
        }
        catch (PublishException e)
        {
            if (!Expired(e, session) && session == selection.Session) LoadError = S.PublishError(e, host: Host);
        }
        finally
        {
            Loading = false;
            Raise();
        }
        // A refresh the new sign-in asked for meanwhile found this one running and returned: run it now.
        if (session != selection.Session)
        {
            if (token is not null) _ = RefreshAsync();
            return;
        }
        if (Selected is not null && Scan is null && !Scanning && ScanMessage is null) _ = RescanAsync();
    }

    public async Task SelectAsync(RepoKey key)
    {
        if (key == Selected) return;
        selection.Select(key);
        Scan = null;
        ScanMessage = null;
        Notice = null;
        settings = settingsStore.Update(s => s with { Selected = key.ToString() });
        Raise();
        await RefreshStateAsync(key);
        _ = RescanAsync();
    }

    /// <summary>The shown gizlet's state, read again.</summary>
    public async Task RefreshStateAsync(RepoKey? key = null)
    {
        key ??= Selected;
        if (key is null || token is null) return;
        var ticket = selection.Ask(key);
        try
        {
            if (selection.Apply(ticket, await Client().ManageAsync(key))) LoadError = null;
        }
        catch (PublishException e)
        {
            if (!Expired(e, ticket.Session) && key == Selected && ticket.Session == selection.Session) LoadError = S.PublishError(e, host: Host);
        }
        Raise();
    }

    // --- The project folder --------------------------------------------------------------------

    public string? Folder => Selected is null ? null : settings.Project(Selected)?.Folder is { Length: > 0 } folder ? folder : null;
    public ProjectScan? Scan { get; private set; }

    /// <summary>Why the folder could not be scanned.</summary>
    public string? ScanMessage { get; private set; }
    public bool Scanning { get; private set; }

    /// <summary>The last build uploaded from this PC for the shown gizlet, and what it held.</summary>
    public UploadedBuild? Uploaded => Selected is null ? null : settings.Project(Selected)?.Uploaded;

    public void SetFolder(string folder)
    {
        if (Selected is not { } key) return;
        settings = settingsStore.UpdateProject(key, p => p with { Folder = folder });
        Scan = null;
        ScanMessage = null;
        _ = RescanAsync();
    }

    /// <summary>Scans the shown gizlet's folder: gizlet.toml as the server reads it, its store files and the newest packages.</summary>
    public async Task RescanAsync()
    {
        var key = Selected;
        var folder = Folder;
        if (key is null || folder is null || Job is { Kind: PublishJobKind.Upload, Checking: false } && Job.Key == key) return;
        scanCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        scanCancel = cancel;
        Scanning = true;
        ScanMessage = null;
        Raise();
        try
        {
            var text = await Task.Run(() => GizletToml.Read(folder), cancel.Token);
            var toml = await Client().InspectAsync(text, cancel.Token);
            var reusable = State is { } st && st.Repo == key.ToString() ? st.ReusableArtPaths : null;
            var scan = await scanner.ScanAsync(folder, text, toml, reusableArt: reusable, cancellationToken: cancel.Token);
            if (!cancel.IsCancellationRequested && key == Selected) Scan = scan;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            Scan = null;
            ScanMessage = S.NoToml(folder);
        }
        catch (PublishException e)
        {
            Scan = null;
            ScanMessage = e.Code == PublishErrors.BadToml ? S.BadToml(e.Detail) : S.PublishError(e, host: Host);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException)
        {
            Scan = null;
            ScanMessage = S.FolderUnreadable(e.Message);
        }
        finally
        {
            if (scanCancel == cancel)
            {
                scanCancel = null;
                Scanning = false;
            }
            cancel.Dispose();
            Raise();
        }
    }

    /// <summary>Reads a folder's gizlet.toml as the server reads it, for a new gizlet.</summary>
    public async Task<(string Text, TomlInspection Toml)> InspectAsync(string folder)
    {
        var text = await Task.Run(() => GizletToml.Read(folder));
        return (text, await Client().InspectAsync(text));
    }

    /// <summary>
    /// Creates a hosted gizlet from a project, remembers its folder and shows it; with
    /// <paramref name="writeHosted"/>, writes its key into the project's gizlet.toml. Returns what to
    /// say: created, or created but gizlet.toml left as it was.
    /// </summary>
    public async Task<string> CreateAsync(string folder, TomlInspection toml, string slug, bool writeHosted)
    {
        var created = await Client().CreateAsync(slug, toml.Id, toml.Name, toml.Version);
        var key = RepoKey.TryParse(created.Repo, out var parsed) && parsed.IsHosted ? parsed : RepoKey.Hosted(Account?.Handle ?? created.Owner, slug);
        settings = settingsStore.UpdateProject(key, p => p with { Folder = folder });
        settings = settingsStore.Update(s => s with { Selected = key.ToString() });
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
        selection.Select(key);
        selection.Apply(selection.Ask(key), created);
        Scan = null;
        ScanMessage = null;
        Tab = "builds";
        Gizlets = [.. Gizlets ?? [], new HostedSummary { Repo = key.ToString(), Owner = key.Owner, Slug = key.Name, Id = created.Id, Name = created.Name, Version = created.Version, NextBuild = created.NextBuild }];
        Raise();
        _ = RefreshAsync();
        return message;
    }

    // --- Builds, stable releases and versions --------------------------------------------------

    public PublishJob? Job { get; private set; }

    /// <summary>An upload or a check runs: closing the window only hides it.</summary>
    public bool Busy => Job is not null;

    /// <summary>Why the last upload or stable release stopped.</summary>
    public string? JobMessage { get; private set; }

    /// <summary>The last build ready or failed, or stable release live or failed, until put away.</summary>
    public PublishNotice? Notice { get; private set; }

    public void DismissNotice()
    {
        Notice = null;
        JobMessage = null;
        Raise();
    }

    /// <summary>Uploads the scanned folder as a new build, then waits for its checks.</summary>
    public async Task UploadAsync()
    {
        if (Job is not null || Selected is not { } key || Scan is not { Complete: true } scan || State is not { } state || (state.Id.Length > 0 && scan.Toml.Id != state.Id)) return;
        var job = new PublishJob(PublishJobKind.Upload, key, state.Name);
        var fingerprint = scan.Fingerprint;
        var session = selection.Session;
        var capturedToken = token;
        PublishClient ActiveClient() => new(launcher.Http, launcher.Site, capturedToken);
        job.Uploader = new BuildUploader(ActiveClient, key)
        {
            Opened = opened => OnUi(() =>
            {
                job.Build = opened.Build;
                job.Tag = opened.Tag;
                Raise();
            }),
            Submitted = opened => OnUi(() =>
            {
                settings = settingsStore.UpdateProject(key, p => p with { Uploaded = new UploadedBuild(opened.Build, fingerprint, opened.Version.Split('-', 2)[0]) });
                Raise();
                _ = RefreshStateAsync(key);
            }),
        };
        Job = job;
        JobMessage = null;
        Notice = null;
        Raise();
        try
        {
            var result = await job.Uploader.RunAsync(scan, new Callback<UploadProgress>(progress => OnProgress(job, progress)), job.Cancellation.Token);
            selection.Apply(selection.Ask(key), result.State);
            var ready = result.Build.Status == HostedBuild.Ready;
            Notify(new PublishNotice(ready ? S.BuildReady(result.Build.Build, result.Build.Tag) : S.BuildFailedShort(result.Build.Build, result.Build.Tag), !ready, key, ready));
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
                JobMessage = S.PublishError(shown, host: Host);
            }
        }
        finally
        {
            if (Job == job) Job = null;
            job.Cancellation.Dispose();
            Raise();
        }
        if (key == Selected && token is not null) await RefreshStateAsync(key);
    }

    /// <summary>An interrupted upload tries again now.</summary>
    public void ResumeUpload() => Job?.Uploader?.ResumeNow();

    public void StopUpload() => Job?.Cancellation.Cancel();

    /// <summary>
    /// Synchronously points the <c>stable</c> channel at any ready release of <paramref name="key"/>
    /// (or rolls back to <c>previous_stable</c>), returning immediately on <c>200 OK</c>.
    /// </summary>
    public async Task SetStableAsync(RepoKey key, HostedBuild build)
    {
        if (Job is not null || !selection.Shows(key, build) || State is not { } state) return;
        var job = new PublishJob(PublishJobKind.Stable, key, state.Name) { Build = build.Build, Tag = build.Tag };
        var session = selection.Session;
        Job = job;
        JobMessage = null;
        Notice = null;
        Raise();
        try
        {
            var capturedToken = token;
            var release = await new PublishClient(launcher.Http, launcher.Site, capturedToken).SetStableAsync(key, build.Tag, job.Cancellation.Token);
            if (session != selection.Session) return;
            var resolved = release.ResolvedTag;
            var message = build.IsPreviousStable ? S.StableRolledBack(resolved) : S.StableSwitched(resolved);
            Notify(new PublishNotice(message, false, key, true));
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
        }
        catch (PublishException e)
        {
            if (!Expired(e, session) && session == selection.Session) JobMessage = S.PublishError(e, host: Host);
        }
        finally
        {
            if (Job == job) Job = null;
            job.Cancellation.Dispose();
            Raise();
        }
        if (key == Selected && token is not null) await RefreshStateAsync(key);
    }

    /// <summary>Failed builds and releases put away with Got it.</summary>
    public bool IsDismissed(HostedBuild build) => Selected is not null && settings.Project(Selected)?.Dismissed.Contains(build.Tag) == true;

    public void Dismiss(HostedBuild build)
    {
        if (Selected is not { } key) return;
        settings = settingsStore.UpdateProject(key, p => p with { Dismissed = [.. p.Dismissed.Where(t => t != build.Tag).TakeLast(19), build.Tag] });
        Raise();
    }

    /// <summary>
    /// Installs the newest dev build on this PC through the Store, on the dev channel. When the dev
    /// channel offers another build than the one shown, nothing is installed and the list is read
    /// again; what is said names the release actually installed. Empty when cancelled.
    /// </summary>
    public async Task<(string Text, bool Installed)> InstallDevAsync(RepoKey key, HostedBuild build)
    {
        if (!selection.Shows(key, build)) return ("", false);
        try
        {
            // The package the dev channel would install now, checked to be this row's before anything is installed.
            var gizlet = await launcher.Store.GizletAsync(key.ToString());
            var install = await launcher.Store.InstallAsync(gizlet, ReleaseChannel.Dev);
            if (install.Tag != build.Tag || install.Package is null)
            {
                _ = RefreshStateAsync(key);
                return (S.NotNewestDev(build.Build, build.Tag), false);
            }
            launcher.AppUpdates.Remember(gizlet);
            var app = await launcher.InstallFromStoreAsync(install.Package, new AppOrigin(install.Repo, install.RepositoryId, install.Tag),
                gizlet.NameIn(S.Language), ReleaseChannel.Dev);
            if (app.Origin is { UpdateChannel: not ReleaseChannel.Dev }) await launcher.SetChannelAsync(app.Id, ReleaseChannel.Dev);
            return (S.InstalledDev(install.Tag), true);
        }
        catch (OperationCanceledException)
        {
            return ("", false);
        }
        catch (Exception e) when (e is GizletException or IOException or UnauthorizedAccessException or HttpRequestException)
        {
            return (S.Error(e), false);
        }
    }

    // --- GitHub and deleting -------------------------------------------------------------------

    public Task<GithubRepos> GithubReposAsync(string? query) => Signed(() => Client().GithubReposAsync(query));

    public async Task BindAsync(string repo)
    {
        if (Selected is not { } key) return;
        var bound = await Signed(() => Client().BindAsync(key, repo));
        selection.Update(key, s => s with { Github = bound });
        Raise();
    }

    public async Task UnbindAsync()
    {
        if (Selected is not { } key) return;
        await Signed(async () =>
        {
            await Client().UnbindAsync(key);
            return true;
        });
        selection.Update(key, s => s with { Github = null });
        Raise();
    }

    /// <summary>Deletes the shown gizlet for good and forgets its folder.</summary>
    public async Task DeleteAsync(string confirm)
    {
        if (Selected is not { } key) return;
        await Signed(async () =>
        {
            await Client().DeleteAsync(key, confirm);
            return true;
        });
        settings = settingsStore.Update(s => s with
        {
            Selected = null,
            Projects = s.Projects.Where(p => p.Key != key.ToString()).ToDictionary(StringComparer.Ordinal),
        });
        Gizlets = Gizlets?.Where(g => g.Repo != key.ToString()).ToList();
        selection.Select(null);
        Scan = null;
        Tab = "builds";
        Notice = new PublishNotice(S.Deleted(key.ToString()), false, key, false);
        Raise();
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
        var saved = await Signed(() => Client().SetLinkAsync(key, id));
        if (session != selection.Session) return null;
        selection.Update(key, s => s with { ShortLink = saved.Id, GizletId = saved.Id, ShortUrl = saved.Url });
        if (Gizlets is { } list)
        {
            Gizlets = list.Select(g => g.Repo == key.ToString() ? g with { GizletId = saved.Id } : g).ToList();
        }
        Raise();
        return saved;
    }

    /// <summary>Removes the custom Gizlet ID from <paramref name="key"/>.</summary>
    public async Task<bool> RemoveLinkAsync(RepoKey key)
    {
        var session = selection.Session;
        await Signed(async () =>
        {
            await Client().RemoveLinkAsync(key);
            return true;
        });
        if (session != selection.Session) return false;
        selection.Update(key, s => s with { ShortLink = null, GizletId = null, ShortUrl = null });
        if (Gizlets is { } list)
        {
            Gizlets = list.Select(g => g.Repo == key.ToString() ? g with { GizletId = null, Link = null } : g).ToList();
        }
        Raise();
        return true;
    }

    /// <summary>The short link on the active site, else the page: what <c>Copy short link</c> and <c>Copy install link</c> copy.</summary>
    public string? ShortLinkText => State is not { } state ? null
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
