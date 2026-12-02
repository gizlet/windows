using Gizlet.Core;
using Gizlet.Core.Profiles;
using Gizlet.Core.Store;
using Gizlet.Launcher.Services;
using Gizlet.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// Profiles, the current profile's language and appearance, Store settings and starting with
/// Windows. Language and appearance belong to the profile and apply at once.
/// </summary>
sealed class SettingsPage : LauncherPage
{
    readonly StackPanel profiles = new() { Spacing = 4 };
    readonly InfoBar profileStatus = new() { IsClosable = true };
    readonly LauncherUpdateCard launcherCard;
    readonly TextBox mirrorDomain = new() { MinWidth = 220, MaxLength = 253 };
    readonly InfoBar mirrorStatus = new() { IsClosable = true };
    readonly StackPanel downloadList = new() { Spacing = 8 };
    readonly Dictionary<string, DownloadRow> downloadRows = new(StringComparer.Ordinal);
    readonly TextBlock emptyDownloads = Ui.Secondary(S.NoDownloads);
    readonly TextBlock controlsStatus = Ui.Secondary("");
    StackPanel mirrorControls = null!;

    sealed record DownloadRow(StackPanel Container, TextBlock Status, ProgressBar Progress, Button Cancel);

    public SettingsPage(Services.Launcher launcher) : base(launcher)
    {
        launcherCard = new(launcher.Updates);
        var page = Ui.Stack(28,
            Ui.Title(S.Settings),
            ProfilesSection(),
            LanguageSection(),
            AppearanceSection(),
            ControllersSection(),
            StoreSection(),
            launcherCard,
            SystemSection());
        Content = Ui.Page(page);
        launcher.Profiles.Changed += OnProfilesChanged;
        BuildProfiles();
        ShowDownloads();
    }

    void OnProfilesChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(BuildProfiles);

    void OnDownloadsChanged(object? sender, EventArgs e) => ShowDownloads();

    public override void Hidden()
    {
        Launcher.Profiles.Changed -= OnProfilesChanged;
        Launcher.StoreDownloadsChanged -= OnDownloadsChanged;
    }

    public override void Shown()
    {
        Launcher.Profiles.Changed -= OnProfilesChanged;
        Launcher.Profiles.Changed += OnProfilesChanged;
        Launcher.StoreDownloadsChanged -= OnDownloadsChanged;
        Launcher.StoreDownloadsChanged += OnDownloadsChanged;
        BuildProfiles();
        ShowDownloads();
        ShowControls();
    }

    public override void Refresh() => _ = Launcher.Updates.CheckAsync();

    public void ShowLauncherUpdate() => launcherCard.Refresh();

    StackPanel StoreSection()
    {
        mirrorDomain.Header = S.MirrorDomain;
        mirrorDomain.Text = Launcher.MirrorDomain;
        mirrorControls = Ui.Stack(8, mirrorDomain, Ui.Row(8,
            Ui.Button(S.Save, () => SaveMirror(mirrorDomain.Text)),
            Ui.Button(S.RestoreOfficialSource, () => SaveMirror(StoreMirror.OfficialDomain))));
        return Ui.Stack(8, Ui.Subtitle(S.Store), Ui.Card(mirrorControls), mirrorStatus,
            Ui.Strong(S.DownloadCenter), emptyDownloads, downloadList);
    }

    void SaveMirror(string value)
    {
        try
        {
            if (StoreMirror.Domain(value) is not { } domain)
            {
                mirrorStatus.Severity = InfoBarSeverity.Error;
                mirrorStatus.Message = S.MirrorInvalid;
                mirrorStatus.IsOpen = true;
                return;
            }
            Launcher.SetStoreMirror(domain);
            mirrorDomain.Text = Launcher.MirrorDomain;
            mirrorStatus.IsOpen = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            mirrorStatus.Severity = InfoBarSeverity.Error;
            mirrorStatus.Message = S.Error(e);
            mirrorStatus.IsOpen = true;
        }
    }

    void ShowDownloads()
    {
        var downloads = Launcher.StoreDownloads.ToArray();
        foreach (var repo in downloadRows.Keys.Where(repo => !downloads.Any(download => download.Repo == repo)).ToArray())
        {
            downloadList.Children.Remove(downloadRows[repo].Container);
            downloadRows.Remove(repo);
        }
        foreach (var download in downloads)
        {
            if (!downloadRows.TryGetValue(download.Repo, out var row))
            {
                var status = Ui.Secondary(S.Downloading);
                var progress = new ProgressBar { Maximum = 100, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
                var cancel = Ui.Button(S.CancelDownload, () => Launcher.CancelStoreDownload(download.Repo));
                var container = Ui.Stack(4, Ui.Strong(download.Name), status, progress, cancel);
                row = new DownloadRow(container, status, progress, cancel);
                downloadRows.Add(download.Repo, row);
                downloadList.Children.Add(container);
            }
            row.Status.Text = download.Cancelling ? S.DownloadCancelling : download.Installing ? S.Installing : S.Downloading;
            row.Progress.IsIndeterminate = download.Fraction is null;
            row.Progress.Value = (download.Fraction ?? 0) * 100;
            row.Progress.Visibility = download.Installing || download.Cancelling ? Visibility.Collapsed : Visibility.Visible;
            row.Cancel.IsEnabled = !download.Installing && !download.Cancelling;
        }
        emptyDownloads.Visibility = downloads.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var child in mirrorControls.Children)
        {
            if (child is Control control) control.IsEnabled = downloads.Length == 0;
            if (child is StackPanel buttons)
            {
                foreach (var button in buttons.Children.OfType<Button>()) button.IsEnabled = downloads.Length == 0;
            }
        }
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
            var name = Ui.Row(8, Ui.Glyph("\uE77B"), Ui.Strong(profile.Name, wrap: false));
            if (isCurrent) name.Children.Add(Ui.Badge(S.CurrentProfile, accent: true));
            var actions = Ui.Row(8);
            if (!isCurrent) actions.Children.Add(Ui.Button(S.SwitchTo, () => Switch(profile)));
            var rename = Ui.Button(S.Rename, () => _ = RenameAsync(profile), "\uE8AC");
            actions.Children.Add(rename);
            if (!isCurrent) actions.Children.Add(Ui.Button(S.Delete, () => _ = DeleteAsync(profile), "\uE74D"));
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            name.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(name);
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
        var folder = new Grid { ColumnSpacing = 16 };
        folder.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folder.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = Ui.Stack(2, Ui.Strong(S.DataFolder), Ui.Secondary(Launcher.Layout.Root, wrap: false));
        folder.Children.Add(text);
        var open = Ui.Button(S.OpenFolder, () => Services.Launcher.OpenInExplorer(Launcher.Layout.Root), "\uE838");
        open.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(open, 1);
        folder.Children.Add(open);
        return Ui.Stack(8, Ui.Card(autostart), Ui.Card(folder));
    }
}
