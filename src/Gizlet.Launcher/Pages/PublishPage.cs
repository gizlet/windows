using Gizlet.Core.Publish;
using Gizlet.Core.Store;
using Gizlet.Launcher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// The publish console for hosted gizlets (<c>gizlet.io/&lt;owner&gt;/&lt;slug&gt;</c>): sign in to
/// gizlet.io, then for the hosted gizlet chosen a header (switcher with New gizlet, icon, name, key,
/// visibility, Open page and Copy short link) over three tabs: Build (the next versions, the upload
/// card for its project folder on this PC, dev builds and stable releases), GitHub repository and
/// Settings. What it shows comes from <see cref="Publishing"/>, which keeps it, and the upload
/// running, while the page is built again.
/// </summary>
sealed class PublishPage : LauncherPage
{
    const string AppInstallUrl = "https://github.com/apps/gizlet/installations/new";

    readonly Publishing publishing;
    readonly StackPanel body = new() { Spacing = 16 };
    readonly InfoBar message = new() { IsClosable = true };
    readonly TextBlock accountLine = Ui.Secondary("", "BodyTextBlockStyle", wrap: false);
    readonly StackPanel accountRow;
    readonly Dictionary<string, (ProgressBar Bar, TextBlock Text)> platformBars = new(StringComparer.Ordinal);
    readonly TextBox repoSearch = new() { PlaceholderText = S.SearchRepos, MinWidth = 280 };
    readonly DispatcherQueueTimer searchTimer;
    TextBlock? uploadLine;
    string? local;
    InfoBarSeverity localSeverity;
    Uri? localAction;
    GithubRepos? repos;
    string? reposError;
    bool reposLoading;
    int reposAsked;

    public PublishPage(Services.Launcher launcher) : base(launcher)
    {
        publishing = launcher.Publishing;
        var signOut = new HyperlinkButton { Content = S.SignOut, Padding = new Thickness(6, 2, 6, 2) };
        signOut.Click += (_, _) => publishing.SignOut();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(signOut, "PublishSignOut");
        accountRow = Ui.Row(4, accountLine, signOut);
        accountRow.VerticalAlignment = VerticalAlignment.Center;
        var title = new Grid { ColumnSpacing = 16 };
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.Children.Add(Ui.Title(S.Publish));
        Grid.SetColumn(accountRow, 1);
        title.Children.Add(accountRow);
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
        Content = Ui.Page(Ui.Stack(16, title, message, body));
    }

    public override void Shown()
    {
        publishing.Changed -= OnChanged;
        publishing.Changed += OnChanged;
        publishing.Progressed -= OnProgressed;
        publishing.Progressed += OnProgressed;
        Render();
        _ = publishing.OpenedAsync();
        // Opening the console scans the project folder again.
        if (publishing.Selected is not null && !publishing.Scanning) _ = publishing.RescanAsync();
    }

    public override void Hidden()
    {
        publishing.Changed -= OnChanged;
        publishing.Progressed -= OnProgressed;
        searchTimer.Stop();
    }

    public override void Refresh()
    {
        repos = null;
        reposError = null;
        _ = publishing.RefreshAsync();
        if (publishing.Selected is not null) _ = publishing.RescanAsync();
    }

    void OnChanged(object? sender, EventArgs e) => Render();

    void OnProgressed(object? sender, EventArgs e) => ShowProgress();

    // --- Rendering -------------------------------------------------------------------------------

    void Render()
    {
        var searching = repoSearch.FocusState != FocusState.Unfocused;
        body.Children.Clear();
        platformBars.Clear();
        uploadLine = null;
        accountRow.Visibility = publishing.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        accountLine.Text = publishing.Account is { } me ? S.SignedInAs($"{me.Shown} (@{me.Handle})") : publishing.Host;
        ShowMessage();
        if (!publishing.SignedIn)
        {
            body.Children.Add(publishing.Pending is { } pending ? CodePanel(pending) : SignInPanel());
            return;
        }
        if (publishing.Gizlets is null || publishing.Gizlets.Count > 0 && publishing.State is null)
        {
            body.Children.Add(publishing.LoadError is { } error ? ErrorPanel(error) : Spinner());
            return;
        }
        if (publishing.Gizlets.Count == 0 || publishing.State is not { } state)
        {
            body.Children.Add(EmptyPanel());
            return;
        }
        body.Children.Add(Header(state));
        body.Children.Add(Tabs());
        switch (publishing.Tab)
        {
            case "github":
                body.Children.Add(GithubTab(state));
                if (searching && repoSearch.Parent is not null)
                {
                    repoSearch.Focus(FocusState.Programmatic);
                    repoSearch.SelectionStart = repoSearch.Text.Length;
                }
                break;
            case "settings":
                body.Children.Add(SettingsTab(state));
                break;
            default:
                body.Children.Add(VersionBar(state));
                body.Children.Add(UploadCard(state));
                body.Children.Add(BuildList(state, dev: true));
                body.Children.Add(BuildList(state, dev: false));
                break;
        }
        ShowProgress();
    }

