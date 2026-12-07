using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
using Gizlet.Core.Store;
using Gizlet.Launcher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// The TF card page. It lists the cards in this PC's readers, telling Gizlet OS cards (with a
/// GIZLETBOOT boot partition) from the others, and shows what a Gizlet OS card's boot partition
/// tells without permission. "Open this card…" asks Windows once and shows the card's apps,
/// services and system; installs, updates, uninstalls and a system update are kept as changes and
/// written to the card's <c>device/inbox/</c> for the handheld to make at its next start. The Files
/// tab copies files in and out of each profile's home folder. "Erase and write…" installs Gizlet OS
/// on a card, with favorite apps if chosen. Writing happens in the elevated helper.
/// </summary>
sealed partial class CardPage : LauncherPage
{
    enum View { Pick, Manage, Writing, Done, New, Busy }

    readonly ICardSource source;
    readonly ContentControl body = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    readonly InfoBar status = new() { IsClosable = true };
    readonly ProgressBar progress = new() { Visibility = Visibility.Collapsed };
    readonly TextBlock progressText = Ui.Text("");
    readonly StackPanel progressPanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    readonly DispatcherQueueTimer timer;

    View view = View.Pick;
    IReadOnlyList<CardDisk> disks = [];
    CardDisk? selected;
    bool listing;
    CancellationTokenSource? running;
    /// <summary>The board chosen for a card that does not say which handheld it is in; kept with the Launcher, like the card's changes.</summary>
    (CardDisk Card, string Board)? ChosenBoard
    {
        get => Launcher.Flash.ChosenBoard;
        set => Launcher.Flash.ChosenBoard = value;
    }

    /// <summary>
    /// The downloaded image that may update <paramref name="disk"/>: the one listing the model its kernel
    /// reported, or else the board chosen for this card. Never another board's image.
    /// </summary>
    (string Board, CardImage Image)? ImageFor(CardDisk disk) =>
        Launcher.Flash.ImageFor(disk.Boot.MachineModel, ChosenBoard is { } chosen && chosen.Card.SameMedia(disk) ? chosen.Board : null);

    /// <summary>Package files a pending change or a write still reads, for the handheld cache to keep; set in <see cref="Build"/>.</summary>
    volatile HashSet<string> inUse = new(StringComparer.OrdinalIgnoreCase);
    IReadOnlyList<string> erasing = [];

