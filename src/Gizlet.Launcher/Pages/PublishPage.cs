using Gizlet.Core.Publish;
using Gizlet.Core.Store;
using Gizlet.Launcher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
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
        var page = Ui.Page(Ui.Stack(16, title, message, body));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(page, "PublishScroll");
        Content = page;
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
        // A borderless switcher, so the name reads as the page's title.
        var switcher = Ui.Themed<DropDownButton>("DropDownButton", "Background=\"{ThemeResource SubtleFillColorTransparentBrush}\" BorderBrush=\"{ThemeResource SubtleFillColorTransparentBrush}\"");
        switcher.Content = Ui.Text(state.Name, "TitleTextBlockStyle", wrap: false);
        switcher.Flyout = menu;
        switcher.Padding = new Thickness(8, 0, 8, 2);
        switcher.Margin = new Thickness(-9, 0, 0, 0);
        Ui.AutomationName(switcher, S.ChooseGizlet);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(switcher, "PublishSwitcher");
        var key = Ui.Secondary(state.Repo, "BodyTextBlockStyle", wrap: false);
        key.FontFamily = Mono();
        key.IsTextSelectionEnabled = true;
        var visibility = Ui.Row(8, Dot(VisibilityTone(state)), Ui.Secondary(VisibilityText(state), wrap: false));
        if (state.VisibilityReason is { Length: > 0 } reason) ToolTipService.SetToolTip(visibility, reason);
        visibility.Margin = new Thickness(0, 4, 0, 0);

        var actions = Ui.Row(8);
        if (state.HasRelease)
        {
            if (state.ShareUrl is { } share) actions.Children.Add(Ui.Button(S.OpenPage, () => publishing.OpenSiteUrl(share), "\uE8A7"));
            if (publishing.ShortLinkText is { } link) actions.Children.Add(Ui.Button(S.CopyShortLink, () => Copy(link), "\uE71B"));
        }
        actions.VerticalAlignment = VerticalAlignment.Center;

        var grid = new Grid { ColumnSpacing = 18 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var art = Ui.AppIcon(publishing.Summary?.IconUrl is { } icon && Launcher.Site.AllowsScheme(icon) ? Launcher.Site.AssetUri(icon) : null, null, state.Name, 68);
        art.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(art);
        var names = Ui.Stack(0, switcher, key, visibility);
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

    static Tone VisibilityTone(HostedState state) => !state.HasRelease ? Tone.Neutral : state.Visibility switch
    {
        "listed" => Tone.Success,
        "published" or null => state.VisibilityReason is null ? Tone.Success : Tone.Caution,
        "blocked" => Tone.Critical,
        _ => Tone.Neutral,
    };

    SelectorBar Tabs()
    {
        var bar = new SelectorBar();
        foreach (var (tab, label, glyph) in new[] { ("builds", S.TabBuilds, "\uE7B8"), ("github", S.TabGithub, "\uE943"), ("settings", S.Settings, "\uE713") })
        {
            var item = new SelectorBarItem { Text = label, Tag = tab, IsSelected = publishing.Tab == tab, Icon = new FontIcon { Glyph = glyph } };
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

    /// <summary>The next stable version, with New version…, and the next build: two tiles side by side.</summary>
    Grid VersionBar(HostedState state)
    {
        var change = Ui.Button(S.NewVersionButton, () => _ = NewVersionAsync(state), "\uE70F");
        change.IsEnabled = publishing.Job is not { Kind: PublishJobKind.Stable };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(change, "PublishNewVersion");
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(Stat("\uE8EC", S.NextStableLabel, state.Version, null, change));
        var next = Stat("\uE7B8", S.NextBuildLabel, $"#{state.NextBuild}", $"v{state.Version}-dev.{state.NextBuild}", null);
        Grid.SetColumn(next, 1);
        grid.Children.Add(next);
        return grid;
    }

    /// <summary>A figure on a card: its icon, its name over it, and an action at the end.</summary>
    static Border Stat(string glyph, string label, string value, string? detail, FrameworkElement? action)
    {
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(grid, Tile(glyph, Tone.Accent, 40), 0);
        var number = Ui.Text(value, "SubtitleTextBlockStyle", wrap: false);
        number.IsTextSelectionEnabled = true;
        var line = Ui.Row(10, number);
        if (detail is not null)
        {
            var more = Ui.Secondary(detail, wrap: false);
            more.FontFamily = Mono();
            more.Margin = new Thickness(0, 4, 0, 0);
            line.Children.Add(more);
        }
        Place(grid, Ui.Stack(0, Ui.Secondary(label, wrap: false), line), 1);
        if (action is not null) Place(grid, action, 2);
        return Ui.Card(grid, 14);
    }

    Border UploadCard(HostedState state)
    {
        var stack = new StackPanel { Spacing = 14 };
        if (publishing.Folder is not { } folder)
        {
            var choose = Ui.Button(S.ChooseProjectFolder, () => _ = ChooseFolderAsync(), "\uE8DA", accent: true);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(choose, "PublishChooseFolder");
            choose.Margin = new Thickness(0, 6, 0, 0);
            var help = Ui.Secondary(S.ChooseFolderHelp, "BodyTextBlockStyle");
            help.MaxWidth = 540;
            var empty = Ui.Stack(8, Tile("\uE8F4", Tone.Accent, 52), Ui.Text(S.NoFolderTitle(state.Name), "BodyStrongTextBlockStyle"), help, choose);
            foreach (var child in empty.Children)
            {
                if (child is FrameworkElement element) element.HorizontalAlignment = HorizontalAlignment.Center;
                if (child is TextBlock text) text.TextAlignment = TextAlignment.Center;
            }
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.Padding = new Thickness(0, 12, 0, 12);
            stack.Children.Add(empty);
            return Ui.Card(stack, 20);
        }
        var job = publishing.Job is { Kind: PublishJobKind.Upload, Checking: false } running && running.Key == publishing.Selected ? running : null;

        var source = new Grid { ColumnSpacing = 14 };
        source.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        source.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        source.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(source, Tile("\uE8B7", Tone.Accent, 40), 0);
        var label = Ui.Row(8, Ui.Secondary(S.ProjectFolderLabel, wrap: false));
        if (publishing.Scan is not null) label.Children.Add(Pill("gizlet.toml ✓", Tone.Success));
        var path = Ui.Text(folder, wrap: false);
        path.FontFamily = Mono();
        path.IsTextSelectionEnabled = true;
        ToolTipService.SetToolTip(path, folder);
        Place(source, Ui.Stack(2, label, path), 1);
        var rescan = Ui.Button(S.Rescan, () => _ = publishing.RescanAsync(), "\uE72C");
        rescan.IsEnabled = job is null && !publishing.Scanning;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(rescan, "PublishRescan");
        var change = Ui.Button(S.ChangeFolder, () => _ = ChooseFolderAsync(), "\uE8DA");
        change.IsEnabled = job is null;
        Place(source, Ui.Row(8, rescan, change), 2);
        stack.Children.Add(source);
        stack.Children.Add(Divider());

        if (job is not null)
        {
            var platforms = publishing.Scan?.Packages.Select(p => p.Platform).Distinct() ?? job.Progress?.Platforms.Keys ?? [];
            var rows = new StackPanel();
            foreach (var platform in HostedPlatforms.All.Where(platforms.Contains))
            {
                if (rows.Children.Count > 0) rows.Children.Add(Divider(52));
                var bar = new ProgressBar { Maximum = 1 };
                var percent = Ui.Secondary("0%", "BodyTextBlockStyle", wrap: false);
                percent.Width = 48;
                percent.TextAlignment = TextAlignment.Right;
                var line = PlatformLine(platform, Tone.Accent);
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Place(line, bar, 2);
                Place(line, percent, 3);
                rows.Children.Add(line);
                platformBars[platform] = (bar, percent);
            }
            if (rows.Children.Count > 0) stack.Children.Add(Inset(rows));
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
            return Ui.Card(stack, 20);
        }
        if (publishing.Scanning)
        {
            stack.Children.Add(Ui.Row(12, new ProgressRing { IsActive = true, Width = 20, Height = 20 }, Ui.Text(S.Scanning)));
            return Ui.Card(stack, 20);
        }
        if (publishing.ScanMessage is { } why)
        {
            stack.Children.Add(Notice(why));
            return Ui.Card(stack, 20);
        }
        if (publishing.Scan is not { } scan) return Ui.Card(stack, 20);
        if (scan.Toml.Id != state.Id)
        {
            stack.Children.Add(Notice(S.IdMismatch(scan.Toml.Id, state.Name, state.Id)));
            return Ui.Card(stack, 20);
        }
        if (publishing.Uploaded is { } uploaded && uploaded.Same(scan.Fingerprint, state.Version))
        {
            var failed = state.Builds.Any(b => !b.IsStable && b.Build == uploaded.Build && b.Status == HostedBuild.Failed);
            stack.Children.Add(failed ? Notice(S.SameAsFailedBuild(uploaded.Build)) : Notice(S.SameAsBuild(uploaded.Build), Tone.Neutral, "\uE73E"));
            return Ui.Card(stack, 20);
        }

        var found = new StackPanel();
        foreach (var platform in HostedPlatforms.All.Where(p => scan.Toml.Packages.Any(e => e.Platform == p)))
        {
            var entries = scan.Toml.Packages.Where(e => e.Platform == platform).ToList();
            var (packages, missing) = scan.Platform(platform);
            if (found.Children.Count > 0) found.Children.Add(Divider(52));
            var line = PlatformLine(platform, missing.Count == 0 ? Tone.Neutral : Tone.Caution);
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var targets = Ui.Secondary(string.Join(" · ", entries.Select(e => e.Target).Distinct()) + " · " + string.Join("/", entries.Select(e => e.Tier).Distinct()), wrap: false);
            targets.FontFamily = Mono();
            Place(line, targets, 2);
            Place(line, Ui.Secondary(missing.Count == 0 ? S.PublishSize(packages.Sum(p => p.Size)) : S.PackageNotFound, "BodyTextBlockStyle", wrap: false), 3);
            Place(line, ToneGlyph(missing.Count == 0 ? "\uE73E" : "\uE7BA", missing.Count == 0 ? Tone.Success : Tone.Caution), 4);
            found.Children.Add(line);
        }
        if (found.Children.Count > 0) stack.Children.Add(Inset(found));
        foreach (var file in scan.MissingFiles) stack.Children.Add(Notice(S.MissingStoreFile(file)));
        foreach (var platform in scan.MissingPackages.Select(p => p.Platform).Distinct()) stack.Children.Add(Notice(S.MissingPackage(S.Platform(platform))));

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
        return Ui.Card(stack, 20);
    }

    /// <summary>A platform's row in the upload card: its icon and name, with the columns after them left to the caller.</summary>
    static Grid PlatformLine(string platform, Tone tone)
    {
        var line = new Grid { ColumnSpacing = 12, Padding = new Thickness(10, 8, 12, 8) };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        Place(line, Tile(PlatformGlyph(platform), tone, 28), 0);
        Place(line, Ui.Strong(S.Platform(platform), wrap: false), 1);
        return line;
    }

    static void Place(Grid grid, FrameworkElement element, int column)
    {
        element.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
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
        var rows = new StackPanel();
        void Add(UIElement row)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(66));
            rows.Children.Add(row);
        }
        var shown = builds.Count;
        // A build being checked or a stable release just asked for, before the state lists it.
        if (publishing.Job is { Checking: true } job && job.Key == publishing.Selected && (job.Kind == PublishJobKind.Stable) != dev
            && job.Tag is { } jobTag && !builds.Any(b => b.Tag == jobTag))
        {
            shown++;
            Add(Row(RepoKey.Parse(state.Repo), new HostedBuild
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
        foreach (var build in builds) Add(Row(key, build, latest));
        if (rows.Children.Count == 0) rows.Children.Add(EmptyRow(dev ? "\uE90F" : "\uE930", dev ? S.NoDevBuilds : S.NoStable));
        return Ui.Stack(10, SectionHeader(dev ? S.DevBuilds : S.StableReleases, shown, dev ? S.DevBuildsHelp : S.StableHelp), Ui.Card(rows, 0));
    }

    /// <param name="key">The gizlet the build was shown for: what its buttons act on.</param>
    Grid Row(RepoKey key, HostedBuild build, HostedBuild? latest)
    {
        var failed = build.Status == HostedBuild.Failed;
        var tone = !build.IsSettled ? Tone.Accent
            : failed ? Tone.Critical
            : build.Role switch { "latest" => Tone.Caution, "stable" => Tone.Success, _ => Tone.Neutral };
        var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 12, 16, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(build.IsSettled ? Tile(BuildGlyph(build), tone, 36) : Tile(new ProgressRing { IsActive = true, Width = 18, Height = 18 }, tone, 36));

        var tag = Ui.Strong(build.Tag, wrap: false);
        tag.FontFamily = Mono();
        tag.IsTextSelectionEnabled = true;
        var status = !build.IsSettled ? S.Role(build.Status == HostedBuild.Uploading ? "uploading" : "checking")
            : failed ? S.Role("failed") : S.Role(build.Role);
        var info = Ui.Stack(5, Ui.Row(8, tag, Pill(status, tone)));
        var meta = build.IsStable ? S.PublishedFrom(build.Build)
            : string.Join(" · ", new[]
            {
                $"#{build.Build}",
                S.BuildSource(build.Source?.Kind ?? ""),
                build.Source?.Commit is { Length: > 0 } commit ? commit[..Math.Min(7, commit.Length)] : "",
                build.CreatedAt is { } at ? S.DayTime(at) : "",
            }.Where(part => part.Length > 0));
        if (meta.Length > 0) info.Children.Add(Ui.Secondary(meta));
        if (build.Status == HostedBuild.Ready)
        {
            var chips = Ui.Row(6);
            foreach (var platform in HostedPlatforms.All.Where(build.Platforms.Contains)) chips.Children.Add(Chip(platform));
            if (chips.Children.Count > 0) info.Children.Add(chips);
        }
        if (!build.IsSettled) info.Children.Add(new ProgressBar { IsIndeterminate = true, MaxWidth = 320, HorizontalAlignment = HorizontalAlignment.Left });
        if (failed)
        {
            var why = Notice(build.IsStable ? S.StableFailed(build.Version) : S.BuildFailed(build.Build, build.ErrorText), Tone.Critical, "\uE783");
            why.Margin = new Thickness(0, 3, 0, 0);
            info.Children.Add(why);
        }
        Place(grid, info, 1);

        // Stacked, so a row with two buttons leaves its platform chips the width they need.
        var actions = Ui.Stack(8);
        if (failed)
        {
            actions.Children.Add(Ui.Button(S.GotIt, () => publishing.Dismiss(build)));
        }
        else if (!build.IsStable && build.Status == HostedBuild.Ready)
        {
            if (build.Promotable)
            {
                var promote = Ui.Button(S.PublishStable(build.BaseVersion), () => _ = PromoteAsync(key, build, latest), "\uE930", accent: true);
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
                    var (said, installed) = await publishing.InstallDevAsync(key, build);
                    install.IsEnabled = true;
                    if (said.Length > 0) Say(said, installed ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
                }, "\uE896");
                actions.Children.Add(install);
            }
        }
        foreach (var action in actions.Children.OfType<FrameworkElement>()) action.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (actions.Children.Count > 0) Place(grid, actions, 2);
        return grid;
    }

    /// <summary>The icon of a build's row: a hammer for dev builds, a seal for the current stable, a clock for the one before.</summary>
    static string BuildGlyph(HostedBuild build) => build.Status == HostedBuild.Failed ? "\uE783" : build.Role switch
    {
        "stable" => "\uE930",
        "previous_stable" => "\uE81C",
        _ => build.IsStable ? "\uE930" : "\uE90F",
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
        var stack = Ui.Stack(14, Ui.Secondary(S.GithubLead(state.Name), "BodyTextBlockStyle"));
        if (state.Github is { } github)
        {
            var bound = new Grid { ColumnSpacing = 14 };
            bound.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bound.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bound.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Place(bound, Tile("\uE71B", Tone.Success, 40), 0);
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
                FontFamily = Mono(),
                Padding = new Thickness(12, 10, 12, 10),
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(yaml, ScrollBarVisibility.Auto);
            Ui.AutomationName(yaml, S.WorkflowHelp);
            var ci = state.Builds.FirstOrDefault(b => b.Source?.Kind == "github-actions");
            stack.Children.Add(Ui.Card(Ui.Stack(14, bound, Divider(), Ui.Text(S.WorkflowHelp), yaml,
                Ui.Row(12, Ui.Button(S.Copy, () => Copy(Workflow()), "\uE8C8"), Ui.Secondary(ci is null ? S.NoCiBuild : S.LastCiBuild(ci.Build), "BodyTextBlockStyle"))), 20));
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
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(connect, "PublishConnectGithub");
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
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(grid, Tile(repo.Private ? "\uE72E" : "\uE8F1", repo.Bindable ? Tone.Accent : Tone.Neutral, 34), 0);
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
            why.TextAlignment = TextAlignment.Right;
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
        var link = state.ShortLink is { Length: > 0 } ? publishing.ShortLinkText : null;
        Add("\uE71B", S.ShortLink, link ?? "—", link is null ? S.ShortLinkLater : null, link is null ? null : Ui.Button(S.CopyShortLink, () => Copy(link), "\uE71B"));

        var delete = Ui.Button(S.DeleteEllipsis, () => _ = DeleteAsync(state), "\uE74D");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(delete, "PublishDelete");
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

    // --- Look ------------------------------------------------------------------------------------

    /// <summary>How something stands, and so its colors: dev builds caution, the stable release success.</summary>
    enum Tone
    {
        Neutral,
        Accent,
        Success,
        Caution,
        Critical,
    }

    /// <summary>A tone's fill and its foreground, as theme brushes.</summary>
    static (string Fill, string Text) Brushes(Tone tone) => tone switch
    {
        Tone.Accent => ("AccentFillColorDefaultBrush", "AccentTextFillColorPrimaryBrush"),
        Tone.Success => ("SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush"),
        Tone.Caution => ("SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush"),
        Tone.Critical => ("SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush"),
        _ => ("SubtleFillColorSecondaryBrush", "TextFillColorSecondaryBrush"),
    };

    static FontFamily Mono() => new("Cascadia Mono, Consolas");

    /// <summary>A glyph on a rounded square tinted with its tone.</summary>
    static Grid Tile(string glyph, Tone tone, double size)
    {
        var icon = Ui.Themed<FontIcon>("FontIcon", $"Foreground=\"{{ThemeResource {Brushes(tone).Text}}}\"");
        icon.Glyph = glyph;
        icon.FontSize = Math.Round(size * 0.44);
        return Tile(icon, tone, size);
    }

    static Grid Tile(UIElement content, Tone tone, double size)
    {
        // The accent's fill is the solid accent color; a light wash of it is the tile.
        var plate = Ui.Themed<Border>("Border", $"Background=\"{{ThemeResource {Brushes(tone).Fill}}}\"");
        plate.CornerRadius = new CornerRadius(size / 4);
        if (tone == Tone.Accent) plate.Opacity = 0.14;
        var tile = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Top };
        tile.Children.Add(plate);
        tile.Children.Add(content);
        return tile;
    }

    /// <summary>A rounded label in its tone's colors.</summary>
    static Border Pill(string text, Tone tone)
    {
        var (fill, foreground) = tone == Tone.Accent ? ("SubtleFillColorSecondaryBrush", "AccentTextFillColorPrimaryBrush") : Brushes(tone);
        var label = Ui.Themed<TextBlock>("TextBlock", $"Foreground=\"{{ThemeResource {foreground}}}\"");
        label.Text = text;
        label.FontSize = 12;
        label.FontWeight = FontWeights.SemiBold;
        var pill = Ui.Themed<Border>("Border", $"Background=\"{{ThemeResource {fill}}}\"");
        pill.Child = label;
        pill.Padding = new Thickness(8, 1, 8, 2);
        pill.CornerRadius = new CornerRadius(10);
        pill.VerticalAlignment = VerticalAlignment.Center;
        return pill;
    }

    /// <summary>A small colored dot, for whether the Store shows the gizlet.</summary>
    static Microsoft.UI.Xaml.Shapes.Ellipse Dot(Tone tone)
    {
        var brush = tone == Tone.Neutral ? "TextFillColorTertiaryBrush" : Brushes(tone).Text;
        var dot = Ui.Themed<Microsoft.UI.Xaml.Shapes.Ellipse>("Ellipse", $"Fill=\"{{ThemeResource {brush}}}\"");
        dot.Width = 8;
        dot.Height = 8;
        dot.VerticalAlignment = VerticalAlignment.Center;
        return dot;
    }

    /// <summary>A glyph in its tone's color, such as a check for a package found.</summary>
    static FontIcon ToneGlyph(string glyph, Tone tone)
    {
        var icon = Ui.Themed<FontIcon>("FontIcon", $"Foreground=\"{{ThemeResource {Brushes(tone).Text}}}\"");
        icon.Glyph = glyph;
        icon.FontSize = 14;
        return icon;
    }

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

    /// <summary>A hairline between rows, starting <paramref name="indent"/> in.</summary>
    static Border Divider(double indent = 0)
    {
        var line = Ui.Themed<Border>("Border", "Background=\"{ThemeResource DividerStrokeColorDefaultBrush}\"");
        line.Height = 1;
        line.Margin = new Thickness(indent, 0, 0, 0);
        return line;
    }

    /// <summary>Rows on a faint panel inside a card.</summary>
    static Border Inset(UIElement child)
    {
        var box = Ui.Themed<Border>("Border", "Background=\"{ThemeResource SubtleFillColorTertiaryBrush}\" BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\"");
        box.Child = child;
        box.BorderThickness = new Thickness(1);
        box.CornerRadius = new CornerRadius(6);
        return box;
    }

    /// <summary>A warning or failure on a tint of its tone, with its glyph.</summary>
    static Border Notice(string text, Tone tone = Tone.Caution, string glyph = "\uE7BA")
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = ToneGlyph(glyph, tone);
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 3, 0, 0);
        grid.Children.Add(icon);
        var body = Ui.Text(text);
        body.IsTextSelectionEnabled = true;
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        var box = Ui.Themed<Border>("Border", $"Background=\"{{ThemeResource {Brushes(tone).Fill}}}\"");
        box.Child = grid;
        box.Padding = new Thickness(12, 8, 12, 9);
        box.CornerRadius = new CornerRadius(6);
        return box;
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
