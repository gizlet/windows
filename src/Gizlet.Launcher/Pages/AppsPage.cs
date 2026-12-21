using Gizlet.Core.Library;
using Gizlet.Core.Store;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Windows.Storage.Pickers;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// The installed apps, favourites first. Each opens with its current profile's saves; updates
/// come from the repository it was installed from, on the update channel it follows (stable or
/// dev, marked DEV); uninstalling keeps every profile's saves.
/// </summary>
sealed class AppsPage : LauncherPage
{
    readonly StackPanel body = new() { Spacing = 24 };
    readonly InfoBar status = Ui.InfoBar();
    readonly HashSet<string> busy = new(StringComparer.Ordinal);
    bool checking;

    public AppsPage(Services.Launcher launcher) : base(launcher)
    {
        var import = Ui.Button(S.ImportPackage, () => _ = ImportAsync(), "\uE8E5");
        ToolTipService.SetToolTip(import, "Ctrl+O");
        var check = Ui.Button(S.CheckAppUpdates, () => _ = CheckAsync(), "\uE895");
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(Ui.Title(S.Library));
        var actions = Ui.Row(8, check, import);
        actions.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        Content = Ui.Page(Ui.Stack(16, header, status, body));
        launcher.AppsChanged += OnAppsChanged;
        Build();
    }

