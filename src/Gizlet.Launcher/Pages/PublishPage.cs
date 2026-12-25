using Gizlet.Core.Publish;
using Gizlet.Core.Store;
using Gizlet.Launcher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

using static Gizlet.Launcher.Pages.Looks;

namespace Gizlet.Launcher.Pages;

/// <summary>My Gizlets: a searchable list of managed projects, with one inline history at a time.</summary>
sealed class PublishPage : LauncherPage
{
    const string AppInstallUrl = "https://github.com/apps/gizlet/installations/new";

    readonly Publishing publishing;
    readonly StackPanel body = new() { Spacing = 12 };
    readonly InfoBar message = Ui.InfoBar();
    readonly TextBlock accountLine = Ui.Secondary("", "BodyTextBlockStyle", wrap: false);
    readonly DropDownButton accountButton;
    readonly TextBox search = new() { PlaceholderText = S.SearchProjects };
    readonly Grid toolbar = new() { ColumnSpacing = 8 };
    readonly Button refresh;
    readonly Button create;
    readonly SemaphoreSlim detailSlots = new(4);
    readonly TextBox repoSearch = new() { PlaceholderText = S.SearchRepos, MinWidth = 200 };
    readonly DispatcherQueueTimer searchTimer;
    long session = -1;
    bool compact;
    bool shown;
    string? local;
    InfoBarSeverity localSeverity;
    Uri? localAction;
    GithubRepos? repos;
    string? reposError;
    bool reposLoading;
    int reposAsked;
    CancellationTokenSource? linkCheckCancel;
    string? linkDraftRepo;
    string? linkDraft;
    readonly HashSet<string> busyLinkRepos = new(StringComparer.Ordinal);

    public PublishPage(Services.Launcher launcher) : base(launcher)
    {
        publishing = launcher.Publishing;
        var signOut = new MenuFlyoutItem { Text = S.SignOut, Icon = Ui.Glyph("\uE8AC") };
        signOut.Click += (_, _) => publishing.SignOut();
        AutomationProperties.SetAutomationId(signOut, "PublishSignOut");
        var menu = new MenuFlyout();
        menu.Items.Add(signOut);
        accountLine.MaxWidth = 190;
        accountButton = new DropDownButton { Content = Ui.Row(8, Ui.Glyph("\uE77B"), accountLine), Flyout = menu };
        var title = new Grid { ColumnSpacing = 12 };
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(title, Ui.Title(S.Publish), 0);
        Place(title, accountButton, 1);

        Ui.AutomationName(search, S.SearchProjects);
        AutomationProperties.SetAutomationId(search, "PublishSearch");
        search.TextChanged += (_, _) => { if (shown) Render(); };
        create = Ui.Button(S.NewGizlet, () => _ = NewGizletAsync(), "\uE710");
        AutomationProperties.SetAutomationId(create, "PublishNew");
        refresh = Ui.Button(S.Refresh, Refresh);
        refresh.Content = Ui.Glyph("\uE72C");
        ToolTipService.SetToolTip(refresh, S.Refresh);
        AutomationProperties.SetAutomationId(refresh, "PublishRefresh");
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(toolbar, search, 0);
        Place(toolbar, refresh, 1);
        Place(toolbar, create, 2);
        toolbar.SizeChanged += (_, args) =>
        {
            var narrow = args.NewSize.Width < 640;
            if (compact == narrow || args.NewSize.Width <= 0) return;
            compact = narrow;
            accountLine.MaxWidth = compact ? 106 : 190;
            if (shown) Render();
        };
        message.Closed += (_, e) =>
        {
            if (e.Reason != InfoBarCloseReason.CloseButton) return;
            local = null;
            localAction = null;
            publishing.DismissNotice();
        };
        Ui.AutomationName(repoSearch, S.SearchRepos);
        searchTimer = DispatcherQueue.CreateTimer();
        searchTimer.Interval = TimeSpan.FromMilliseconds(400);
        searchTimer.IsRepeating = false;
        searchTimer.Tick += (_, _) => _ = LoadReposAsync();
        repoSearch.TextChanged += (_, _) =>
        {
            searchTimer.Stop();
            searchTimer.Start();
        };
        var page = Ui.Page(Ui.Stack(16, title, toolbar, message, body));
        AutomationProperties.SetAutomationId(page, "PublishScroll");
        Content = page;
    }

    public override void Shown()
    {
        if (shown) return;
        shown = true;
        publishing.Changed += OnChanged;
        publishing.Progressed += OnProgressed;
        Render();
        _ = publishing.OpenedAsync();
    }

    public override void Hidden()
    {
        shown = false;
        publishing.Changed -= OnChanged;
        publishing.Progressed -= OnProgressed;
        publishing.Expand(null);
        searchTimer.Stop();
        linkCheckCancel?.Cancel();
    }

    public override bool FocusSearch()
    {
        if (publishing.SignedIn)
        {
            search.Focus(FocusState.Programmatic);
            search.SelectAll();
        }
        return true;
    }

    public override void Refresh()
    {
        ResetRepos();
        local = null;
        _ = publishing.RefreshAsync();
    }

    void ResetRepos()
    {
        reposAsked++;
        repos = null;
        reposLoading = false;
        reposError = null;
        repoSearch.Text = "";
        searchTimer.Stop();
    }

    void OnChanged(object? sender, EventArgs e) => Render();

    void OnProgressed(object? sender, EventArgs e)
    {
        if (publishing.TrayText is { } text) message.Message = text;
    }