    void ShowMessage()
    {
        message.ActionButton = null;
        message.Content = null;
        message.Title = "";
        if (local is not null)
        {
            message.Severity = localSeverity;
            message.Message = local;
            if (localAction is { } action) message.ActionButton = Ui.Button(S.InstallApp, () => Services.Launcher.OpenUrl(action));
            message.IsOpen = true;
        }
        else if (publishing.JobMessage is { } failure)
        {
            message.Severity = InfoBarSeverity.Error;
            message.Message = failure;
            message.IsOpen = true;
        }
        else if (publishing.Notice is { } notice && notice.Key == publishing.Selected)
        {
            message.Severity = notice.Failed ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
            message.Message = notice.Text;
            if (notice.Ready)
            {
                var actions = Ui.Row(8);
                if (publishing.State?.ShareUrl is { } share) actions.Children.Add(Ui.Button(S.OpenPage, () => publishing.OpenSiteUrl(share)));
                if (publishing.ShortLinkText is { } link) actions.Children.Add(Ui.Button(S.CopyInstallLink, () => Copy(link)));
                actions.Margin = new Thickness(0, 0, 0, 12);
                if (actions.Children.Count > 0) message.Content = actions;
            }
            message.IsOpen = true;
        }
        else if (!publishing.SignedIn && publishing.AccountMessage is { } why)
        {
            message.Severity = InfoBarSeverity.Warning;
            message.Message = why;
            message.IsOpen = true;
        }
        else
        {
            message.IsOpen = false;
        }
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
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(signIn, "PublishSignIn");
        return Centered(Ui.AppIcon(null, null, "Gizlet", 56), Ui.Subtitle(S.SignInTitle), Ui.Secondary(S.SignInBody, "BodyTextBlockStyle"), signIn);
    }

    Border CodePanel(DeviceAuthorization pending)
    {
        var code = Ui.Text(pending.UserCode, "TitleLargeTextBlockStyle", wrap: false);
        code.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        code.IsTextSelectionEnabled = true;
        code.CharacterSpacing = 120;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(code, "PublishUserCode");
        var page = pending.VerificationUri is { } uri ? uri.Host + uri.AbsolutePath : publishing.Host + "/device";
        var waiting = Ui.Row(8, new ProgressRing { IsActive = true, Width = 16, Height = 16 }, Ui.Secondary(S.WaitingForConfirm, "BodyTextBlockStyle"));
        var buttons = Ui.Row(8, Ui.Button(S.OpenBrowserAgain, publishing.OpenVerification, "\uE774"), Ui.Button(S.Cancel, publishing.CancelSignIn));
        return Centered(Ui.Subtitle(S.ConfirmCodeTitle), code, Ui.Secondary(S.ConfirmCodeBody(page), "BodyTextBlockStyle"), waiting, buttons);
    }

