using Gizlet.Core.Flash;
using Gizlet.Core.Store;
using Gizlet.Launcher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Gizlet.Launcher.Pages;

sealed class UpdatesPage : LauncherPage
{
    readonly LauncherUpdateCard launcherCard;
    readonly Grid osHeader = new() { ColumnSpacing = 12 };
    readonly StackPanel osHeaderLeft = Ui.Stack(4);
    readonly Button checkOsButton;
    readonly StackPanel chipCards = Ui.Stack(12);
    readonly Dictionary<OsImageKey, ProgressBar> progressBars = [];
    readonly Dictionary<OsImageKey, TextBlock> progressLabels = [];

    public UpdatesPage(Services.Launcher launcher) : base(launcher)
    {
        launcherCard = new(launcher.Updates, compact: true);
        checkOsButton = Ui.Button(S.CheckNow, () => _ = Launcher.Flash.CheckReleaseAsync(manual: true), "\uE895");
        checkOsButton.VerticalAlignment = VerticalAlignment.Center;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(checkOsButton, "UpdatesCheckOs");
        osHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        osHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        osHeader.Children.Add(osHeaderLeft);
        Grid.SetColumn(checkOsButton, 1);
        osHeader.Children.Add(checkOsButton);

        Content = Ui.Page(Ui.Stack(24,
            Ui.Title(S.Updates),
            Ui.Stack(8, Ui.Subtitle(S.LauncherUpdates), Ui.Card(launcherCard, 12)),
            Ui.Stack(10, osHeader, chipCards)));
    }

