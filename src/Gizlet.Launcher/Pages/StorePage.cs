using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Library;
using Gizlet.Core.Store;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Gizlet.Launcher.Pages;

enum StoreMode { Discover, Games, Apps }

/// <summary>
/// The Gizlet Store, split into Discover, Games (with platform filter bar), and Apps shelves,
/// plus search and a page per gizlet with its screenshots, controls, platform, required runtimes,
/// update channel and an Install, Update or Open button, or Handheld for one without a package
/// this PC runs. Every gizlet can be starred (★) for the current profile, the same favorites as
/// the Library page; a starred gizlet's handheld package is downloaded for TF cards. Lists include
/// gizlets with only development releases, labelled Dev; installed apps that follow the dev
/// channel are marked DEV.
/// </summary>
sealed class StorePage : LauncherPage
{
    const double ShelfCardMinWidth = 176;
    const int ShelfMaxColumns = 6;
    const double ListCardMinWidth = 460;
    const double ControlItemMinWidth = 260;
    const int ControlMaxColumns = 4;
    const double HeroArtMaxWidth = 560;
    const double HeroDescriptionMaxWidth = 680;

    readonly StoreMode mode;
    readonly AutoSuggestBox search = new() { QueryIcon = new SymbolIcon(Symbol.Find) };
    readonly Grid content = new();
    readonly InfoBar status = Ui.InfoBar();
    CancellationTokenSource? loading;
    string query = "";
    string? selectedPlatform;
    bool catalogue;
    string? cursor;
    Ui.AdaptiveGridPanel? resultsGrid;
    ContentControl? resultsFooter;
    StoreGizlet? detail;
    /// <summary>The channel chosen on the detail page for an install, until another gizlet is opened.</summary>
    ReleaseChannel? chosenChannel;
    StoreClient source;
    StorePlatformCatalog builtPlatforms = StorePlatformCatalog.Current;
    readonly List<(StoreGizlet Gizlet, ContentControl Holder)> holders = [];
    /// <summary>Icons and badges that show how an app is installed, built again when apps change.</summary>
    readonly List<(StoreGizlet Gizlet, ContentControl Holder, Func<StoreGizlet, UIElement> Build)> marks = [];
    DispatcherQueueTimer? heroTimer;
    global::Windows.Media.Playback.MediaPlayer? activeVideoPlayer;
    MediaPlayerElement? activeVideoElement;
    bool visible = true;