    void OnAppsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Build);

    public override void Hidden() => Launcher.AppsChanged -= OnAppsChanged;

    public override void Shown()
    {
        Launcher.AppsChanged -= OnAppsChanged;
        Launcher.AppsChanged += OnAppsChanged;
        Build();
    }

    public override void Refresh() => _ = CheckAsync();

    void Build()
    {
        body.Children.Clear();
        var apps = Launcher.Library.List();
        var installed = apps.ToDictionary(app => app.Id, StringComparer.Ordinal);
        var editable = Launcher.Settings.EditableFavorites(installed.ContainsKey).ToList();
        var favorites = editable.Where(installed.ContainsKey).Select(id => installed[id]).ToList();
        if (favorites.Count > 0 || editable.Count > 1)
        {
            var heading = Ui.Row(12, Ui.Subtitle(S.Favorites));
            if (editable.Count > 1)
            {
                var reorder = Ui.Button(S.Reorder, () => _ = FavoriteOrderDialog.ShowAsync(XamlRoot, Launcher, installed));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(reorder, "ReorderFavorites");
                heading.Children.Add(reorder);
            }
            body.Children.Add(favorites.Count > 0 ? Section(heading, favorites) : Ui.Stack(8, heading, Ui.Secondary(S.NoInstalledFavorites)));
        }
        if (apps.Count == 0)
        {
            body.Children.Add(Ui.Card(Ui.Stack(12,
                Ui.Text(S.NoApps),
                Ui.Wrap(8, Ui.Button(S.GoToStore, () => Window.Navigate("store"), "\uE719", accent: true),
                    Ui.Button(S.ImportPackage, () => _ = ImportAsync(), "\uE8E5"))), 24));
            return;
        }
        body.Children.Add(Section(Ui.Subtitle(S.AllApps), apps));
    }

    StackPanel Section(FrameworkElement heading, IEnumerable<InstalledApp> apps)
    {
        var list = new StackPanel { Spacing = 4 };
        foreach (var app in apps) list.Children.Add(Tile(app));
        return Ui.Stack(8, heading, list);
    }

    Border Tile(InstalledApp app)
    {
        var manifest = app.Manifest;
        var name = manifest.NameIn(S.Language);
        var running = Launcher.Runner.IsRunning(app.Id);
        var update = Launcher.AppUpdates.For(app.Id);
        var working = busy.Contains(app.Id);

        var channel = app.Origin?.UpdateChannel;
        var icon = Ui.DevMarked(Ui.AppIcon(app.IconPath is { } path && File.Exists(path) ? new Uri(path) : null, manifest.Color, name, 48), channel == ReleaseChannel.Dev);
        var badges = Ui.Row(6);
        if (running) badges.Children.Add(Ui.Badge(S.Running, accent: true));
        if (update is not null) badges.Children.Add(Ui.Badge(update.Downgrade ? S.StableAvailable : S.UpdateAvailable, accent: true));
        if (manifest.IsSplit && Launcher.LocalAssets.ResolveSlots(app).Any(s => s.Slot.Required && !s.IsReady))
        {
            badges.Children.Add(Ui.Badge(S.AssetNeedsAttention));
        }
        var details = S.Version(manifest.Version) + (app.Origin is { } origin ? $" · {origin.Repo}" : $" · {S.LocalPackage}");
        UIElement heading = badges.Children.Count > 0
            ? Ui.InlineTitle(Ui.Strong(name, wrap: false), badges)
            : Ui.Strong(name, wrap: false);
        var text = Ui.Stack(2, heading, Ui.Secondary(details, wrap: false));
        text.VerticalAlignment = VerticalAlignment.Center;

        var open = Ui.Button(running ? S.Running : S.Open, () => _ = StartAsync(app), "\uE768", accent: true);
        open.IsEnabled = !working;
        var favorite = new ToggleButton
        {
            IsChecked = Launcher.IsFavorite(app.Id),
            Content = Ui.Glyph(Launcher.IsFavorite(app.Id) ? "\uE735" : "\uE734", 14),
        };
        var favoriteName = Launcher.IsFavorite(app.Id) ? S.RemoveFavorite : S.AddFavorite;
        Ui.AutomationName(favorite, favoriteName);
        ToolTipService.SetToolTip(favorite, favoriteName);
        favorite.Click += (_, _) => Launcher.ToggleFavorite(app.Id);

        var menu = new MenuFlyout();
        if (update is not null)
        {
            var version = update.Version ?? "";
            var updateItem = new MenuFlyoutItem
            {
                Text = update.Downgrade ? S.SwitchBackToStableVersion(version) : S.UpdateTo(version),
                Icon = new FontIcon { Glyph = "\uE896" },
                IsEnabled = !running && !working,
            };
            updateItem.Click += (_, _) => _ = UpdateAsync(app);
            menu.Items.Add(updateItem);
        }
        if (app.Origin is { } storeOrigin) menu.Items.Add(ChannelMenu(app, storeOrigin, name, menu, enabled: !working));
        if (manifest.IsSplit)
        {
            var assetsItem = new MenuFlyoutItem { Text = S.ManageAssets, Icon = new FontIcon { Glyph = "\uE8B7" }, IsEnabled = !working };
            assetsItem.Click += (_, _) => _ = AppAssetsSection.ShowDialogAsync(Launcher, app, Window.AppWindow.Id, XamlRoot);
            menu.Items.Add(assetsItem);
        }
        var folder = new MenuFlyoutItem { Text = S.OpenFolder, Icon = new FontIcon { Glyph = "\uE838" } };
        folder.Click += (_, _) => Services.Launcher.OpenInExplorer(Launcher.Profiles.SaveDirectory(Launcher.Profile.Id, app.Id));
        menu.Items.Add(folder);
        menu.Items.Add(new MenuFlyoutSeparator());
        var uninstall = new MenuFlyoutItem { Text = S.Uninstall, Icon = new FontIcon { Glyph = "\uE74D" }, IsEnabled = !running && !working };
        uninstall.Click += (_, _) => _ = UninstallAsync(app, status);
        menu.Items.Add(uninstall);
        var more = new Button { Content = Ui.Glyph("\uE712", 14), Flyout = menu };
        Ui.AutomationName(more, S.Details);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(more, $"AppActions:{app.Id}");

        var actions = Ui.Wrap(8);
        if (working) actions.Children.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center });
        if (update is not null)
        {
            var updateButton = Ui.Button(update.Downgrade ? S.SwitchBackToStable : S.Update, () => _ = UpdateAsync(app), "\uE896");
            ToolTipService.SetToolTip(updateButton, update.Downgrade ? S.SwitchBackToStableVersion(update.Version ?? "") : S.UpdateTo(update.Version ?? ""));
            updateButton.IsEnabled = !running && !working;
            actions.Children.Add(updateButton);
        }
        if (manifest.IsSplit)
        {
            var assetsButton = Ui.Button(S.AssetsAndExpansions, () => _ = AppAssetsSection.ShowDialogAsync(Launcher, app, Window.AppWindow.Id, XamlRoot), "\uE8B7");
            assetsButton.IsEnabled = !working;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(assetsButton, $"AppAssets:{app.Id}");
            actions.Children.Add(assetsButton);
        }
        actions.Children.Add(open);
        actions.Children.Add(favorite);
        actions.Children.Add(more);

        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        Grid.SetColumn(actions, 2);
        actions.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(actions);
        if (actions.Children.Count > 3)
        {
            bool? stacked = null;
            grid.SizeChanged += (_, args) =>
            {
                if (args.NewSize.Width <= 0) return;
                var narrow = args.NewSize.Width < 680;
                if (stacked == narrow) return;
                stacked = narrow;
                Grid.SetColumnSpan(text, narrow ? 2 : 1);
                Grid.SetRow(actions, narrow ? 1 : 0);
                Grid.SetColumn(actions, narrow ? 1 : 2);
                Grid.SetColumnSpan(actions, narrow ? 2 : 1);
                actions.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                grid.RowSpacing = narrow ? 10 : 0;
            };
        }
        grid.DoubleTapped += (_, _) => _ = StartAsync(app);
        return Ui.Card(grid, 12);
    }

    /// <summary>
    /// "Update channel: Dev ›", choosing stable or dev for every profile, each with the version it
    /// installs, read from the Store when the menu opens.
    /// </summary>
    MenuFlyoutSubItem ChannelMenu(InstalledApp app, AppOrigin origin, string name, MenuFlyout menu, bool enabled)
    {
        var current = origin.UpdateChannel;
        var sub = new MenuFlyoutSubItem { Text = S.UpdateChannelIs(current), Icon = new FontIcon { Glyph = "\uE8AB" }, IsEnabled = enabled };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(sub, "UpdateChannel");
        var items = new Dictionary<ReleaseChannel, RadioMenuFlyoutItem>();
        foreach (var channel in new[] { ReleaseChannel.Stable, ReleaseChannel.Dev })
        {
            var item = new RadioMenuFlyoutItem { Text = S.Channel(channel), GroupName = $"channel:{app.Id}", IsChecked = channel == current };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, $"Channel:{channel.Name()}");
            item.Click += (_, _) =>
            {
                // As it is now, not as when the page was built.
                if (channel != (Launcher.Library.Find(app.Id)?.Origin?.UpdateChannel ?? current)) _ = SwitchChannelAsync(app, name, channel);
            };
            items[channel] = item;
            sub.Items.Add(item);
        }
        void Fill(StoreChannels? channels)
        {
            if (channels is null) return;
            items[ReleaseChannel.Stable].Text = channels.Stable is { } stable ? S.ChannelRelease(ReleaseChannel.Stable, stable.Version) : S.NoStableRelease;
            items[ReleaseChannel.Dev].Text = S.ChannelRelease(ReleaseChannel.Dev, (channels.Dev ?? channels.Stable)?.Version);
        }
        Fill(Launcher.AppUpdates.Channels(origin.Repo));
        menu.Opening += async (_, _) =>
        {
            try
            {
                Fill(await Launcher.AppUpdates.LoadChannelsAsync(origin.Repo));
            }
            catch (Exception e)
            {
                // Offline: the channels are still listed, without their versions.
                App.Log(e);
            }
        };
        return sub;
    }

    async Task SwitchChannelAsync(InstalledApp app, string name, ReleaseChannel channel)
    {
        if (!busy.Add(app.Id)) return;
        Build();
        try
        {
            try
            {
                await Launcher.SetChannelAsync(app.Id, channel);
            }
            catch (Exception e)
            {
                Show(InfoBarSeverity.Error, S.Error(e));
                return;
            }
            var set = S.ChannelSet(name, channel);
            Show(InfoBarSeverity.Informational, $"{set} {S.Checking}");
            try
            {
                var update = await Launcher.AppUpdates.CheckAsync(app.Id);
                Show(InfoBarSeverity.Success, $"{set} {S.ChannelChecked(update)}");
            }
            catch (Exception e)
            {
                Show(InfoBarSeverity.Warning, $"{set} {S.ChannelCheckFailed(S.Error(e))}");
            }
        }
        finally
        {
            busy.Remove(app.Id);
            Build();
        }
    }

    async Task StartAsync(InstalledApp app)
    {
        try
        {
            await Launcher.Runner.StartAsync(app);
            Launcher.RaiseAppsChanged();
        }
        catch (Exception e)
        {
            Show(InfoBarSeverity.Error, S.Error(e));
        }
    }

    /// <summary>Installs a .gzl from disk, chosen with Windows' file picker.</summary>
    public async Task ImportAsync()
    {
        var picker = new FileOpenPicker(Window.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add(".gzl");
        var file = await picker.PickSingleFileAsync();
        if (file?.Path is not { Length: > 0 } path) return;
        Show(InfoBarSeverity.Informational, S.Installing);
        try
        {
            var app = await Launcher.InstallAsync(path, null);
            Show(InfoBarSeverity.Success, S.Installed(app.Manifest.NameIn(S.Language)));
        }
        catch (Exception e)
        {
            Show(InfoBarSeverity.Error, S.Error(e));
        }
    }

    async Task CheckAsync()
    {
        if (checking) return;
        checking = true;
        Show(InfoBarSeverity.Informational, S.Checking);
        try
        {
            await Launcher.AppUpdates.CheckAsync();
            var count = Launcher.AppUpdates.Count;
            Show(InfoBarSeverity.Success, count == 0 ? S.AppsUpToDate : S.UpdatesFound(count));
        }
        catch (Exception e)
        {
            Show(InfoBarSeverity.Error, S.Error(e));
        }
        finally
        {
            checking = false;
        }
    }

    async Task UpdateAsync(InstalledApp app)
    {
        if (Launcher.AppUpdates.For(app.Id) is not { Package: { } package } update || app.Origin is not { } origin) return;
        busy.Add(app.Id);
        Build();
        try
        {
            Show(InfoBarSeverity.Informational, S.Downloading);
            // Same repository: only where the package came from changes. The channel stays the one
            // the app follows when the update is installed, which may change during the download.
            var source = new AppOrigin(origin.Repo, update.RepositoryId ?? origin.RepositoryId, update.Tag ?? origin.Tag);
            var installed = await Launcher.InstallFromStoreAsync(package, source, app.Manifest.NameIn(S.Language), update.Channel is { } answered ? ReleaseChannels.Parse(answered) : origin.UpdateChannel);
            Show(InfoBarSeverity.Success, S.Installed($"{installed.Manifest.NameIn(S.Language)} {installed.Manifest.Version}"));
        }
        catch (OperationCanceledException e) when (e is not TaskCanceledException)
        {
            Show(InfoBarSeverity.Informational, S.DownloadCancelled);
        }
        catch (Exception e)
        {
            Show(InfoBarSeverity.Error, S.Error(e));
        }
        finally
        {
            busy.Remove(app.Id);
            Build();
        }
    }

    void Show(InfoBarSeverity severity, string message)
    {
        status.Severity = severity;
        status.Title = "";
        status.Message = message;
        status.IsOpen = true;
    }
}