    internal static Grid Row(string glyph, StackPanel text, params UIElement[] actions)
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
        Launcher.Flash.ImageProgress -= OnImageProgress;
        Launcher.Flash.ImageProgress += OnImageProgress;
        ShowOsRelease();
    }

    public override void Hidden()
    {
        Launcher.Flash.ReleaseChanged -= OnReleaseChanged;
        Launcher.Flash.ImageProgress -= OnImageProgress;
    }

    public override void Refresh()
    {
        _ = Launcher.Updates.CheckAsync();
        _ = Launcher.Flash.CheckReleaseAsync(manual: true);
    }

    void OnReleaseChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ShowOsRelease);

    void OnImageProgress(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        var flash = Launcher.Flash;
        foreach (var (key, bar) in progressBars)
        {
            if (flash.Transfer(key) is not { } transfer) continue;
            bar.IsIndeterminate = transfer.Fraction is null;
            bar.Value = (transfer.Fraction ?? 0) * 100;
            if (progressLabels.TryGetValue(key, out var label))
            {
                label.Text = transfer.System
                    ? S.ImageDownloadingSystem(transfer.Tag, transfer.Fraction)
                    : S.ImageDownloading(transfer.Tag, transfer.Fraction, transfer.Unpacking, key.Board, key.Channel);
            }
        }
    });

    async Task DeleteImageAsync(OsImageKey key, CardImage localImage)
    {
        if (localImage.Tag is not { } tag) return;
        var name = S.BoardChannelName(key.Board, key.Channel);
        if (!await Ui.ConfirmAsync(XamlRoot, S.DeleteOsImageTitle(name, tag), S.DeleteOsImageBody(S.Size(localImage.Size)), S.Delete, destructive: true)) return;
        try
        {
            Launcher.Flash.DeleteCached(key);
        }
        catch (Exception error)
        {
            App.Log($"Could not delete cached Gizlet OS image for {key}", error);
            await Ui.AlertAsync(XamlRoot, S.Updates, S.DeleteOsImageFailed(name, S.Error(error)));
        }
    }

    static string? LatestChannelTag(FlashSession flash, ReleaseChannel channel) =>
        flash.ReleasesFor(channel).Values.FirstOrDefault()?.Tag ?? flash.LatestSystem(channel)?.Tag;

    void ShowOsRelease()
    {
        var flash = Launcher.Flash;
        chipCards.Children.Clear();
        progressBars.Clear();
        progressLabels.Clear();
        checkOsButton.IsEnabled = !flash.CheckingRelease;

        var stableHeadTag = LatestChannelTag(flash, ReleaseChannel.Stable);
        var devHeadTag = LatestChannelTag(flash, ReleaseChannel.Dev);
        osHeaderLeft.Children.Clear();
        var titleWrap = Ui.Wrap(8, Ui.Subtitle(S.OsImagesTitle));
        if (stableHeadTag is not null)
        {
            titleWrap.Children.Add(Looks.Pill($"{S.ChannelStable} {stableHeadTag}", Looks.Tone.Success));
        }
        if (devHeadTag is not null)
        {
            var devPillText = stableHeadTag is not null && string.Equals(devHeadTag, stableHeadTag, StringComparison.Ordinal)
                ? $"{S.ChannelDev} {devHeadTag} · {S.SameAsStable}"
                : $"{S.ChannelDev} {devHeadTag}";
            titleWrap.Children.Add(Looks.Pill(devPillText, Looks.Tone.Caution));
        }
        osHeaderLeft.Children.Add(titleWrap);
        osHeaderLeft.Children.Add(Ui.Secondary(S.OsImagesSubtitle));

        var allBoards = flash.Releases.Keys.Select(k => k.Board)
            .Concat(flash.Cached.Keys.Select(k => k.Board))
            .Concat(flash.Downloading.Select(k => k.Board))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (allBoards.Count == 0)
        {
            var fallbackDetail = flash.CheckingRelease
                ? S.Checking
                : flash.ReleaseCheckFailed(ReleaseChannel.Stable) && flash.ReleaseCheckFailed(ReleaseChannel.Dev)
                    ? S.OsCheckFailed
                    : flash.LatestCheckedAt is { } when
                        ? $"{S.NotDownloaded} · {S.LastChecked(when)}"
                        : S.NotDownloaded;
            var checkBtn = Ui.Button(S.CheckNow, () => _ = flash.CheckReleaseAsync(manual: true));
            checkBtn.IsEnabled = !flash.CheckingRelease;
            chipCards.Children.Add(Ui.Card(Row("\uE88E", Ui.Stack(4, Ui.Text(S.BoardName("")), Ui.Secondary(fallbackDetail)), checkBtn), 12));
            return;
        }

        bool HasLocalOrActive(string board) =>
            flash.Cached.ContainsKey(new OsImageKey(board, ReleaseChannel.Stable))
            || flash.Cached.ContainsKey(new OsImageKey(board, ReleaseChannel.Dev))
            || flash.Transfer(new OsImageKey(board, ReleaseChannel.Stable)) is not null
            || flash.Transfer(new OsImageKey(board, ReleaseChannel.Dev)) is not null;

        // Cached or actively downloading chips first, preserving RK3326-first tie-breaker order.
        var orderedBoards = OsImages.SortBoards(allBoards)
            .OrderByDescending(HasLocalOrActive)
            .ToList();

        foreach (var board in orderedBoards)
        {
            chipCards.Children.Add(BuildChipCard(flash, board));
        }
    }

    Border BuildChipCard(FlashSession flash, string board)
    {
        var stableKey = new OsImageKey(board, ReleaseChannel.Stable);
        var devKey = new OsImageKey(board, ReleaseChannel.Dev);
        var stableRelease = flash.Releases.GetValueOrDefault(stableKey);
        var devRelease = flash.Releases.GetValueOrDefault(devKey);
        var stableLocal = flash.Cached.GetValueOrDefault(stableKey);
        var devLocal = flash.Cached.GetValueOrDefault(devKey);
        var cachedBytes = (stableLocal?.Size ?? 0) + (devLocal?.Size ?? 0);

        var headerGrid = new Grid { ColumnSpacing = 12 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var headerLeft = Ui.LeadingRow(10, Looks.Tile("\uE88E", Looks.Tone.Neutral, 28), Ui.Strong(S.BoardName(board), wrap: false));
        headerGrid.Children.Add(headerLeft);
        var storagePill = Looks.Pill(cachedBytes > 0 ? S.OsTrackChipCached(S.Size(cachedBytes)) : S.NotDownloaded, Looks.Tone.Neutral);
        Grid.SetColumn(storagePill, 1);
        headerGrid.Children.Add(storagePill);

        var headerBand = Ui.Themed<Border>("Border", "Background=\"{ThemeResource SubtleFillColorSecondaryBrush}\"");
        headerBand.Child = headerGrid;
        headerBand.Padding = new Thickness(14, 10, 14, 10);
        headerBand.CornerRadius = new CornerRadius(7, 7, 0, 0);

        var cardStack = Ui.Stack(0,
            headerBand,
            Looks.Divider(),
            BuildTrackRow(flash, board, ReleaseChannel.Stable, stableRelease, devRelease),
            Looks.Divider(),
            BuildTrackRow(flash, board, ReleaseChannel.Dev, stableRelease, devRelease));

        return Ui.Card(cardStack, padding: 0);
    }

    Grid BuildTrackRow(FlashSession flash, string board, ReleaseChannel channel, OsRelease? stableRelease, OsRelease? devRelease)
    {
        var key = new OsImageKey(board, channel);
        var isDev = channel == ReleaseChannel.Dev;
        var tone = isDev ? Looks.Tone.Caution : Looks.Tone.Success;
        var release = isDev ? devRelease : stableRelease;
        var localImage = flash.Cached.GetValueOrDefault(key);
        var local = localImage?.Tag;
        var transfer = flash.Transfer(key);
        var downloading = transfer is not null;
        var checkFailed = flash.ReleaseCheckFailed(channel);
        var available = flash.HasDownload(key) && !checkFailed;
        var sameAsStable = isDev && release is not null && stableRelease is not null
            && string.Equals(release.Tag, stableRelease.Tag, StringComparison.Ordinal);

        string title;
        if (downloading)
        {
            title = transfer!.System
                ? S.ImageDownloadingSystem(transfer.Tag, transfer.Fraction)
                : S.ImageDownloading(transfer.Tag, transfer.Fraction, transfer.Unpacking, board, channel);
        }
        else if (available)
        {
            title = local is not null ? S.OsTrackUpdateAvailable(release!.Tag) : S.OsTrackDownloadAvailable(release!.Tag);
        }
        else if (local is not null)
        {
            title = S.OsTrackReady(local);
        }
        else if (checkFailed)
        {
            title = S.OsCheckFailedChannel(channel);
        }
        else if (flash.CheckingRelease)
        {
            title = S.Checking;
        }
        else if (release is null && flash.CheckedAt(channel) is not null)
        {
            title = S.OsTrackNoImageInRelease;
        }
        else
        {
            title = S.NotDownloaded;
        }

        var detail = flash.Errors.GetValueOrDefault(key)
            ?? (flash.CheckingRelease && !downloading ? S.Checking
                : checkFailed && !downloading ? flash.ReleaseError(channel) ?? S.OsCheckFailedChannel(channel)
                : null);
        detail ??= string.Join(" · ", new[]
        {
            available && localImage is not null ? S.OsTrackCachedLocal(local!, S.Size(localImage.Size)) : null,
            !available && localImage is not null ? S.OsTrackCachedSize(S.Size(localImage.Size)) : null,
            !downloading && localImage is null && release is not null ? (isDev ? S.OsDevTrackDesc : S.OsStableTrackDesc) : null,
            !downloading && flash.CheckedAt(channel) is { } when ? S.LastChecked(when) : null,
        }.Where(part => part is not null));

        var titleText = Ui.Text(title, wrap: false);
        UIElement titleElement = sameAsStable && !downloading
            ? Ui.InlineTitle(titleText, Looks.Pill(S.SameAsStable, Looks.Tone.Neutral))
            : titleText;
        var subtitle = Ui.Secondary(detail, wrap: false);
        ToolTipService.SetToolTip(subtitle, detail);

        var actions = new List<UIElement>();
        if (downloading)
        {
            var bar = new ProgressBar
            {
                Width = 100,
                Maximum = 100,
                IsIndeterminate = transfer!.Fraction is null,
                Value = (transfer.Fraction ?? 0) * 100,
                VerticalAlignment = VerticalAlignment.Center,
            };
            progressBars[key] = bar;
            progressLabels[key] = titleText;
            actions.Add(bar);
            var cancelBtn = Ui.Button(S.Cancel, () => flash.CancelDownload(key));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(cancelBtn, $"UpdatesCancel:{board}:{channel.Name()}");
            actions.Add(cancelBtn);
        }
        else
        {
            if (available)
            {
                var updateBtn = Ui.Button(local is not null ? S.Update : S.DownloadImage, () => _ = flash.DownloadAsync(key));
                updateBtn.IsEnabled = !flash.CheckingRelease && !flash.IsProtectedForPendingUpdate(key);
                if (flash.IsProtectedForPendingUpdate(key)) ToolTipService.SetToolTip(updateBtn, S.DeleteOsImageProtectedTip);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(updateBtn, $"UpdatesDownload:{board}:{channel.Name()}");
                actions.Add(updateBtn);
            }
            else if (checkFailed && local is null)
            {
                var retryBtn = Ui.Button(S.TryAgain, () => _ = flash.CheckReleaseAsync(manual: true));
                retryBtn.IsEnabled = !flash.CheckingRelease;
                actions.Add(retryBtn);
            }
            if (localImage is not null)
            {
                var deleteBtn = Ui.Button(S.Delete, () => _ = DeleteImageAsync(key, localImage));
                deleteBtn.IsEnabled = flash.CanDelete(key);
                if (flash.IsProtectedForPendingUpdate(key)) ToolTipService.SetToolTip(deleteBtn, S.DeleteOsImageProtectedTip);
                else if (flash.Busy) ToolTipService.SetToolTip(deleteBtn, S.DeleteOsImageBusyTip);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(deleteBtn, $"UpdatesDelete:{board}:{channel.Name()}");
                actions.Add(deleteBtn);
            }
        }

        var stripe = Ui.Themed<Border>("Border", $"Background=\"{{ThemeResource {Looks.Brushes(tone).Text}}}\"");
        stripe.Width = 4;
        stripe.CornerRadius = new CornerRadius(2);
        stripe.VerticalAlignment = VerticalAlignment.Stretch;
        stripe.Margin = new Thickness(0, 2, 0, 2);

        var pillHolder = new Border
        {
            MinWidth = 64,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = Looks.Pill(S.Channel(channel), tone),
        };

        var grid = new Grid { ColumnSpacing = 12, MinHeight = 62, Padding = new Thickness(12, 10, 14, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(stripe);
        Grid.SetColumn(pillHolder, 1);
        grid.Children.Add(pillHolder);

        var textStack = Ui.Stack(2, titleElement, subtitle);
        textStack.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(textStack, 2);
        grid.Children.Add(textStack);

        var buttons = Ui.Row(8, [.. actions]);
        buttons.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(buttons, 3);
        grid.Children.Add(buttons);

        if (!isDev) return grid;

        var tint = Ui.Themed<Border>("Border", "Background=\"{ThemeResource SystemFillColorCautionBackgroundBrush}\"");
        tint.Opacity = 0.45;
        tint.CornerRadius = new CornerRadius(0, 0, 7, 7);
        var host = new Grid();
        host.Children.Add(tint);
        host.Children.Add(grid);
        return host;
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
