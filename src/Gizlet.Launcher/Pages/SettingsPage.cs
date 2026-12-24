using System.Diagnostics;
using System.Globalization;
using Gizlet.Core;
using Gizlet.Core.Profiles;
using Gizlet.Core.Sites;
using Gizlet.Launcher.Services;
using Gizlet.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// Profiles, the current profile's language and appearance, the gizlet.io account, Gizlet Site
/// selection, Store downloads and starting with Windows. Language and appearance belong to the profile and apply at once;
/// Gizlet Site is shared across every profile.
/// </summary>
sealed class SettingsPage : LauncherPage
{
    readonly StackPanel profiles = new() { Spacing = 4 };
    readonly InfoBar profileStatus = Ui.InfoBar();
    readonly LauncherUpdateCard launcherCard;
    readonly ComboBox regionChoice = new() { MinWidth = 180, MaxWidth = 360 };
    readonly TextBlock effectiveRegion = Ui.Text("");
    readonly ComboBox mirrorChoice = new() { MinWidth = 180, MaxWidth = 360 };
    readonly TextBlock effectiveSite = Ui.Strong("");
    readonly InfoBar siteStatus = Ui.InfoBar();
    readonly StackPanel downloadList = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    readonly Dictionary<string, DownloadRow> downloadRows = new(StringComparer.Ordinal);
    readonly TextBlock emptyDownloads = Ui.Secondary(S.NoDownloads);
    readonly TextBlock controlsStatus = Ui.Secondary("");
    readonly StackPanel account = new() { Spacing = 8 };
    readonly InfoBar localAssetsStatus = Ui.InfoBar();
    readonly InfoBar dataFolderStatus = Ui.InfoBar();
    Button changeDataFolderButton = null!;
    bool movingDataFolder;
    readonly TextBlock scanStatusText = Ui.Secondary("");
    readonly ProgressRing scanSpinner = new() { Width = 18, Height = 18, IsActive = false, Visibility = Visibility.Collapsed };
    readonly StackPanel scanRootsList = new() { Spacing = 4 };
    readonly StackPanel matchedAssetsList = new() { Spacing = 6 };
    StackPanel matchedAssetsSection = null!;
    Button scanAssetsButton = null!;
    List<SiteChoice> regionOptions = [];
    List<SiteChoice> mirrorOptions = [];
    string[] mirrorHosts = [];
    Button refreshSite = null!;
    bool updatingSiteUi;

    sealed record DownloadRow(StackPanel Container, TextBlock Status, ProgressBar Progress, Button Cancel);
    sealed record SiteChoice(string? Value, string Label);

    public SettingsPage(Services.Launcher launcher) : base(launcher)
    {
        launcherCard = new(launcher.Updates);
        var page = Ui.Stack(28,
            Ui.Title(S.Settings),
            ProfilesSection(),
            LanguageSection(),
            AppearanceSection(),
            ControllersSection(),
            Ui.Stack(8, Ui.Subtitle(S.GizletAccount), account),
            SiteSection(),
            StoreSection(),
            LocalAssetsSection(),
            launcherCard,
            SystemSection());
        Content = Ui.Page(page);
        launcher.Profiles.Changed += OnProfilesChanged;
        launcher.SiteStateChanged += OnSiteStateChanged;
        launcher.Publishing.Changed += OnAccountChanged;
        launcher.LocalAssets.Changed += OnLocalAssetsChanged;
        BuildProfiles();
        ShowSite();
        ShowDownloads();
        ShowAccount();
        ShowLocalAssets();
    }

    void OnAccountChanged(object? sender, EventArgs e) => ShowAccount();