    Border EmptyPanel()
    {
        var create = Ui.Button(S.NewGizlet, () => _ = NewGizletAsync(), "\uE710", accent: true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(create, "PublishNew");
        return Centered(Ui.Subtitle(S.NoHostedTitle), Ui.Secondary(S.NoHostedBody, "BodyTextBlockStyle"), create, Ui.Secondary(S.GithubGizletsElsewhere));
    }

    Grid Header(HostedState state)
    {
        var menu = new MenuFlyout();
        foreach (var gizlet in publishing.Gizlets ?? [])
        {
            var item = new ToggleMenuFlyoutItem { Text = gizlet.Name, IsChecked = gizlet.Repo == state.Repo };
            item.Click += (_, _) =>
            {
                if (RepoKey.TryParse(gizlet.Repo, out var key) && key.IsHosted) _ = publishing.SelectAsync(key);
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var add = new MenuFlyoutItem { Text = S.NewGizletMenu };
        add.Click += (_, _) => _ = NewGizletAsync();
        menu.Items.Add(add);
        var switcher = new DropDownButton { Content = Ui.Text(state.Name, "SubtitleTextBlockStyle", wrap: false), Flyout = menu, Padding = new Thickness(8, 2, 8, 2) };
        Ui.AutomationName(switcher, S.ChooseGizlet);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(switcher, "PublishSwitcher");
        var key = Ui.Secondary(state.Repo, "BodyTextBlockStyle", wrap: false);
        key.IsTextSelectionEnabled = true;
        key.Margin = new Thickness(8, 0, 0, 0);

        var actions = Ui.Row(8, Ui.Badge(VisibilityText(state)));
        if (state.HasRelease)
        {
            if (state.ShareUrl is { } share) actions.Children.Add(Ui.Button(S.OpenPage, () => publishing.OpenSiteUrl(share), "\uE8A7"));
            if (publishing.ShortLinkText is { } link) actions.Children.Add(Ui.Button(S.CopyShortLink, () => Copy(link), "\uE71B"));
        }
        actions.VerticalAlignment = VerticalAlignment.Center;

        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Ui.AppIcon(publishing.Summary?.IconUrl is { } icon && Launcher.Site.AllowsScheme(icon) ? Launcher.Site.AssetUri(icon) : null, null, state.Name, 56));
        var names = Ui.Stack(2, switcher, key);
        names.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(names, 1);
        grid.Children.Add(names);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        return grid;
    }

    static string VisibilityText(HostedState state) => !state.HasRelease ? S.VisibilityNoBuild : state.Visibility switch
    {
        "listed" => S.VisibilityListed,
        "published" or null => state.VisibilityReason is null ? S.VisibilityPublished : S.VisibilityAwaiting,
        _ => state.VisibilityReason ?? state.Visibility,
    };

    SelectorBar Tabs()
    {
        var bar = new SelectorBar();
        foreach (var (tab, label) in new[] { ("builds", S.TabBuilds), ("github", S.TabGithub), ("settings", S.Settings) })
        {
            var item = new SelectorBarItem { Text = label, Tag = tab, IsSelected = publishing.Tab == tab };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, $"PublishTab:{tab}");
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

    Border VersionBar(HostedState state)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = Ui.Row(12, Ui.Strong(S.NextStable(state.Version)), Ui.Secondary("·", "BodyTextBlockStyle"), Ui.Strong(S.NextBuild(state.NextBuild)));
        left.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(left);
        var change = Ui.Button(S.NewVersionButton, () => _ = NewVersionAsync(state), "\uE70F");
        change.IsEnabled = publishing.Job is not { Kind: PublishJobKind.Stable };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(change, "PublishNewVersion");
        Grid.SetColumn(change, 1);
        grid.Children.Add(change);
        return Ui.Card(grid, 12);
    }

    Border UploadCard(HostedState state)
    {
        var stack = new StackPanel { Spacing = 10 };
        if (publishing.Folder is not { } folder)
        {
            stack.Children.Add(Ui.Text(S.ChooseFolderHelp));
            var choose = Ui.Button(S.ChooseProjectFolder, () => _ = ChooseFolderAsync(), "\uE8DA", accent: true);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(choose, "PublishChooseFolder");
            stack.Children.Add(choose);
            return Ui.Card(stack);
        }
        var job = publishing.Job is { Kind: PublishJobKind.Upload, Checking: false } running && running.Key == publishing.Selected ? running : null;

        var source = new Grid { ColumnSpacing = 12 };
        source.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        source.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var where = Ui.Stack(2, Ui.Secondary(S.ProjectFolder(folder), "BodyTextBlockStyle"));
        if (publishing.Scan is not null) where.Children.Add(Ui.Secondary("gizlet.toml ✓"));
        source.Children.Add(where);
        var rescan = Ui.Button(S.Rescan, () => _ = publishing.RescanAsync(), "\uE72C");
        rescan.IsEnabled = job is null && !publishing.Scanning;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(rescan, "PublishRescan");
        var change = Ui.Button(S.ChangeFolder, () => _ = ChooseFolderAsync());
        change.IsEnabled = job is null;
        var buttons = Ui.Row(8, rescan, change);
        buttons.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(buttons, 1);
        source.Children.Add(buttons);
        stack.Children.Add(source);

        if (job is not null)
        {
            var platforms = publishing.Scan?.Packages.Select(p => p.Platform).Distinct() ?? job.Progress?.Platforms.Keys ?? [];
            foreach (var platform in HostedPlatforms.All.Where(platforms.Contains))
            {
                var bar = new ProgressBar { Maximum = 1, Width = 220, VerticalAlignment = VerticalAlignment.Center };
                var percent = Ui.Secondary("0%");
                var name = Ui.Text(S.Platform(platform), wrap: false);
                name.Width = 120;
                stack.Children.Add(Ui.Row(12, name, bar, percent));
                platformBars[platform] = (bar, percent);
            }
            uploadLine = Ui.Strong("");
            stack.Children.Add(uploadLine);
            if (job.Progress?.Stage == UploadStage.Interrupted)
            {
                stack.Children.Add(new InfoBar
                {
                    Severity = InfoBarSeverity.Warning,
                    Message = S.UploadInterrupted,
                    IsOpen = true,
                    IsClosable = false,
                    ActionButton = Ui.Button(S.ContinueUpload, publishing.ResumeUpload),
                });
            }
            var stop = Ui.Button(S.StopUpload, publishing.StopUpload, "\uE711");
            stack.Children.Add(Ui.Row(12, stop, Ui.Secondary(S.KeepsUploading, "BodyTextBlockStyle")));
            return Ui.Card(stack);
        }
        if (publishing.Scanning)
        {
            stack.Children.Add(Ui.Row(12, new ProgressRing { IsActive = true, Width = 20, Height = 20 }, Ui.Text(S.Scanning)));
            return Ui.Card(stack);
        }
        if (publishing.ScanMessage is { } why)
        {
            stack.Children.Add(Warning(why));
            return Ui.Card(stack);
        }
        if (publishing.Scan is not { } scan) return Ui.Card(stack);
        if (scan.Toml.Id != state.Id)
        {
            stack.Children.Add(Warning(S.IdMismatch(scan.Toml.Id, state.Name, state.Id)));
            return Ui.Card(stack);
        }
        if (publishing.Uploaded is { } uploaded && uploaded.Fingerprint == scan.Fingerprint)
        {
            var failed = state.Builds.Any(b => !b.IsStable && b.Build == uploaded.Build && b.Status == HostedBuild.Failed);
            stack.Children.Add(Ui.Text(failed ? S.SameAsFailedBuild(uploaded.Build) : S.SameAsBuild(uploaded.Build)));
            return Ui.Card(stack);
        }

        foreach (var platform in HostedPlatforms.All.Where(p => scan.Toml.Packages.Any(e => e.Platform == p)))
        {
            var entries = scan.Toml.Packages.Where(e => e.Platform == platform).ToList();
            var (found, missing) = scan.Platform(platform);
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(Ui.Glyph(missing.Count == 0 ? "\uE73E" : "\uE7BA", 14));
            Place(grid, Ui.Strong(S.Platform(platform), wrap: false), 1);
            var targets = string.Join(" · ", entries.Select(e => e.Target).Distinct()) + " · " + string.Join("/", entries.Select(e => e.Tier).Distinct());
            Place(grid, Ui.Secondary(targets, wrap: false), 2);
            Place(grid, Ui.Secondary(missing.Count == 0 ? S.PublishSize(found.Sum(p => p.Size)) : S.PackageNotFound, "BodyTextBlockStyle", wrap: false), 3);
            stack.Children.Add(grid);
        }
        foreach (var path in scan.MissingFiles) stack.Children.Add(Warning(S.MissingStoreFile(path)));
        foreach (var platform in scan.MissingPackages.Select(p => p.Platform).Distinct()) stack.Children.Add(Warning(S.MissingPackage(S.Platform(platform))));

        var footer = new Grid { ColumnSpacing = 12 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var what = Ui.Secondary(S.UploadWhat(scan.Packages.Count, scan.Files.Count, S.PublishSize(scan.Bytes)), "BodyTextBlockStyle");
        what.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(what);
        var upload = Ui.Button(S.UploadAs(state.NextBuild, state.Version), () => _ = publishing.UploadAsync(), "\uE898", accent: true);
        upload.IsEnabled = scan.Complete && publishing.Job is null;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(upload, "PublishUpload");
        Grid.SetColumn(upload, 1);
        footer.Children.Add(upload);
        stack.Children.Add(footer);
        return Ui.Card(stack);
    }

    static void Place(Grid grid, FrameworkElement element, int column)
    {
        element.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    static TextBlock Warning(string text)
    {
        var block = Ui.Themed<TextBlock>("TextBlock", "Foreground=\"{ThemeResource SystemFillColorCautionBrush}\"");
        block.Text = text;
        block.Style = Ui.Resource<Style>("BodyTextBlockStyle");
        block.TextWrapping = TextWrapping.WrapWholeWords;
        return block;
    }

    /// <summary>The running upload's bars and line, set in place.</summary>
    void ShowProgress()
    {
        if (publishing.Job is not { Kind: PublishJobKind.Upload } job || job.Key != publishing.Selected) return;
        var progress = job.Progress;
        foreach (var (platform, (bar, text)) in platformBars)
        {
            var fraction = progress is null ? 0
                : progress.Platforms.TryGetValue(platform, out var sent) ? UploadProgress.PlatformFraction(sent)
                : progress.Stage >= UploadStage.Submitting ? 1 : 0;
            bar.Value = fraction;
            text.Text = $"{fraction:P0}";
        }
        if (uploadLine is not null)
        {
            uploadLine.Text = progress?.Stage == UploadStage.Submitting && job.Build is { } build
                ? S.SubmittingBuild(build)
                : S.UploadingBuild(job.Build, S.PublishSize(progress?.Sent ?? 0), S.PublishSize(progress?.Total ?? 0));
        }
    }

    StackPanel BuildList(HostedState state, bool dev)
    {
        var builds = state.Builds.Where(b => b.IsStable != dev && !(b.Status == HostedBuild.Failed && publishing.IsDismissed(b)))
            .OrderBy(b => b.IsSettled ? b.Status == HostedBuild.Failed ? 1 : 2 : 0)
            .ThenByDescending(b => b.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(b => b.Build)
            .ToList();
        var latest = state.Builds.FirstOrDefault(b => !b.IsStable && b.Role == "latest")
            ?? state.Builds.FirstOrDefault(b => !b.IsStable && b.Status == HostedBuild.Ready);
        var stack = new StackPanel { Spacing = 8 };
        var header = Ui.Row(12, Ui.Subtitle(dev ? S.DevBuilds : S.StableReleases), Ui.Secondary(dev ? S.DevBuildsHelp : S.StableHelp));
        stack.Children.Add(header);
        // A build being checked or a stable release just asked for, before the state lists it.
        if (publishing.Job is { Checking: true } job && job.Key == publishing.Selected && (job.Kind == PublishJobKind.Stable) != dev
            && job.Tag is { } jobTag && !builds.Any(b => b.Tag == jobTag))
        {
            stack.Children.Add(Row(RepoKey.Parse(state.Repo), new HostedBuild
            {
                Build = job.Build ?? 0,
                Tag = jobTag,
                Version = jobTag.TrimStart('v'),
                Channel = dev ? "dev" : "stable",
                Status = HostedBuild.Checking,
                Role = "pending",
                Source = dev ? new BuildSource { Kind = "windows" } : null,
            }, latest));
        }
        var key = RepoKey.Parse(state.Repo);
        foreach (var build in builds) stack.Children.Add(Row(key, build, latest));
        if (stack.Children.Count == 1) stack.Children.Add(Ui.Secondary(dev ? S.NoDevBuilds : S.NoStable, "BodyTextBlockStyle"));
        return stack;
    }

    /// <param name="key">The gizlet the build was shown for: what its buttons act on.</param>
    Border Row(RepoKey key, HostedBuild build, HostedBuild? latest)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var number = Ui.Secondary(build.IsStable ? "" : $"#{build.Build}", "BodyStrongTextBlockStyle", wrap: false);
        number.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(number);

        var tag = Ui.Strong(build.Tag, wrap: false);
        tag.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        tag.IsTextSelectionEnabled = true;
        var title = Ui.Row(8, tag);
        if (build.Status == HostedBuild.Ready)
        {
            foreach (var platform in HostedPlatforms.All.Where(build.Platforms.Contains)) title.Children.Add(Ui.Badge(Chip(platform)));
        }
        var info = Ui.Stack(4, title);
        var meta = build.IsStable ? S.PublishedFrom(build.Build)
            : S.BuildSource(build.Source?.Kind ?? "") + (build.Source?.Commit is { Length: > 0 } commit ? " · " + commit[..Math.Min(7, commit.Length)] : "");
        if (meta.Length > 0) info.Children.Add(Ui.Secondary(meta));
        if (!build.IsSettled) info.Children.Add(new ProgressBar { IsIndeterminate = true, MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Left });
        if (build.Status == HostedBuild.Failed)
        {
            info.Children.Add(Warning(build.IsStable ? S.StableFailed(build.Version) : S.BuildFailed(build.Build, build.ErrorText)));
        }
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var status = !build.IsSettled ? S.Role(build.Status == HostedBuild.Uploading ? "uploading" : "checking")
            : build.Status == HostedBuild.Failed ? S.Role("failed") : S.Role(build.Role);
        var actions = Ui.Row(8, Ui.Badge(status, accent: build.Role is "latest" or "stable" && build.Status == HostedBuild.Ready));
        if (build.Status == HostedBuild.Failed)
        {
            actions.Children.Add(Ui.Button(S.GotIt, () => publishing.Dismiss(build)));
        }
        else if (!build.IsStable && build.Status == HostedBuild.Ready)
        {
            if (build.Promotable)
            {
                var promote = Ui.Button(S.PublishStable(build.BaseVersion), () => _ = PromoteAsync(key, build, latest), accent: true);
                promote.IsEnabled = publishing.Job is not { Kind: PublishJobKind.Stable };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(promote, $"PublishStable:{build.Build}");
                actions.Children.Add(promote);
            }
            if (latest is not null && build.Build == latest.Build && build.Platforms.Contains(HostedPlatforms.Windows))
            {
                Button? install = null;
                install = Ui.Button(S.InstallHere, async () =>
                {
                    install!.IsEnabled = false;
                    var said = await publishing.InstallDevAsync(key, build);
                    install.IsEnabled = true;
                    if (said.Length > 0) Say(said, said == S.InstalledDev(build.Tag) ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                }, "\uE896");
                actions.Children.Add(install);
            }
        }
        actions.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        return Ui.Card(grid, 12);
    }

    static string Chip(string platform) => platform switch
    {
        "gizlet-os" => "OS",
        "windows" => "Win",
        "macos" => "Mac",
        "web" => "Web",
        _ => platform,
    };

    async Task PromoteAsync(RepoKey key, HostedBuild build, HostedBuild? latest)
    {
        var next = HostedVersion.TryParse(build.BaseVersion, out var version) ? version.NextPatch.ToString() : "";
        var text = S.PromoteBody(build.Build, build.Tag, build.BaseVersion, next);
        if (latest is not null && latest.Build != build.Build) text += "\n\n" + S.PromoteSpare(latest.Build);
        if (!await Ui.ConfirmAsync(XamlRoot, S.PublishStable(build.BaseVersion), text, S.PublishStable(build.BaseVersion))) return;
        await publishing.PromoteAsync(key, build);
    }

    async Task NewVersionAsync(HostedState state)
    {
        if (!HostedVersion.TryParse(state.Version, out var current)) return;
        var minor = new RadioButton { Content = S.VersionMinor(current.NextMinor.ToString()), GroupName = "next-version", IsChecked = true };
        var major = new RadioButton { Content = S.VersionMajor(current.NextMajor.ToString()), GroupName = "next-version" };
        var custom = new RadioButton { Content = S.VersionCustom, GroupName = "next-version" };
        var typed = new TextBox { PlaceholderText = new HostedVersion(current.Major, current.Minor + 2, 0).ToString(), Width = 140 };
        Ui.AutomationName(typed, S.VersionCustom);
        var note = Ui.Secondary("", "BodyTextBlockStyle");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = S.NewVersionTitle,
            Content = Ui.Stack(12, Ui.Text(S.NewVersionBody(current.ToString())), minor, major, Ui.Row(8, custom, typed), note),
            PrimaryButtonText = S.ChangeVersion,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };
        HostedVersion? Target() => minor.IsChecked == true ? current.NextMinor
            : major.IsChecked == true ? current.NextMajor
            : HostedVersion.TryParse(typed.Text, out var chosen) ? chosen : null;
        void Check()
        {
            if (Target() is not { } target)
            {
                note.Text = S.VersionFormat;
                dialog.IsPrimaryButtonEnabled = false;
                dialog.PrimaryButtonText = S.ChangeVersion;
                return;
            }
            var higher = target > current;
            note.Text = higher ? S.VersionNextBuild(target.ToString(), state.NextBuild) : S.VersionMustBeHigher(current.ToString());
            dialog.IsPrimaryButtonEnabled = higher;
            dialog.PrimaryButtonText = higher ? S.ChangeVersionTo(target.ToString()) : S.ChangeVersion;
        }
        minor.Checked += (_, _) => Check();
        major.Checked += (_, _) => Check();
        custom.Checked += (_, _) => Check();
        typed.TextChanged += (_, _) =>
        {
            custom.IsChecked = true;
            Check();
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                if (Target() is not { } target || target <= current)
                {
                    args.Cancel = true;
                    return;
                }
                if (await publishing.SetVersionAsync(target.ToString()) is { } error)
                {
                    note.Text = error;
                    args.Cancel = true;
                }
            }
            finally
            {
                deferral.Complete();
            }
        };
        Check();
        await dialog.ShowAsync();
    }

    async Task ChooseFolderAsync()
    {
        var picked = await new FolderPicker(Window.AppWindow.Id).PickSingleFolderAsync();
        if (picked?.Path is { Length: > 0 } folder) publishing.SetFolder(folder);
    }

    /// <summary>New hosted gizlet: a project folder, its gizlet.toml as the server reads it, and the address.</summary>
    async Task NewGizletAsync()
    {
        var handle = publishing.Account?.Handle ?? "";
        var prefix = $"gizlet.io/{handle}/";
        string? folder = null;
        TomlInspection? toml = null;
        string? created = null;

        var pickNote = Ui.Secondary("", "BodyTextBlockStyle");
        var choose = Ui.Button(S.ChooseProjectFolder, () => { }, "\uE8DA", accent: true);
        var pickPanel = Ui.Stack(12, Ui.Text(S.NewHostedPick), choose, pickNote);

        var folderText = Ui.Secondary("", "BodyTextBlockStyle", wrap: false);
        var change = Ui.Button(S.ChangeEllipsis, () => { });
        var tomlText = Ui.Text("");
        var slug = new TextBox { MinWidth = 220 };
        Ui.AutomationName(slug, S.Address);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(slug, "PublishSlug");
        var slugNote = Ui.Secondary("", "BodyTextBlockStyle");
        var write = new CheckBox { IsChecked = true };
        var formPanel = Ui.Stack(12, Ui.Row(8, folderText, change), tomlText, Ui.Strong(S.Address), Ui.Row(4, Ui.Secondary(prefix, "BodyTextBlockStyle", wrap: false), slug), slugNote, write);
        formPanel.Visibility = Visibility.Collapsed;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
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
            if (picked?.Path is not { Length: > 0 } path) return;
            pickNote.Text = S.Scanning;
            try
            {
                var (_, read) = await publishing.InspectAsync(path);
                folder = path;
                toml = read;
                folderText.Text = path;
                tomlText.Text = S.TomlRead(read.Name, read.Id, read.Version, read.Packages.Select(p => p.Platform).Distinct().Count());
                slug.Text = DefaultSlug(read, path, handle);
                pickPanel.Visibility = Visibility.Collapsed;
                formPanel.Visibility = Visibility.Visible;
                pickNote.Text = "";
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                pickNote.Text = S.NoToml(path);
            }
            catch (PublishException e)
            {
                pickNote.Text = e.Code == PublishErrors.BadToml ? S.BadToml(e.Detail) : S.PublishError(e, host: publishing.Host);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.DecoderFallbackException)
            {
                pickNote.Text = S.FolderUnreadable(e.Message);
            }
            if (toml is not null && formPanel.Visibility == Visibility.Visible) Validate();
        }

        choose.Click += (_, _) => _ = PickAsync();
        change.Click += (_, _) => _ = PickAsync();
        slug.TextChanged += (_, _) => Validate();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (folder is null || toml is null || !RepoKey.IsValidSlug(slug.Text.Trim()))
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
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && created is not null) Say(created);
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
        var stack = Ui.Stack(12, Ui.Secondary(S.GithubLead(state.Name), "BodyTextBlockStyle"));
        if (state.Github is { } github)
        {
            var bound = new Grid { ColumnSpacing = 12 };
            bound.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bound.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bound.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bound.Children.Add(Ui.Glyph("\uE8F1", 20));
            Place(bound, Ui.Stack(2, Ui.Strong("github.com/" + github.Name), Ui.Secondary(S.BoundBy(github.BoundBy, github.BoundAt is { } at ? S.Day(at) : ""))), 1);
            var unbind = Ui.Button(S.Unbind, () => _ = UnbindAsync(github.Name));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(unbind, "PublishUnbind");
            Place(bound, unbind, 2);
            var yaml = new TextBox
            {
                Text = Workflow(),
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(yaml, ScrollBarVisibility.Auto);
            Ui.AutomationName(yaml, S.WorkflowHelp);
            var ci = state.Builds.FirstOrDefault(b => b.Source?.Kind == "github-actions");
            stack.Children.Add(Ui.Card(Ui.Stack(12, bound, Ui.Text(S.WorkflowHelp), yaml,
                Ui.Row(12, Ui.Button(S.Copy, () => Copy(Workflow()), "\uE8C8"), Ui.Secondary(ci is null ? S.NoCiBuild : S.LastCiBuild(ci.Build), "BodyTextBlockStyle")))));
            return stack;
        }

        if (repos is null && !reposLoading && reposError is null) _ = LoadReposAsync();
        if (reposError is { } error)
        {
            stack.Children.Add(Ui.Card(Ui.Stack(12, Ui.Text(error), Ui.Button(S.Retry, () => _ = LoadReposAsync(), "\uE72C"))));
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
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(connect, "PublishConnectGithub");
            stack.Children.Add(Ui.Card(Ui.Stack(12, Ui.Text(S.PublishError(new PublishException(403, PublishErrors.GithubNotLinked))), connect)));
            return stack;
        }
        var list = new StackPanel { Spacing = 8 };
        if (repoSearch.Parent is Panel parent) parent.Children.Remove(repoSearch);
        list.Children.Add(repoSearch);
        if (reposLoading) list.Children.Add(new ProgressBar { IsIndeterminate = true });
        foreach (var repo in repos.Repos) list.Children.Add(RepoRow(repo, state));
        if (repos.Repos.Count == 0) list.Children.Add(Ui.Secondary(S.NoRepos, "BodyTextBlockStyle"));
        list.Children.Add(Ui.Secondary(S.ReposFootnote(repos.Login)));
        stack.Children.Add(Ui.Card(list));
        return stack;
    }

    Grid RepoRow(GithubRepo repo, HostedState state)
    {
        var grid = new Grid { ColumnSpacing = 12, Opacity = repo.Bindable ? 1 : 0.75 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Ui.Glyph("\uE8F1", 16));
        Place(grid, Ui.Stack(2, Ui.Strong(repo.Repo, wrap: false), Ui.Secondary($"{repo.Permission} · {S.RepoVisibility(repo.Private)}")), 1);
        var right = Ui.Row(8);
        if (repo.Bindable)
        {
            var bind = Ui.Button(S.Bind, () => _ = BindAsync(repo.Repo, state));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(bind, $"PublishBind:{repo.Repo}");
            right.Children.Add(bind);
        }
        else
        {
            var why = Ui.Secondary(S.RepoReason(repo.Reason, repo.BoundTo));
            why.MaxWidth = 280;
            why.VerticalAlignment = VerticalAlignment.Center;
            right.Children.Add(why);
            if (repo.Reason == GithubRepo.ReasonAppNotInstalled) right.Children.Add(Ui.Button(S.InstallApp, () => Services.Launcher.OpenUrl(new Uri(AppInstallUrl))));
        }
        Place(grid, right, 2);
        return grid;
    }

    async Task LoadReposAsync()
    {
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
        if (!await Ui.ConfirmAsync(XamlRoot, S.BindTitle(repo), S.BindBody(state.Name, repo), S.BindButton(repo))) return;
        try
        {
            await publishing.BindAsync(repo);
            Say(S.Bound(repo));
        }
        catch (PublishException e)
        {
            Say(S.PublishError(e, host: publishing.Host), InfoBarSeverity.Error, e.Code == PublishErrors.AppNotInstalled ? e.InstallUrl ?? new Uri(AppInstallUrl) : null);
        }
        repos = null;
    }

    async Task UnbindAsync(string repo)
    {
        if (!await Ui.ConfirmAsync(XamlRoot, S.UnbindTitle(repo), S.UnbindBody, S.Unbind, destructive: true)) return;
        try
        {
            await publishing.UnbindAsync();
            Say(S.Unbound(repo));
        }
        catch (PublishException e)
        {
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
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 100 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var row = 0;
        void Add(string label, string value, FrameworkElement note)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = Ui.Text(label, wrap: false);
            var shown = Ui.Strong(value, wrap: false);
            shown.FontFamily = new FontFamily("Cascadia Mono, Consolas");
            shown.IsTextSelectionEnabled = true;
            foreach (var (element, column) in new[] { ((FrameworkElement)name, 0), (shown, 1), (note, 2) })
            {
                element.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetRow(element, row);
                Grid.SetColumn(element, column);
                grid.Children.Add(element);
            }
            row++;
        }
        Add(S.Address, state.Repo, Ui.Secondary(S.FixedOnceCreated));
        Add("id", state.Id, Ui.Secondary(S.IdFixed));
        var link = state.ShortLink is { Length: > 0 } ? publishing.ShortLinkText : null;
        Add(S.ShortLink, link ?? "—", link is null ? Ui.Secondary(S.ShortLinkLater) : Ui.Button(S.CopyShortLink, () => Copy(link), "\uE71B"));

        var delete = Ui.Button(S.DeleteEllipsis, () => _ = DeleteAsync(state), "\uE74D");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(delete, "PublishDelete");
        var danger = Ui.Stack(8, Ui.Strong(S.DeleteGizletTitle), Ui.Text(S.DeleteGizletBody(state.Repo)), delete);
        return Ui.Stack(16, Ui.Card(grid), Ui.Card(danger));
    }

    async Task DeleteAsync(HostedState state)
    {
        var typed = new TextBox { Header = S.TypeSlug(state.Slug), PlaceholderText = state.Slug };
        var note = Ui.Secondary("", "BodyTextBlockStyle");
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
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
                await publishing.DeleteAsync(typed.Text.Trim());
            }
            catch (PublishException e)
            {
                args.Cancel = true;
                note.Text = S.PublishError(e, host: publishing.Host);
            }
            finally
            {
                deferral.Complete();
            }
        };
        await dialog.ShowAsync();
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