    void Render()
    {
        if (!shown) return;
        if (session != publishing.Session)
        {
            session = publishing.Session;
            local = null;
            localAction = null;
            linkDraftRepo = null;
            linkCheckCancel?.Cancel();
            ResetRepos();
            search.Text = "";
        }
        var searching = repoSearch.FocusState != FocusState.Unfocused;
        body.Children.Clear();
        toolbar.Visibility = accountButton.Visibility = publishing.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        accountLine.Text = publishing.Account is { } me ? $"@{me.Handle}" : publishing.Host;
        var account = publishing.Account is { } owner ? S.SignedInAs($"{owner.Shown} (@{owner.Handle})") : publishing.Host;
        Ui.AutomationName(accountButton, account);
        ToolTipService.SetToolTip(accountButton, account);
        refresh.IsEnabled = !publishing.Loading;
        create.IsEnabled = publishing.Account is not null;
        create.Visibility = publishing.Gizlets?.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowMessage();
        if (!publishing.SignedIn)
        {
            body.Children.Add(publishing.Pending is { } pending ? CodePanel(pending) : SignInPanel());
            return;
        }
        if (publishing.LoadError is { } error) body.Children.Add(ErrorPanel(error));
        if (publishing.Gizlets is null)
        {
            if (publishing.LoadError is null) body.Children.Add(Spinner());
            return;
        }
        if (publishing.Loading) body.Children.Add(new ProgressBar { IsIndeterminate = true });
        if (publishing.Gizlets.Count == 0)
        {
            body.Children.Add(EmptyPanel());
            return;
        }
        var results = publishing.Search(search.Text);
        if (results.Count == 0)
        {
            body.Children.Add(Centered(Ui.Strong(S.NothingFound), Ui.Button(S.ClearSearch, () => search.Text = "")));
            return;
        }
        var rows = new StackPanel();
        foreach (var summary in results)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(78));
            var key = RepoKey.Parse(summary.Repo);
            rows.Children.Add(ProjectRow(key, summary));
            if (key == publishing.Selected) rows.Children.Add(Expanded(key));
        }
        body.Children.Add(Ui.Card(rows, 0));
        if (searching && repoSearch.IsLoaded)
        {
            repoSearch.Focus(FocusState.Programmatic);
            repoSearch.SelectionStart = repoSearch.Text.Length;
        }
    }

    void ShowMessage()
    {
        message.ActionButton = null;
        message.Title = "";
        message.IsClosable = publishing.Job is null;
        if (publishing.Job is { } job)
        {
            var interrupted = job.Progress?.Stage == UploadStage.Interrupted;
            message.Severity = interrupted ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            message.Message = publishing.TrayText ?? job.Name;
            if (job.Kind == PublishJobKind.Upload)
            {
                message.ActionButton = interrupted ? Ui.Button(S.ContinueUpload, () => job.Uploader?.ResumeNow())
                    : Ui.Button(S.ViewProgress, () => _ = UploadDialogAsync(job.Key, job.Name));
            }
        }
        else if (local is not null)
        {
            message.Severity = localSeverity;
            message.Message = local;
            if (localAction is { } action) message.ActionButton = Ui.Button(S.InstallApp, () => Services.Launcher.OpenUrl(action));
        }
        else if (publishing.Notice is { } notice)
        {
            message.Severity = notice.Failed ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
            message.Message = notice.Text;
            if (publishing.HasProject(notice.Key))
            {
                message.ActionButton = Ui.Button(S.AllBuilds, () =>
                {
                    if (!publishing.Search(search.Text).Any(g => g.Repo == notice.Key.ToString())) search.Text = "";
                    publishing.Tab = "builds";
                    publishing.Expand(notice.Key);
                    Render();
                });
            }
        }
        else if (!publishing.SignedIn && publishing.AccountMessage is { } why)
        {
            message.Severity = InfoBarSeverity.Warning;
            message.Message = why;
        }
        else
        {
            message.IsOpen = false;
            return;
        }
        message.IsOpen = true;
    }

    void Say(string text, InfoBarSeverity severity = InfoBarSeverity.Success, Uri? action = null)
    {
        local = text;
        localSeverity = severity;
        localAction = action;
        ShowMessage();
    }

    static Border Centered(params UIElement[] children)
    {
        var stack = Ui.Stack(12, children);
        stack.HorizontalAlignment = HorizontalAlignment.Center;
        stack.MaxWidth = 560;
        foreach (var child in children)
        {
            if (child is FrameworkElement element) element.HorizontalAlignment = HorizontalAlignment.Center;
            if (child is TextBlock text) text.TextAlignment = TextAlignment.Center;
        }
        return Ui.Card(stack, 32);
    }

    static StackPanel Spinner()
    {
        var ring = new ProgressRing { IsActive = true, Width = 20, Height = 20 };
        return Ui.Row(12, ring, Ui.Text(S.Loading));
    }

    Border ErrorPanel(string error) => Ui.Card(Ui.Stack(12, Ui.Text(error), Ui.Button(S.Retry, () => _ = publishing.RefreshAsync(), "\uE72C")));

    Border SignInPanel()
    {
        var signIn = Ui.Button(S.SignInGizlet, () => _ = publishing.SignInAsync(), "\uE77B", accent: true);
        AutomationProperties.SetAutomationId(signIn, "PublishSignIn");
        return Centered(Ui.AppIcon(null, null, "Gizlet", 56), Ui.Subtitle(S.SignInTitle), Ui.Secondary(S.SignInBody, "BodyTextBlockStyle"), signIn);
    }

    Border CodePanel(DeviceAuthorization pending)
    {
        var code = Ui.Text(pending.UserCode, "TitleLargeTextBlockStyle", wrap: false);
        code.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        code.IsTextSelectionEnabled = true;
        code.CharacterSpacing = 120;
        AutomationProperties.SetAutomationId(code, "PublishUserCode");
        var page = pending.VerificationUri is { } uri ? uri.Host + uri.AbsolutePath : publishing.Host + "/device";
        var waiting = Ui.Row(8, new ProgressRing { IsActive = true, Width = 16, Height = 16 }, Ui.Secondary(S.WaitingForConfirm, "BodyTextBlockStyle"));
        var buttons = Ui.Row(8, Ui.Button(S.OpenBrowserAgain, publishing.OpenVerification, "\uE774"), Ui.Button(S.Cancel, publishing.CancelSignIn));
        return Centered(Ui.Subtitle(S.ConfirmCodeTitle), code, Ui.Secondary(S.ConfirmCodeBody(page), "BodyTextBlockStyle"), waiting, buttons);
    }

    Border EmptyPanel()
    {
        var add = Ui.Button(S.NewGizlet, () => _ = NewGizletAsync(), "\uE710", accent: true);
        AutomationProperties.SetAutomationId(add, "PublishNew");
        return Centered(Ui.Subtitle(S.NoHostedTitle), Ui.Secondary(S.NoHostedBody, "BodyTextBlockStyle"), add);
    }

    Grid ProjectRow(RepoKey key, HostedSummary summary)
    {
        var expanded = key == publishing.Selected;
        var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(4, 5, 14, 5) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var summaryGrid = new Grid { ColumnSpacing = 12 };
        summaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        summaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        summaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var title = string.IsNullOrEmpty(summary.Name) ? key.Name : summary.Name;
        var icon = summary.EffectiveIconUrl is { } url && Launcher.Site.AllowsScheme(url) ? Launcher.Site.AssetUri(url) : null;
        Place(summaryGrid, Ui.Glyph(expanded ? "\uE70D" : "\uE76C", 12), 0);
        Place(summaryGrid, Ui.AppIcon(icon, null, title, 44), 1);
        var stable = Ui.Secondary("", wrap: false);
        var recent = Ui.Strong("—", wrap: false);
        var date = Ui.Secondary("—", wrap: false);
        var names = Ui.Stack(1, Ui.Strong(title, wrap: false), Ui.Secondary(summary.Repo, wrap: false), stable);
        Place(summaryGrid, names, 2);
        if (compact)
        {
            names.Children.Add(Ui.Row(10, recent, date));
        }
        else
        {
            summaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
            summaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
            Place(summaryGrid, Ui.Stack(2, Ui.Secondary(S.RecentBuild), recent), 3);
            Place(summaryGrid, Ui.Stack(2, Ui.Secondary(S.Updated), date), 4);
        }
        var open = Ui.Themed<Button>("Button", "Background=\"{ThemeResource SubtleFillColorTransparentBrush}\" BorderBrush=\"{ThemeResource SubtleFillColorTransparentBrush}\"");
        open.HorizontalAlignment = open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        open.Content = summaryGrid;
        open.Padding = new Thickness(8, 6, 8, 6);
        ToolTipService.SetToolTip(open, $"{title}\n{summary.Repo}");
        AutomationProperties.SetAutomationId(open, $"PublishProject:{key}");
        open.Click += (_, _) =>
        {
            linkCheckCancel?.Cancel();
            ResetRepos();
            publishing.Expand(expanded ? null : key);
        };
        Place(row, open, 0);
        var running = publishing.Job is { Kind: PublishJobKind.Upload } job && job.Key == key;
        var label = running ? S.ViewProgress : S.UploadBuild;
        var upload = Ui.Button(label, () => _ = UploadDialogAsync(key, title), "\uE898");
        if (compact) upload.Content = running ? S.ViewProgress : S.UploadCompact;
        Ui.AutomationName(upload, $"{label} · {title}");
        ToolTipService.SetToolTip(upload, label);
        AutomationProperties.SetAutomationId(upload, $"PublishUpload:{key}");
        Place(row, upload, 1);

        void Update(HostedState? state)
        {
            var current = state is null ? summary.Stable : state.EffectiveStableTag;
            stable.Text = current is { Length: > 0 } tag ? S.ChannelRelease(ReleaseChannel.Stable, tag)
                : state is null ? "—" : state.Builds.Count == 0 ? S.VisibilityNoBuild : S.NoStableRelease;
            var build = state?.RecentBuild;
            recent.Text = build?.Build is { } number ? $"#{number}" : "—";
            date.Text = build?.CreatedAt is { } updated ? S.Day(updated) : "—";
            upload.IsEnabled = running || !publishing.Busy && state?.CanManage != false;
            Ui.AutomationName(open, $"{title}, {summary.Repo}, {stable.Text}, {S.RecentBuild} {recent.Text}, {date.Text}");
        }
        var known = publishing.Details(key);
        Update(known);
        if (known is null && !expanded && publishing.ErrorFor(key) is null)
        {
            // WinUI reports the visible rectangle in the row's coordinates. No disk access here.
            var requested = false;
            var owner = session;
            row.EffectiveViewportChanged += async (_, args) =>
            {
                var rect = args.EffectiveViewport;
                if (requested || rect.Height <= 0 || rect.Y >= row.ActualHeight || rect.Y + rect.Height <= 0) return;
                requested = true;
                await Task.Yield(); // The first viewport update can precede Loaded.
                await detailSlots.WaitAsync();
                try
                {
                    if (!shown || owner != publishing.Session || !row.IsLoaded) return;
                    var state = await publishing.ReadStateAsync(key);
                    if (owner == publishing.Session && row.IsLoaded) Update(state);
                }
                finally { detailSlots.Release(); }
            };
        }
        return row;
    }

    StackPanel Expanded(RepoKey key)
    {
        var section = Ui.Stack(12);
        section.Padding = new Thickness(16, 2, 16, 16);
        if (publishing.ErrorFor(key) is { } error)
        {
            section.Children.Add(Ui.Text(error));
            section.Children.Add(Ui.Button(S.Retry, () => _ = publishing.RefreshStateAsync(key), "\uE72C"));
        }
        else if (publishing.State is not { } state) section.Children.Add(Spinner());
        else
        {
            var actions = Ui.Wrap(8);
            if (state.HasRelease)
            {
                if (state.ShareUrl is { } share) actions.Children.Add(Ui.Button(S.OpenPage, () => publishing.OpenSiteUrl(share), "\uE8A7"));
                if (publishing.ShortLinkText(state) is { } link) actions.Children.Add(Ui.Button(S.CopyShortLink, () => Copy(link), "\uE71B"));
            }
            var meta = Ui.Wrap(8, Dot(VisibilityTone(state)), Ui.Secondary(VisibilityText(state)),
                Pill(S.GizletSourceBadge(state.IsHosted, state.Github is not null), Tone.Neutral));
            if (S.GizletTypeBadge(state.GizletKind, state.Category, state.EffectiveGamePlatform, state.EffectiveSubcategories) is { Length: > 0 } type)
                meta.Children.Add(Pill(type, state.IsRuntime ? Tone.Accent : Tone.Neutral));
            if (state.VisibilityReason is { Length: > 0 } reason) ToolTipService.SetToolTip(meta, reason);
            if (compact) section.Children.Add(meta);
            else
            {
                var line = new Grid { ColumnSpacing = 12 };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Place(line, meta, 0);
                Place(line, actions, 1);
                section.Children.Add(line);
            }
            if (compact && actions.Children.Count > 0) section.Children.Add(actions);
            if ((!state.IsHosted || !state.CanManage) && publishing.Tab == "github") publishing.Tab = "builds";
            section.Children.Add(Tabs(state));
            switch (publishing.Tab)
            {
                case "github": section.Children.Add(GithubTab(state)); break;
                case "settings": section.Children.Add(SettingsTab(state)); break;
                default:
                    section.Children.Add(BuildList(state));
                    if (TypeConfigCard(state) is { } config) section.Children.Add(config);
                    break;
            }
        }
        return section;
    }

    async Task UploadDialogAsync(RepoKey key, string name)
    {
        local = null;
        await new PublishUploadDialog(publishing, key, name, Window.AppWindow.Id).ShowAsync(this);
    }

    static string VisibilityText(HostedState state) => !state.HasRelease ? S.VisibilityNoBuild : state.Visibility switch
    {
        "listed" => S.VisibilityListed,
        "published" or null => state.VisibilityReason is null ? S.VisibilityPublished : S.VisibilityAwaiting,
        _ => state.VisibilityReason ?? state.Visibility,
    };

    static Tone VisibilityTone(HostedState state) => !state.HasRelease ? Tone.Neutral : state.Visibility switch
    {
        "listed" => Tone.Success,
        "published" or null => state.VisibilityReason is null ? Tone.Success : Tone.Caution,
        "blocked" => Tone.Critical,
        _ => Tone.Neutral,
    };

    SelectorBar Tabs(HostedState state)
    {
        var bar = new SelectorBar();
        var items = new List<(string Tab, string Label, string Glyph)> { ("builds", S.TabBuilds, "\uE7B8") };
        if (state.IsHosted && state.CanManage) items.Add(("github", S.TabGithub, "\uE943"));
        items.Add(("settings", S.Settings, "\uE713"));
        foreach (var (tab, label, glyph) in items)
        {
            var item = new SelectorBarItem { Text = label, Tag = tab, IsSelected = publishing.Tab == tab, Icon = new FontIcon { Glyph = glyph } };
            AutomationProperties.SetAutomationId(item, $"PublishTab:{tab}");
            bar.Items.Add(item);
        }
        bar.SelectionChanged += (sender, _) =>
        {
            if (sender.SelectedItem?.Tag is not string tab || tab == publishing.Tab) return;
            publishing.Tab = tab;
            DispatcherQueue.TryEnqueue(Render);
        };
        return bar;
    }

    // --- The Build tab ---------------------------------------------------------------------------

    /// <summary>Type-adapted configuration summary for Runtime, Runner/Emulator games, Services, and Games.</summary>
    static Border? TypeConfigCard(HostedState state)
    {
        if (!state.HasTypeDetails) return null;
        var rows = new StackPanel { Spacing = 8 };
        void AddFact(string label, FrameworkElement value)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Place(row, Ui.Secondary(label, "BodyTextBlockStyle", wrap: false), 0);
            Place(row, value, 1);
            rows.Children.Add(row);
        }
        TextBlock MonoValue(string text)
        {
            var block = Ui.Text(text);
            block.FontFamily = Mono();
            block.IsTextSelectionEnabled = true;
            return block;
        }
        Ui.WrapPanel BadgeList(IEnumerable<string> items)
        {
            var row = Ui.Wrap(6);
            foreach (var item in items) row.Children.Add(Pill(item, Tone.Neutral));
            return row;
        }

        var titleText = Ui.Strong(S.TypeConfigTitle(state.IsRuntime, state.IsService));
        FrameworkElement titleElement = S.GizletTypeBadge(state.GizletKind, state.Category, state.EffectiveGamePlatform, state.EffectiveSubcategories) is { Length: > 0 } badge
            ? Ui.InlineTitle(titleText, Pill(badge, state.IsRuntime ? Tone.Accent : Tone.Neutral))
            : titleText;
        var heading = Ui.LeadingRow(10,
            Tile(state.IsRuntime ? "\uE950" : state.IsService ? "\uE968" : "\uE7FC", state.IsRuntime ? Tone.Accent : Tone.Neutral, 32),
            titleElement);

        if (state.IsRuntime)
        {
            if (state.MountNames.Count > 0) AddFact(S.MountNamesLabel, BadgeList(state.MountNames));
            if (state.Rootfs is { Length: > 0 } rootfs) AddFact(S.RootfsLabel, MonoValue(rootfs));
            rows.Children.Add(Ui.Secondary(S.RuntimeCatalogHiddenNote, "BodyTextBlockStyle"));
        }
        else
        {
            if (state.EffectiveGamePlatform is { } plat) AddFact(S.PlatformLabel, Ui.Text(S.GamePlatform(plat)));
            if (state.EffectivePermissions is { Count: > 0 } perms) AddFact(S.PermissionsLabel, BadgeList(perms.Select(S.Permission)));
            if (state.Runner is { Length: > 0 } runner) AddFact(S.RunnerLabel, MonoValue(runner));
            if (state.Runtimes.Count > 0) AddFact(S.RuntimesLabel, BadgeList(state.Runtimes));
            if (state.Payload is { Length: > 0 } payload) AddFact(S.PayloadLabel, MonoValue(payload));
            if (state.Args.Count > 0) AddFact(S.ArgsLabel, MonoValue(string.Join(" ", state.Args)));
            if (state.Rootfs is { Length: > 0 } rootfs) AddFact(S.RootfsLabel, MonoValue(rootfs));
        }
        if (rows.Children.Count == 0) return null;
        return Ui.Card(Ui.Stack(12, heading, Divider(), rows), 16);
    }

    static void Place(Grid grid, FrameworkElement element, int column)
    {
        element.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    StackPanel BuildList(HostedState state)
    {
        var builds = state.Builds.Where(b => !(b.Status == HostedBuild.Failed && publishing.IsDismissed(b)))
            .OrderBy(b => b.IsSettled ? b.Status == HostedBuild.Failed ? 1 : 2 : 0)
            .ThenByDescending(b => b.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(b => b.Build ?? 0)
            .ToList();
        var rows = new StackPanel();
        void Add(UIElement row)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(66));
            rows.Children.Add(row);
        }
        var shown = builds.Count;
        // A build being checked just after submit, before the manage state lists it.
        if (publishing.Job is { Kind: PublishJobKind.Upload, Checking: true } job && job.Key == publishing.Selected
            && job.Tag is { } jobTag && !builds.Any(b => b.Tag == jobTag))
        {
            shown++;
            Add(Row(RepoKey.Parse(state.Repo), state, new HostedBuild
            {
                Build = job.Build,
                Tag = jobTag,
                Version = jobTag.TrimStart('v'),
                Channel = "dev",
                Status = HostedBuild.Checking,
                Role = "pending",
                Source = new BuildSource { Kind = "windows" },
            }));
        }
        var key = RepoKey.Parse(state.Repo);
        foreach (var build in builds) Add(Row(key, state, state.WithPointers(build)));
        if (rows.Children.Count == 0) rows.Children.Add(EmptyRow("\uE90F", S.NoBuildsYet));
        return Ui.Stack(10, SectionHeader(S.AllBuilds, shown, S.AllBuildsHelp), Ui.Card(rows, 0));
    }

    /// <param name="key">The gizlet the build was shown for: what its buttons act on.</param>
    Grid Row(RepoKey key, HostedState state, HostedBuild build)
    {
        var failed = build.Status == HostedBuild.Failed;
        var tone = !build.IsSettled ? Tone.Accent
            : failed ? Tone.Critical
            : build.IsStablePointer ? Tone.Success
            : build.Role == "latest" ? Tone.Caution
            : Tone.Neutral;
        var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 12, 16, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(build.IsSettled ? Tile(BuildGlyph(build), tone, 36) : Tile(new ProgressRing { IsActive = true, Width = 18, Height = 18 }, tone, 36));

        var tag = Ui.Strong(build.Tag, wrap: false);
        tag.FontFamily = Mono();
        tag.IsTextSelectionEnabled = true;
        var status = !build.IsSettled ? S.Role(build.Status == HostedBuild.Uploading ? "uploading" : "checking")
            : failed ? S.Role("failed")
            : build.IsStablePointer ? S.Role("stable")
            : build.IsPreviousStable ? S.Role("previous_stable")
            : build.Role is "latest" or "spare" ? S.Role(build.Role)
            : build.Channel == "dev" ? S.ChannelDev : S.Role("history");
        var info = Ui.Stack(5, compact ? Ui.Stack(4, tag, Pill(status, tone)) : Ui.InlineTitle(tag, Pill(status, tone)));
        var meta = string.Join(" · ", new[]
        {
            build.Build is { } n ? $"#{n}" : "",
            S.BuildSource(build.Source?.Kind ?? ""),
            build.Source?.Commit is { Length: > 0 } commit ? commit[..Math.Min(7, commit.Length)] : "",
            build.CreatedAt is { } at ? S.DayTime(at) : "",
        }.Where(part => part.Length > 0));
        if (meta.Length > 0) info.Children.Add(Ui.Secondary(meta));
        if (build.Status == HostedBuild.Ready)
        {
            if (compact) info.Children.Add(Ui.Secondary(string.Join(", ", build.Platforms.Select(S.Platform))));
            else
            {
                var chips = Ui.Wrap(6);
                foreach (var platform in HostedPlatforms.All.Where(build.Platforms.Contains)) chips.Children.Add(Chip(platform));
                if (chips.Children.Count > 0) info.Children.Add(chips);
            }
        }
        if (!build.IsSettled) info.Children.Add(new ProgressBar { IsIndeterminate = true, MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Left });
        if (failed)
        {
            var why = Notice(S.BuildFailed(build.Build, build.Tag, build.ErrorText), Tone.Critical, "\uE783");
            why.Margin = new Thickness(0, 3, 0, 0);
            info.Children.Add(why);
        }
        Place(grid, info, 1);

        // Stacked, so a row with two buttons leaves its platform chips the width they need.
        var actions = Ui.Stack(8);
        var channel = build.IsStablePointer || build.IsPreviousStable || build.Channel == "stable" ? ReleaseChannel.Stable : ReleaseChannel.Dev;
        if (failed)
        {
            actions.Children.Add(Ui.Button(S.GotIt, () => publishing.Dismiss(key, build)));
        }
        else if (build.Status == HostedBuild.Ready)
        {
            if (state.CanManage && build.CanSetStable)
            {
                var label = build.IsPreviousStable ? S.RollBackToStable : S.SetAsStable;
                var glyph = build.IsPreviousStable ? "\uE7A7" : "\uE930";
                var promote = Ui.Button(label, () => _ = SetStableAsync(key, state, build), glyph, accent: !build.IsPreviousStable);
                promote.IsEnabled = publishing.Job is null;
                var autoId = $"PublishStable:{build.Tag}";
                AutomationProperties.SetAutomationId(promote, autoId);
                actions.Children.Add(promote);
            }
            if (!state.IsRuntime && !state.IsService && build.Platforms.Contains(HostedPlatforms.Windows))
            {
                Button? install = null;
                install = Ui.Button(S.InstallHere, async () =>
                {
                    install!.IsEnabled = false;
                    var owner = publishing.Session;
                    var (said, installed) = await publishing.InstallHereAsync(key, build, channel);
                    if (owner != publishing.Session || publishing.Selected != key) return;
                    install.IsEnabled = true;
                    if (said.Length > 0) Say(said, installed ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
                }, "\uE896");
                AutomationProperties.SetAutomationId(install, $"PublishInstall:{build.Tag}");
                actions.Children.Add(install);
            }
        }
        if (!failed && build.Status == HostedBuild.Ready && build.Platforms.Contains(HostedPlatforms.GizletOs) && Launcher.Lan.SignedIn)
        {
            actions.Children.Add(HandheldMenu(key, build, channel));
        }
        foreach (var action in actions.Children.OfType<FrameworkElement>()) action.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (actions.Children.Count > 0)
        {
            if (compact) info.Children.Add(actions);
            else Place(grid, actions, 2);
        }
        return grid;
    }

    /// <summary>
    /// Install on handheld: the account's handhelds, those on this network to choose, the others saying
    /// why not, and Manage handhelds. The list is read when the menu opens.
    /// </summary>
    DropDownButton HandheldMenu(RepoKey key, HostedBuild build, ReleaseChannel channel)
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            var lan = Launcher.Lan;
            foreach (var device in lan.Devices ?? [])
            {
                var state = lan.StateOf(device);
                var item = new MenuFlyoutItem
                {
                    Text = $"{device.Shown} · {S.HandheldState(state)}",
                    IsEnabled = state == Core.Lan.HandheldState.OnNetwork,
                    Icon = new FontIcon { Glyph = "\uE7FC" },
                };
                AutomationProperties.SetAutomationId(item, $"InstallOnHandheld:{build.Tag}:{device.Id}");
                item.Click += (_, _) => _ = InstallOnHandheldAsync(device, key, build, channel);
                menu.Items.Add(item);
            }
            if (menu.Items.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = lan.Searching ? S.Searching : S.NoHandheldsShort, IsEnabled = false });
            menu.Items.Add(new MenuFlyoutSeparator());
            var manage = new MenuFlyoutItem { Text = S.ManageHandhelds };
            manage.Click += (_, _) => Window.Navigate("handhelds");
            menu.Items.Add(manage);
        };
        var button = new DropDownButton { Content = Ui.Row(8, Ui.Glyph("\uE7FC", 14), new TextBlock { Text = S.InstallOnHandheld }), Flyout = menu };
        Ui.AutomationName(button, S.InstallOnHandheld);
        // By tag: a stable release shares its build number with the dev build it was published from.
        AutomationProperties.SetAutomationId(button, $"InstallOnHandheld:{build.Tag}");
        return button;
    }

    async Task InstallOnHandheldAsync(Core.Lan.AccountDevice device, RepoKey key, HostedBuild build, ReleaseChannel channel)
    {
        var lan = Launcher.Lan;
        var owner = publishing.Session;
        bool Current() => owner == publishing.Session && key == publishing.Selected;
        Say(S.InstallingOnHandheld(build.Tag, device.Shown, 0), InfoBarSeverity.Informational);
        var installing = false;
        var done = false;
        try
        {
            var client = await lan.ConnectAsync(device);
            if (owner != publishing.Session) return;
            // The row's own release, whether or not it is the newest on its channel.
            var progress = new Progress<double>(p =>
            {
                if (done || installing || !Current()) return;
                Say(S.InstallingOnHandheld(build.Tag, device.Shown, p), InfoBarSeverity.Informational);
            });
            var stage = new Progress<Core.Lan.HandheldInstallStage>(s =>
            {
                if (done || !Current()) return;
                if (s == Core.Lan.HandheldInstallStage.Installing)
                {
                    installing = true;
                    Say(S.InstallingOnNamedHandheldStage(build.Tag, device.Shown), InfoBarSeverity.Informational);
                }
            });
            Core.Lan.HandheldInstalled installed;
            try
            {
                installed = await lan.InstallFromStoreAsync(client, key.ToString(), channel, progress, build.Tag, stage: stage);
            }
            finally
            {
                done = true;
            }
            if (!Current()) return;
            Say(S.InstalledOnNamedHandheld(installed.Name, installed.Version, device.Shown));
        }
        catch (ReleaseMovedException moved)
        {
            if (!Current()) return;
            Say(S.NotCurrentRelease(moved.Tag), InfoBarSeverity.Warning);
            _ = publishing.RefreshStateAsync(key);
        }
        catch (Exception e) when (e is Core.Lan.HandheldException or Core.GizletException or HttpRequestException or IOException or PublishException)
        {
            if (!Current()) return;
            Say(e is Core.Lan.HandheldException h ? S.HandheldError(h) : e is PublishException p ? S.PublishError(p, host: publishing.Host) : S.Error(e), InfoBarSeverity.Error);
        }
    }

    /// <summary>The icon of a build's row: a seal for the current stable, a clock for the previous stable, a hammer for other builds.</summary>
    static string BuildGlyph(HostedBuild build) => build.Status == HostedBuild.Failed ? "\uE783"
        : build.IsStablePointer ? "\uE930"
        : build.IsPreviousStable ? "\uE81C"
        : "\uE90F";

    async Task SetStableAsync(RepoKey key, HostedState state, HostedBuild build)
    {
        var title = build.IsPreviousStable ? S.RollBackTitle(build.Tag) : S.SetStableTitle(build.Tag);
        var body = build.IsPreviousStable ? S.RollBackBody(build.Tag, state.EffectiveStableTag) : S.SetStableBody(build.Tag, state.EffectiveStableTag);
        if ((build.HasAssets || state.LatestReusableAssets.Count > 0) && state.EffectiveStableTag is { Length: > 0 })
        {
            body = $"{body}\n\n{S.SetStableAssetGc}";
        }
        var confirm = build.IsPreviousStable ? S.RollBackToStable : S.SetAsStable;
        var owner = publishing.Session;
        if (!await Ui.ConfirmAsync(XamlRoot, title, $"{state.Name}\n{state.Repo}\n\n{body}", confirm)) return;
        if (owner != publishing.Session || key != publishing.Selected || publishing.State?.EffectiveStableTag != state.EffectiveStableTag) return;
        local = null;
        await publishing.SetStableAsync(key, build);
    }

    /// <summary>New hosted gizlet: a project folder, its gizlet.toml as the server reads it, and the address.</summary>
    async Task NewGizletAsync()
    {
        var owner = publishing.Session;
        var handle = publishing.Account?.Handle ?? "";
        var prefix = $"gizlet.io/{handle}/";
        string? folder = null;
        TomlInspection? toml = null;
        string? created = null;

        var pickNote = Ui.Secondary("", "BodyTextBlockStyle");
        pickNote.Visibility = Visibility.Collapsed;
        var pickError = Ui.InfoBar(closable: false);
        void SetPickStatus(string text)
        {
            pickError.IsOpen = false;
            pickNote.Text = text;
            pickNote.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }
        void SetPickProblem(InfoBarSeverity severity, string text)
        {
            pickNote.Visibility = Visibility.Collapsed;
            pickError.Severity = severity;
            pickError.Message = text;
            pickError.IsOpen = !string.IsNullOrEmpty(text);
        }
        var choose = Ui.Button(S.ChooseProjectFolder, () => { }, "\uE8DA", accent: true);
        var pickPanel = Ui.Stack(12, Ui.Text(S.NewHostedPick), choose, pickNote, pickError);

        var folderText = Ui.Secondary("", "BodyTextBlockStyle", wrap: false);
        var change = Ui.Button(S.ChangeEllipsis, () => { });
        var folderRow = new Grid { ColumnSpacing = 8 };
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(folderRow, folderText, 0);
        Place(folderRow, change, 1);
        var tomlText = Ui.Text("");
        var slug = new TextBox { MinWidth = 140, HorizontalAlignment = HorizontalAlignment.Stretch };
        Ui.AutomationName(slug, S.Address);
        AutomationProperties.SetAutomationId(slug, "PublishSlug");
        var slugNote = Ui.Secondary("", "BodyTextBlockStyle");
        var write = new CheckBox { IsChecked = true };
        var formPanel = Ui.Stack(12, folderRow, tomlText, Ui.Strong(S.Address), Ui.LeadingRow(4, Ui.Secondary(prefix, "BodyTextBlockStyle", wrap: false), slug), slugNote, write);
        formPanel.Visibility = Visibility.Collapsed;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = S.NewHostedTitle,
            Content = Ui.Stack(0, pickPanel, formPanel),
            PrimaryButtonText = S.Create,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };

        void Validate()
        {
            var text = slug.Text.Trim();
            var valid = RepoKey.IsValidSlug(text);
            slugNote.Text = valid ? S.AddressFixed : S.SlugRule;
            write.Content = S.WriteHosted(prefix + text.ToLowerInvariant());
            dialog.IsPrimaryButtonEnabled = valid && toml is not null;
        }

        async Task PickAsync()
        {
            var picked = await new FolderPicker(Window.AppWindow.Id).PickSingleFolderAsync();
            if (owner != publishing.Session || picked?.Path is not { Length: > 0 } path) return;
            toml = null;
            dialog.IsPrimaryButtonEnabled = false;
            pickPanel.Visibility = Visibility.Visible;
            formPanel.Visibility = Visibility.Collapsed;
            choose.IsEnabled = false;
            SetPickStatus(S.Scanning);
            try
            {
                var (_, read) = await publishing.InspectAsync(path);
                folder = path;
                toml = read;
                folderText.Text = path;
                var typeTag = S.GizletTypeBadge(read.Kind, read.Category, read.EffectiveGamePlatform, read.EffectiveSubcategories);
                var readLine = S.TomlRead(read.Name, read.Id, read.Version, read.Packages.Select(p => p.Platform).Distinct().Count());
                tomlText.Text = string.IsNullOrEmpty(typeTag) ? readLine : $"{readLine} · {typeTag}";
                slug.Text = DefaultSlug(read, path, handle);
                pickPanel.Visibility = Visibility.Collapsed;
                formPanel.Visibility = Visibility.Visible;
                SetPickStatus("");
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                SetPickProblem(InfoBarSeverity.Warning, S.NoToml(path));
            }
            catch (PublishException e)
            {
                SetPickProblem(InfoBarSeverity.Error, e.Code == PublishErrors.BadToml ? S.BadToml(e.Detail) : S.PublishError(e, host: publishing.Host));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.DecoderFallbackException)
            {
                SetPickProblem(InfoBarSeverity.Error, S.FolderUnreadable(e.Message));
            }
            choose.IsEnabled = true;
            if (toml is not null && formPanel.Visibility == Visibility.Visible) Validate();
        }

        choose.Click += (_, _) => _ = PickAsync();
        change.Click += (_, _) => _ = PickAsync();
        slug.TextChanged += (_, _) => Validate();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (owner != publishing.Session || folder is null || toml is null || !RepoKey.IsValidSlug(slug.Text.Trim()))
            {
                args.Cancel = true;
                return;
            }
            var deferral = args.GetDeferral();
            try
            {
                created = await publishing.CreateAsync(folder, toml, slug.Text.Trim(), write.IsChecked == true);
            }
            catch (PublishException e)
            {
                args.Cancel = true;
                slugNote.Text = S.PublishError(e, slug: slug.Text.Trim(), id: toml.Id, host: publishing.Host);
            }
            finally
            {
                deferral.Complete();
            }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && owner == publishing.Session && created is not null)
        {
            search.Text = "";
            Say(created);
        }
    }

    /// <summary>The address to start from: gizlet.toml's hosted slug when it is this account's, else the id's last part, else the folder's name.</summary>
    static string DefaultSlug(TomlInspection toml, string folder, string handle)
    {
        if (RepoKey.TryParse(toml.Hosted, out var hosted) && hosted.IsHosted && hosted.Owner == handle) return hosted.Name;
        var last = toml.Id.Split('.')[^1];
        if (RepoKey.IsValidSlug(last)) return last;
        var name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).ToLowerInvariant();
        return new string(name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
    }

    // --- The GitHub repository tab ---------------------------------------------------------------

    StackPanel GithubTab(HostedState state)
    {
        var stack = Ui.Stack(14, Ui.Secondary(S.GithubLead(state.Name), "BodyTextBlockStyle"));
        if (state.Github is { } github)
        {
            var bound = new Grid { ColumnSpacing = 14 };
            bound.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bound.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bound.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Place(bound, Tile("\uE71B", Tone.Success, 40), 0);
            Place(bound, Ui.Stack(2, Ui.Strong("github.com/" + github.Name), Ui.Secondary(S.BoundBy(github.BoundBy, github.BoundAt is { } at ? S.Day(at) : ""))), 1);
            var unbind = Ui.Button(S.Unbind, () => _ = UnbindAsync(state, github.Name));
            AutomationProperties.SetAutomationId(unbind, "PublishUnbind");
            Place(bound, unbind, 2);
            var yaml = new TextBox
            {
                Text = Workflow(),
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = Mono(),
                Padding = new Thickness(12, 10, 12, 10),
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(yaml, ScrollBarVisibility.Auto);
            Ui.AutomationName(yaml, S.WorkflowHelp);
            var ci = state.Builds.FirstOrDefault(b => b.Source?.Kind == "github-actions");
            stack.Children.Add(Ui.Card(Ui.Stack(14, bound, Divider(), Ui.Text(S.WorkflowHelp), yaml,
                Ui.LeadingRow(12, Ui.Button(S.Copy, () => Copy(Workflow()), "\uE8C8"), Ui.Secondary(ci is null ? S.NoCiBuild : S.LastCiBuild(ci.Build, ci.Tag), "BodyTextBlockStyle"))), 20));
            return stack;
        }

        if (repos is null && !reposLoading && reposError is null) _ = LoadReposAsync();
        if (reposError is { } error)
        {
            stack.Children.Add(Ui.Card(Ui.Stack(12, Notice(error), Ui.Button(S.Retry, () => _ = LoadReposAsync(), "\uE72C")), 20));
            return stack;
        }
        if (repos is null)
        {
            stack.Children.Add(Spinner());
            return stack;
        }
        if (!repos.Linked)
        {
            var connect = Ui.Button(S.ConnectGithub, () =>
            {
                publishing.OpenAccountProfile();
                repos = null;
            }, "\uE8A7", accent: true);
            AutomationProperties.SetAutomationId(connect, "PublishConnectGithub");
            var lead = new Grid { ColumnSpacing = 14 };
            lead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            lead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Place(lead, Tile("\uE77B", Tone.Accent, 40), 0);
            Place(lead, Ui.Text(S.PublishError(new PublishException(403, PublishErrors.GithubNotLinked))), 1);
            stack.Children.Add(Ui.Card(Ui.Stack(14, lead, connect), 20));
            return stack;
        }
        var list = new StackPanel();
        if (repoSearch.Parent is Panel parent) parent.Children.Remove(repoSearch);
        repoSearch.Margin = new Thickness(14, 14, 14, 14);
        list.Children.Add(repoSearch);
        list.Children.Add(Divider());
        if (reposLoading) list.Children.Add(new ProgressBar { IsIndeterminate = true });
        foreach (var repo in repos.Repos)
        {
            if (list.Children.Count > 2 + (reposLoading ? 1 : 0)) list.Children.Add(Divider(64));
            list.Children.Add(RepoRow(repo, state));
        }
        if (repos.Repos.Count == 0) list.Children.Add(EmptyRow("\uE8F1", S.NoRepos));
        stack.Children.Add(Ui.Card(list, 0));
        stack.Children.Add(Ui.Secondary(S.ReposFootnote(repos.Login)));
        return stack;
    }

    Grid RepoRow(GithubRepo repo, HostedState state)
    {
        var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 10, 16, 10), Opacity = repo.Bindable ? 1 : 0.8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (!compact) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(grid, Tile(repo.Private ? "\uE72E" : "\uE8F1", repo.Bindable ? Tone.Accent : Tone.Neutral, 34), 0);
        var info = Ui.Stack(2, Ui.Strong(repo.Repo, wrap: false), Ui.Secondary($"{repo.Permission} · {S.RepoVisibility(repo.Private)}"));
        Panel right = compact ? Ui.Wrap(8) : Ui.Row(8);
        if (repo.Bindable)
        {
            var bind = Ui.Button(S.Bind, () => _ = BindAsync(repo.Repo, state));
            AutomationProperties.SetAutomationId(bind, $"PublishBind:{repo.Repo}");
            right.Children.Add(bind);
        }
        else
        {
            var why = Ui.Secondary(S.RepoReason(repo.Reason, repo.BoundTo));
            if (!compact)
            {
                why.MaxWidth = 280;
                why.TextAlignment = TextAlignment.Right;
            }
            why.VerticalAlignment = VerticalAlignment.Center;
            right.Children.Add(why);
            if (repo.Reason == GithubRepo.ReasonAppNotInstalled) right.Children.Add(Ui.Button(S.InstallApp, () => Services.Launcher.OpenUrl(new Uri(AppInstallUrl))));
        }
        if (compact)
        {
            right.Margin = new Thickness(0, 4, 0, 0);
            info.Children.Add(right);
            Place(grid, info, 1);
        }
        else
        {
            Place(grid, info, 1);
            Place(grid, right, 2);
        }
        return grid;
    }

    async Task LoadReposAsync()
    {
        if (!shown || session != publishing.Session || publishing.Tab != "github" || publishing.State is not { IsHosted: true, CanManage: true }) return;
        var asked = ++reposAsked;
        reposLoading = true;
        reposError = null;
        try
        {
            var found = await publishing.GithubReposAsync(repoSearch.Text);
            if (asked == reposAsked) repos = found;
        }
        catch (PublishException e)
        {
            if (asked == reposAsked) reposError = S.PublishError(e, host: publishing.Host);
        }
        finally
        {
            if (asked == reposAsked) reposLoading = false;
        }
        if (asked == reposAsked && publishing.Tab == "github") Render();
    }

    async Task BindAsync(string repo, HostedState state)
    {
        var key = RepoKey.Parse(state.Repo);
        var owner = publishing.Session;
        if (!await Ui.ConfirmAsync(XamlRoot, S.BindTitle(repo), S.BindBody(state.Name, repo), S.BindButton(repo))) return;
        try
        {
            if (owner != publishing.Session || key != publishing.Selected) return;
            await publishing.BindAsync(key, repo);
            if (owner != publishing.Session || key != publishing.Selected) return;
            Say(S.Bound(repo));
        }
        catch (PublishException e)
        {
            if (owner != publishing.Session || key != publishing.Selected) return;
            Say(S.PublishError(e, host: publishing.Host), InfoBarSeverity.Error, e.Code == PublishErrors.AppNotInstalled ? e.InstallUrl ?? new Uri(AppInstallUrl) : null);
        }
        repos = null;
    }

    async Task UnbindAsync(HostedState state, string repo)
    {
        var key = RepoKey.Parse(state.Repo);
        var owner = publishing.Session;
        if (!await Ui.ConfirmAsync(XamlRoot, S.UnbindTitle(repo), S.UnbindBody, S.Unbind, destructive: true)) return;
        try
        {
            if (owner != publishing.Session || key != publishing.Selected) return;
            await publishing.UnbindAsync(key);
            if (owner != publishing.Session || key != publishing.Selected) return;
            Say(S.Unbound(repo));
        }
        catch (PublishException e)
        {
            if (owner != publishing.Session || key != publishing.Selected) return;
            Say(S.PublishError(e, host: publishing.Host), InfoBarSeverity.Error);
        }
        repos = null;
    }

    /// <summary>The job a bound repository's workflow adds to upload a build on each push.</summary>
    static string Workflow() =>
        "  upload:\n" +
        $"    needs: packages        # {S.WorkflowNeedsComment}\n" +
        "    if: github.event_name == 'push'\n" +
        "    permissions:\n" +
        "      contents: read\n" +
        "      id-token: write\n" +
        "    uses: gizlet/.github/.github/workflows/hosted-build.yml@latest\n";

    // --- The Settings tab ------------------------------------------------------------------------

    StackPanel SettingsTab(HostedState state)
    {
        var rows = new StackPanel();
        void Add(string glyph, string label, string value, string? note, FrameworkElement? action)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(66));
            var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 12, 16, 12) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Place(grid, Tile(glyph, Tone.Neutral, 36), 0);
            Place(grid, Ui.Secondary(label, "BodyTextBlockStyle", wrap: false), 1);
            var shown = Ui.Strong(value, wrap: false);
            shown.FontFamily = Mono();
            shown.IsTextSelectionEnabled = true;
            var detail = Ui.Stack(2, shown);
            if (note is not null) detail.Children.Add(Ui.Secondary(note));
            Place(grid, detail, 2);
            if (action is not null) Place(grid, action, 3);
            rows.Children.Add(grid);
        }
        Add("\uE774", S.Address, state.Repo, S.FixedOnceCreated, null);
        Add("\uE8EC", "id", state.Id, S.IdFixed, null);
        rows.Children.Add(Divider(66));
        rows.Children.Add(GizletIdRow(state));

        if (!state.IsHosted || !state.CanManage) return Ui.Stack(16, Ui.Card(rows, 0));

        var delete = Ui.Button(S.DeleteEllipsis, () => _ = DeleteAsync(state), "\uE74D");
        delete.IsEnabled = publishing.Job?.Key.ToString() != state.Repo;
        AutomationProperties.SetAutomationId(delete, "PublishDelete");
        var danger = new Grid { ColumnSpacing = 14 };
        danger.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        danger.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        danger.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(danger, Tile("\uE74D", Tone.Critical, 40), 0);
        Place(danger, Ui.Stack(4, Ui.Strong(S.DeleteGizletTitle), Ui.Secondary(S.DeleteGizletBody(state.Repo), "BodyTextBlockStyle")), 1);
        Place(danger, delete, 2);
        var zone = Ui.Themed<Border>("Border", "Background=\"{ThemeResource SystemFillColorCriticalBackgroundBrush}\" BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\"");
        zone.Child = danger;
        zone.Padding = new Thickness(16);
        zone.CornerRadius = new CornerRadius(8);
        zone.BorderThickness = new Thickness(1);
        return Ui.Stack(16, Ui.Card(rows, 0), zone);
    }

    Grid GizletIdRow(HostedState state)
    {
        var targetRepo = state.Repo;
        var targetSession = publishing.Session;
        var currentId = state.EffectiveGizletId ?? "";
        var busy = busyLinkRepos.Contains(targetRepo);
        if (!string.Equals(linkDraftRepo, targetRepo, StringComparison.Ordinal))
        {
            linkDraftRepo = targetRepo;
            linkDraft = currentId;
        }
        var minLength = publishing.LinkMinLength;
        var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 12, 16, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Place(grid, Tile("\uE71B", Tone.Neutral, 36), 0);
        Place(grid, Ui.Secondary(S.GizletIdLabel, "BodyTextBlockStyle", wrap: false), 1);

        var input = new TextBox
        {
            Text = linkDraft ?? currentId,
            PlaceholderText = S.GizletIdPlaceholder,
            FontFamily = Mono(),
            MinWidth = 120,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxLength = GizletLinkValidation.MaxLength,
            IsReadOnly = !state.CanManage || busy,
        };
        Ui.AutomationName(input, S.GizletIdLabel);
        AutomationProperties.SetAutomationId(input, "PublishGizletId");

        var statusNote = Ui.Secondary(currentId.Length > 0 ? S.GizletIdCurrent : S.GizletIdHint(minLength));
        var saveBtn = Ui.Button(S.Save, () => { }, "\uE74E", accent: true);
        AutomationProperties.SetAutomationId(saveBtn, "PublishGizletIdSave");
        GizletLinkStatus? remoteStatus = null;
        string? checkedValue = null;

        bool IsCurrentTarget() =>
            publishing.Session == targetSession && string.Equals(publishing.State?.Repo, targetRepo, StringComparison.Ordinal);

        void UpdateButtons()
        {
            var isBusy = busyLinkRepos.Contains(targetRepo);
            var normalized = GizletLinkValidation.Normalize(input.Text);
            var changed = !string.Equals(normalized, currentId, StringComparison.Ordinal);
            var localProblem = GizletLinkValidation.Validate(normalized, minLength);
            var blocked = remoteStatus is GizletLinkStatus.Taken or GizletLinkStatus.Reserved or GizletLinkStatus.TooShort or GizletLinkStatus.Invalid;
            saveBtn.IsEnabled = state.CanManage && !isBusy && changed && localProblem is null && !(checkedValue == normalized && blocked);
        }

        var actions = Ui.Wrap(8);
        if (state.CanManage) actions.Children.Add(saveBtn);
        if (currentId.Length > 0 && publishing.ShortLinkText(state) is { Length: > 0 } shareLink)
        {
            actions.Children.Add(Ui.Button(S.Copy, () => Copy(shareLink), "\uE8C8"));
            if (state.CanManage)
            {
                var removeBtn = Ui.Button(S.Remove, () => { }, "\uE74D");
                AutomationProperties.SetAutomationId(removeBtn, "PublishGizletIdRemove");
                removeBtn.IsEnabled = !busy;
                removeBtn.Click += async (_, _) =>
                {
                    if (!RepoKey.TryParse(targetRepo, out var key) || !busyLinkRepos.Add(targetRepo)) return;
                    input.IsReadOnly = true;
                    removeBtn.IsEnabled = false;
                    saveBtn.IsEnabled = false;
                    try
                    {
                        var removed = await publishing.RemoveLinkAsync(key);
                        if (removed && IsCurrentTarget())
                        {
                            linkDraftRepo = targetRepo;
                            linkDraft = "";
                            Say(S.GizletIdRemoved);
                        }
                    }
                    catch (PublishException e)
                    {
                        if (IsCurrentTarget()) Say(S.PublishError(e, host: publishing.Host), InfoBarSeverity.Error);
                    }
                    finally
                    {
                        busyLinkRepos.Remove(targetRepo);
                        if (IsCurrentTarget()) Render();
                    }
                };
                actions.Children.Add(removeBtn);
            }
        }

        async Task CheckAsync(string candidate)
        {
            linkCheckCancel?.Cancel();
            var cts = new CancellationTokenSource();
            linkCheckCancel = cts;
            statusNote.Text = S.GizletIdChecking;
            try
            {
                await Task.Delay(350, cts.Token);
                var result = await publishing.CheckLinkAsync(candidate, targetRepo, cts.Token);
                if (cts.IsCancellationRequested || !IsCurrentTarget() || !string.Equals(GizletLinkValidation.Normalize(input.Text), candidate, StringComparison.Ordinal)) return;
                remoteStatus = result.Status;
                checkedValue = candidate;
                statusNote.Text = result.Status switch
                {
                    GizletLinkStatus.Available => S.GizletIdAvailable(publishing.Host, candidate),
                    GizletLinkStatus.OwnedByCurrent => S.GizletIdCurrent,
                    GizletLinkStatus.Taken => S.GizletIdTaken,
                    GizletLinkStatus.Reserved => S.GizletIdReserved,
                    GizletLinkStatus.TooShort => S.GizletIdTooShort(minLength),
                    _ => S.GizletIdInvalid,
                };
                UpdateButtons();
            }
            catch (OperationCanceledException)
            {
            }
            catch (PublishException e)
            {
                if (!cts.IsCancellationRequested && IsCurrentTarget()) statusNote.Text = S.PublishError(e, host: publishing.Host);
            }
        }

        input.TextChanged += (_, _) =>
        {
            if (IsCurrentTarget())
            {
                linkDraftRepo = targetRepo;
                linkDraft = input.Text;
            }
            var normalized = GizletLinkValidation.Normalize(input.Text);
            remoteStatus = null;
            checkedValue = null;
            if (normalized.Length == 0)
            {
                linkCheckCancel?.Cancel();
                statusNote.Text = S.GizletIdHint(minLength);
            }
            else if (string.Equals(normalized, currentId, StringComparison.Ordinal))
            {
                linkCheckCancel?.Cancel();
                statusNote.Text = S.GizletIdCurrent;
            }
            else if (GizletLinkValidation.Validate(normalized, minLength) is { } problem)
            {
                linkCheckCancel?.Cancel();
                statusNote.Text = S.GizletIdProblem(problem, minLength);
            }
            else
            {
                _ = CheckAsync(normalized);
            }
            UpdateButtons();
        };

        saveBtn.Click += async (_, _) =>
        {
            var normalized = GizletLinkValidation.Normalize(input.Text);
            if (GizletLinkValidation.Validate(normalized, minLength) is not null || !RepoKey.TryParse(targetRepo, out var key) || !busyLinkRepos.Add(targetRepo)) return;
            input.IsReadOnly = true;
            saveBtn.IsEnabled = false;
            try
            {
                var saved = await publishing.SaveLinkAsync(key, normalized);
                if (saved is not null && IsCurrentTarget())
                {
                    linkDraftRepo = targetRepo;
                    linkDraft = saved.Id;
                    Say(S.GizletIdSaved(publishing.Host, saved.Id));
                }
            }
            catch (PublishException e)
            {
                if (IsCurrentTarget()) Say(S.PublishError(e, host: publishing.Host), InfoBarSeverity.Error);
            }
            finally
            {
                busyLinkRepos.Remove(targetRepo);
                if (IsCurrentTarget()) Render();
            }
        };

        UpdateButtons();
        var prefixText = Ui.Secondary($"{publishing.Host}/", "BodyTextBlockStyle", wrap: false);
        prefixText.FontFamily = Mono();
        var edit = Ui.Stack(4, Ui.LeadingRow(4, prefixText, input), statusNote, actions);
        Place(grid, edit, 2);
        return grid;
    }

    async Task DeleteAsync(HostedState state)
    {
        var owner = publishing.Session;
        var key = RepoKey.Parse(state.Repo);
        var typed = new TextBox { Header = S.TypeSlug(state.Slug), PlaceholderText = state.Slug };
        var note = Ui.Secondary("", "BodyTextBlockStyle");
        note.Visibility = Visibility.Collapsed;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = S.DeleteGizletConfirm(state.Name),
            Content = Ui.Stack(12, Ui.Text(S.DeleteGizletBody(state.Repo)), typed, note),
            PrimaryButtonText = S.Delete,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
        };
        typed.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = typed.Text.Trim() == state.Slug;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                if (owner != publishing.Session || key != publishing.Selected) return;
                local = null;
                await publishing.DeleteAsync(key, typed.Text.Trim());
            }
            catch (PublishException e)
            {
                args.Cancel = true;
                note.Text = S.PublishError(e, host: publishing.Host);
                note.Visibility = Visibility.Visible;
            }
            finally
            {
                deferral.Complete();
            }
        };
        await dialog.ShowAsync();
    }

    // --- Look ------------------------------------------------------------------------------------

    static string PlatformGlyph(string platform) => platform switch
    {
        "gizlet-os" => "\uE7FC",
        "windows" => "\uE977",
        "macos" => "\uE7F8",
        "web" => "\uE774",
        _ => "\uE8A5",
    };

    /// <summary>A platform a build has: its glyph and name on a soft capsule.</summary>
    static Border Chip(string platform)
    {
        var icon = Ui.Themed<FontIcon>("FontIcon", "Foreground=\"{ThemeResource TextFillColorSecondaryBrush}\"");
        icon.Glyph = PlatformGlyph(platform);
        icon.FontSize = 11;
        var chip = Ui.Themed<Border>("Border", "Background=\"{ThemeResource SubtleFillColorSecondaryBrush}\"");
        chip.Child = Ui.Row(5, icon, Ui.Secondary(S.Platform(platform), wrap: false));
        chip.Padding = new Thickness(8, 2, 9, 3);
        chip.CornerRadius = new CornerRadius(10);
        return chip;
    }

    /// <summary>A list's title with how many it holds, over a note on what is kept.</summary>
    static StackPanel SectionHeader(string title, int count, string help)
    {
        var line = Ui.Row(8, Ui.Subtitle(title));
        if (count > 0) line.Children.Add(Pill($"{count}", Tone.Neutral));
        var header = Ui.Stack(2, line, Ui.Secondary(help));
        header.Margin = new Thickness(2, 6, 0, 0);
        return header;
    }

    /// <summary>A row saying a list has nothing yet.</summary>
    static Grid EmptyRow(string glyph, string text)
    {
        var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 12, 16, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Place(grid, Tile(glyph, Tone.Neutral, 36), 0);
        Place(grid, Ui.Secondary(text, "BodyTextBlockStyle"), 1);
        return grid;
    }


    void Copy(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
        Clipboard.Flush();
        Say(S.Copied);
    }
}
