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

using static Gizlet.Launcher.Pages.Looks;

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
    CancellationTokenSource? linkCheckCancel;
    string? linkDraftRepo;
    string? linkDraft;
    readonly HashSet<string> busyLinkRepos = new(StringComparer.Ordinal);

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
        linkCheckCancel?.Cancel();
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
        if (!state.IsHosted && publishing.Tab == "github") publishing.Tab = "builds";
        body.Children.Add(Header(state));
        body.Children.Add(Tabs(state));
        switch (publishing.Tab)
        {
            case "github" when state.IsHosted:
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
                if (TypeConfigCard(state) is { } typeCard) body.Children.Add(typeCard);
                body.Children.Add(UploadCard(state));
                body.Children.Add(BuildList(state));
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
            var typeLabel = S.GizletTypeBadge(gizlet.Kind, gizlet.Category, gizlet.EffectiveGamePlatform);
            var sourceLabel = S.GizletSourceBadge(gizlet.IsHosted, gizlet.EffectiveGithub is not null);
            var itemText = string.IsNullOrEmpty(typeLabel) ? $"{gizlet.Name} · {sourceLabel}" : $"{gizlet.Name} · {typeLabel} · {sourceLabel}";
            var item = new ToggleMenuFlyoutItem { Text = itemText, IsChecked = gizlet.Repo == state.Repo };
            item.Click += (_, _) =>
            {
                if (RepoKey.TryParse(gizlet.Repo, out var key)) _ = publishing.SelectAsync(key);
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
        var metaRow = Ui.Row(8, Dot(VisibilityTone(state)), Ui.Secondary(VisibilityText(state), wrap: false));
        metaRow.Children.Add(Pill(S.GizletSourceBadge(state.IsHosted, state.Github is not null), Tone.Neutral));
        if (S.GizletTypeBadge(state.GizletKind, state.Category, state.EffectiveGamePlatform) is { Length: > 0 } stateType)
        {
            metaRow.Children.Add(Pill(stateType, state.IsRuntime ? Tone.Accent : Tone.Neutral));
        }
        if (state.VisibilityReason is { Length: > 0 } reason) ToolTipService.SetToolTip(metaRow, reason);
        metaRow.Margin = new Thickness(0, 4, 0, 0);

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
        var art = Ui.AppIcon(publishing.Summary?.EffectiveIconUrl is { } icon && Launcher.Site.AllowsScheme(icon) ? Launcher.Site.AssetUri(icon) : null, null, state.Name, 68);
        art.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(art);
        var names = Ui.Stack(0, switcher, key, metaRow);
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

    SelectorBar Tabs(HostedState state)
    {
        var bar = new SelectorBar();
        var items = new List<(string Tab, string Label, string Glyph)> { ("builds", S.TabBuilds, "\uE7B8") };
        if (state.IsHosted) items.Add(("github", S.TabGithub, "\uE943"));
        items.Add(("settings", S.Settings, "\uE713"));
        foreach (var (tab, label, glyph) in items)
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

    /// <summary>Current stable pointer and the next build: two tiles side by side.</summary>
    Grid VersionBar(HostedState state)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var stableDetail = state.PreviousStableTag is { Length: > 0 } prev ? S.PreviousStableDetail(prev) : null;
        grid.Children.Add(Stat("\uE930", S.CurrentStableLabel, state.EffectiveStableTag ?? "—", stableDetail, null));
        var baseVersion = publishing.Scan?.Toml.Version is { Length: > 0 } scannedVersion ? scannedVersion
            : state.Version.Length > 0 ? state.Version : "0.1.0";
        var next = Stat("\uE7B8", S.NextBuildLabel, $"#{state.NextBuild}", $"v{baseVersion}-dev.{state.NextBuild}", null);
        Grid.SetColumn(next, 1);
        grid.Children.Add(next);
        return grid;
    }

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
        StackPanel BadgeList(IEnumerable<string> items)
        {
            var row = Ui.Row(6);
            foreach (var item in items) row.Children.Add(Pill(item, Tone.Neutral));
            return row;
        }

        var heading = Ui.Row(10,
            Tile(state.IsRuntime ? "\uE950" : state.IsService ? "\uE968" : "\uE7FC", state.IsRuntime ? Tone.Accent : Tone.Neutral, 32),
            Ui.Strong(S.TypeConfigTitle(state.IsRuntime, state.IsService)));
        if (S.GizletTypeBadge(state.GizletKind, state.Category, state.EffectiveGamePlatform) is { Length: > 0 } badge)
        {
            heading.Children.Add(Pill(badge, state.IsRuntime ? Tone.Accent : Tone.Neutral));
        }

        if (state.IsRuntime)
        {
            if (state.MountNames.Count > 0) AddFact(S.MountNamesLabel, BadgeList(state.MountNames));
            if (state.Rootfs is { Length: > 0 } rootfs) AddFact(S.RootfsLabel, MonoValue(rootfs));
            rows.Children.Add(Ui.Secondary(S.RuntimeCatalogHiddenNote, "BodyTextBlockStyle"));
        }
        else
        {
            if (state.EffectiveGamePlatform is { } plat) AddFact(S.PlatformLabel, Ui.Text(S.GamePlatform(plat)));
            if (state.Runner is { Length: > 0 } runner) AddFact(S.RunnerLabel, MonoValue(runner));
            if (state.Runtimes.Count > 0) AddFact(S.RuntimesLabel, BadgeList(state.Runtimes));
            if (state.Payload is { Length: > 0 } payload) AddFact(S.PayloadLabel, MonoValue(payload));
            if (state.Args.Count > 0) AddFact(S.ArgsLabel, MonoValue(string.Join(" ", state.Args)));
            if (state.Rootfs is { Length: > 0 } rootfs) AddFact(S.RootfsLabel, MonoValue(rootfs));
        }
        if (rows.Children.Count == 0) return null;
        return Ui.Card(Ui.Stack(12, heading, Divider(), rows), 16);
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
        if (state.Id.Length > 0 && scan.Toml.Id != state.Id)
        {
            stack.Children.Add(Notice(S.IdMismatch(scan.Toml.Id, state.Name, state.Id)));
            return Ui.Card(stack, 20);
        }
        if (publishing.Uploaded is { } uploaded && uploaded.Same(scan.Fingerprint))
        {
            var failed = state.Builds.Any(b => b.Build == uploaded.Build && b.Status == HostedBuild.Failed);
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
        var what = Ui.Secondary(S.UploadWhat(scan.Packages.Count, scan.Files.Count, scan.ReusedFiles.Count, S.PublishSize(scan.Bytes)), "BodyTextBlockStyle");
        what.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(what);
        var uploadVersion = scan.Toml.Version is { Length: > 0 } tomlVer ? tomlVer : (state.Version.Length > 0 ? state.Version : "0.1.0");
        var upload = Ui.Button(S.UploadAs(state.NextBuild, uploadVersion), () => _ = publishing.UploadAsync(), "\uE898", accent: true);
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
            uploadLine.Text = progress?.Stage switch
            {
                UploadStage.Patching when job.Build is { } pb => S.PatchingBuild(pb),
                UploadStage.Submitting when job.Build is { } sb => S.SubmittingBuild(sb),
                _ => S.UploadingBuild(job.Build, S.PublishSize(progress?.Sent ?? 0), S.PublishSize(progress?.Total ?? 0)),
            };
        }
    }

    StackPanel BuildList(HostedState state)
    {
        var builds = state.Builds.Where(b => !(b.Status == HostedBuild.Failed && publishing.IsDismissed(b)))
            .OrderBy(b => b.IsSettled ? b.Status == HostedBuild.Failed ? 1 : 2 : 0)
            .ThenByDescending(b => b.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(b => b.Build ?? 0)
            .ToList();
        var latest = state.Builds.FirstOrDefault(b => b.Role == "latest")
            ?? state.Builds.FirstOrDefault(b => b.Status == HostedBuild.Ready);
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
            }, latest));
        }
        var key = RepoKey.Parse(state.Repo);
        foreach (var build in builds) Add(Row(key, state, build, latest));
        if (rows.Children.Count == 0) rows.Children.Add(EmptyRow("\uE90F", S.NoBuildsYet));
        return Ui.Stack(10, SectionHeader(S.AllBuilds, shown, S.AllBuildsHelp), Ui.Card(rows, 0));
    }

    /// <param name="key">The gizlet the build was shown for: what its buttons act on.</param>
    Grid Row(RepoKey key, HostedState state, HostedBuild build, HostedBuild? latest)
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
            : S.Role(build.Role);
        var info = Ui.Stack(5, Ui.Row(8, tag, Pill(status, tone)));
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
            var chips = Ui.Row(6);
            foreach (var platform in HostedPlatforms.All.Where(build.Platforms.Contains)) chips.Children.Add(Chip(platform));
            if (chips.Children.Count > 0) info.Children.Add(chips);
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
        if (failed)
        {
            actions.Children.Add(Ui.Button(S.GotIt, () => publishing.Dismiss(build)));
        }
        else if (build.Status == HostedBuild.Ready)
        {
            if (build.CanSetStable)
            {
                var label = build.IsPreviousStable ? S.RollBackToStable : S.SetAsStable;
                var glyph = build.IsPreviousStable ? "\uE7A7" : "\uE930";
                var promote = Ui.Button(label, () => _ = SetStableAsync(key, state, build), glyph, accent: !build.IsPreviousStable);
                promote.IsEnabled = publishing.Job is null;
                var autoId = build.Build is { } bn ? $"PublishStable:{bn}" : $"PublishStable:{build.Tag}";
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(promote, autoId);
                actions.Children.Add(promote);
            }
            if (latest is not null && build.Tag == latest.Tag && build.Platforms.Contains(HostedPlatforms.Windows))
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
        // Keep current and previous stable releases on the stable channel when installed to a handheld.
        var channel = (build.IsStablePointer || build.IsPreviousStable) ? ReleaseChannel.Stable : ReleaseChannel.Dev;
        if (!failed && build.Status == HostedBuild.Ready && build.Platforms.Contains(HostedPlatforms.GizletOs) && Launcher.Lan.SignedIn)
        {
            actions.Children.Add(HandheldMenu(key, build, channel));
        }
        foreach (var action in actions.Children.OfType<FrameworkElement>()) action.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (actions.Children.Count > 0) Place(grid, actions, 2);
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
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, $"InstallOnHandheld:{build.Tag}:{device.Id}");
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
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, $"InstallOnHandheld:{build.Tag}");
        return button;
    }

    async Task InstallOnHandheldAsync(Core.Lan.AccountDevice device, RepoKey key, HostedBuild build, ReleaseChannel channel)
    {
        var lan = Launcher.Lan;
        Say(S.InstallingOnHandheld(build.Tag, device.Shown, 0), InfoBarSeverity.Informational);
        try
        {
            var client = await lan.ConnectAsync(device);
            // The row's own release, whether or not it is the newest on its channel.
            var installed = await lan.InstallFromStoreAsync(client, key.ToString(), channel,
                new Progress<double>(p => Say(S.InstallingOnHandheld(build.Tag, device.Shown, p), InfoBarSeverity.Informational)), build.Tag);
            Say(S.InstalledOnNamedHandheld(installed.Name, installed.Version, device.Shown));
        }
        catch (ReleaseMovedException moved)
        {
            Say(S.NotCurrentRelease(moved.Tag), InfoBarSeverity.Warning);
            _ = publishing.RefreshAsync();
        }
        catch (Exception e) when (e is Core.Lan.HandheldException or Core.GizletException or HttpRequestException or IOException or PublishException)
        {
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
        var confirm = build.IsPreviousStable ? S.RollBackToStable : S.SetAsStable;
        if (!await Ui.ConfirmAsync(XamlRoot, title, body, confirm)) return;
        await publishing.SetStableAsync(key, build);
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
                var typeTag = S.GizletTypeBadge(read.Kind, read.Category, read.EffectiveGamePlatform);
                var readLine = S.TomlRead(read.Name, read.Id, read.Version, read.Packages.Select(p => p.Platform).Distinct().Count());
                tomlText.Text = string.IsNullOrEmpty(typeTag) ? readLine : $"{readLine} · {typeTag}";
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
                Ui.Row(12, Ui.Button(S.Copy, () => Copy(Workflow()), "\uE8C8"), Ui.Secondary(ci is null ? S.NoCiBuild : S.LastCiBuild(ci.Build, ci.Tag), "BodyTextBlockStyle"))), 20));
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
        rows.Children.Add(Divider(66));
        rows.Children.Add(GizletIdRow(state));

        if (!state.IsHosted) return Ui.Stack(16, Ui.Card(rows, 0));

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
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(grid, Tile("\uE71B", Tone.Neutral, 36), 0);
        Place(grid, Ui.Secondary(S.GizletIdLabel, "BodyTextBlockStyle", wrap: false), 1);

        var input = new TextBox
        {
            Text = linkDraft ?? currentId,
            PlaceholderText = S.GizletIdPlaceholder,
            FontFamily = Mono(),
            MinWidth = 180,
            MaxLength = GizletLinkValidation.MaxLength,
            IsReadOnly = !state.CanManage || busy,
        };
        Ui.AutomationName(input, S.GizletIdLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(input, "PublishGizletId");

        var statusNote = Ui.Secondary(currentId.Length > 0 ? S.GizletIdCurrent : S.GizletIdHint(minLength));
        var saveBtn = Ui.Button(S.Save, () => { }, "\uE74E", accent: true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(saveBtn, "PublishGizletIdSave");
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

        var actions = Ui.Row(8);
        if (state.CanManage) actions.Children.Add(saveBtn);
        if (currentId.Length > 0 && publishing.ShortLinkText is { Length: > 0 } shareLink)
        {
            actions.Children.Add(Ui.Button(S.Copy, () => Copy(shareLink), "\uE8C8"));
            if (state.CanManage)
            {
                var removeBtn = Ui.Button(S.Remove, () => { }, "\uE74D");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(removeBtn, "PublishGizletIdRemove");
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
        Place(grid, Ui.Stack(4, Ui.Row(4, prefixText, input), statusNote), 2);
        Place(grid, actions, 3);
        return grid;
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

    /// <summary>Rows on a faint panel inside a card.</summary>
    static Border Inset(UIElement child)
    {
        var box = Ui.Themed<Border>("Border", "Background=\"{ThemeResource SubtleFillColorTertiaryBrush}\" BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\"");
        box.Child = child;
        box.BorderThickness = new Thickness(1);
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
