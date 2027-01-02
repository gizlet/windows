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
    readonly InfoBar status = Ui.InfoBar();
    readonly TransferBar transferBar = new();
    readonly ProgressBar progress = new() { Visibility = Visibility.Collapsed };
    readonly TextBlock progressText = Ui.Text("");
    readonly StackPanel progressPanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    readonly DispatcherQueueTimer timer;

    View view = View.Pick;
    IReadOnlyList<CardDisk> disks = [];
    IReadOnlyList<SkippedCardDisk> skipped = [];
    bool? skippedExpanded;
    CardDisk? selected;
    bool listing;
    bool savingBoardSelection;
    bool imageRefreshedOnSelect;
    CancellationTokenSource? running;
    (string Path, string Key)? activeCatalogTarget;
    BoardCatalog? activeCatalog;
    int activeCatalogGeneration;

    string SelectedDtb
    {
        get => Launcher.Flash.SelectedDtb ?? BoardSelection.Auto;
        set => Launcher.Flash.SelectedDtb = value;
    }

    string? UpdateSelectedDtb
    {
        get => Launcher.Flash.UpdateSelectedDtb;
        set => Launcher.Flash.UpdateSelectedDtb = value;
    }

    /// <summary>The OS image board currently selected on the TF card page (RK3326 by default).</summary>
    string? ImageBoard() => Launcher.Flash.ActiveBoard();

    /// <summary>The OS release channel currently selected on the TF card page.</summary>
    ReleaseChannel SelectedChannel => Launcher.Flash.SelectedChannel;

    /// <summary>The OS image (board, channel) track currently selected on the TF card page.</summary>
    OsImageKey? ImageKey() => Launcher.Flash.ActiveKey();

    static ReleaseChannel? CardCurrentChannel(DeviceInfo? device)
    {
        if (device is null) return null;
        if (!string.IsNullOrEmpty(device.SystemChannel)) return ReleaseChannels.Parse(device.SystemChannel);
        if (!string.IsNullOrEmpty(device.Base)) return ReleaseChannels.Of(device.Base);
        return null;
    }

    static string? CardKey(CardDisk? disk)
    {
        if (disk is null) return null;
        var id = DiskIdentity.Of(disk.Disk);
        return $"{id.Number}|{id.DevicePath.ToLowerInvariant()}|{id.Size}|{id.Serial}|{id.MediaChangeCount}|{id.ArrivedAt}";
    }

    CardDisk? ActiveCardDisk() => card?.Disk ?? selected;

    /// <summary>
    /// Updates per-card defaulting when the selected or opened card changes, defaulting the OS image
    /// once per card to that card's detected SoC/memory variant and (when opened) defaulting the
    /// release channel once per card from <c>device/info.json</c>, without locking manual switches.
    /// </summary>
    bool SyncActiveCardDefaults(CardDisk? disk, DeviceInfo? device = null)
    {
        var key = CardKey(disk);
        var changed = !string.Equals(Launcher.Flash.ActiveCardKey, key, StringComparison.Ordinal);
        Launcher.Flash.ActiveCardKey = key;
        if (changed)
        {
            UpdateSelectedDtb = null;
            Launcher.Flash.SelectedDtb = activeCatalog?.DefaultSelection;
            Launcher.Flash.BoardDefaults.SelectCard(key);
        }
        if (disk is null || !disk.IsGizlet) return false;
        if (running is not null || Launcher.Flash.Busy || Editor?.System is not null) return false;
        var defaulted = key is not null && Launcher.Flash.ApplyCardDefaults(key, disk.Boot.Board);
        if (key is not null && device is not null)
        {
            var cardChannel = !string.IsNullOrEmpty(device.SystemChannel)
                ? device.SystemChannel
                : (device.Base is { Length: > 0 } b ? ReleaseChannels.Of(b).Name() : ReleaseChannel.Stable.Name());
            if (Launcher.Flash.ApplyCardChannelDefault(key, cardChannel)) defaulted = true;
        }
        if (!Launcher.Flash.BoardDefaults.UserChoseEraseDtb
            && activeCatalog is not null
            && activeCatalog.MatchingCardSelection(disk.Boot.BoardConfig, disk.Boot.Board, ImageBoard()) is { } matched)
        {
            SelectedDtb = matched;
        }
        return defaulted;
    }

    static InfoBar? BuildMemoryVariantWarning(CardDisk? cardDisk, string? targetBoard)
    {
        if (cardDisk?.Boot.Board is not { } cardBoard
            || targetBoard is null
            || !OsImages.IsMemoryVariantMismatch(cardBoard, targetBoard))
        {
            return null;
        }
        var bar = new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            Message = S.MemoryVariantMismatchWarning(S.BoardModelName(cardBoard), S.BoardModelName(targetBoard)),
            IsOpen = true,
            IsClosable = false,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(bar, "CardMemoryVariantWarning");
        return bar;
    }

    /// <summary>The download shown now, updated as it goes without building the page again.</summary>
    TextBlock? imageText;
    ProgressBar? imageBar;
    readonly Dictionary<ReleaseChannel, TextBlock> channelStateTexts = [];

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
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(transferBar, "CardTransferBar");
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(page);
        Grid.SetRow(transferBar, 1);
        root.Children.Add(transferBar);
        Content = root;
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
        Launcher.Flash.ImageProgress -= OnImageProgress;
        Launcher.Flash.ImageProgress += OnImageProgress;
        Launcher.Flash.ImageSiteAnswered -= OnImageSiteAnswered;
        Launcher.Flash.ImageSiteAnswered += OnImageSiteAnswered;
        Launcher.Handhelds.Changed -= OnHandheldsChanged;
        Launcher.Handhelds.Changed += OnHandheldsChanged;
        timer.Start();
        _ = ListAsync();
        // Favorites' handheld packages brought up to date for the card.
        _ = Launcher.Handhelds.RefreshAsync();
        // Back before a file operation ended: the card stays open.
        Launcher.Flash.Card?.Session.KeepOpen();
        if (card is not null && running is null && !card.Session.Busy) _ = ReloadAsync();
        // Check release metadata only; never auto-download OS images.
        if (card is not null || view == View.New || selected is { IsGizlet: true }) _ = RefreshImageAsync("TF card page shown");
    }

    public override void Hidden()
    {
        Launcher.Flash.ReleaseChanged -= OnReleaseChanged;
        Launcher.Flash.ImageProgress -= OnImageProgress;
        Launcher.Flash.ImageSiteAnswered -= OnImageSiteAnswered;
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
        // The Files tab shows nothing of the image; its browser is left where it is.
        if (running is not null || (view == View.Manage && filesTab && files is not null)) return;
        Build();
    });

    void OnImageProgress(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        var key = ImageKey();
        if (key is { } activeKey)
        {
            foreach (var (channel, label) in channelStateTexts)
            {
                if (Launcher.Flash.Transfer(new OsImageKey(activeKey.Board, channel)) is { } chTransfer)
                {
                    label.Text = S.OsTrackStateDownloading(chTransfer.Fraction);
                }
            }
        }
        if (imageText is null || imageBar is null) return;
        if (Launcher.Flash.CardImages.Status(key) is not { State: CardImageState.Downloading, Transfer: { } transfer }) return;
        imageText.Text = DownloadText(transfer, key);
        imageBar.IsIndeterminate = transfer.Fraction is null;
        imageBar.Value = (transfer.Fraction ?? 0) * 100;
    });

    /// <summary>The site answered again after the page found it unreachable: the image is brought up to date.</summary>
    void OnImageSiteAnswered(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() => _ = RefreshImageAsync("the Gizlet site answered again"));

    /// <summary>
    /// Brings the image the page shows to the newest release (<see cref="CardImages.RefreshAsync"/>): when a
    /// card is selected or opened, when Erase and write shows, on Try again and when the site answers again.
    /// </summary>
    async Task RefreshImageAsync(string reason)
    {
        try
        {
            await Launcher.Flash.CardImages.RefreshAsync(ImageKey, reason);
        }
        catch (Exception e)
        {
            App.Log("Bringing the TF card page's image up to date failed", e);
        }
    }

    static string DownloadText(CardImageTransfer transfer, OsImageKey? key) =>
        transfer.System ? S.ImageDownloadingSystem(transfer.Tag, transfer.Fraction) : S.ImageDownloading(transfer.Tag, transfer.Fraction, transfer.Unpacking, key?.Board, key?.Channel);

    /// <summary>
    /// What the page says about the image of <paramref name="key"/>: the newest being looked for or
    /// downloaded, with its progress, or which image is used and why, with Try again; null when there is
    /// nothing to say. Without the card's board, only that the newest is looked for.
    /// </summary>
    FrameworkElement? ImageStatusView(OsImageKey? key, bool showCurrent = true)
    {
        var status = Launcher.Flash.CardImages.Status(key);
        if (status is null)
        {
            if (key is { } k
                && Launcher.Flash.CachedImageFor(k) is null
                && Launcher.Flash.CheckedAt(k.Channel) is not null
                && Launcher.Flash.ReleaseError(k.Channel) is null
                && !Launcher.Flash.Releases.ContainsKey(k))
            {
                var unavailable = Ui.LeadingRow(8, Ui.Glyph("\uE946", 14), Ui.Secondary(S.OsTrackNoImage(k.Board, k.Channel)));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(unavailable, "CardImageStatus");
                return unavailable;
            }
            return null;
        }
        if ((key is null && status.State != CardImageState.Checking) || (!showCurrent && status.State == CardImageState.Current)) return null;
        var board = key?.Board;
        var channel = key?.Channel;
        FrameworkElement view;
        switch (status.State)
        {
            case CardImageState.Checking:
                view = Ui.LeadingRow(8, new ProgressRing { IsActive = true, Width = 16, Height = 16 }, Ui.Secondary(S.ImageChecking));
                break;
            case CardImageState.Downloading:
                var transfer = status.Transfer!;
                imageText = Ui.Secondary(DownloadText(transfer, key));
                imageBar = new ProgressBar { Maximum = 100, IsIndeterminate = transfer.Fraction is null, Value = (transfer.Fraction ?? 0) * 100 };
                var cancel = Ui.Button(S.Cancel, () => { if (key is { } k) Launcher.Flash.CancelDownload(k); });
                var downloadRow = new Grid { ColumnSpacing = 12 };
                downloadRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                downloadRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var progressStack = Ui.Stack(4, imageText, imageBar);
                progressStack.VerticalAlignment = VerticalAlignment.Center;
                downloadRow.Children.Add(progressStack);
                cancel.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(cancel, 1);
                downloadRow.Children.Add(cancel);
                view = downloadRow;
                break;
            case CardImageState.Current:
                view = Ui.LeadingRow(8, Ui.Glyph("\uE73E", 14), Ui.Secondary(S.ImageCurrent(status.Cached!, board, channel)));
                break;
            case CardImageState.UpdateAvailable:
                var localTag = status.Cached ?? (key is { } kLocal ? Launcher.Flash.CachedImageFor(kLocal)?.Tag : null);
                var newestTag = status.Tag!;
                var updateMessage = localTag is not null
                    ? S.ImageLocalWithUpdate(localTag, newestTag, board, channel)
                    : S.ImageNotDownloaded(newestTag, board, channel);
                var downloadBtn = Ui.Button(localTag is not null ? S.UpdateImageTo(newestTag) : S.DownloadImageTag(newestTag),
                    () => { if (key is { } kDl) _ = Launcher.Flash.DownloadAsync(kDl); });
                downloadBtn.IsEnabled = key is { } kCheck && running is null && !Launcher.Flash.Busy && !Launcher.Flash.IsProtectedForPendingUpdate(kCheck);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(downloadBtn, "CardImageDownload");
                var updateGrid = new Grid { ColumnSpacing = 12 };
                updateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                updateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var updateText = Ui.LeadingRow(8, Ui.Glyph("\uE896", 14), Ui.Secondary(updateMessage));
                updateText.VerticalAlignment = VerticalAlignment.Center;
                updateGrid.Children.Add(updateText);
                downloadBtn.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(downloadBtn, 1);
                updateGrid.Children.Add(downloadBtn);
                view = updateGrid;
                break;
            default:
                // The newest image here, its Runtime and Launcher not: those are what failed.
                var fallbackCached = status.Cached ?? (key is { } kFallback ? Launcher.Flash.CachedImageFor(kFallback)?.Tag : null);
                var isFailed = status.State == CardImageState.Failed;
                var message = !isFailed ? S.ImageOffline(fallbackCached, board, channel)
                    : status is { Cached: { } has, Tag: { } newest } && GizletVersion.Compare(has, newest) >= 0 ? S.ImageSystemFailed(has)
                    : S.ImageFailed(status.Tag, fallbackCached, board, channel);
                var retry = Ui.Button(S.TryAgain, () =>
                {
                    if (isFailed && key is { } kRetry) _ = Launcher.Flash.RetryDownloadAsync(kRetry);
                    else _ = RefreshImageAsync("Try again");
                }, "\uE72C");
                retry.IsEnabled = running is null;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(retry, "CardImageRetry");
                var grid = new Grid { ColumnSpacing = 12 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var text = Ui.Stack(2, Ui.Text(message), Ui.Secondary(status.Reason ?? ""));
                text.VerticalAlignment = VerticalAlignment.Center;
                grid.Children.Add(text);
                retry.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(retry, 1);
                grid.Children.Add(retry);
                view = grid;
                break;
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(view, "CardImageStatus");
        return view;
    }

    /// <summary>Why the newest image could not be had, when the image of <paramref name="key"/> is offline or failed.</summary>
    string? ImageProblem(OsImageKey? key) => Launcher.Flash.CardImages.Status(key) is { State: CardImageState.Offline or CardImageState.Failed } status ? status.Reason : null;

    /// <summary>The first reason a system update cannot start now (<see cref="SystemUpdateCheck"/>).</summary>
    SystemUpdateRefusal? SystemRefusal(bool opened, bool needsSystemFiles)
    {
        var key = ImageKey();
        var image = Launcher.Flash.ActiveImage();
        return SystemUpdateCheck.Check(
            busy: running is not null || Launcher.Flash.Busy,
            work: Launcher.Flash.CardImages.Work(key),
            chooseBoard: false,
            hasImage: image is not null,
            readOnly: opened && !Writable,
            newer: true,
            needsSystemFiles: needsSystemFiles,
            hasSystemFiles: image is { } withFiles && Launcher.Flash.Images.CachedSystem(withFiles.Key.Board, withFiles.Key.Channel, withFiles.Image.Tag!) is not null);
    }

    /// <summary>Says why a system update of <paramref name="disk"/> does not start, and logs it.</summary>
    void Refuse(SystemUpdateRefusal refusal, CardDisk disk)
    {
        var key = ImageKey();
        var active = Launcher.Flash.ActiveImage();
        var tag = active?.Image.Tag ?? "";
        var text = refusal switch
        {
            SystemUpdateRefusal.Busy => S.CardInUse,
            SystemUpdateRefusal.ImageComing => S.UpdateWaits(Launcher.Flash.CardImages.Work(key) ?? new CardImageWork(CardImageWorkKind.Checking)),
            SystemUpdateRefusal.ChooseBoard => S.ChooseBoardFirst,
            SystemUpdateRefusal.NoImage => S.UpdateNoImage(ImageProblem(key), key?.Board, key?.Channel),
            SystemUpdateRefusal.ReadOnly => openState?.State == CardOpenState.Interrupted ? S.Interrupted : openState?.State == CardOpenState.Errors ? S.FsErrors : S.WriteProtected,
            SystemUpdateRefusal.UpToDate => S.UpdateUpToDate(tag),
            _ => S.SystemFilesMissing(tag, (active is { } found ? Launcher.Flash.Errors.GetValueOrDefault(found.Key) : null) ?? Launcher.Flash.ReleaseError(key?.Channel ?? SelectedChannel)),
        };
        App.Log($"Card: Update system for disk {disk.Disk.Number} does not start: {refusal}.");
        Show(refusal is SystemUpdateRefusal.ImageComing or SystemUpdateRefusal.UpToDate or SystemUpdateRefusal.ChooseBoard ? InfoBarSeverity.Informational : InfoBarSeverity.Warning, text);
    }

    (string Path, string Key)? ActiveCatalogTarget()
    {
        if (view == View.New && !useOfficial)
        {
            return string.IsNullOrEmpty(localImage) ? null : (localImage, $"local|{localImage}");
        }
        if (Launcher.Flash.ActiveImage() is { } active)
        {
            return (active.Image.Path, $"cached|{active.Key.Board}|{active.Key.Channel}|{active.Image.Sha256}|{active.Image.Path}");
        }
        return null;
    }

    void RefreshActiveBoardCatalog()
    {
        var target = ActiveCatalogTarget();
        if (target == activeCatalogTarget) return;
        activeCatalogTarget = target;
        activeCatalog = null;
        if (target is not { } current) return;
        var generation = ++activeCatalogGeneration;
        _ = Task.Run(() => Fat16Boot.ReadBoardCatalogFromFile(current.Path)).ContinueWith(t =>
        {
            var loaded = t.IsCompletedSuccessfully ? t.Result : null;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (generation != activeCatalogGeneration || activeCatalogTarget != current) return;
                activeCatalog = loaded;
                if (loaded is not null)
                {
                    var seeded = !Launcher.Flash.BoardDefaults.UserChoseEraseDtb
                        && ActiveCardDisk() is { IsGizlet: true } activeDisk
                        ? loaded.MatchingCardSelection(activeDisk.Boot.BoardConfig, activeDisk.Boot.Board, ImageBoard())
                        : null;
                    SelectedDtb = seeded ?? loaded.ResolveSelection(SelectedDtb);
                    UpdateSelectedDtb = loaded.ResolveUpdateSelection(UpdateSelectedDtb);
                }
                if (running is null && (view is View.Pick or View.New || (view == View.Manage && (!filesTab || files is null)))) Build();
            });
        }, TaskScheduler.Default);
    }

    async Task<BoardCatalog?> ResolveCatalogForImageAsync(string path, CancellationToken token)
    {
        if (activeCatalog is not null && activeCatalogTarget is { } target && string.Equals(target.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            return activeCatalog;
        }
        return await Task.Run(() => Fat16Boot.ReadBoardCatalogFromFile(path), token);
    }

    static string DefaultBoardDisplayName(BoardCatalog catalog)
    {
        var def = catalog.DefaultSelection;
        if (string.Equals(def, BoardSelection.Auto, StringComparison.OrdinalIgnoreCase)) return S.StartBoardAutoShort;
        return catalog.Boards.FirstOrDefault(b => string.Equals(b.Dtb, def, StringComparison.OrdinalIgnoreCase))?.Name ?? def;
    }

    static string? BoardDisplayName(BoardCatalog? catalog, string? selection)
    {
        if (catalog is null || string.IsNullOrEmpty(selection)) return null;
        if (string.Equals(selection, BoardSelection.Auto, StringComparison.OrdinalIgnoreCase)) return S.StartBoardAutoShort;
        return catalog.Boards.FirstOrDefault(b => string.Equals(b.Dtb, selection, StringComparison.OrdinalIgnoreCase))?.Name ?? selection;
    }

    static string DescribeTargetImage(string board, ReleaseChannel channel, string tag, BoardCatalog? catalog, string? selection)
    {
        var baseText = $"{S.BoardChannelName(board, channel)} {tag}".TrimEnd();
        return BoardDisplayName(catalog, selection) is { } dtbLabel ? $"{baseText} · {dtbLabel}" : baseText;
    }

    Grid? BuildOsImagePicker(bool enabled, string automationId)
    {
        var boards = Launcher.Flash.EraseBoards();
        if (boards.Count == 0) return null;
        var active = ImageBoard();
        var channel = SelectedChannel;
        var options = boards.Select(board =>
        {
            var localTag = Launcher.Flash.CachedImageFor(new OsImageKey(board, channel))?.Tag;
            var label = localTag is not null ? $"{S.BoardName(board)} · {localTag}" : $"{S.BoardName(board)} · {S.NotDownloaded}";
            return new CachedChoice(board, label);
        }).ToList();
        var combo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = "Name",
            SelectedValuePath = "Board",
            ItemsSource = options,
            SelectedItem = options.FirstOrDefault(option => option.Board == active),
            IsEnabled = enabled,
        };
        Ui.AutomationName(combo, S.OsImageLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(combo, automationId);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedValue is not string picked || picked == ImageBoard()) return;
            Launcher.Flash.BoardDefaults.OnUserSelectedBoard(CardKey(ActiveCardDisk()));
            Launcher.Flash.SelectedBoard = picked;
            _ = RefreshImageAsync($"{picked} ({SelectedChannel.Name()}) chosen");
            DispatcherQueue.TryEnqueue(Build);
        };
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = Ui.Text(S.OsImageLabel, wrap: false);
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        Grid.SetColumn(combo, 1);
        row.Children.Add(combo);
        return row;
    }

    StackPanel BuildChannelPicker(bool enabled, string automationId, string? board)
    {
        var pair = new Grid { ColumnSpacing = 8 };
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pair.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var stableBtn = BuildChannelOption(ReleaseChannel.Stable, board, enabled, $"{automationId}:stable");
        var devBtn = BuildChannelOption(ReleaseChannel.Dev, board, enabled, $"{automationId}:dev");
        pair.Children.Add(stableBtn);
        Grid.SetColumn(devBtn, 1);
        pair.Children.Add(devBtn);

        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = Ui.Text(S.OsChannelLabel, wrap: false);
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        Grid.SetColumn(pair, 1);
        row.Children.Add(pair);

        var stack = Ui.Stack(8, row);
        if (SelectedChannel == ReleaseChannel.Dev)
        {
            stack.Children.Add(Looks.Notice(S.OsDevTrackHint, Looks.Tone.Caution));
        }
        return stack;
    }

    Button BuildChannelOption(ReleaseChannel channel, string? board, bool enabled, string automationId)
    {
        var flash = Launcher.Flash;
        var isSelected = SelectedChannel == channel;
        var isDev = channel == ReleaseChannel.Dev;
        var tone = isDev ? Looks.Tone.Caution : Looks.Tone.Success;
        var key = board is not null ? new OsImageKey(board, channel) : (OsImageKey?)null;
        var remote = key is { } k ? flash.Releases.GetValueOrDefault(k)?.Tag : null;
        var stableRemote = board is not null ? flash.Releases.GetValueOrDefault(new OsImageKey(board, ReleaseChannel.Stable))?.Tag : null;
        var local = key is { } kLocal ? flash.CachedImageFor(kLocal)?.Tag : null;
        var transfer = key is { } kTransfer ? flash.Transfer(kTransfer) : null;
        var sameAsStable = isDev && remote is not null && stableRemote is not null && string.Equals(remote, stableRemote, StringComparison.Ordinal);

        var versionLabel = remote ?? local ?? "—";
        if (sameAsStable) versionLabel = $"{versionLabel} · {S.SameAsStable}";

        string stateLabel;
        if (transfer is not null) stateLabel = S.OsTrackStateDownloading(transfer.Fraction);
        else if (flash.CheckingRelease && remote is null && local is null) stateLabel = S.Checking;
        else if (flash.ReleaseCheckFailed(channel)) stateLabel = S.OsTrackStateOffline(local);
        else if (local is not null && (remote is null || GizletVersion.Compare(local, remote) >= 0)) stateLabel = S.OsTrackStateReady(local);
        else if (local is not null && remote is not null) stateLabel = S.OsTrackStateUpdate(local, remote);
        else if (remote is not null) stateLabel = S.OsTrackStateNotDownloaded(remote);
        else if (flash.CheckedAt(channel) is not null) stateLabel = S.OsTrackNoImageInRelease;
        else stateLabel = S.NotDownloaded;

        var top = new Grid { ColumnSpacing = 8 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var pill = Looks.Pill(S.Channel(channel), tone);
        pill.HorizontalAlignment = HorizontalAlignment.Left;
        top.Children.Add(pill);
        if (isSelected)
        {
            var check = Looks.ToneGlyph("\uE73E", tone);
            Grid.SetColumn(check, 1);
            top.Children.Add(check);
        }

        var brushes = isSelected
            ? $"Background=\"{{ThemeResource {Looks.Brushes(tone).Fill}}}\" BorderBrush=\"{{ThemeResource {Looks.Brushes(tone).Text}}}\""
            : "Background=\"{ThemeResource ControlFillColorDefaultBrush}\" BorderBrush=\"{ThemeResource ControlStrokeColorDefaultBrush}\"";
        var button = Ui.Themed<Button>("Button", brushes);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.Padding = new Thickness(10, 8, 10, 8);
        button.CornerRadius = new CornerRadius(6);
        button.BorderThickness = new Thickness(isSelected ? 1.5 : 1);
        button.IsEnabled = enabled;
        var stateBlock = Ui.Secondary(stateLabel, wrap: false);
        channelStateTexts[channel] = stateBlock;
        button.Content = Ui.Stack(3, top, Ui.Strong(versionLabel, wrap: false), stateBlock);
        Ui.AutomationName(button, $"{S.OsChannelLabel}: {S.Channel(channel)} {versionLabel} {stateLabel}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, automationId);
        button.Click += (_, _) =>
        {
            if (SelectedChannel == channel) return;
            Launcher.Flash.BoardDefaults.OnUserSelectedChannel(CardKey(ActiveCardDisk()));
            Launcher.Flash.SelectedChannel = channel;
            _ = RefreshImageAsync($"{board ?? "card"} ({channel.Name()}) chosen");
            DispatcherQueue.TryEnqueue(Build);
        };
        return button;
    }

    StackPanel? BuildImageStartBoardPanel(bool enabled, string automationId, bool forUpdate = false)
    {
        if (activeCatalog is not { Boards.Count: > 0 } catalog) return null;
        var items = new List<BoardSelectionItem>();
        if (forUpdate)
        {
            var keepLabel = ActiveCardDisk() is { IsGizlet: true } activeDisk
                && catalog.MatchingCardSelection(activeDisk.Boot.BoardConfig, activeDisk.Boot.Board, ImageBoard(), allowCustom: true) is { } cardSel
                ? S.StartBoardKeepCardCurrent(BoardDisplayName(catalog, cardSel) ?? cardSel)
                : S.StartBoardKeepCard(DefaultBoardDisplayName(catalog));
            items.Add(new BoardSelectionItem("", keepLabel));
        }
        if (catalog.SupportsAuto)
        {
            items.Add(new BoardSelectionItem(BoardSelection.Auto, S.StartBoardAuto));
        }
        foreach (var board in catalog.Boards)
        {
            var dtb = board.Dtb.ToLowerInvariant();
            var hint = board.LocalizedHint(S.Language);
            items.Add(new BoardSelectionItem(dtb, hint.Length > 0 ? $"{board.Name} — {hint}" : board.Name));
        }
        if (items.Count == 0) return null;
        var current = forUpdate ? (catalog.ResolveUpdateSelection(UpdateSelectedDtb) ?? "") : catalog.ResolveSelection(SelectedDtb);
        var combo = new ComboBox
        {
            ItemsSource = items,
            DisplayMemberPath = "Label",
            SelectedItem = items.FirstOrDefault(i => string.Equals(i.Value, current, StringComparison.OrdinalIgnoreCase)) ?? items[0],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = enabled,
        };
        Ui.AutomationName(combo, S.StartBoardLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(combo, automationId);
        static string HintFor(string value, bool update) =>
            value.Length == 0 ? S.StartBoardUpdateKeepHint
            : string.Equals(value, BoardSelection.Auto, StringComparison.OrdinalIgnoreCase) ? (update ? S.StartBoardUpdateAutoHint : S.StartBoardEraseAutoHint)
            : S.StartBoardEraseManualHint(value);
        var hintText = Ui.Secondary(HintFor(current, forUpdate));
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not BoardSelectionItem chosen) return;
            if (forUpdate)
            {
                UpdateSelectedDtb = chosen.Value.Length == 0 ? null : chosen.Value;
            }
            else if (!string.Equals(SelectedDtb, chosen.Value, StringComparison.OrdinalIgnoreCase))
            {
                Launcher.Flash.BoardDefaults.OnUserSelectedEraseDtb();
                SelectedDtb = chosen.Value;
            }
            hintText.Text = HintFor(chosen.Value, forUpdate);
        };
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = Ui.Text(S.StartBoardLabel, wrap: false);
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        Grid.SetColumn(combo, 1);
        row.Children.Add(combo);
        return Ui.Stack(4, row, hintText);
    }

    void OnHandheldsChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (running is null && view is View.Manage or View.New) Build();
    });

    void Build()
    {
        if (running is null && Launcher.Flash.ApplyDeferredCardDefault())
        {
            _ = RefreshImageAsync("deferred card default applied");
        }
        // The open card's changes, also while the page before this one is still writing them.
        var changes = Editor ?? Launcher.Flash.Card?.Session.Editor;
        inUse = new HashSet<string>(
            (changes?.Installs.SelectMany(i => new[] { i.Path }.Concat(i.Assets.Select(a => a.Source)).Concat(i.LocalAssetFallbacks.Select(a => a.Source))) ?? [])
            .Concat(erasing).OfType<string>().Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        SweepDownloads();
        RefreshActiveBoardCatalog();
        imageText = null;
        imageBar = null;
        channelStateTexts.Clear();
        body.Content = view switch
        {
            View.Manage when card is not null => BuildManage(),
            View.Writing => writingPanel,
            View.Done => BuildDone(),
            View.New => BuildNew(),
            View.Busy => Ui.Card(Ui.LeadingRow(12, new ProgressRing { IsActive = true, Width = 20, Height = 20 }, Ui.Text(S.CardBusy)), 20),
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
            var snapshot = await source.ListAsync();
            var found = snapshot.Cards;
            var foundSkipped = snapshot.Skipped;
            var sameCards = found.Count == disks.Count && found.Zip(disks).All(p =>
                p.First.SameCard(p.Second)
                && p.First.Disk.VolumeNames == p.Second.Disk.VolumeNames
                && string.Equals(p.First.Boot.Board, p.Second.Boot.Board, StringComparison.Ordinal)
                && string.Equals(p.First.Boot.BoardConfig?.Selection, p.Second.Boot.BoardConfig?.Selection, StringComparison.Ordinal));
            var sameSkipped = foundSkipped.Count == skipped.Count && foundSkipped.Zip(skipped).All(p => p.First.SameEntry(p.Second));
            if (sameCards && sameSkipped && !force) return;
            var previousSelected = selected;
            disks = found;
            skipped = foundSkipped;
            if (skipped.Count == 0) skippedExpanded = null;
            selected = (selected is null ? null : disks.FirstOrDefault(d => d.SameCard(selected)) ?? disks.FirstOrDefault(d => d.SameMedia(selected))) ?? (disks.Count > 0 ? disks[0] : null);
            var selectedChanged = previousSelected is null ? selected is not null : (selected is null || !selected.SameMedia(previousSelected));
            var boardDefaulted = card is null && SyncActiveCardDefaults(selected);
            // Refresh the active OS image once a Gizlet OS card appears or changes.
            if (selected is { IsGizlet: true } shown && (!imageRefreshedOnSelect || selectedChanged || boardDefaulted))
            {
                imageRefreshedOnSelect = true;
                _ = RefreshImageAsync($"disk {shown.Disk.Number} selected");
            }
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
            App.Log("Listing the cards failed", e);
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
            list.Children.Add(Ui.Card(Ui.LeadingRow(12, Ui.Glyph("\uE88E", 20), Ui.Text(S.NoCards)), 20));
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
                SyncActiveCardDefaults(disk);
                if (view == View.Pick && disk.IsGizlet)
                {
                    imageRefreshedOnSelect = true;
                    _ = RefreshImageAsync($"disk {disk.Disk.Number} selected");
                }
                DispatcherQueue.TryEnqueue(Build);
            };
            list.Children.Add(Ui.Card(radio, 12));
        }
        return list;
    }

    static StackPanel Describe(CardDisk disk)
    {
        var title = Ui.InlineTitle(Ui.Strong(disk.Title, wrap: false), Ui.Badge(disk.IsGizlet ? S.GizletCard : S.OtherCard, accent: disk.IsGizlet));
        var names = disk.Disk.VolumeNames is { Length: > 0 } v ? v : S.NoVolumeName;
        var panel = Ui.Stack(4, title, Ui.Secondary($"{S.Disk(disk.Disk.Number)} · {names}", wrap: false));
        var badges = Ui.Wrap(6);
        if (disk.Disk.LooksLikeStockCard) badges.Children.Add(Ui.Badge(S.StockCard));
        if (disk.Disk.Size > DiskRules.LargeCard) badges.Children.Add(Ui.Badge(S.LargeDisk, accent: true));
        if (badges.Children.Count > 0) panel.Children.Add(badges);
        return panel;
    }

    Expander BuildSkippedCardsSection()
    {
        var items = new StackPanel { Spacing = 8 };
        foreach (var item in skipped)
        {
            var trailing = new List<UIElement>(3);
            if (item.Disk.HasGizletOs) trailing.Add(Ui.Badge(S.GizletCard, accent: true));
            if (item.Disk.LooksLikeStockCard) trailing.Add(Ui.Badge(S.StockCard));
            trailing.Add(Looks.Pill(S.NotWritable, Looks.Tone.Caution));
            var titleText = Ui.Strong(item.Title, wrap: false);
            // Put AutomationId on the TextBlock (which UI Automation always exposes; a Border may not).
            Ui.AutomationName(titleText, $"{item.Title} {S.DiskRefusalReasonText(item.Reason, item.Disk)}");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(titleText, $"CardSkipped:{item.Disk.Number}");
            var title = Ui.InlineTitle(titleText, [.. trailing]);
            var names = item.Disk.VolumeNames is { Length: > 0 } v ? v : S.NoVolumeName;
            var meta = Ui.Secondary($"{S.Disk(item.Disk.Number)} · {names} · {S.DiskBusName(item.Disk.Bus)}", wrap: false);

            var top = new Grid { ColumnSpacing = 12 };
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var left = Ui.Stack(4, title, meta);
            left.VerticalAlignment = VerticalAlignment.Center;
            top.Children.Add(left);
            if (item.CanInspectBootLogs)
            {
                var logsBtn = Ui.Button(S.BootLogsReadOnlyEllipsis, () => _ = ShowSkippedBootLogsAsync(item), "\uE8A5");
                logsBtn.IsEnabled = running is null && !Launcher.Flash.Busy;
                logsBtn.VerticalAlignment = VerticalAlignment.Center;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(logsBtn, $"CardSkippedBootLogs:{item.Disk.Number}");
                Grid.SetColumn(logsBtn, 1);
                top.Children.Add(logsBtn);
            }

            var detail = Looks.Notice(S.DiskRefusalDetail(item.Reason, item.Disk, item.CanInspectBootLogs), Looks.Tone.Caution);
            var cardContent = Ui.Stack(8, top, detail);
            items.Children.Add(Ui.Card(cardContent, 12));
        }

        var shouldExpand = skippedExpanded ?? DiskRules.ShouldAutoExpandSkipped(
            disks.Count,
            skipped.Select(s => new SkippedDisk(s.Disk, s.Reason)));
        var expander = new Expander
        {
            Header = S.SkippedCardsHeader(skipped.Count),
            IsExpanded = shouldExpand,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = items,
        };
        expander.Expanding += (_, _) => skippedExpanded = true;
        expander.Collapsed += (_, _) => skippedExpanded = false;
        Ui.AutomationName(expander, S.SkippedCardsHeader(skipped.Count));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(expander, "CardSkippedExpander");
        return expander;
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
        var cardsSection = Ui.Stack(8, header, CardList());
        if (skipped.Count > 0) cardsSection.Children.Add(BuildSkippedCardsSection());
        var panel = Ui.Stack(16, cardsSection);
        if (selected is null) return panel;
        var current = selected;
        var bootLogs = Ui.Button(S.BootLogsEllipsis, () => _ = ShowBootLogsAsync(current), "\uE8A5");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(bootLogs, "CardBootLogs");
        var erase = Ui.Button(S.WriteCard, () => GoNew(), "\uE88E");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(erase, "CardErase");
        bootLogs.IsEnabled = erase.IsEnabled = running is null && !Launcher.Flash.Busy;
        if (!current.IsGizlet)
        {
            panel.Children.Add(PickActionBar(bootLogs, erase));
            return panel;
        }
        var facts = new StackPanel { Spacing = 8 };
        facts.Children.Add(Fact(S.ModelLabel, current.Boot.Model ?? S.NotKnown));
        facts.Children.Add(Fact(S.LastBoot, current.Boot.LastBoot is { } when ? S.DayTime(when) : S.NotKnown));
        if (current.Disk.HasUserDataVolume || current.Boot.HasStorageV2)
        {
            facts.Children.Add(Fact(S.StorageLayoutLabel, current.Disk.HasUserDataVolume ? S.StorageV2Layout : S.StorageV1Upgradeable));
        }
        if (current.Boot.BoardConfig is { SupportsSelection: true } boardConfig && BuildPickBoardSelector(current, boardConfig) is { } cardBoardSelector)
        {
            facts.Children.Add(cardBoardSelector);
        }
        facts.Children.Add(Ui.Secondary(S.OpenCardHint));
        var open = Ui.Button(S.OpenCard, () => _ = OpenAsync(current, then: null), accent: true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(open, "CardOpen");
        var update = Ui.Button(S.UpdateSystemEllipsis, () => _ = UpdateFromPickAsync(current));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(update, "CardUpdateSystem");
        // Update system is offered whatever the image: asked when it cannot start, it says why.
        open.IsEnabled = update.IsEnabled = running is null && !Launcher.Flash.Busy;
        panel.Children.Add(Ui.Stack(8, Ui.Subtitle(S.ThisCard), Ui.Card(facts)));

        var osControlsEnabled = running is null && !Launcher.Flash.Busy;
        var osContent = new StackPanel { Spacing = 8 };
        var activeKey = ImageKey();
        if (BuildOsImagePicker(osControlsEnabled, "CardPickBoard") is { } osPicker)
        {
            osContent.Children.Add(osPicker);
            osContent.Children.Add(BuildChannelPicker(osControlsEnabled, "CardPickChannel", activeKey?.Board));
        }
        if (BuildMemoryVariantWarning(current, activeKey?.Board) is { } mismatchWarning) osContent.Children.Add(mismatchWarning);
        if (ImageStatusView(activeKey) is { } imageStatus) osContent.Children.Add(imageStatus);
        if (BuildImageStartBoardPanel(osControlsEnabled, "CardPickImageStartBoard", forUpdate: true) is { } startBoardPicker) osContent.Children.Add(startBoardPicker);
        if (osContent.Children.Count == 0) osContent.Children.Add(Ui.Secondary(S.NoImageYet));
        panel.Children.Add(Ui.Stack(8, Ui.Subtitle(S.BoardName("")), Ui.Card(osContent)));

        UIElement leftActions = bootLogs;
        if (current.Disk.GizletDataVolume?.MountPoint is { Length: > 0 } dataMount)
        {
            var openData = Ui.Button(S.OpenGizletData, () => OpenUserDataFolder(dataMount), "\uE8B7");
            openData.IsEnabled = running is null && !Launcher.Flash.Busy;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(openData, "CardOpenUserData");
            leftActions = Ui.Wrap(8, bootLogs, openData);
        }
        panel.Children.Add(PickActionBar(leftActions, open, update, erase));
        return panel;
    }

    void OpenUserDataFolder(string mountPoint)
    {
        try
        {
            Services.Launcher.OpenInExplorer(mountPoint);
        }
        catch (Exception e)
        {
            App.Log($"Card: failed to open {mountPoint}", e);
            Show(InfoBarSeverity.Error, e.Message);
        }
    }

    static Grid PickActionBar(UIElement left, params UIElement[] right)
    {
        var bar = new Grid { ColumnSpacing = 12 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bar.Children.Add(left);
        var actions = Ui.Wrap(8, right);
        Grid.SetColumn(actions, 2);
        bar.Children.Add(actions);
        bool? stacked = null;
        bar.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var narrow = args.NewSize.Width < 740;
            if (stacked == narrow) return;
            stacked = narrow;
            if (left is FrameworkElement leftFe) Grid.SetColumnSpan(leftFe, narrow ? 3 : 1);
            Grid.SetRow(actions, narrow ? 1 : 0);
            Grid.SetColumn(actions, narrow ? 0 : 2);
            Grid.SetColumnSpan(actions, narrow ? 3 : 1);
            bar.RowSpacing = narrow ? 8 : 0;
        };
        return bar;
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

    sealed record BoardSelectionItem(string Value, string Label);

    static List<BoardSelectionItem> BuildBoardItems(CardBoardConfig config)
    {
        var supportsAuto = config.Catalog?.SupportsAuto ?? true;
        var items = new List<BoardSelectionItem>();
        if (supportsAuto || string.Equals(config.Selection, BoardSelection.Auto, StringComparison.OrdinalIgnoreCase))
        {
            items.Add(new BoardSelectionItem(BoardSelection.Auto, S.StartBoardAuto));
        }
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var availableSet = new HashSet<string>(config.AvailableDtbs, StringComparer.OrdinalIgnoreCase);
        if (config.Catalog is { Boards: { Count: > 0 } boards })
        {
            foreach (var board in boards)
            {
                var dtb = board.Dtb.ToLowerInvariant();
                if (availableSet.Count > 0 && !availableSet.Contains(dtb)) continue;
                if (!known.Add(dtb)) continue;
                var hint = board.LocalizedHint(S.Language);
                var label = hint.Length > 0 ? $"{board.Name} — {hint}" : board.Name;
                items.Add(new BoardSelectionItem(dtb, label));
            }
        }
        foreach (var dtb in config.AvailableDtbs)
        {
            var lower = dtb.ToLowerInvariant();
            if (!known.Add(lower)) continue;
            items.Add(new BoardSelectionItem(lower, S.StartBoardCustom(lower)));
        }
        if (!string.Equals(config.Selection, BoardSelection.Auto, StringComparison.OrdinalIgnoreCase)
            && !known.Contains(config.Selection))
        {
            items.Add(new BoardSelectionItem(config.Selection, S.StartBoardMissing(config.Selection)));
        }
        return items;
    }

    StackPanel? BuildPickBoardSelector(CardDisk current, CardBoardConfig config)
    {
        var items = BuildBoardItems(config);
        if (items.Count == 0) return null;
        var combo = new ComboBox
        {
            ItemsSource = items,
            DisplayMemberPath = "Label",
            SelectedItem = items.FirstOrDefault(i => string.Equals(i.Value, config.Selection, StringComparison.OrdinalIgnoreCase)) ?? items[0],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = running is null && !Launcher.Flash.Busy && !savingBoardSelection,
        };
        Ui.AutomationName(combo, S.StartBoardLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(combo, "CardPickStartBoard");
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not BoardSelectionItem chosen) return;
            if (string.Equals(chosen.Value, config.Selection, StringComparison.OrdinalIgnoreCase) && config.InvalidToken is null) return;
            _ = SavePickBoardSelectionAsync(current, chosen.Value);
        };
        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = Ui.Text(S.StartBoardLabel, wrap: false);
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        Grid.SetColumn(combo, 1);
        row.Children.Add(combo);
        var hint = config.InvalidToken is { } bad
            ? Ui.Secondary(config.Catalog is { SupportsAuto: false } cat
                ? S.StartBoardInvalidFallbackHint(bad, cat.DefaultSelection)
                : S.StartBoardInvalidHint(bad))
            : Ui.Secondary(S.StartBoardCardHint);
        return Ui.Stack(4, row, hint);
    }

    async Task SavePickBoardSelectionAsync(CardDisk disk, string selection)
    {
        if (savingBoardSelection || running is not null || Launcher.Flash.Busy) return;
        savingBoardSelection = true;
        status.IsOpen = false;
        Build();
        try
        {
            await source.SetBoardSelectionAsync(disk, selection);
            App.Log($"Card: set dtbs/selection.txt on disk {disk.Disk.Number} to {selection}.");
            await ListAsync(force: true);
        }
        catch (Exception e)
        {
            App.Log($"Card: setting dtbs/selection.txt on disk {disk.Disk.Number} failed", e);
            Show(InfoBarSeverity.Error, S.StartBoardWriteFailed(e.Message));
        }
        finally
        {
            savingBoardSelection = false;
            Build();
        }
    }

    // ---------- opening and closing

    async Task OpenAsync(CardDisk disk, Func<Task>? then, bool applyDefaults = true)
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
            App.Log("Opening the card failed", e);
            if (card is not null) CloseCard(null);
            Show(e is OperationCanceledException ? InfoBarSeverity.Warning : InfoBarSeverity.Error, S.CardOpenFailed(S.CardError(e)));
        }
        finally
        {
            EndReport();
            running.Dispose();
            running = null;
            if (card is { } openedCard)
            {
                if (applyDefaults) SyncActiveCardDefaults(openedCard.Disk, info?.Device);
                _ = RefreshImageAsync($"disk {openedCard.Disk.Disk.Number} opened");
            }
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
            if (!open.Session.Busy && Launcher.Flash.ApplyDeferredCardDefault())
            {
                _ = RefreshImageAsync("card became idle");
            }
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
        Launcher.Flash.StagedSystemImage = null;
        Launcher.Flash.StagedSystemBoardSelection = null;
        open.Dispose();
        open.Session.Editor = null;
        info = null;
        openState = null;
        files = null;
        transferBar.Update(null, immediate: true);
        view = View.Pick;
        if (message is not null) Show(InfoBarSeverity.Warning, message);
        Build();
        _ = ListAsync(force: true);
    }

    /// <summary>
    /// Ends a write that was written and checked: the card ejected (a busy eject tried again for a few seconds)
    /// and closed. When it cannot be ejected, for whatever reason, the write still ended as written: the done view
    /// says so with a warning, and keeps the card open for Eject again while the helper can still eject it.
    /// Never throws.
    /// </summary>
    async Task<bool> EjectAfterWriteAsync(OpenCard open)
    {
        // The changes are on the card now: a page built again reads them from it, not from these edits.
        open.Session.Editor = null;
        Launcher.Flash.StagedSystemImage = null;
        Launcher.Flash.StagedSystemBoardSelection = null;
        try
        {
            await open.Session.EjectAsync();
            unejected = null;
            doneWarning = null;
            CloseOpen(open);
            return true;
        }
        catch (Exception e)
        {
            App.Log("The card was written and checked, but not ejected", e);
            NotEjected(open, e);
            return false;
        }
    }

    /// <summary>The written card could not be ejected: kept for Eject again while its helper can, else closed.</summary>
    void NotEjected(OpenCard open, Exception e)
    {
        var takenOut = e is CardToolException { Code: CardToolException.DiskChanged };
        var canRetry = !open.Client.IsClosed && !takenOut;
        doneWarning = takenOut ? S.TakenOutAfterWrite
            : S.WrittenNotEjected(e is CardToolException { Code: CardToolException.NotEjected } ? null : S.CardError(e), canRetry);
        if (canRetry)
        {
            unejected = open;
        }
        else
        {
            unejected = null;
            CloseOpen(open);
        }
    }

    /// <summary>The done view's Eject again, for a card written and checked that Windows did not eject.</summary>
    async Task EjectAgainAsync()
    {
        if (unejected is not { } open || running is not null) return;
        running = new CancellationTokenSource();
        try
        {
            Build();
            Report(S.StepEject, null);
            await open.Session.EjectAsync();
            App.Log("Card: ejected after writing, on Eject again.");
            unejected = null;
            doneWarning = null;
            CloseOpen(open);
            Show(InfoBarSeverity.Success, S.CardEjected);
        }
        catch (Exception e)
        {
            App.Log("Ejecting the written card failed again", e);
            NotEjected(open, e);
        }
        finally
        {
            EndReport();
            running.Dispose();
            running = null;
            Build();
        }
    }

    /// <summary>Leaves the done view: a written card left un-ejected is closed, so Windows can eject it.</summary>
    void FinishDone()
    {
        if (unejected is { } open)
        {
            unejected = null;
            CloseOpen(open);
        }
        doneWarning = null;
        doneApps = [];
        view = View.Pick;
        Build();
        _ = ListAsync(force: true);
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
            App.Log("Windows could not eject the card", e);
            Show(InfoBarSeverity.Warning, S.CardError(e));
        }
        catch (Exception e)
        {
            App.Log("Ejecting the card failed", e);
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
        Launcher.Flash.StagedSystemImage = null;
        Launcher.Flash.StagedSystemBoardSelection = null;
        open.Dispose();
        open.Session.Editor = null;
        info = null;
        openState = null;
        files = null;
        transferBar.Update(null, immediate: true);
    }
}