    public CardPage(Services.Launcher launcher) : base(launcher)
    {
        source = DemoCards.Enabled ? DemoCards.Shared : new ReaderCards();
        var page = Ui.Page(Ui.Stack(16,
            Ui.Stack(4, Ui.Title(S.Flash), Ui.Secondary(S.FlashIntro, "BodyTextBlockStyle")),
            status,
            progressPanel,
            body));
        progressPanel.Children.Add(progressText);
        progressPanel.Children.Add(progress);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(page, "CardScroll");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(status, "CardStatus");
        Content = page;
        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            if (view == View.Busy)
            {
                if (!Launcher.Flash.Busy) Attach();
                return;
            }
            _ = ListAsync();
        };
        launcher.Handhelds.Cache.InUse = path => inUse.Contains(path);
        // Updates downloaded by an earlier run, or for a card that is closed now: no change names them any more.
        // A card still open keeps its changes, and the updates downloaded for them, in its session.
        if (!launcher.Flash.Busy && launcher.Flash.Card is null) ClearDownloads();
        // A write that the page before this one (another language, theme or profile) is still doing: this
        // page waits for it, and does nothing to the card meanwhile.
        if (launcher.Flash.Busy) view = View.Busy;
        else if (launcher.Flash.Card is { } open)
        {
            // A card opened before the page was built again stays open, with the changes made to it.
            card = open;
            openState = open.State;
            info = open.Session.Editor?.Card;
            view = View.Manage;
            Watch(open);
        }
        Build();
    }

    /// <summary>After the earlier page's write: its card, if it left one open, or the list.</summary>
    void Attach()
    {
        if (Launcher.Flash.Card is { } open && !open.Client.IsClosed)
        {
            card = open;
            openState = open.State;
            view = View.Manage;
            Watch(open);
            _ = ReloadAsync();
        }
        else
        {
            view = View.Pick;
            _ = ListAsync(force: true);
        }
        Build();
    }

    void ClearDownloads()
    {
        Launcher.Flash.CardDownloads.Clear();
        var folder = Path.Combine(Launcher.Layout.Downloads, "card");
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            App.Log(e);
        }
    }

    /// <summary>Removes downloaded updates no pending change names; never while a card is written.</summary>
    void SweepDownloads()
    {
        if (running is not null || Launcher.Flash.Busy) return;
        var downloads = Launcher.Flash.CardDownloads;
        foreach (var file in downloads.Where(file => !inUse.Contains(file)).ToList())
        {
            downloads.Remove(file);
            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                App.Log(e);
            }
        }
    }

    OpenCard? Card => card;

    public override void Shown()
    {
        Launcher.Flash.ReleaseChanged -= OnReleaseChanged;
        Launcher.Flash.ReleaseChanged += OnReleaseChanged;
        Launcher.Handhelds.Changed -= OnHandheldsChanged;
        Launcher.Handhelds.Changed += OnHandheldsChanged;
        timer.Start();
        _ = ListAsync();
        // Favorites' handheld packages and the system update, brought up to date for the card.
        _ = Launcher.Handhelds.RefreshAsync();
        _ = Launcher.Flash.EnsureSystemAsync();
        // Back before a file operation ended: the card stays open.
        Launcher.Flash.Card?.Session.KeepOpen();
        if (card is not null && running is null && !card.Session.Busy) _ = ReloadAsync();
    }

    public override void Hidden()
    {
        Launcher.Flash.ReleaseChanged -= OnReleaseChanged;
        Launcher.Handhelds.Changed -= OnHandheldsChanged;
        timer.Stop();
        // gizlet-card marks the filesystem valid again and checks it, after a file operation running now;
        // the helper stays for the next visit.
        if (card is not null && running is null) card.Session.CloseWhenIdle();
    }

    public override void Refresh()
    {
        if (card is not null && running is null && !card.Session.Busy) _ = ReloadAsync();
        else _ = ListAsync(force: true);
    }

    void OnReleaseChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (running is not null) return;
        Build();
    });

    void OnHandheldsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (running is null && view is View.Manage or View.New) Build();
    });

    void Build()
    {
        // The open card's changes, also while the page before this one is still writing them.
        var changes = Editor ?? Launcher.Flash.Card?.Session.Editor;
        inUse = new HashSet<string>((changes?.Installs.Select(i => i.Path) ?? []).Concat(erasing).OfType<string>().Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        SweepDownloads();
        body.Content = view switch
        {
            View.Manage when card is not null => BuildManage(),
            View.Writing => writingPanel,
            View.Done => BuildDone(),
            View.New => BuildNew(),
            View.Busy => Ui.Card(Ui.Row(12, new ProgressRing { IsActive = true, Width = 20, Height = 20 }, Ui.Text(S.CardBusy)), 20),
            _ => BuildPick(),
        };
    }

    void Show(InfoBarSeverity severity, string message)
    {
        status.Severity = severity;
        status.Title = "";
        status.Message = message;
        status.IsOpen = true;
    }

    void Report(string text, double? fraction)
    {
        progressPanel.Visibility = Visibility.Visible;
        progressText.Text = text;
        progress.Visibility = Visibility.Visible;
        progress.IsIndeterminate = fraction is null;
        if (fraction is { } f) progress.Value = f * 100;
    }

    void EndReport()
    {
        progressPanel.Visibility = Visibility.Collapsed;
        progressText.Text = "";
        progress.Visibility = Visibility.Collapsed;
    }

    // ---------- the card list

    /// <summary>Lists the cards again, keeping the choice only while it is the same card.</summary>
    async Task ListAsync(bool force = false)
    {
        if (listing || running is not null || Launcher.Flash.Busy)
        {
            if (force) App.Log($"Card: the card list is not read again now (listing {listing}, running {running is not null}, busy {Launcher.Flash.Busy}).");
            return;
        }
        listing = true;
        try
        {
            var found = await source.ListAsync();
            var same = found.Count == disks.Count && found.Zip(disks).All(p => p.First.SameCard(p.Second) && p.First.Disk.VolumeNames == p.Second.Disk.VolumeNames);
            if (same && !force) return;
            disks = found;
            selected = (selected is null ? null : disks.FirstOrDefault(d => d.SameCard(selected)) ?? disks.FirstOrDefault(d => d.SameMedia(selected))) ?? (disks.Count > 0 ? disks[0] : null);
            // The open card's volumes are locked by the helper, so Windows no longer describes them: it is
            // followed by its reader and media, as the helper itself does.
            if (card is not null && !disks.Any(d => d.SameMedia(card.Disk)) && running is null)
            {
                CloseCard(S.CardError(new CardToolException(CardToolException.DiskChanged, "")));
                return;
            }
            if (view is View.Pick or View.New) Build();
        }
        catch (Exception e)
        {
            App.Log(new InvalidOperationException("Listing the cards failed.", e));
        }
        finally
        {
            listing = false;
        }
    }

    /// <summary>Radio cards for the cards; choosing one shows what it is.</summary>
    StackPanel CardList(Func<CardDisk, bool>? enabled = null)
    {
        var list = new StackPanel { Spacing = 4 };
        if (disks.Count == 0)
        {
            list.Children.Add(Ui.Card(Ui.Row(12, Ui.Glyph("\uE88E", 20), Ui.Text(S.NoCards)), 20));
            return list;
        }
        foreach (var disk in disks)
        {
            var radio = new RadioButton
            {
                GroupName = "card",
                IsChecked = selected is not null && disk.SameCard(selected),
                Content = Describe(disk),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = running is null && (enabled?.Invoke(disk) ?? true),
            };
            Ui.AutomationName(radio, $"{disk.Title} {disk.Disk.Reader}");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(radio, $"Card:{disk.Disk.Number}");
            radio.Checked += (_, _) =>
            {
                if (selected is not null && selected.SameCard(disk)) return;
                selected = disk;
                DispatcherQueue.TryEnqueue(Build);
            };
            list.Children.Add(Ui.Card(radio, 12));
        }
        return list;
    }

    static StackPanel Describe(CardDisk disk)
    {
        var title = Ui.Row(8, Ui.Strong(disk.Title, wrap: false), Ui.Badge(disk.IsGizlet ? S.GizletCard : S.OtherCard, accent: disk.IsGizlet));
        var names = disk.Disk.VolumeNames is { Length: > 0 } v ? v : S.NoVolumeName;
        var panel = Ui.Stack(4, title, Ui.Secondary($"{S.Disk(disk.Disk.Number)} · {names}", wrap: false));
        var badges = Ui.Row(6);
        if (disk.Disk.LooksLikeStockCard) badges.Children.Add(Ui.Badge(S.StockCard));
        if (disk.Disk.Size > DiskRules.LargeCard) badges.Children.Add(Ui.Badge(S.LargeDisk, accent: true));
        if (badges.Children.Count > 0) panel.Children.Add(badges);
        return panel;
    }

    StackPanel BuildPick()
    {
        var refresh = Ui.Button(S.Refresh, () => _ = ListAsync(force: true), "\uE72C");
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(Ui.Subtitle(S.Cards));
        Grid.SetColumn(refresh, 1);
        header.Children.Add(refresh);
        var panel = Ui.Stack(16, Ui.Stack(8, header, CardList()));
        if (selected is null) return panel;
        var erase = Ui.Button(S.WriteCard, () => GoNew(), "\uE88E");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(erase, "CardErase");
        if (!selected.IsGizlet)
        {
            panel.Children.Add(Ui.Row(8, erase));
            return panel;
        }
        var facts = new StackPanel { Spacing = 8 };
        facts.Children.Add(Fact(S.ModelLabel, selected.Boot.Model ?? S.NotKnown));
        facts.Children.Add(Fact(S.LastBoot, selected.Boot.LastBoot is { } when ? S.DayTime(when) : S.NotKnown));
        facts.Children.Add(Ui.Secondary(S.OpenCardHint));
        var open = Ui.Button(S.OpenCard, () => _ = OpenAsync(selected, then: null), accent: true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(open, "CardOpen");
        var update = Ui.Button(S.UpdateSystemEllipsis, () => _ = UpdateFromPickAsync(selected));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(update, "CardUpdateSystem");
        open.IsEnabled = update.IsEnabled = erase.IsEnabled = running is null && !Launcher.Flash.Busy;
        // Without an identified board the card opens, and its board is chosen there.
        update.IsEnabled &= ImageFor(selected) is not null || Launcher.Flash.BoardChoices(selected.Boot.MachineModel).Count > 0;
        panel.Children.Add(Ui.Stack(8, Ui.Subtitle(S.ThisCard), Ui.Card(facts)));
        panel.Children.Add(Ui.Row(8, open, update, erase));
        return panel;
    }

    static Grid Fact(string label, string value)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Ui.Text(label));
        var text = Ui.Text(value, wrap: false);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    // ---------- opening and closing

    async Task OpenAsync(CardDisk disk, Func<Task>? then)
    {
        if (running is not null || Launcher.Flash.Busy) return;
        running = new CancellationTokenSource();
        status.IsOpen = false;
        try
        {
            Build();
            Report(S.OpeningCard, null);
            App.Log($"Card: opening disk {disk.Disk.Number}.");
            var open = await source.OpenAsync(disk, () => DispatcherQueue.TryEnqueue(() => Report(S.AskingCardPermission, null)), running.Token);
            card = open;
            Launcher.Flash.Card = open;
            Watch(open);
            openState = open.State = await open.Client.OpenAsync(running.Token);
            App.Log($"Card: data partition {openState.State}, {(openState.Writable ? "writable" : "read-only")}.");
            await LoadAsync(open);
            view = View.Manage;
            filesTab = false;
        }
        catch (Exception e)
        {
            App.Log(new InvalidOperationException("Opening the card failed.", e));
            if (card is not null) CloseCard(null);
            Show(e is OperationCanceledException ? InfoBarSeverity.Warning : InfoBarSeverity.Error, S.CardOpenFailed(S.CardError(e)));
        }
        finally
        {
            EndReport();
            running.Dispose();
            running = null;
            Build();
        }
        if (then is not null && card is not null) await then();
    }

    /// <summary>Back to the card list when the card is taken out or the helper goes.</summary>
    void Watch(OpenCard open)
    {
        // Eject, Write changes and the like follow the card's file operations.
        open.Session.BusyChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (card != open || running is not null || view != View.Manage) return;
            // On the Files tab only Eject follows; the file browser stays where it is.
            if (filesTab && filesEject is not null) filesEject.IsEnabled = !open.Session.Busy;
            else Build();
        });
        open.DiskChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (card == open && running is null) CloseCard(S.CardError(new CardToolException(CardToolException.DiskChanged, "")));
        });
        _ = open.Client.Ended.ContinueWith(_ => DispatcherQueue.TryEnqueue(() =>
        {
            if (card == open && running is null) CloseCard(S.CardError(new CardToolException(CardToolException.Closed, "")));
        }), TaskScheduler.Default);
    }

    /// <summary>Ends the open card: the helper exits, and gizlet-card marks the filesystem valid again.</summary>
    void CloseCard(string? message)
    {
        if (card is null) return;
        var open = card;
        card = null;
        if (Launcher.Flash.Card == open) Launcher.Flash.Card = null;
        open.Dispose();
        open.Session.Editor = null;
        info = null;
        openState = null;
        files = null;
        view = View.Pick;
        if (message is not null) Show(InfoBarSeverity.Warning, message);
        Build();
        _ = ListAsync(force: true);
    }

    /// <summary>Ejects once a write is done; false when Windows could not, which the done view then says.</summary>
    static async Task<bool> EjectAfterWriteAsync(OpenCard open)
    {
        try
        {
            await open.Session.EjectAsync();
            return true;
        }
        catch (CardToolException e) when (e.Code == CardToolException.NotEjected)
        {
            App.Log(new InvalidOperationException("Windows could not eject the card after writing.", e));
            return false;
        }
    }

    async Task EjectAsync()
    {
        if (card is not { } open || running is not null || open.Session.Busy) return;
        running = new CancellationTokenSource();
        try
        {
            Build();
            Report(S.StepCheckAgain, null);
            // A close already running (the page was left a moment ago) is awaited, not started again.
            var check = await open.Session.CloseAsync();
            Report(S.StepEject, null);
            await open.Session.EjectAsync();
            App.Log($"Card: ejected; check {(check.Ok ? "clean" : string.Join("; ", check.Problems))}.");
            card = null;
            CloseOpen(open);
            Show(check.Ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning, check.Ok ? S.CardEjected : S.CardEjectedNotChecked(string.Join("; ", check.Problems)));
        }
        catch (CardToolException e) when (e.Code == CardToolException.NotEjected && !open.Client.IsClosed)
        {
            // Still open, and still the same card: Eject can be tried again.
            App.Log(new InvalidOperationException("Windows could not eject the card.", e));
            Show(InfoBarSeverity.Warning, S.CardError(e));
        }
        catch (Exception e)
        {
            App.Log(new InvalidOperationException("Ejecting the card failed.", e));
            card = null;
            CloseOpen(open);
            Show(InfoBarSeverity.Warning, S.CardError(e));
        }
        finally
        {
            EndReport();
            running.Dispose();
            running = null;
            view = card is null ? View.Pick : View.Manage;
            Build();
            _ = ListAsync(force: true);
        }
    }

    void CloseOpen(OpenCard open)
    {
        if (Launcher.Flash.Card == open) Launcher.Flash.Card = null;
        open.Dispose();
        open.Session.Editor = null;
        info = null;
        openState = null;
        files = null;
    }
}