    /// <summary>The gizlet.io sign-in the publish console uses: the account and Sign out, or Sign in.</summary>
    void ShowAccount()
    {
        var publishing = Launcher.Publishing;
        account.Children.Clear();
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Button action;
        if (publishing.SignedIn)
        {
            var who = publishing.Account is { } me ? $"{me.Shown} (@{me.Handle})" : publishing.Host;
            grid.Children.Add(Ui.Stack(2, Ui.Strong(S.SignedInAs(who)), Ui.Secondary(publishing.Host)));
            action = Ui.Button(S.SignOut, () => publishing.SignOut(), "\uF3B1");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(action, "AccountSignOut");
        }
        else
        {
            grid.Children.Add(Ui.Stack(2, Ui.Strong(S.NotSignedIn), Ui.Secondary(publishing.AccountMessage ?? S.AccountHelp)));
            action = Ui.Button(S.SignInGizlet, () =>
            {
                Window.Navigate("publish");
                _ = publishing.SignInAsync();
            }, "\uE77B");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(action, "AccountSignIn");
        }
        action.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(action, 1);
        grid.Children.Add(action);
        account.Children.Add(Ui.Card(grid));
    }

    void OnProfilesChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(BuildProfiles);

    void OnSiteStateChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ShowSite);

    void OnDownloadsChanged(object? sender, EventArgs e) => ShowDownloads();

    void OnLocalAssetsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ShowLocalAssets);

    public override void Hidden()
    {
        Launcher.Profiles.Changed -= OnProfilesChanged;
        Launcher.SiteStateChanged -= OnSiteStateChanged;
        Launcher.StoreDownloadsChanged -= OnDownloadsChanged;
        Launcher.Publishing.Changed -= OnAccountChanged;
        Launcher.LocalAssets.Changed -= OnLocalAssetsChanged;
    }

    public override void Shown()
    {
        Launcher.Profiles.Changed -= OnProfilesChanged;
        Launcher.Profiles.Changed += OnProfilesChanged;
        Launcher.SiteStateChanged -= OnSiteStateChanged;
        Launcher.SiteStateChanged += OnSiteStateChanged;
        Launcher.StoreDownloadsChanged -= OnDownloadsChanged;
        Launcher.StoreDownloadsChanged += OnDownloadsChanged;
        Launcher.Publishing.Changed -= OnAccountChanged;
        Launcher.Publishing.Changed += OnAccountChanged;
        Launcher.LocalAssets.Changed -= OnLocalAssetsChanged;
        Launcher.LocalAssets.Changed += OnLocalAssetsChanged;
        ShowAccount();
        _ = Launcher.Publishing.LoadAccountAsync();
        BuildProfiles();
        ShowSite();
        ShowDownloads();
        ShowLocalAssets();
        ShowControls();
    }

    public override void Refresh()
    {
        _ = Launcher.Updates.CheckAsync();
        _ = Launcher.RefreshSiteAsync();
    }

    public void ShowLauncherUpdate() => launcherCard.Refresh();

    StackPanel SiteSection()
    {
        regionOptions =
        [
            new SiteChoice(null, S.SiteRegionAutomatic),
            .. SiteRegions.All.Select(region => new SiteChoice(region.Code, SiteRegions.Label(region.Code, S.Language))),
        ];
        regionChoice.ItemsSource = regionOptions.Select(option => option.Label).ToList();
        Ui.AutomationName(regionChoice, S.SiteRegion);
        regionChoice.SelectionChanged += (_, _) =>
        {
            if (updatingSiteUi || regionChoice.SelectedIndex < 0 || regionChoice.SelectedIndex >= regionOptions.Count) return;
            SaveSitePreference(() => Launcher.SetSiteRegion(regionOptions[regionChoice.SelectedIndex].Value));
        };

        Ui.AutomationName(mirrorChoice, S.SiteOfficialMirror);
        mirrorChoice.SelectionChanged += (_, _) =>
        {
            if (updatingSiteUi || mirrorChoice.SelectedIndex < 0 || mirrorChoice.SelectedIndex >= mirrorOptions.Count) return;
            SaveSitePreference(() => Launcher.SetSiteMirror(mirrorOptions[mirrorChoice.SelectedIndex].Value));
        };

        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 110 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var row = 0; row < 4; row++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        void AddRow(int row, string label, FrameworkElement value)
        {
            var title = Ui.Text(label);
            title.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(title, row);
            grid.Children.Add(title);
            value.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(value, row);
            Grid.SetColumn(value, 1);
            grid.Children.Add(value);
        }

        AddRow(0, S.SiteRegion, regionChoice);
        AddRow(1, S.SiteEffectiveRegion, effectiveRegion);
        AddRow(2, S.SiteOfficialMirror, mirrorChoice);
        AddRow(3, S.SiteEffectiveSite, effectiveSite);

        refreshSite = Ui.Button(S.SiteRefresh, () => _ = Launcher.RefreshSiteAsync(), "\uE72C");
        return Ui.Stack(8,
            Ui.Subtitle(S.GizletSite),
            siteStatus,
            Ui.Card(Ui.Stack(12, grid, refreshSite, Ui.Secondary(S.SiteSharedHelp))));
    }

    void SaveSitePreference(Action save)
    {
        try
        {
            save();
            siteStatus.IsOpen = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            siteStatus.Severity = InfoBarSeverity.Error;
            siteStatus.Message = S.Error(e);
            siteStatus.IsOpen = true;
            ShowSite();
        }
    }

    void ShowSite()
    {
        updatingSiteUi = true;
        try
        {
            var sites = Launcher.Sites;
            var regionIndex = regionOptions.FindIndex(option => string.Equals(option.Value, sites.Preferences.Region, StringComparison.OrdinalIgnoreCase));
            regionChoice.SelectedIndex = regionIndex >= 0 ? regionIndex : 0;

            effectiveRegion.Text = sites.EffectiveRegion is { } code
                ? SiteRegions.Label(code, S.Language)
                : sites.Refreshing ? S.SiteDetecting : S.SiteUnavailable;

            var hosts = sites.Mirrors.Hosts().ToArray();
            if (!hosts.SequenceEqual(mirrorHosts, StringComparer.Ordinal))
            {
                mirrorHosts = hosts;
                mirrorOptions =
                [
                    new SiteChoice(null, S.SiteMirrorAutomatic),
                    .. hosts.Select(host => new SiteChoice(host, host)),
                ];
                mirrorChoice.ItemsSource = mirrorOptions.Select(option => option.Label).ToList();
            }
            var mirrorIndex = mirrorOptions.FindIndex(option => string.Equals(option.Value, sites.Preferences.Mirror, StringComparison.OrdinalIgnoreCase));
            mirrorChoice.SelectedIndex = mirrorIndex >= 0 ? mirrorIndex : 0;

            effectiveSite.Text = Launcher.Site.DisplayText;
            refreshSite.IsEnabled = !sites.Refreshing && !sites.Current.IsOverride;
        }
        finally
        {
            updatingSiteUi = false;
        }
    }

    StackPanel StoreSection() =>
        Ui.Stack(8, Ui.Subtitle(S.Store), Ui.Card(Ui.Stack(8, Ui.Strong(S.DownloadCenter), emptyDownloads, downloadList)));

    StackPanel LocalAssetsSection()
    {
        scanAssetsButton = Ui.Button(S.ScanLocalAssets, () => _ = ScanLocalAssetsAsync(), "\uE721", accent: true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(scanAssetsButton, "SettingsScanAssets");
        var addFolder = Ui.Button(S.AddScanFolder, () => _ = AddScanFolderAsync(), "\uE8DA");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(addFolder, "SettingsAddScanFolder");
        var scanRow = new Grid();
        scanRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        scanRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        scanRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        scanAssetsButton.VerticalAlignment = VerticalAlignment.Center;
        scanAssetsButton.Margin = new Thickness(0, 0, 10, 0);
        scanRow.Children.Add(scanAssetsButton);
        scanSpinner.VerticalAlignment = VerticalAlignment.Center;
        scanSpinner.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(scanSpinner, 1);
        scanRow.Children.Add(scanSpinner);
        scanStatusText.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(scanStatusText, 2);
        scanRow.Children.Add(scanStatusText);
        matchedAssetsSection = Ui.Stack(6, Ui.Strong(S.MatchedUninstalledAssetsLabel), matchedAssetsList);
        matchedAssetsSection.Visibility = Visibility.Collapsed;
        return Ui.Stack(8,
            Ui.Subtitle(S.LocalAssetsTitle),
            Ui.Secondary(S.LocalAssetsHelp, "BodyTextBlockStyle"),
            localAssetsStatus,
            Ui.Card(Ui.Stack(12,
                scanRow,
                Ui.Strong(S.ScanRootsLabel),
                Ui.Secondary(S.ScanRootsDefaultHint),
                scanRootsList,
                addFolder,
                matchedAssetsSection)));
    }

    void ShowLocalAssets()
    {
        var svc = Launcher.LocalAssets;
        scanAssetsButton.IsEnabled = !svc.Scanning;
        scanSpinner.IsActive = svc.Scanning;
        scanSpinner.Visibility = svc.Scanning ? Visibility.Visible : Visibility.Collapsed;
        if (svc.Scanning)
        {
            scanStatusText.Text = svc.ScanProgress is { } p
                ? S.ScanLocalAssetsProgress(p.FilesChecked, p.MatchesFound)
                : S.ScanningLocalAssets;
        }
        else if (svc.LastScan is { } last)
        {
            scanStatusText.Text = S.ScanLocalAssetsSummary(last.VolumesScanned, last.FilesChecked, last.MatchesFound);
        }
        else
        {
            scanStatusText.Text = "";
        }

        scanRootsList.Children.Clear();
        var roots = svc.CustomRoots;
        if (roots.Count == 0)
        {
            scanRootsList.Children.Add(Ui.Secondary(S.NoCustomScanFolders));
        }
        else
        {
            foreach (var root in roots)
            {
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var label = Ui.Text(root);
                label.VerticalAlignment = VerticalAlignment.Center;
                label.TextWrapping = TextWrapping.Wrap;
                row.Children.Add(label);
                var remove = Ui.Button(S.Remove, () => svc.RemoveCustomRoot(root), "\uE74D");
                remove.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                scanRootsList.Children.Add(row);
            }
        }

        matchedAssetsList.Children.Clear();
        var matched = svc.MatchedUninstalled();
        matchedAssetsSection.Visibility = matched.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in matched)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var info = Ui.Stack(2, Ui.Strong(item.NameIn(S.Language)), Ui.Secondary(item.Repo));
            info.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(info);
            var repo = item.Repo;
            var open = Ui.Button(S.InstallFromStore, () => Window.Page<StorePage>("discover").OpenRepo(repo), "\uE719");
            open.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(open, 1);
            row.Children.Add(open);
            matchedAssetsList.Children.Add(row);
        }
    }

    async Task ScanLocalAssetsAsync()
    {
        localAssetsStatus.IsOpen = false;
        try
        {
            var result = await Launcher.LocalAssets.ScanManualAsync();
            localAssetsStatus.Severity = InfoBarSeverity.Success;
            localAssetsStatus.Message = S.ScanLocalAssetsSummary(result.VolumesScanned, result.FilesChecked, result.MatchesFound);
            localAssetsStatus.IsOpen = true;
        }
        catch (Exception e)
        {
            localAssetsStatus.Severity = InfoBarSeverity.Error;
            localAssetsStatus.Message = S.Error(e);
            localAssetsStatus.IsOpen = true;
        }
    }

    async Task AddScanFolderAsync()
    {
        var picked = await new FolderPicker(Window.AppWindow.Id).PickSingleFolderAsync();
        if (picked?.Path is not { Length: > 0 } path) return;
        try
        {
            Launcher.LocalAssets.AddCustomRoot(path);
            localAssetsStatus.IsOpen = false;
        }
        catch (Exception e)
        {
            localAssetsStatus.Severity = InfoBarSeverity.Error;
            localAssetsStatus.Message = S.Error(e);
            localAssetsStatus.IsOpen = true;
        }
    }

    void ShowDownloads()
    {
        var downloads = Launcher.StoreDownloads.ToArray();
        foreach (var key in downloadRows.Keys.Where(key => !downloads.Any(download => download.Key == key)).ToArray())
        {
            downloadList.Children.Remove(downloadRows[key].Container);
            downloadRows.Remove(key);
        }
        foreach (var download in downloads)
        {
            if (!downloadRows.TryGetValue(download.Key, out var row))
            {
                var status = Ui.Secondary(S.Downloading);
                var progress = new ProgressBar { Maximum = 100, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
                var cancel = Ui.Button(S.CancelDownload, () => Launcher.CancelStoreDownload(download.Key));
                var container = Ui.Stack(4, Ui.Strong(download.Name), status, progress, cancel);
                row = new DownloadRow(container, status, progress, cancel);
                downloadRows.Add(download.Key, row);
                downloadList.Children.Add(container);
            }
            row.Status.Text = download.Cancelling ? S.DownloadCancelling : download.Installing ? S.Installing : S.Downloading;
            row.Progress.IsIndeterminate = download.Fraction is null;
            row.Progress.Value = (download.Fraction ?? 0) * 100;
            row.Progress.Visibility = download.Installing || download.Cancelling ? Visibility.Collapsed : Visibility.Visible;
            row.Cancel.IsEnabled = !download.Installing && !download.Cancelling;
        }
        emptyDownloads.Visibility = downloads.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        downloadList.Visibility = downloads.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    StackPanel ProfilesSection()
    {
        var create = Ui.Button(S.NewProfile, () => _ = CreateProfileAsync(), "\uE8FA");
        return Ui.Stack(8, Ui.Subtitle(S.Profiles), Ui.Secondary(S.ProfilesHelp, "BodyTextBlockStyle"), profileStatus, profiles, create);
    }

    void BuildProfiles()
    {
        profiles.Children.Clear();
        var current = Launcher.Profile.Id;
        foreach (var profile in Launcher.Profiles.List())
        {
            var isCurrent = profile.Id == current;
            FrameworkElement label = isCurrent
                ? Ui.InlineTitle(Ui.Strong(profile.Name, wrap: false), Ui.Badge(S.CurrentProfile, accent: true))
                : Ui.Strong(profile.Name, wrap: false);
            var name = Ui.LeadingRow(8, Ui.Glyph("\uE77B"), label);
            var actions = Ui.Row(8);
            if (!isCurrent) actions.Children.Add(Ui.Button(S.SwitchTo, () => Switch(profile)));
            var rename = Ui.Button(S.Rename, () => _ = RenameAsync(profile), "\uE8AC");
            actions.Children.Add(rename);
            if (!isCurrent) actions.Children.Add(Ui.Button(S.Delete, () => _ = DeleteAsync(profile), "\uE74D"));
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            name.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(name);
            actions.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(actions, 1);
            grid.Children.Add(actions);
            profiles.Children.Add(Ui.Card(grid, 12));
        }
    }

    void Switch(Profile profile)
    {
        try
        {
            Launcher.SwitchProfile(profile.Id);
        }
        catch (Exception e) when (e is InvalidOperationException or GizletException)
        {
            ShowProfileError(e is GizletException g ? S.Error(g) : e.Message);
        }
    }

    async Task CreateProfileAsync()
    {
        var name = await Ui.AskAsync(XamlRoot, S.NewProfile, S.ProfileName, "", S.Save);
        if (name is null) return;
        try
        {
            Launcher.Profiles.Create(name);
        }
        catch (GizletException e)
        {
            ShowProfileError(S.Error(e));
        }
    }

    async Task RenameAsync(Profile profile)
    {
        var name = await Ui.AskAsync(XamlRoot, S.Rename, S.ProfileName, profile.Name, S.Save);
        if (name is null || name == profile.Name) return;
        try
        {
            Launcher.Profiles.Rename(profile.Id, name);
            if (profile.Id == Launcher.Profile.Id) Launcher.ReloadProfile();
        }
        catch (GizletException e)
        {
            ShowProfileError(S.Error(e));
        }
    }

    async Task DeleteAsync(Profile profile)
    {
        if (!await Ui.ConfirmAsync(XamlRoot, S.DeleteProfileTitle(profile.Name), S.DeleteProfileBody, S.Delete, destructive: true)) return;
        try
        {
            await Task.Run(() => Launcher.Profiles.Delete(profile.Id));
        }
        catch (Exception e) when (e is GizletException or IOException or UnauthorizedAccessException)
        {
            ShowProfileError(S.Error(e));
        }
    }

    void ShowProfileError(string message)
    {
        profileStatus.Severity = InfoBarSeverity.Error;
        profileStatus.Message = message;
        profileStatus.IsOpen = true;
    }

    StackPanel LanguageSection()
    {
        var choices = new RadioButtons();
        Ui.AutomationName(choices, S.Language_);
        string[] values = ["system", "en", "ja", "zh-CN", "zh-TW"];
        choices.Items.Add(S.FollowWindows);
        choices.Items.Add("English");
        choices.Items.Add("日本語");
        choices.Items.Add("简体中文");
        choices.Items.Add("繁體中文");
        choices.SelectedIndex = Math.Max(0, Array.IndexOf(values, Launcher.Settings.Language));
        choices.SelectionChanged += (_, _) =>
        {
            var value = values[Math.Max(0, choices.SelectedIndex)];
            if (value != Launcher.Settings.Language) DispatcherQueue.TryEnqueue(() => Launcher.ChangeSettings(s => s with { Language = value }, rebuild: true));
        };
        return Ui.Stack(8, Ui.Subtitle(S.Language_), Ui.Card(choices));
    }

    StackPanel AppearanceSection()
    {
        var choices = new RadioButtons();
        Ui.AutomationName(choices, S.Appearance);
        ThemeChoice[] values = [ThemeChoice.System, ThemeChoice.Light, ThemeChoice.Dark];
        choices.Items.Add(S.ThemeSystem);
        choices.Items.Add(S.ThemeLight);
        choices.Items.Add(S.ThemeDark);
        choices.SelectedIndex = Array.IndexOf(values, Launcher.Settings.Theme);
        choices.SelectionChanged += (_, _) =>
        {
            var value = values[Math.Max(0, choices.SelectedIndex)];
            if (value != Launcher.Settings.Theme) DispatcherQueue.TryEnqueue(() => Launcher.ChangeSettings(s => s with { Theme = value }, rebuild: true));
        };
        return Ui.Stack(8, Ui.Subtitle(S.Appearance), Ui.Card(choices));
    }

    StackPanel ControllersSection()
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Ui.Stack(2, Ui.Strong(S.KeyboardAndControllers), controlsStatus));
        ShowControls();
        var open = Ui.Button(S.SetUpControllers, () => Window.Navigate("controllers"), "\uE7FC");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(open, "OpenControllers");
        open.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(open, 1);
        grid.Children.Add(open);
        return Ui.Stack(8, Ui.Subtitle(S.Controllers), Ui.Secondary(S.ControllersHelp, "BodyTextBlockStyle"), Ui.Card(grid));
    }

    void ShowControls() =>
        controlsStatus.Text = Launcher.Input.Equals(Gizlet.Core.Input.InputMapping.Defaults()) ? S.DefaultControls : S.CustomControls;

    StackPanel SystemSection()
    {
        var autostart = new ToggleSwitch { Header = S.StartWithWindows, IsOn = Autostart.Enabled };
        autostart.Toggled += (_, _) =>
        {
            try
            {
                Autostart.Set(autostart.IsOn);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                autostart.IsOn = Autostart.Enabled;
            }
        };
        var pathText = Ui.Secondary(Launcher.Layout.Root);
        pathText.IsTextSelectionEnabled = true;
        var folderInfo = Ui.Stack(2, Ui.Strong(S.DataFolder), pathText);
        if (DataLayout.HasEnvironmentOverride) folderInfo.Children.Add(Ui.Secondary(S.DataFolderEnvOverride));
        var open = Ui.Button(S.OpenFolder, () => Services.Launcher.OpenInExplorer(Launcher.Layout.Root), "\uE838");
        changeDataFolderButton = Ui.Button(S.ChangeFolderEllipsis, () => _ = ChangeDataFolderAsync(), "\uE8DA");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(changeDataFolderButton, "SettingsChangeDataFolder");
        changeDataFolderButton.IsEnabled = !DataLayout.HasEnvironmentOverride;
        var actions = Ui.Wrap(8, open, changeDataFolderButton);
        return Ui.Stack(8, Ui.Card(autostart), dataFolderStatus, Ui.Card(Ui.Stack(10, folderInfo, actions)));
    }

    bool IsBusyForDataFolderChange() =>
        Launcher.Runner.AnyRunning
        || Launcher.LibraryBusy
        || Launcher.LocalAssets.Busy
        || Launcher.Flash.Busy
        || Launcher.Flash.HasActiveDownloads
        || Launcher.Flash.Card is not null
        || Launcher.Lan.Busy
        || Launcher.StoreDownloads.Any()
        || Launcher.Publishing.Busy
        || Launcher.Updates.State is UpdateState.Downloading or UpdateState.Verifying or UpdateState.WaitingForFlash or UpdateState.WaitingForGames or UpdateState.Installing;

    void ShowDataFolderStatus(InfoBarSeverity severity, string message)
    {
        dataFolderStatus.Severity = severity;
        dataFolderStatus.Message = message;
        dataFolderStatus.IsOpen = true;
    }

    async Task ChangeDataFolderAsync()
    {
        if (movingDataFolder || DataLayout.HasEnvironmentOverride || XamlRoot is null) return;
        dataFolderStatus.IsOpen = false;
        if (IsBusyForDataFolderChange())
        {
            ShowDataFolderStatus(InfoBarSeverity.Warning, S.DataFolderBusy);
            return;
        }

        var picked = await new FolderPicker(Window.AppWindow.Id).PickSingleFolderAsync();
        if (picked?.Path is not { Length: > 0 } chosenPath || XamlRoot is null) return;

        var check = DataFolderMigration.ValidateTarget(chosenPath, Launcher.Layout.Root, AppContext.BaseDirectory);
        if (!check.Ok || check.NormalizedPath is null)
        {
            ShowDataFolderStatus(InfoBarSeverity.Warning, check.Error switch
            {
                DataFolderError.SameAsCurrent => S.DataFolderSame,
                DataFolderError.OverlapsCurrent => S.DataFolderOverlapsCurrent,
                DataFolderError.OverlapsProgram => S.DataFolderOverlapsProgram,
                DataFolderError.IsLinkOrFile => S.DataFolderIsLink,
                DataFolderError.NotEmpty => S.DataFolderNotEmpty,
                _ => S.DataFolderInvalidPath,
            });
            return;
        }

        var target = check.NormalizedPath;
        var isMove = check.TargetKind == DataFolderTargetKind.Empty;
        var deleteOldCheck = new CheckBox { Content = S.DeleteOldDataCopy, IsChecked = true };
        var confirmBody = isMove
            ? Ui.Stack(12, Ui.Text(S.MoveDataFolderBody(Launcher.Layout.Root, target)), deleteOldCheck)
            : Ui.Stack(12, Ui.Text(S.SwitchDataFolderBody(Launcher.Layout.Root, target)));
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = isMove ? S.MoveDataFolderTitle : S.SwitchDataFolderTitle,
            Content = confirmBody,
            PrimaryButtonText = isMove ? S.MoveAndRestart : S.SwitchAndRestart,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary || XamlRoot is null) return;

        if (IsBusyForDataFolderChange())
        {
            ShowDataFolderStatus(InfoBarSeverity.Warning, S.DataFolderBusy);
            return;
        }

        movingDataFolder = true;
        Launcher.DataFolderMigrating = true;
        changeDataFolderButton.IsEnabled = false;
        try
        {
            if (!isMove)
            {
                await Task.Run(() =>
                {
                    DataFolderMigration.EnsureWritable(target);
                    DataLocation.SaveCustomRoot(target);
                });
                Launcher.DataFolderMigrating = false;
                await RelaunchOrExitAsync(target);
                return;
            }

            var deleteOld = deleteOldCheck.IsChecked == true;
            using var cancel = new CancellationTokenSource();
            var statusText = Ui.Secondary(S.MovingDataFolderPreparing, "BodyTextBlockStyle");
            var progressBar = new ProgressBar { Maximum = 100, IsIndeterminate = true };
            var progressDialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
                Title = S.MovingDataFolderTitle,
                Content = Ui.Stack(12, statusText, progressBar),
                CloseButtonText = S.Cancel,
                DefaultButton = ContentDialogButton.Close,
            };
            var allowClose = false;
            var switched = false;
            progressDialog.Closing += (_, args) =>
            {
                if (allowClose) return;
                if (!Volatile.Read(ref switched)) cancel.Cancel();
                args.Cancel = true;
            };

            var sourceRoot = Launcher.Layout.Root;
            var installedDirs = Launcher.Library.List().Select(app => app.Directory).ToList();
            long lastReportTicks = 0;
            var progress = new Progress<(long Done, long Total)>(p =>
            {
                var now = Environment.TickCount64;
                if (p.Total > 0 && p.Done < p.Total && now - Interlocked.Read(ref lastReportTicks) < 100) return;
                Interlocked.Exchange(ref lastReportTicks, now);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (p.Total > 0)
                    {
                        progressBar.IsIndeterminate = false;
                        progressBar.Value = Math.Clamp((double)p.Done * 100.0 / p.Total, 0, 100);
                        statusText.Text = S.MovingDataFolderStatus(S.FileSize(p.Done), S.FileSize(p.Total));
                    }
                    else
                    {
                        progressBar.IsIndeterminate = true;
                        statusText.Text = S.MovingDataFolderPreparing;
                    }
                });
            });

            Exception? failure = null;
            var cancelled = false;
            progressDialog.Opened += async (_, _) =>
            {
                try
                {
                    await Task.Run(() =>
                    {
                        DataFolderMigration.EnsureWritable(target);
                        foreach (var appDir in installedDirs) LocalAssetsService.UnmountForApp(appDir);
                        DataFolderMigration.CopyData(sourceRoot, target, AppContext.BaseDirectory, progress, cancel.Token);
                        DataLocation.SaveCustomRoot(target);
                        Volatile.Write(ref switched, true);
                        if (deleteOld)
                        {
                            DispatcherQueue.TryEnqueue(() =>
                            {
                                progressBar.IsIndeterminate = true;
                                statusText.Text = S.MovingDataFolderCleaning;
                            });
                            DataFolderMigration.CleanupOldData(sourceRoot);
                        }
                    }, cancel.Token);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    cancelled = true;
                }
                catch (Exception e)
                {
                    failure = e;
                }
                finally
                {
                    allowClose = true;
                    progressDialog.Hide();
                }
            };
            await progressDialog.ShowAsync();

            if (cancelled)
            {
                ShowDataFolderStatus(InfoBarSeverity.Informational, S.DataFolderCancelled);
                return;
            }
            if (failure is not null)
            {
                App.Log("Moving data folder failed", failure);
                ShowDataFolderStatus(InfoBarSeverity.Error, S.Error(failure));
                return;
            }
            Launcher.DataFolderMigrating = false;
            await RelaunchOrExitAsync(target);
        }
        catch (Exception e)
        {
            App.Log("Changing data folder failed", e);
            ShowDataFolderStatus(InfoBarSeverity.Error, S.Error(e));
        }
        finally
        {
            movingDataFolder = false;
            Launcher.DataFolderMigrating = false;
            changeDataFolderButton.IsEnabled = !DataLayout.HasEnvironmentOverride;
        }
    }

    async Task RelaunchOrExitAsync(string target)
    {
        try
        {
            if (Environment.ProcessPath is { Length: > 0 } exe && File.Exists(exe))
            {
                using var _ = Process.Start(new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    ArgumentList = { Program.WaitExitArgument, Environment.ProcessId.ToString(CultureInfo.InvariantCulture) },
                });
                Application.Current.Exit();
                return;
            }
        }
        catch (Exception e)
        {
            App.Log("Relaunching after data folder change failed", e);
        }
        if (XamlRoot is not null)
        {
            await Ui.AlertAsync(XamlRoot, S.DataFolder, S.DataFolderRestartManually(target));
        }
        Application.Current.Exit();
    }
}