    public StorePage(Services.Launcher launcher, StoreMode mode = StoreMode.Discover) : base(launcher)
    {
        this.mode = mode;
        source = launcher.Store;
        search.PlaceholderText = S.SearchStore;
        Ui.AutomationName(search, S.SearchStore);
        search.QuerySubmitted += (_, e) => Search(e.QueryText);
        search.KeyboardAccelerators.Add(new KeyboardAccelerator { Key = global::Windows.System.VirtualKey.Escape });
        search.KeyboardAccelerators[0].Invoked += (_, e) =>
        {
            search.Text = "";
            Search("");
            e.Handled = true;
        };
        var header = new Grid { ColumnSpacing = 16 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 320 });
        header.Children.Add(Ui.Title(PageTitle()));
        search.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(search, 1);
        header.Children.Add(search);
        var page = Ui.Page(Ui.Stack(16, header, status, content), PageWidth.Wide);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(page, "StoreScroll");
        Content = page;
        launcher.AppsChanged += OnAppsChanged;
        launcher.SiteChanged += OnSiteChanged;
        launcher.PlatformsChanged += OnPlatformsChanged;
        launcher.Handhelds.Changed += OnHandheldsChanged;
        launcher.StoreDownloadsChanged += OnDownloadsChanged;
        _ = LoadModeAsync();
    }

    string PageTitle() => mode switch
    {
        StoreMode.Games => S.Games,
        StoreMode.Apps => S.Apps,
        _ => S.Discover,
    };

    string? ShelfCategory => mode switch
    {
        StoreMode.Games => "game",
        StoreMode.Apps => "app",
        _ => null,
    };

    void OnHandheldsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (detail is not null) UpdateHandheldSection(detail, immediate: true);
    });

    void OnAppsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Rebuild);

    /// <summary>Everything that shows how apps are installed, as they are now: a detail page is built again.</summary>
    void Rebuild()
    {
        if (status.ActionButton?.Tag is string id && Launcher.Library.Find(id) is null)
        {
            status.IsOpen = false;
            status.ActionButton = null;
        }
        if (detail is not null)
        {
            ShowDetail(detail);
            return;
        }
        foreach (var (gizlet, holder, build) in marks) holder.Content = build(gizlet);
        Redraw();
    }

    void OnDownloadsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        Redraw();
        if (detail is not null) UpdateHandheldSection(detail, immediate: false);
    });

    void OnSiteChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (source == Launcher.Store) return;
        source = Launcher.Store;
        detail = null;
        Refresh();
    });

    void OnPlatformsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!visible || detail is not null || query.Length > 0) return;
        if (mode is StoreMode.Games or StoreMode.Apps) _ = LoadShelfAsync();
    });

    public override void Hidden()
    {
        visible = false;
        heroTimer?.Stop();
        DisposeVideoPlayer();
        Launcher.Handhelds.Changed -= OnHandheldsChanged;
        Launcher.AppsChanged -= OnAppsChanged;
        Launcher.StoreDownloadsChanged -= OnDownloadsChanged;
        Launcher.SiteChanged -= OnSiteChanged;
        Launcher.PlatformsChanged -= OnPlatformsChanged;
    }

    public override void Shown()
    {
        visible = true;
        Launcher.Handhelds.Changed -= OnHandheldsChanged;
        Launcher.Handhelds.Changed += OnHandheldsChanged;
        Launcher.AppsChanged -= OnAppsChanged;
        Launcher.AppsChanged += OnAppsChanged;
        Launcher.StoreDownloadsChanged -= OnDownloadsChanged;
        Launcher.StoreDownloadsChanged += OnDownloadsChanged;
        Launcher.SiteChanged -= OnSiteChanged;
        Launcher.SiteChanged += OnSiteChanged;
        Launcher.PlatformsChanged -= OnPlatformsChanged;
        Launcher.PlatformsChanged += OnPlatformsChanged;
        if (source != Launcher.Store)
        {
            source = Launcher.Store;
            detail = null;
            Refresh();
        }
        else if (detail is null && query.Length == 0 && mode is StoreMode.Games or StoreMode.Apps
            && !ReferenceEquals(builtPlatforms, StorePlatformCatalog.Current))
        {
            _ = LoadShelfAsync();
        }
        // Apps may have changed, or changed channel, while this page was hidden.
        else
        {
            Rebuild();
            if (detail is null) heroTimer?.Start();
        }
    }

    public override bool FocusSearch() => search.Focus(FocusState.Keyboard);

    public override void Refresh()
    {
        catalogue = false;
        if (detail is not null) _ = OpenAsync(detail.Repo);
        else if (query.Length > 0) Search(query);
        else _ = LoadModeAsync();
    }

    Task LoadModeAsync() => mode == StoreMode.Discover ? LoadDiscoverAsync() : LoadShelfAsync();

    CancellationToken Begin()
    {
        loading?.Cancel();
        loading = new CancellationTokenSource();
        status.IsOpen = false;
        return loading.Token;
    }

    /// <summary>Shows new content. Builders call <see cref="Fresh"/> first, so the buttons they register stay live.</summary>
    void Set(UIElement element)
    {
        content.Children.Clear();
        content.Children.Add(element);
    }

    void DisposeVideoPlayer()
    {
        if (activeVideoElement is not null)
        {
            activeVideoElement.SetMediaPlayer(null);
            activeVideoElement = null;
        }
        if (activeVideoPlayer is not null)
        {
            try { activeVideoPlayer.Pause(); } catch { }
            try { activeVideoPlayer.Source = null; } catch { }
            try { activeVideoPlayer.Dispose(); } catch { }
            activeVideoPlayer = null;
        }
    }

    void Fresh()
    {
        heroTimer?.Stop();
        heroTimer = null;
        DisposeVideoPlayer();
        holders.Clear();
        marks.Clear();
        resultsGrid = null;
        resultsFooter = null;
        handheldHost = null;
        handheldBar = null;
        handheldSignature = null;
    }

    /// <summary>An icon or badges kept up to date with how the app is installed.</summary>
    ContentControl Marked(StoreGizlet gizlet, Func<StoreGizlet, UIElement> build, bool stretch = false)
    {
        var holder = new ContentControl
        {
            Content = build(gizlet),
            IsTabStop = false,
            VerticalAlignment = stretch ? VerticalAlignment.Stretch : VerticalAlignment.Center,
            HorizontalContentAlignment = stretch ? HorizontalAlignment.Stretch : HorizontalAlignment.Center,
            VerticalContentAlignment = stretch ? VerticalAlignment.Stretch : VerticalAlignment.Center,
        };
        if (stretch) holder.HorizontalAlignment = HorizontalAlignment.Stretch;
        marks.Add((gizlet, holder, build));
        return holder;
    }

    static ProgressRing Spinner() => new() { IsActive = true, Width = 32, Height = 32, Margin = new Thickness(0, 48, 0, 48), HorizontalAlignment = HorizontalAlignment.Center };

    async Task LoadDiscoverAsync()
    {
        detail = null;
        query = "";
        var token = Begin();
        Set(Spinner());
        try
        {
            await Launcher.Ready.WaitAsync(token);
            source = Launcher.Store;
            var discover = await source.DiscoverAsync(token);
            token.ThrowIfCancellationRequested();
            Fresh();
            var panel = new StackPanel { Spacing = 28 };
            if (discover.Hero.Count > 0) panel.Children.Add(HeroCarousel(discover.Hero));
            foreach (var section in discover.Sections) panel.Children.Add(Ui.Stack(12, Ui.Subtitle(section.TitleIn(S.Language)), Shelf(section.Gizlets)));
            if (panel.Children.Count == 0)
            {
                // Nothing hand-picked for Windows yet: page through the whole catalogue instead.
                ShowList(S.AllApps, "", catalogueMode: true);
                return;
            }
            Set(panel);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Offline(e, () => _ = LoadDiscoverAsync());
        }
    }

    ScrollViewer PlatformFilterBar()
    {
        builtPlatforms = StorePlatformCatalog.Current;
        var row = Ui.Row(6);
        void AddPill(string? platform, string label)
        {
            var active = string.Equals(selectedPlatform, platform, StringComparison.OrdinalIgnoreCase);
            var button = Ui.Button(label, () =>
            {
                if (string.Equals(selectedPlatform, platform, StringComparison.OrdinalIgnoreCase)) return;
                selectedPlatform = platform;
                _ = LoadShelfAsync();
            }, accent: active);
            button.Padding = new Thickness(12, 5, 12, 5);
            button.CornerRadius = new CornerRadius(14);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, $"StorePlatform:{platform ?? "all"}");
            row.Children.Add(button);
        }
        AddPill(null, S.AllPlatforms);
        foreach (var platform in StorePlatformCatalog.Current.Filterable)
        {
            AddPill(platform.Id, S.GamePlatform(platform.Id));
        }
        return new ScrollViewer
        {
            Content = row,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 0, 8),
        };
    }

    Task LoadShelfAsync()
    {
        detail = null;
        cursor = null;
        query = "";
        catalogue = true;
        Fresh();
        resultsGrid = new Ui.AdaptiveGridPanel(ListCardMinWidth, 12, 8);
        resultsFooter = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsTabStop = false,
        };
        var body = new StackPanel { Spacing = 12 };
        if (mode is StoreMode.Games or StoreMode.Apps) body.Children.Add(PlatformFilterBar());
        body.Children.Add(resultsGrid);
        body.Children.Add(resultsFooter);
        Set(body);
        return MoreAsync();
    }

    void Search(string text)
    {
        query = text.Trim();
        if (query.Length == 0)
        {
            _ = LoadModeAsync();
            return;
        }
        ShowList(S.Results(query), query, catalogueMode: false);
    }

    void ShowList(string title, string text, bool catalogueMode)
    {
        detail = null;
        cursor = null;
        query = text;
        catalogue = catalogueMode;
        Fresh();
        resultsGrid = new Ui.AdaptiveGridPanel(ListCardMinWidth, 12, 8);
        resultsFooter = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsTabStop = false,
        };
        Set(Ui.Stack(12, Ui.Subtitle(title), resultsGrid, resultsFooter));
        _ = MoreAsync();
    }

    async Task MoreAsync()
    {
        if (resultsGrid is not { } grid || resultsFooter is not { } footer) return;
        var token = Begin();
        footer.Content = Spinner();
        try
        {
            await Launcher.Ready.WaitAsync(token);
            source = Launcher.Store;
            // A page may come back empty while later ones do not: keep going until something is found or the catalogue ends.
            var added = 0;
            var browsingShelf = catalogue && query.Length == 0 && ShelfCategory is not null;
            var platform = mode is StoreMode.Games or StoreMode.Apps ? selectedPlatform : null;
            for (var pages = 0; pages < 10; pages++)
            {
                var page = browsingShelf
                    ? await source.BrowseAsync(ShelfCategory, platform, cursor, 48, cancellationToken: token)
                    : await source.SearchAsync(query, cursor, 48, token);
                IEnumerable<StoreGizlet> items = page.Gizlets;
                if (browsingShelf && platform is not null)
                {
                    var canonicalSelected = StorePlatformCatalog.Current.CanonicalId(platform) ?? platform;
                    items = items.Where(g =>
                    {
                        var itemPlat = g.EffectiveGamePlatform;
                        if (itemPlat is null) return false;
                        var canonicalItem = StorePlatformCatalog.Current.CanonicalId(itemPlat) ?? itemPlat;
                        return string.Equals(canonicalItem, canonicalSelected, StringComparison.OrdinalIgnoreCase);
                    });
                }
                foreach (var gizlet in items)
                {
                    grid.Children.Add(Row(gizlet));
                    added++;
                }
                cursor = page.NextCursor;
                if (added > 0 || cursor is null) break;
            }
            var footerItems = new List<UIElement>(2);
            if (grid.Children.Count == 0)
            {
                var empty = browsingShelf && platform is not null
                    ? (mode == StoreMode.Games
                        ? S.NoGamesOnPlatform(S.GamePlatform(platform))
                        : S.NoAppsOnPlatform(S.GamePlatform(platform)))
                    : catalogue ? S.NothingForWindows : S.NothingFound;
                footerItems.Add(Ui.Card(Ui.Text(empty), 24));
            }
            if (cursor is not null)
            {
                var loadMore = Ui.Button(S.LoadMore, () => _ = MoreAsync());
                loadMore.HorizontalAlignment = HorizontalAlignment.Center;
                loadMore.Margin = new Thickness(0, 4, 0, 0);
                footerItems.Add(loadMore);
            }
            footer.Content = footerItems.Count switch
            {
                0 => null,
                1 => footerItems[0],
                _ => Ui.Stack(12, [.. footerItems]),
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            footer.Content = null;
            Offline(e, () =>
            {
                if (query.Length > 0) Search(query);
                else _ = LoadModeAsync();
            });
        }
    }

    void Offline(Exception e, Action retry)
    {
        status.Severity = InfoBarSeverity.Error;
        status.Title = S.StoreOffline;
        status.Message = e is GizletException g ? S.Error(g) : "";
        status.ActionButton = Ui.Button(S.Retry, retry);
        status.IsOpen = true;
        if (content.Children.FirstOrDefault() is ProgressRing) content.Children.Clear();
    }

    UIElement HeroCarousel(List<StoreGizlet> items)
    {
        if (items.Count == 1) return Hero(items[0]);

        var stage = new Border();
        double maxSlideHeight = 0;
        bool? stageStacked = null;
        Action? unregister = null;
        void ShowSlide(int i)
        {
            // Build only the visible cover. Release the previous slide's live controls
            // without removing the shelf controls registered on the same page.
            unregister?.Invoke();
            var firstButton = holders.Count;
            var firstMark = marks.Count;
            var slide = Hero(items[i]);
            var buttonCount = holders.Count - firstButton;
            var markCount = marks.Count - firstMark;
            unregister = () =>
            {
                holders.RemoveRange(firstButton, buttonCount);
                marks.RemoveRange(firstMark, markCount);
            };
            slide.SizeChanged += (_, args) =>
            {
                if (args.NewSize.Height > maxSlideHeight)
                {
                    maxSlideHeight = args.NewSize.Height;
                    stage.MinHeight = maxSlideHeight;
                }
            };
            stage.Child = slide;
        }
        ShowSlide(0);
        stage.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var stacked = args.NewSize.Width < 632;
            if (stageStacked is not null && stageStacked != stacked)
            {
                maxSlideHeight = 0;
                stage.MinHeight = 0;
            }
            stageStacked = stacked;
        };

        var timer = DispatcherQueue.CreateTimer();
        var index = 0;
        var hovering = false;
        var dotHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        TextBlock? counterText = null;
        var dots = new List<Border>();

        void RenderIndicators()
        {
            if (counterText is not null)
            {
                counterText.Text = $"{index + 1} / {items.Count}";
                return;
            }
            for (var i = 0; i < dots.Count; i++)
            {
                var active = i == index;
                dots[i].Width = active ? 20 : 8;
                dots[i].Opacity = active ? 1.0 : 0.35;
            }
        }

        void Select(int next)
        {
            var wrapped = ((next % items.Count) + items.Count) % items.Count;
            if (heroTimer != timer || wrapped == index) return;
            index = wrapped;
            ShowSlide(index);
            RenderIndicators();
        }

        if (items.Count <= 8)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var targetIndex = i;
                var pill = Ui.Themed<Border>("Border", "Background=\"{ThemeResource AccentFillColorDefaultBrush}\"");
                pill.Height = 8;
                pill.CornerRadius = new CornerRadius(4);
                var dotBtn = new Button
                {
                    Content = pill,
                    Padding = new Thickness(2),
                    MinWidth = 0,
                    MinHeight = 0,
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                };
                Ui.AutomationName(dotBtn, items[i].NameIn(S.Language));
                dotBtn.Click += (_, _) => Select(targetIndex);
                dots.Add(pill);
                dotHost.Children.Add(dotBtn);
            }
        }
        else
        {
            counterText = Ui.Secondary($"1 / {items.Count}", wrap: false);
            counterText.VerticalAlignment = VerticalAlignment.Center;
            dotHost.Children.Add(counterText);
        }
        RenderIndicators();

        var prevBtn = new Button { Content = new FontIcon { Glyph = "\uE76B", FontSize = 12 }, Padding = new Thickness(8, 4, 8, 4) };
        Ui.AutomationName(prevBtn, S.PreviousSlide);
        prevBtn.Click += (_, _) => Select(index - 1);

        var nextBtn = new Button { Content = new FontIcon { Glyph = "\uE76C", FontSize = 12 }, Padding = new Thickness(8, 4, 8, 4) };
        Ui.AutomationName(nextBtn, S.NextSlide);
        nextBtn.Click += (_, _) => Select(index + 1);

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        controls.Children.Add(prevBtn);
        controls.Children.Add(dotHost);
        controls.Children.Add(nextBtn);

        var container = Ui.Stack(8, stage, controls);
        container.PointerEntered += (_, _) => hovering = true;
        container.PointerExited += (_, _) => hovering = false;

        timer.Interval = TimeSpan.FromSeconds(7);
        timer.Tick += (_, _) =>
        {
            if (!hovering && visible && detail is null) Select(index + 1);
        };
        heroTimer = timer;
        if (visible) timer.Start();
        return container;
    }

    Border Hero(StoreGizlet gizlet)
    {
        var name = gizlet.NameIn(S.Language);
        var grid = new Grid { ColumnSpacing = 24 };
        var headingBadges = new List<UIElement>();
        if (gizlet.IsInstaller) headingBadges.Add(Ui.Badge(S.Subcategory(StoreSubcategories.Installer)));
        if (gizlet.HasNonNativePlatform) headingBadges.Add(Ui.Badge(S.GamePlatform(gizlet.EffectiveGamePlatform!)));
        if (gizlet.IsDevOnly()) headingBadges.Add(Ui.Badge(S.ChannelDev));
        UIElement heading = headingBadges.Count > 0 ? Ui.InlineTitle(Ui.Title(name), [.. headingBadges]) : Ui.Title(name);
        var description = Ui.Text(gizlet.DescriptionIn(S.Language) ?? "");
        description.MaxLines = 3;
        description.TextTrimming = TextTrimming.CharacterEllipsis;
        description.HorizontalAlignment = HorizontalAlignment.Left;
        description.MaxWidth = HeroDescriptionMaxWidth;
        var text = Ui.Stack(8, heading, description, Ui.Wrap(8, StateButton(gizlet), Marked(gizlet, g => Star(g))));
        text.VerticalAlignment = VerticalAlignment.Center;
        if (gizlet.CoverUrl is { } cover)
        {
            var artColumn = new ColumnDefinition { MaxWidth = HeroArtMaxWidth };
            grid.ColumnDefinitions.Add(artColumn);
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var art = Marked(gizlet, g => Ui.DevMarked(new Border
            {
                CornerRadius = new CornerRadius(6),
                Child = new Image { Source = new BitmapImage(cover) { DecodePixelWidth = 960 }, Stretch = Stretch.UniformToFill, MaxHeight = 280 },
            }, Following(g) == ReleaseChannel.Dev), stretch: true);
            grid.Children.Add(art);
            Grid.SetColumn(text, 1);
            bool? wasStacked = null;
            grid.SizeChanged += (_, args) =>
            {
                if (args.NewSize.Width <= 0) return;
                var stacked = args.NewSize.Width < 600;
                if (wasStacked == stacked) return;
                wasStacked = stacked;
                artColumn.MaxWidth = stacked ? double.PositiveInfinity : HeroArtMaxWidth;
                Grid.SetColumnSpan(art, stacked ? 2 : 1);
                Grid.SetRow(text, stacked ? 1 : 0);
                Grid.SetColumn(text, stacked ? 0 : 1);
                Grid.SetColumnSpan(text, stacked ? 2 : 1);
                grid.RowSpacing = stacked ? 16 : 0;
            };
        }
        grid.Children.Add(text);
        return Clickable(Ui.Card(grid, 16), gizlet);
    }

    Ui.AdaptiveGridPanel Shelf(IEnumerable<StoreGizlet> gizlets)
    {
        var grid = new Ui.AdaptiveGridPanel(ShelfCardMinWidth, 12, 12, ShelfMaxColumns);
        foreach (var gizlet in gizlets)
        {
            var name = gizlet.NameIn(S.Language);
            var title = Ui.Strong(name, wrap: false);
            ToolTipService.SetToolTip(title, name);
            var foot = new Grid { ColumnSpacing = 6 };
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var kindText = string.Join(" · ", new[]
            {
                Category(gizlet),
                gizlet.IsInstaller ? S.Subcategory(StoreSubcategories.Installer) : null,
                gizlet.HasNonNativePlatform ? S.GamePlatform(gizlet.EffectiveGamePlatform!) : null,
                gizlet.IsDevOnly() ? S.ChannelDev : null,
                source.Runs(gizlet) ? null : S.Handheld,
            }.OfType<string>());
            var kind = Ui.Secondary(kindText, wrap: false);
            kind.VerticalAlignment = VerticalAlignment.Center;
            ToolTipService.SetToolTip(kind, kindText);
            foot.Children.Add(kind);
            var star = Marked(gizlet, g => Star(g, small: true));
            Grid.SetColumn(star, 1);
            foot.Children.Add(star);

            var icon = Marked(gizlet, g => Icon(g, 96));
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.Margin = new Thickness(0, 6, 0, 8);

            var body = new Grid { RowSpacing = 4 };
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.Children.Add(icon);
            title.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRow(title, 1);
            body.Children.Add(title);
            foot.VerticalAlignment = VerticalAlignment.Bottom;
            Grid.SetRow(foot, 2);
            body.Children.Add(foot);

            grid.Children.Add(Clickable(Ui.Card(body, 14), gizlet));
        }
        return grid;
    }

    Border Row(StoreGizlet gizlet)
    {
        var name = gizlet.NameIn(S.Language);
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = Marked(gizlet, g => Icon(g, 48));
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);
        var title = Ui.Strong(name, wrap: false);
        ToolTipService.SetToolTip(title, name);
        var description = gizlet.DescriptionIn(S.Language);
        var subtitleText = string.IsNullOrWhiteSpace(description) ? Category(gizlet) : $"{Category(gizlet)} · {description}";
        var subtitle = Ui.Secondary(subtitleText, wrap: false);
        ToolTipService.SetToolTip(subtitle, subtitleText);
        var text = Ui.Stack(2, Ui.InlineTitle(title, Marked(gizlet, Badges)), subtitle);
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var button = Ui.Row(8, StateButton(gizlet), Marked(gizlet, g => Star(g, small: true)));
        button.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(button, 2);
        grid.Children.Add(button);
        return Clickable(Ui.Card(grid, 14), gizlet);
    }

    Border Clickable(Border card, StoreGizlet gizlet)
    {
        card.IsTabStop = true;
        card.UseSystemFocusVisuals = true;
        Ui.AutomationName(card, gizlet.NameIn(S.Language));
        card.Tapped += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && IsInButton(source, card)) return;
            _ = OpenAsync(gizlet.Repo);
        };
        card.KeyDown += (_, e) =>
        {
            if (e.Key is global::Windows.System.VirtualKey.Enter or global::Windows.System.VirtualKey.Space)
            {
                _ = OpenAsync(gizlet.Repo);
                e.Handled = true;
            }
        };
        return card;
    }

    static bool IsInButton(DependencyObject element, DependencyObject stop)
    {
        for (var at = element; at is not null && at != stop; at = VisualTreeHelper.GetParent(at))
        {
            if (at is ButtonBase) return true;
        }
        return false;
    }

    static string Category(StoreGizlet gizlet) => gizlet.Kind == "service" ? S.Service : gizlet.Category == "game" ? S.Game : S.App;

    /// <summary>★: stars or unstars the gizlet for the current profile, installed on this PC or not.</summary>
    ToggleButton Star(StoreGizlet gizlet, bool small = false)
    {
        var on = Launcher.IsFavorite(gizlet.Id);
        var glyph = Ui.Glyph(on ? "\uE735" : "\uE734", 14);
        var star = new ToggleButton
        {
            IsChecked = on,
            Content = small ? glyph : Ui.Row(8, glyph, new TextBlock { Text = on ? S.Starred : S.AddFavorite }),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = Core.Packages.PackageManifest.IsValidId(gizlet.Id),
        };
        if (small) star.Padding = new Thickness(8, 5, 8, 5);
        var label = on ? S.RemoveFavorite : S.AddFavorite;
        Ui.AutomationName(star, label);
        ToolTipService.SetToolTip(star, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(star, $"StoreStar:{gizlet.Id}");
        star.Click += (_, _) => Launcher.ToggleFavorite(gizlet);
        return star;
    }

    /// <summary>Updates the detail page's handheld package status, live progress bar, or error/retry controls in place.</summary>
    void UpdateHandheldSection(StoreGizlet gizlet, bool immediate)
    {
        if (handheldHost is null) return;
        if (!HandheldTarget.ForHandhelds(gizlet.Targets))
        {
            handheldHost.Visibility = Visibility.Collapsed;
            return;
        }
        handheldHost.Visibility = Visibility.Visible;

        if (!Launcher.IsFavorite(gizlet.Id))
        {
            SetHandheldStatic("unstarred", Ui.Secondary(S.StarToCard, "BodyTextBlockStyle"));
            return;
        }

        var hh = Launcher.Handhelds.For(gizlet.Id);
        if (hh.Status == Services.Handhelds.Status.Downloading)
        {
            var snapshot = hh.Progress ?? new StoreDownloadSnapshot(StoreDownloadStage.Preparing, default);
            var sig = $"downloading:{gizlet.Id}";
            if (handheldSignature != sig || handheldBar is null)
            {
                handheldSignature = sig;
                handheldBar = new TransferBar(inline: true, cancelAutomationId: $"StoreHandheldCancel:{gizlet.Id}");
                handheldHost.Children.Clear();
                handheldHost.Children.Add(handheldBar);
            }
            var stageTitle = S.HandheldStageTitle(snapshot.Stage, snapshot.DetailName);
            var state = TransferBarState.FromStoreDownload(
                stageTitle,
                snapshot,
                () => Launcher.CancelStoreDownload(Services.Handhelds.DownloadKey(gizlet.Id)));
            handheldBar.Update(state, immediate);
            return;
        }

        handheldBar = null;

        if (hh.Status == Services.Handhelds.Status.Ready && hh.Package is { } package)
        {
            var breakdown = RuntimeResolver.ComputeBreakdown([package], Launcher.Handhelds.Cache, HandheldTarget.R36, language: S.Language);
            var ready = S.HandheldReady(package.Version, breakdown.AppBytes);
            var readyText = breakdown.HasMissingRuntimes
                ? $"{ready} · {S.WriteBreakdown(breakdown.AppBytes, breakdown.RuntimeBytes, breakdown.RuntimeCount, breakdown.UnknownRuntimeCount)}"
                : ready;
            var sig = $"ready:{readyText}:{hh.RuntimeWarning ?? ""}";
            if (handheldSignature == sig) return;
            handheldSignature = sig;
            handheldHost.Children.Clear();
            handheldHost.Children.Add(Ui.Secondary(readyText, "BodyTextBlockStyle"));
            if (hh.RuntimeWarning is { Length: > 0 } warn)
            {
                var retryRt = Ui.Button(S.RetryRuntimePrefetch, () => _ = Launcher.Handhelds.FetchAsync(gizlet.Id, gizlet.Repo, gizlet.NameIn(S.Language)), "\uE72C");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(retryRt, $"StoreHandheldRetry:{gizlet.Id}");
                handheldHost.Children.Add(Ui.Stack(8, Looks.Notice(S.HandheldRuntimePrefetchFailed(warn), Looks.Tone.Caution), retryRt));
            }
            return;
        }

        if (hh.Status == Services.Handhelds.Status.Failed)
        {
            var errText = S.HandheldFailed(hh.Error ?? "");
            var sig = $"failed:{errText}";
            if (handheldSignature == sig) return;
            handheldSignature = sig;
            var retry = Ui.Button(S.Retry, () => _ = Launcher.Handhelds.FetchAsync(gizlet.Id, gizlet.Repo, gizlet.NameIn(S.Language)), "\uE72C", accent: true);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(retry, $"StoreHandheldRetry:{gizlet.Id}");
            handheldHost.Children.Clear();
            handheldHost.Children.Add(Looks.Notice(errText, Looks.Tone.Critical, "\uEA39"));
            handheldHost.Children.Add(retry);
            return;
        }

        if (hh.Status == Services.Handhelds.Status.Cancelled)
        {
            var sig = $"cancelled:{gizlet.Id}";
            if (handheldSignature == sig) return;
            handheldSignature = sig;
            var download = Ui.Button(S.DownloadHandheld, () => _ = Launcher.Handhelds.FetchAsync(gizlet.Id, gizlet.Repo, gizlet.NameIn(S.Language)), "\uE896");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(download, $"StoreHandheldRetry:{gizlet.Id}");
            handheldHost.Children.Clear();
            handheldHost.Children.Add(Ui.Wrap(8, Ui.Secondary(S.HandheldCancelled, "BodyTextBlockStyle"), download));
            return;
        }

        if (hh.Status == Services.Handhelds.Status.NoPackage)
        {
            SetHandheldStatic("nopkg", Ui.Secondary(S.NoHandheldVersion, "BodyTextBlockStyle"));
            return;
        }

        var waitSig = $"waiting:{gizlet.Id}";
        if (handheldSignature == waitSig) return;
        handheldSignature = waitSig;
        var fetchNow = Ui.Button(S.DownloadHandheld, () => _ = Launcher.Handhelds.FetchAsync(gizlet.Id, gizlet.Repo, gizlet.NameIn(S.Language)), "\uE896");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(fetchNow, $"StoreHandheldRetry:{gizlet.Id}");
        handheldHost.Children.Clear();
        handheldHost.Children.Add(Ui.Wrap(8, Ui.Secondary(S.HandheldWaiting, "BodyTextBlockStyle"), fetchNow));
    }

    void SetHandheldStatic(string sig, UIElement element)
    {
        if (handheldSignature == sig || handheldHost is null) return;
        handheldSignature = sig;
        handheldHost.Children.Clear();
        handheldHost.Children.Add(element);
    }

    /// <summary>Installed, Update available or Stable available, non-native platform, and Dev for a gizlet with only development releases.</summary>
    StackPanel Badges(StoreGizlet gizlet)
    {
        var badges = Ui.Row(6);
        if (gizlet.IsInstaller) badges.Children.Add(Ui.Badge(S.Subcategory(StoreSubcategories.Installer)));
        if (gizlet.HasNonNativePlatform) badges.Children.Add(Ui.Badge(S.GamePlatform(gizlet.EffectiveGamePlatform!)));
        if (Installed(gizlet) is { } app)
        {
            var offer = Offer(gizlet, app);
            badges.Children.Add(Ui.Badge(offer switch
            {
                StoreOffer.Update => S.UpdateAvailable,
                StoreOffer.Downgrade => S.StableAvailable,
                _ => S.InstalledBadge,
            }, accent: offer != StoreOffer.None));
        }
        if (gizlet.IsDevOnly()) badges.Children.Add(Ui.Badge(S.ChannelDev));
        return badges;
    }

    /// <summary>The installed app, when this gizlet's repository installed it (or a file did).</summary>
    InstalledApp? Installed(StoreGizlet gizlet) =>
        Launcher.Library.Find(gizlet.Id) is { } app && (app.Origin is null || string.Equals(app.Origin.Repo, gizlet.Repo, StringComparison.OrdinalIgnoreCase))
            ? app
            : null;

    /// <summary>The installed version, when this gizlet's repository installed it.</summary>
    string? InstalledVersion(StoreGizlet gizlet) => Installed(gizlet)?.Manifest.Version;

    /// <summary>The channel a Store install of this gizlet follows; null when it is not one.</summary>
    ReleaseChannel? Following(StoreGizlet gizlet) => Installed(gizlet)?.Origin?.UpdateChannel;

    /// <summary>The channel the next install or update of this gizlet comes from.</summary>
    ReleaseChannel ChannelFor(StoreGizlet gizlet) =>
        Following(gizlet) ?? ReleaseChannels.ForInstall(gizlet, detail?.Repo == gizlet.Repo ? chosenChannel ?? ReleaseChannel.Stable : ReleaseChannel.Stable);

    /// <summary>
    /// What the Store has over the installed app: the last update check's answer for a Store install,
    /// else what this page's data says the app's channel offers. A file install is only updated.
    /// </summary>
    StoreOffer Offer(StoreGizlet gizlet, InstalledApp app)
    {
        if (app.Origin is not null && Launcher.AppUpdates.For(app.Id) is { } update) return update.Downgrade ? StoreOffer.Downgrade : StoreOffer.Update;
        var offer = ReleaseChannels.Offer(gizlet, app.Manifest.Version, ChannelFor(gizlet));
        return app.Origin is null && offer == StoreOffer.Downgrade ? StoreOffer.None : offer;
    }

    /// <summary>The gizlet's icon, marked DEV when its install follows the dev channel.</summary>
    FrameworkElement Icon(StoreGizlet gizlet, double size) =>
        Ui.DevMarked(Ui.AppIcon(gizlet.IconUrl, gizlet.Color, gizlet.NameIn(S.Language), size), Following(gizlet) == ReleaseChannel.Dev);

    /// <summary>Install, Update, Open, or the install's progress, kept up to date in place.</summary>
    ContentControl StateButton(StoreGizlet gizlet)
    {
        var holder = new ContentControl { Content = State(gizlet), IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
        holders.Add((gizlet, holder));
        return holder;
    }

    FrameworkElement State(StoreGizlet gizlet)
    {
        if (Launcher.StoreDownloads.FirstOrDefault(task => !task.Handheld && task.Repo == gizlet.Repo) is { } download)
        {
            if (download.Cancelling) return Ui.Secondary(S.DownloadCancelling);
            if (download.Installing) return Ui.Secondary(S.Installing);
            return new ProgressBar { Value = (download.Fraction ?? 0) * 100, Width = 120, IsIndeterminate = download.Fraction is null };
        }
        if (Installed(gizlet) is { } installed)
        {
            var offer = Offer(gizlet, installed);
            Button primary;
            if (offer != StoreOffer.None)
            {
                var channel = ChannelFor(gizlet);
                primary = Ui.Button(offer == StoreOffer.Downgrade ? S.SwitchBackToStable : S.Update, () => _ = InstallAsync(gizlet, channel), "\uE896", accent: true);
            }
            else
            {
                primary = Ui.Button(S.Open, () =>
                {
                    if (Installed(gizlet) is { } app) _ = OpenAppAsync(app);
                }, "\uE768");
            }
            if (detail?.Repo != gizlet.Repo) return primary;
            var uninstall = Ui.Button(S.Uninstall, () => _ = UninstallAsync(installed, status), "\uE74D");
            uninstall.IsEnabled = !Launcher.Runner.IsRunning(installed.Id);
            if (!uninstall.IsEnabled) ToolTipService.SetToolTip(uninstall, S.Error(GizletError.AppRunning));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(uninstall, $"StoreUninstall:{installed.Id}");
            return Ui.Row(8, primary, uninstall);
        }
        if (!source.Runs(gizlet))
        {
            // No package for this PC: it runs on Gizlet OS handhelds.
            var badge = Ui.Badge(S.Handheld);
            badge.Padding = new Thickness(10, 4, 10, 4);
            ToolTipService.SetToolTip(badge, S.HandheldTip);
            Ui.AutomationName(badge, S.HandheldTip);
            return Ui.Row(6, Ui.Glyph("\uE7FC", 14), badge);
        }
        var install = ChannelFor(gizlet);
        var get = Ui.Button(install == ReleaseChannel.Dev ? S.InstallDev : S.Get, () => _ = InstallAsync(gizlet, install), "\uE896", accent: true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(get, $"StoreGet:{gizlet.Id}");
        return get;
    }

    async Task OpenAppAsync(InstalledApp app)
    {
        try
        {
            await Launcher.Runner.StartAsync(app);
        }
        catch (Exception e)
        {
            Error(e);
        }
    }

    async Task InstallAsync(StoreGizlet gizlet, ReleaseChannel channel)
    {
        try
        {
            var app = await Launcher.InstallFromStoreAsync(gizlet, channel);
            status.Severity = InfoBarSeverity.Success;
            status.Title = S.Installed(app.Manifest.NameIn(S.Language));
            status.Message = "";
            var open = Ui.Button(S.Open, () =>
            {
                if (Installed(gizlet) is { } current) _ = OpenAppAsync(current);
            });
            open.Tag = app.Id;
            status.ActionButton = open;
            status.IsOpen = true;
        }
        catch (OperationCanceledException e) when (e is not TaskCanceledException)
        {
            status.Severity = InfoBarSeverity.Informational;
            status.Title = S.DownloadCancelled;
            status.Message = "";
            status.ActionButton = null;
            status.IsOpen = true;
        }
        catch (Exception e)
        {
            Error(e);
        }
    }

    void Redraw()
    {
        foreach (var (gizlet, holder) in holders) holder.Content = State(gizlet);
    }

    void Error(Exception e) => Notice(InfoBarSeverity.Error, S.Error(e));

    void Notice(InfoBarSeverity severity, string title)
    {
        status.Severity = severity;
        status.Title = title;
        status.Message = "";
        status.ActionButton = null;
        status.IsOpen = true;
    }

    /// <summary>
    /// "Update channel" and a menu of stable and dev, each with the version it installs. For a Store
    /// install it changes the channel for every profile and checks it for an update; before an
    /// install it chooses where the install comes from. A gizlet with only development releases
    /// cannot be installed from stable. Not shown for a file install or a Store without channels.
    /// </summary>
    StackPanel? ChannelRow(StoreGizlet gizlet)
    {
        if (gizlet.Channels is not { } channels) return null;
        var app = Installed(gizlet);
        if (app is { Origin: null }) return null;
        var following = app?.Origin?.UpdateChannel;
        var shown = following ?? ChannelFor(gizlet);
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
        foreach (var channel in new[] { ReleaseChannel.Stable, ReleaseChannel.Dev })
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = channel == ReleaseChannel.Stable
                    ? channels.Stable is { } stable ? S.ChannelRelease(channel, stable.Version) : S.NoStableRelease
                    : S.ChannelRelease(channel, (channels.Dev ?? channels.Stable)?.Version),
                GroupName = "store-channel",
                IsChecked = channel == shown,
                // Before an install, stable is only a choice when it has a release.
                IsEnabled = following is not null || channel == ReleaseChannel.Dev || channels.Stable is not null,
            };
            item.Click += (_, _) =>
            {
                // As things are now: the channel may have changed elsewhere since this menu was built.
                if (Installed(gizlet) is { Origin: { } origin } now)
                {
                    if (channel != origin.UpdateChannel) _ = SwitchChannelAsync(now, gizlet, channel);
                    else ShowDetail(gizlet);
                }
                else
                {
                    chosenChannel = channel;
                    ShowDetail(gizlet);
                }
            };
            menu.Items.Add(item);
        }
        var button = new DropDownButton { Content = S.Channel(shown), Flyout = menu };
        Ui.AutomationName(button, S.UpdateChannelIs(shown));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, "StoreUpdateChannel");
        return Ui.Row(12, Ui.Text(S.UpdateChannel), button);
    }

    async Task SwitchChannelAsync(InstalledApp app, StoreGizlet gizlet, ReleaseChannel channel)
    {
        var set = S.ChannelSet(gizlet.NameIn(S.Language), channel);
        try
        {
            await Launcher.SetChannelAsync(app.Id, channel);
        }
        catch (Exception e)
        {
            Error(e);
            return;
        }
        Notice(InfoBarSeverity.Informational, $"{set} {S.Checking}");
        try
        {
            var update = await Launcher.AppUpdates.CheckAsync(app.Id);
            Notice(InfoBarSeverity.Success, $"{set} {S.ChannelChecked(update)}");
        }
        catch (Exception e)
        {
            Notice(InfoBarSeverity.Warning, $"{set} {S.ChannelCheckFailed(S.Error(e))}");
        }
    }

    internal void OpenRepo(string repo) => _ = OpenAsync(repo);

    async Task OpenAsync(string repo)
    {
        var token = Begin();
        Set(Spinner());
        try
        {
            await Launcher.Ready.WaitAsync(token);
            source = Launcher.Store;
            var gizlet = await source.GizletAsync(repo, token);
            if (detail?.Repo != gizlet.Repo) chosenChannel = null;
            Launcher.AppUpdates.Remember(gizlet);
            detail = gizlet;
            ShowDetail(gizlet);
            if (gizlet.AboutUrls.Count > 0) _ = LoadAboutAsync(gizlet, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Offline(e, () => _ = OpenAsync(repo));
        }
    }

    TextBlock? about;
    string? aboutText;
    StackPanel? handheldHost;
    TransferBar? handheldBar;
    string? handheldSignature;

    void ShowDetail(StoreGizlet gizlet)
    {
        Fresh();
        var name = gizlet.NameIn(S.Language);
        var back = Ui.Button(S.Back, () =>
        {
            detail = null;
            if (query.Length > 0) Search(query);
            else _ = LoadModeAsync();
        }, "\uE72B");
        back.KeyboardAccelerators.Add(new KeyboardAccelerator { Key = global::Windows.System.VirtualKey.Left, Modifiers = global::Windows.System.VirtualKeyModifiers.Menu });
        back.KeyboardAccelerators.Add(new KeyboardAccelerator { Key = global::Windows.System.VirtualKey.Back, Modifiers = global::Windows.System.VirtualKeyModifiers.None });

        var head = new Grid { ColumnSpacing = 20 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(Icon(gizlet, 112));
        var installed = InstalledVersion(gizlet);
        var platformPart = gizlet.EffectiveGamePlatform is { } gamePlat ? $" · {S.GamePlatform(gamePlat)}" : "";
        var facts = $"{Category(gizlet)}{platformPart} · {S.Version(gizlet.Version ?? "?")}" + (gizlet.IsDevOnly() ? $" · {S.DevOnly}" : "") + (source.Runs(gizlet) ? "" : $" · {S.Handheld}") + (installed is not null ? $" · {S.InstalledBadge} {installed}" : "");
        UIElement detailHeading = gizlet.IsInstaller
            ? Ui.InlineTitle(Ui.Title(name), Ui.Badge(S.Subcategory(StoreSubcategories.Installer)))
            : Ui.Title(name);
        var title = Ui.Stack(6, detailHeading, Ui.Secondary(facts, "BodyTextBlockStyle"), Ui.Text(gizlet.DescriptionIn(S.Language) ?? ""));
        if (ChannelRow(gizlet) is { } channelRow) title.Children.Add(channelRow);
        title.Children.Add(Ui.Wrap(8, StateButton(gizlet), Marked(gizlet, g => Star(g))));
        if (HandheldTarget.ForHandhelds(gizlet.Targets))
        {
            handheldHost = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
            title.Children.Add(handheldHost);
            UpdateHandheldSection(gizlet, immediate: true);
        }
        Grid.SetColumn(title, 1);
        head.Children.Add(title);

        var panel = Ui.Stack(24, back, head);
        if (gizlet.Packages.Any(p => p.HasRequiredLocalAssets))
        {
            panel.Children.Add(Looks.Notice(S.RequiresLocalAssetsNotice, Looks.Tone.Neutral, "\uE946"));
        }
        if (Installed(gizlet) is { Manifest.IsSplit: true } installedSplitApp)
        {
            panel.Children.Add(AppAssetsSection.BuildPanel(
                Launcher,
                installedSplitApp,
                Window.AppWindow.Id,
                XamlRoot,
                Notice,
                onChanged: () => { if (detail?.Repo == gizlet.Repo) ShowDetail(gizlet); }));
        }
        else
        {
            var optionalPreview = gizlet.Packages
                .SelectMany(p => p.OptionalHostedAssets)
                .DistinctBy(a => a.Name, StringComparer.Ordinal)
                .ToList();
            if (optionalPreview.Count > 0)
            {
                var optRows = new StackPanel { Spacing = 4 };
                foreach (var opt in optionalPreview)
                {
                    var label = opt.Size > 0 ? $"{opt.TitleIn(S.Language)} · {S.Size(opt.Size)}" : opt.TitleIn(S.Language);
                    optRows.Children.Add(Ui.Text(label));
                }
                panel.Children.Add(Ui.Stack(8, Ui.Subtitle(S.OptionalDlcsLabel), Ui.Card(optRows)));
            }
        }
        var previewVideos = gizlet.Mp4Videos
            .Where(v => v.Url is { } uri && Launcher.Site.AllowsScheme(uri))
            .ToList();
        if (previewVideos.Count > 0)
        {
            var videoSection = BuildVideoSection(previewVideos);
            panel.Children.Add(Ui.Stack(8, Ui.Subtitle(S.PreviewVideos), videoSection));
        }
        if (gizlet.Screenshots.Count > 0)
        {
            var shots = Ui.Row(12);
            foreach (var shot in gizlet.Screenshots)
            {
                shots.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Child = new Image { Source = new BitmapImage(shot) { DecodePixelWidth = 640 }, Height = 240, Stretch = Stretch.Uniform },
                });
            }
            panel.Children.Add(Ui.Stack(8, Ui.Subtitle(S.Screenshots), new ScrollViewer
            {
                Content = shots,
                HorizontalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(0, 0, 0, 12),
            }));
        }
        about = Ui.Text(aboutText ?? "");
        if (gizlet.AboutUrls.Count > 0) panel.Children.Add(Ui.Card(about, 20));
        if (gizlet.Controls.Count > 0)
        {
            var controls = new Ui.AdaptiveGridPanel(ControlItemMinWidth, 24, 8, ControlMaxColumns);
            foreach (var control in gizlet.Controls)
            {
                var action = control.Actions.TryGetValue(S.Language, out var local) ? local : control.Action;
                controls.Children.Add(Ui.LeadingRow(12, Ui.Badge(control.Button.ToUpperInvariant()), Ui.Text(action)));
            }
            panel.Children.Add(Ui.Stack(8, Ui.Subtitle(S.Controls), Ui.Card(controls)));
        }
        if (gizlet.EffectivePermissions is { Count: > 0 } permissions)
        {
            var permList = new StackPanel { Spacing = 6 };
            permList.Children.Add(Ui.Secondary(S.PermissionsNote, "BodyTextBlockStyle"));
            foreach (var perm in permissions)
            {
                var desc = S.PermissionDescription(perm);
                if (desc is not null)
                {
                    permList.Children.Add(Ui.LeadingRow(10, Ui.Badge(perm), Ui.Text(desc)));
                }
                else
                {
                    var badge = Ui.Badge(perm);
                    badge.HorizontalAlignment = HorizontalAlignment.Left;
                    permList.Children.Add(badge);
                }
            }
            panel.Children.Add(Ui.Stack(8, Ui.Subtitle(S.PermissionsLabel), Ui.Card(permList)));
        }
        var details = new StackPanel { Spacing = 6 };
        // A hosted gizlet's developer is the Gizlet account in its key, which has no GitHub owner.
        var owner = RepoKey.TryParse(gizlet.Repo, out var key) && key.IsHosted ? key.Owner : gizlet.Owner;
        if (owner is not null) details.Children.Add(Ui.LeadingRow(8, Ui.Strong(S.Developer, wrap: false), Ui.Text(owner)));
        if (gizlet.EffectiveSubcategories is { Count: > 0 } subcategories)
        {
            var subRow = Ui.Wrap(6);
            foreach (var sub in subcategories) subRow.Children.Add(Ui.Badge(S.Subcategory(sub)));
            details.Children.Add(Ui.LeadingRow(8, Ui.Strong(S.SubcategoriesLabel, wrap: false), subRow));
        }
        if (gizlet.EffectiveGamePlatform is { } detailPlatform) details.Children.Add(Ui.LeadingRow(8, Ui.Strong(S.PlatformLabel, wrap: false), Ui.Text(S.GamePlatform(detailPlatform))));
        if (gizlet.RuntimeDependencies is { Count: > 0 } runtimeDeps)
        {
            var depRow = Ui.Wrap(6);
            foreach (var dep in runtimeDeps) depRow.Children.Add(Ui.Badge(dep));
            details.Children.Add(Ui.LeadingRow(8, Ui.Strong(S.RequiredRuntimes, wrap: false), depRow));
        }
        if (gizlet.License is { } license) details.Children.Add(Ui.LeadingRow(8, Ui.Strong(S.License, wrap: false), Ui.Text(license)));
        if (gizlet.ShareUrl is { } share) details.Children.Add(new HyperlinkButton { Content = S.ViewOnWeb, NavigateUri = share, Padding = new Thickness(0) });
        panel.Children.Add(Ui.Stack(8, Ui.Subtitle(S.Details), Ui.Card(details)));
        Set(panel);
    }

    UIElement BuildVideoSection(List<StoreVideo> videos)
    {
        DisposeVideoPlayer();
        var player = new global::Windows.Media.Playback.MediaPlayer
        {
            IsMuted = true,
            IsLoopingEnabled = true,
            AutoPlay = visible,
        };
        var element = new MediaPlayerElement
        {
            AreTransportControlsEnabled = true,
            AutoPlay = visible,
            MaxHeight = 360,
            MinHeight = 240,
            Stretch = Stretch.Uniform,
        };
        element.TransportControls = new MediaTransportControls
        {
            IsCompact = true,
            IsZoomButtonVisible = false,
            IsVolumeButtonVisible = true,
            IsVolumeEnabled = true,
        };
        element.SetMediaPlayer(player);
        activeVideoPlayer = player;
        activeVideoElement = element;

        void PlayClip(StoreVideo clip)
        {
            if (clip.Url is null) return;
            try
            {
                player.Source = global::Windows.Media.Core.MediaSource.CreateFromUri(clip.Url);
                if (visible) player.Play();
            }
            catch
            {
            }
        }

        if (visible) PlayClip(videos[0]);

        var frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(global::Windows.UI.Color.FromArgb(255, 17, 19, 24)),
            MaxWidth = 640,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = element,
        };
        if (videos.Count == 1) return frame;

        var selector = Ui.Wrap(8);
        for (var i = 0; i < videos.Count; i++)
        {
            var clip = videos[i];
            var label = string.IsNullOrWhiteSpace(clip.Title) ? S.VideoClip(i + 1) : clip.Title;
            var btn = new Button { Content = label };
            btn.Click += (_, _) => PlayClip(clip);
            selector.Children.Add(btn);
        }
        return Ui.Stack(10, frame, selector);
    }

    async Task LoadAboutAsync(StoreGizlet gizlet, CancellationToken token)
    {
        var url = gizlet.AboutUrls.TryGetValue(S.Language, out var local) ? local : gizlet.AboutUrls.GetValueOrDefault("en") ?? gizlet.AboutUrls.Values.First();
        if (!Launcher.Site.AllowsScheme(url)) return;
        try
        {
            var markdown = await Launcher.Http.GetStringAsync(url, token);
            aboutText = Plain(markdown);
            if (about is not null && detail?.Repo == gizlet.Repo) about.Text = aboutText;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
        }
    }

    /// <summary>A Markdown about page as plain paragraphs: headings, emphasis and links kept as text.</summary>
    static string Plain(string markdown)
    {
        var lines = markdown.Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(line =>
        {
            var text = line.TrimStart('#', ' ', '>');
            text = System.Text.RegularExpressions.Regex.Replace(text, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
            text = text.Replace("**", "", StringComparison.Ordinal).Replace("__", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal);
            return System.Text.RegularExpressions.Regex.Replace(text, @"^\s*[-*+]\s+", "• ");
        });
        return string.Join('\n', lines).Trim();
    }
}
