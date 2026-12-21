using Gizlet.Core.Flash;
using Gizlet.Launcher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Gizlet.Launcher.Pages;

sealed class UpdatesPage : LauncherPage
{
    readonly LauncherUpdateCard launcherCard;
    readonly StackPanel imageRows = Ui.Stack(0);

    public UpdatesPage(Services.Launcher launcher) : base(launcher)
    {
        launcherCard = new(launcher.Updates, compact: true);
        Content = Ui.Page(Ui.Stack(24,
            Ui.Title(S.Updates),
            Ui.Stack(8, Ui.Subtitle(S.SystemUpdates), Ui.Card(Ui.Stack(0, launcherCard, imageRows), 12))));
    }

    internal static Grid Row(string glyph, StackPanel text, params Button[] actions)
    {
        var grid = new Grid { ColumnSpacing = 16, MinHeight = 76, Padding = new Thickness(0, 12, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = Ui.Glyph(glyph, 24);
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var buttons = Ui.Row(8, actions);
        buttons.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);
        return grid;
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
        _ = Launcher.Flash.CheckReleaseAsync(manual: true);
    }

    void OnReleaseChanged(object? sender, EventArgs e) => ShowOsRelease();

    void ShowOsRelease()
    {
        var flash = Launcher.Flash;
        imageRows.Children.Clear();
        var releaseCanonical = flash.Releases.Keys.Select(OsImages.CanonicalBoard).ToHashSet(StringComparer.Ordinal);
        var boards = OsImages.SortBoards(
            flash.Releases.Keys.Concat(flash.Cached.Keys.Where(b => !releaseCanonical.Contains(OsImages.CanonicalBoard(b))))
                .Distinct(StringComparer.Ordinal))
            .DefaultIfEmpty("");
        foreach (var board in boards)
        {
            var name = S.BoardName(board);
            var local = board.Length > 0 ? flash.CachedImageFor(board)?.Tag : null;
            var available = flash.HasDownload(board) && !flash.ReleaseCheckFailed;
            var downloading = flash.Downloading.Contains(board);
            var title = available ? S.AvailableImage(name, flash.Releases[board].Tag) : $"{name} {local}".TrimEnd();
            var detail = flash.Errors.GetValueOrDefault(board) ?? (downloading ? S.Downloading : flash.CheckingRelease ? S.Checking : flash.ReleaseCheckFailed ? S.OsCheckFailed : null);
            detail ??= string.Join(" · ", new[] { available ? local ?? S.NotDownloaded : null, flash.CheckedAt is { } when ? S.LastChecked(when) : null }.Where(part => part is not null));
            var action = available
                ? Ui.Button(S.DownloadImage, () => _ = flash.DownloadAsync(board))
                : Ui.Button(S.CheckNow, () => _ = flash.CheckReleaseAsync(manual: true));
            action.IsEnabled = !flash.CheckingRelease && !downloading;
            var subtitle = Ui.Secondary(detail, wrap: false);
            ToolTipService.SetToolTip(subtitle, detail);
            imageRows.Children.Add(Row("\uE88E", Ui.Stack(4, Ui.Text(title, wrap: false), subtitle), action));
        }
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
    readonly bool compact;

    public LauncherUpdateCard(LauncherUpdates updates, bool compact = false)
    {
        this.updates = updates;
        this.compact = compact;
        checkLauncher = Ui.Button(S.CheckNow, () => _ = updates.CheckAsync(), "\uE895");
        installLauncher = Ui.Button(S.InstallUpdate, () => _ = updates.InstallAsync(), accent: true);
        var title = S.CurrentVersion(Services.Launcher.Version.ToString());
        Content = compact
            ? UpdatesPage.Row("\uECAA", Ui.Stack(4, Ui.Text(title), launcherDetail), installLauncher, checkLauncher)
            : Ui.Stack(8, Ui.Subtitle(S.LauncherUpdates), Ui.Card(Ui.Stack(4, Ui.Strong(title), launcherText, launcherDetail, Ui.Wrap(8, installLauncher, checkLauncher))));
        Refresh();
    }

    public void Refresh()
    {
        checkLauncher.IsEnabled = updates.State is UpdateState.Idle or UpdateState.Available or UpdateState.Failed;
        installLauncher.Visibility = updates.Available is not null && updates.State is (UpdateState.Available or UpdateState.Failed) ? Visibility.Visible : Visibility.Collapsed;
        checkLauncher.Visibility = compact && installLauncher.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        launcherText.Text = updates.State switch
        {
            UpdateState.Checking => S.Checking,
            UpdateState.Available or UpdateState.Failed when updates.Available is { } update => S.NewLauncher(update.Version.ToString()),
            UpdateState.Downloading => $"{S.UpdateDownloading} {updates.Progress:P0}",
            UpdateState.Verifying or UpdateState.Installing => S.UpdateVerifying,
            UpdateState.WaitingForFlash => S.UpdateWaitsForFlash,
            UpdateState.WaitingForGames => S.UpdateWaitsForApps,
            _ when updates.LastCheckFailed => S.UpdateCheckFailed,
            _ when updates.CheckedAt is not null => S.UpToDate,
            _ => "",
        };
        var notes = updates.State is UpdateState.Available && updates.Available is { } available ? available.Manifest.NotesIn(S.Language) : null;
        var failure = updates.State == UpdateState.Failed ? S.UpdateFailed(updates.Failure ?? "") : null;
        var checkedAt = updates.CheckedAt is { } when ? S.LastChecked(when) : null;
        launcherDetail.Text = string.Join("\n", new[] { failure, notes, checkedAt }.Where(text => !string.IsNullOrWhiteSpace(text)));
        if (compact)
        {
            launcherDetail.Text = string.Join(" · ", new[] { failure ?? launcherText.Text, checkedAt }.Where(part => !string.IsNullOrWhiteSpace(part)));
            launcherDetail.MaxLines = 1;
            launcherDetail.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTipService.SetToolTip(launcherDetail, launcherDetail.Text);
        }
        else
        {
            launcherText.Visibility = string.IsNullOrWhiteSpace(launcherText.Text) ? Visibility.Collapsed : Visibility.Visible;
            launcherDetail.Visibility = string.IsNullOrWhiteSpace(launcherDetail.Text) ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
