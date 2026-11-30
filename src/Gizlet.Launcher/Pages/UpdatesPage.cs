using Gizlet.Launcher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Gizlet.Launcher.Pages;

sealed class UpdatesPage : LauncherPage
{
    readonly LauncherUpdateCard launcherCard;
    readonly TextBlock osVersion = Ui.Strong("");
    readonly TextBlock osStatus = Ui.Secondary("");
    readonly Button checkOs;
    readonly Button openFlash;

    public UpdatesPage(Services.Launcher launcher) : base(launcher)
    {
        launcherCard = new(launcher.Updates);
        checkOs = Ui.Button(S.CheckNow, () => _ = launcher.Flash.CheckReleaseAsync(), "\uE895");
        openFlash = Ui.Button(S.OpenFlash, () => Window.Page<FlashPage>("flash").SelectOfficialImage());
        Content = Ui.Page(Ui.Stack(24,
            Ui.Title(S.Updates),
            launcherCard,
            Section(S.GizletOsForR36S, Ui.Stack(4, osVersion, osStatus), openFlash, checkOs)));
    }

    internal static StackPanel Section(string title, StackPanel text, Button primary, Button check)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(text);
        var buttons = Ui.Row(8, primary, check);
        buttons.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);
        return Ui.Stack(8, Ui.Subtitle(title), Ui.Card(grid));
    }

    public override void Shown()
    {
        Launcher.Flash.ReleaseChanged -= OnReleaseChanged;
        Launcher.Flash.ReleaseChanged += OnReleaseChanged;
        ShowOsRelease();
    }

    public override void Hidden() => Launcher.Flash.ReleaseChanged -= OnReleaseChanged;

    public override void Refresh()
    {
        _ = Launcher.Updates.CheckAsync();
        _ = Launcher.Flash.CheckReleaseAsync();
    }

    void OnReleaseChanged(object? sender, EventArgs e) => ShowOsRelease();

    void ShowOsRelease()
    {
        var flash = Launcher.Flash;
        osVersion.Text = flash.LatestRelease is { } release ? S.LatestOsRelease(release.Tag) : "";
        osVersion.Visibility = flash.LatestRelease is null ? Visibility.Collapsed : Visibility.Visible;
        osStatus.Text = flash.CheckingRelease ? S.Checking : flash.ReleaseCheckFailed ? S.OsCheckFailed : "";
        osStatus.Visibility = osStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        checkOs.IsEnabled = !flash.CheckingRelease;
        openFlash.Visibility = flash.LatestRelease is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public void ShowLauncherUpdate() => launcherCard.Refresh();
}

sealed class LauncherUpdateCard : UserControl
{
    readonly LauncherUpdates updates;
    readonly TextBlock launcherText = Ui.Text("");
    readonly TextBlock launcherDetail = Ui.Secondary("");
    readonly Button checkLauncher;
    readonly Button installLauncher;

    public LauncherUpdateCard(LauncherUpdates updates)
    {
        this.updates = updates;
        checkLauncher = Ui.Button(S.CheckNow, () => _ = updates.CheckAsync(), "\uE895");
        installLauncher = Ui.Button(S.InstallUpdate, () => _ = updates.InstallAsync(), accent: true);
        Content = UpdatesPage.Section(S.LauncherUpdates,
            Ui.Stack(4, Ui.Strong(S.CurrentVersion(Services.Launcher.Version.ToString())), launcherText, launcherDetail),
            installLauncher, checkLauncher);
        Refresh();
    }

    public void Refresh()
    {
        checkLauncher.IsEnabled = updates.State is UpdateState.Idle or UpdateState.Available or UpdateState.Failed;
        installLauncher.Visibility = updates.State is UpdateState.Available or UpdateState.Failed ? Visibility.Visible : Visibility.Collapsed;
        launcherText.Text = updates.State switch
        {
            UpdateState.Checking => S.Checking,
            UpdateState.Available or UpdateState.Failed when updates.Available is { } update => S.NewLauncher(update.Version.ToString()),
            UpdateState.Downloading => $"{S.UpdateDownloading} {updates.Progress:P0}",
            UpdateState.Verifying or UpdateState.Installing => S.UpdateVerifying,
            UpdateState.WaitingForFlash => S.UpdateWaitsForFlash,
            _ when updates.LastCheckFailed => S.UpdateCheckFailed,
            _ when updates.CheckedAt is not null => S.UpToDate,
            _ => "",
        };
        var notes = updates.State is UpdateState.Available && updates.Available is { } available ? available.Manifest.NotesIn(S.Language) : null;
        var failure = updates.State == UpdateState.Failed ? S.UpdateFailed(updates.Failure ?? "") : null;
        var checkedAt = updates.CheckedAt is { } when ? S.LastChecked(when) : null;
        launcherDetail.Text = string.Join("\n", new[] { failure, notes, checkedAt }.Where(text => !string.IsNullOrWhiteSpace(text)));
    }
}
