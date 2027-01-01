using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
using Gizlet.Core.Store;
using Gizlet.Launcher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Gizlet.Launcher.Pages;

/// <summary>An open card: its apps, services and system, the changes made to them, and writing them.</summary>
sealed partial class CardPage
{
    OpenCard? card;
    CardOpenState? openState;
    CardInfo? info;

    /// <summary>The open card's changes not written yet: kept in its session, so a page built again takes them up.</summary>
    CardEditor? Editor => card?.Session.Editor;
    bool filesTab;
    CardFiles? files;
    /// <summary>The Files tab's Eject, which follows the card's file operations.</summary>
    Button? filesEject;
    bool filesChecked;
    bool filesWritable;
    /// <summary>Updates the Store offers for the card's packages, by ID.</summary>
    Dictionary<string, StoreUpdate> updates = new(StringComparer.Ordinal);
    readonly HashSet<string> fetching = new(StringComparer.Ordinal);

    /// <summary>Whether the card's apps may be changed: a card-inbox system and a clean, writable filesystem.</summary>
    bool Manageable => card is not null && card.Disk.Boot.Manageable && Writable;

    bool Writable => openState is { Writable: true, State: CardOpenState.Clean or CardOpenState.Recovered };

    HandheldTarget Target => HandheldTarget.Of(info?.Device);

    async Task LoadAsync(OpenCard open)
    {
        var rawInfo = await open.Client.InfoAsync();
        info = open.UserData is { } userData ? rawInfo.WithUserData(userData) : rawInfo;
        open.Session.Editor = CardEditor.For(info, open.Disk.Boot.Features);
        filesChecked = false;
        files = null;
        updates = new(StringComparer.Ordinal);
        _ = CheckUpdatesAsync(open, info);
    }

    /// <param name="failed">After a write that failed or was stopped: its changes and how far it got, so everything it did not make stays pending.</param>
    async Task ReloadAsync((CardEditor Written, CardWriteState State)? failed = null)
    {
        if (card is not { } open) return;
        try
        {
            var rawInfo = await open.Client.InfoAsync();
            var loadedInfo = open.UserData is { } userData ? rawInfo.WithUserData(userData) : rawInfo;
            info = loadedInfo;
            // Changes not written yet stay; the card's own pending ones come from it again otherwise.
            var keep = open.Session.Editor;
            var features = open.Disk.Boot.Features;
            open.Session.Editor = failed is { } write ? CardEditor.AfterFailedWrite(write.Written, loadedInfo, features, write.State)
                : keep is not null && keep.Changed ? CardEditor.Rebase(keep, loadedInfo, features)
                : CardEditor.For(loadedInfo, features);
            SyncActiveCardDefaults(open.Disk, loadedInfo.Device);
            _ = CheckUpdatesAsync(open, loadedInfo);
            // The Files tab shows none of it, once its browser is there: the Apps tab is built from it when chosen.
            if (view == View.Manage && (!filesTab || files is null)) Build();
        }
        catch (Exception e)
        {
            App.Log(e);
        }
    }

    /// <summary>
    /// Asks the Store, on each package's own channel, whether the card's Store packages have updates
    /// for this handheld. Offline, only handheld packages downloaded on this PC count.
    /// </summary>
    async Task CheckUpdatesAsync(OpenCard open, CardInfo card)
    {
        var questions = card.Packages
            .Select(p => (Package: p, Origin: card.OriginFor(p.Id)))
            .Where(x => x.Origin is not null)
            .Select(x => (new StoreInstalled(x.Origin!.Repo, x.Origin.RepositoryId, x.Package.Id, x.Package.Version, x.Origin.UpdateChannel), x.Package.Target ?? HandheldTarget.Gnu))
            .ToList();
        if (questions.Count == 0) return;
        try
        {
            var answers = await Launcher.Store.UpdatesAsync(questions, HandheldTarget.Of(card.Device).Tier);
            var target = HandheldTarget.Of(card.Device);
            var found = answers.Where(a => a.HasUpdate && !a.Downgrade && a.Package is { } package && target.Runs(package.Target) && target.RunsTier(package.Tier))
                .GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            if (this.card != open) return;
            updates = found;
            if (view == View.Manage && running is null) Build();
        }
        catch (Exception e)
        {
            App.Log("Could not check the card's apps for updates", e);
        }
    }

    /// <summary>A newer handheld package for <paramref name="package"/>: the Store's, else one downloaded on this PC.</summary>
    (string Version, CachedPackage? Cached, StoreUpdate? Update)? UpdateFor(CardPackage package)
    {
        if (info?.OriginFor(package.Id) is not { } origin) return null;
        var cached = Launcher.Handhelds.Cache.Find(package.Id);
        if (cached is not null && !string.Equals(cached.Repo, origin.Repo, StringComparison.OrdinalIgnoreCase)) cached = null;
        if (updates.TryGetValue(package.Id, out var update) && update.Version is { } version)
        {
            return (version, cached is not null && cached.Version == version ? cached : null, update);
        }
        // Offline fallback: without Store channel metadata, avoid offering a prerelease cache entry on the stable channel.
        if (cached is not null && origin.UpdateChannel == ReleaseChannel.Stable && GizletVersion.IsPrerelease(cached.Version)) cached = null;
        if (cached is not null && GizletVersion.Compare(cached.Version, package.Version) > 0 && Target.Runs(cached.Target) && Target.RunsTier(cached.Tier))
        {
            return (cached.Version, cached, null);
        }
        return null;
    }

    StackPanel BuildManage()
    {
        var open = card!;
        var tabs = new SelectorBar();
        var appsTab = new SelectorBarItem { Text = S.AppsTab, IsSelected = !filesTab };
        var filesTabItem = new SelectorBarItem { Text = S.FilesTab, IsSelected = filesTab };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(appsTab, "CardAppsTab");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(filesTabItem, "CardFilesTab");
        tabs.Items.Add(appsTab);
        tabs.Items.Add(filesTabItem);
        tabs.SelectionChanged += (_, _) =>
        {
            var wantFiles = tabs.SelectedItem == filesTabItem;
            if (wantFiles == filesTab) return;
            filesTab = wantFiles;
            DispatcherQueue.TryEnqueue(Build);
        };
        var eject = Ui.Button(S.Eject, () => _ = EjectAsync(), "\uF847");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(eject, "CardEject");
        // Not while a file operation runs: it is waited for.
        eject.IsEnabled = running is null && !open.Session.Busy;
        if (filesTab)
        {
            filesEject = eject;
            var foot = WithHint(eject, S.EjectHint);
            // The card's profiles are read again (a page built again before it): said, never an empty pane.
            if (info is null) return Ui.Stack(16, tabs, Ui.Card(Ui.LeadingRow(12, new ProgressRing { IsActive = true, Width = 20, Height = 20 }, Ui.Secondary(S.Loading, "BodyTextBlockStyle")), 20), foot);
            files ??= new CardFiles(open.Session, info.Profiles, info.FreeBytes, Writable && open.Disk.Boot.Manageable, FilesNotice(open), CheckBeforeWriteAsync, FilesChangedAsync, (state, immediate) => transferBar.Update(state, immediate));
            files.Locked = running is not null;
            // The same browser, where it was, when the page is built again: an element has one parent.
            if (files.Parent is Panel previous) previous.Children.Remove(files);
            return Ui.Stack(16, tabs, files, foot);
        }
        var sections = new List<UIElement> { tabs, Summary(open) };
        if (Notices(open) is { } notices) sections.Add(notices);
        sections.Add(SystemSection(open));
        sections.Add(AppsSection());
        if (RuntimesSection() is { } runtimes) sections.Add(runtimes);
        if (FavoritesSection() is { } favorites) sections.Add(favorites);
        sections.Add(ChangesBar(eject));
        return Ui.Stack(16, [.. sections]);
    }

    /// <summary>Why the card's files cannot be changed, at the top of the Files tab; for an older card, with Update system there.</summary>
    CardFiles.Notice? FilesNotice(OpenCard open)
    {
        if (openState?.State == CardOpenState.Interrupted) return new(S.Interrupted);
        if (openState?.State == CardOpenState.Errors) return new(S.FsErrors);
        if (openState is { Writable: false }) return new(S.WriteProtected);
        if (!open.Disk.Boot.Manageable) return new(S.FilesOldCard, S.UpdateSystemEllipsis, () => _ = UpdateOldCardAsync());
        return null;
    }

    /// <summary>
    /// After files were copied in or deleted: the card's info read again, so its free space on the Apps tab
    /// and in the space check follows, and the free bytes for the file browser.
    /// </summary>
    async Task<long?> FilesChangedAsync()
    {
        await ReloadAsync();
        return info?.FreeBytes;
    }

    /// <summary>Before the first file written after opening: a full check, and only browsing when it fails.</summary>
    async Task<bool> CheckBeforeWriteAsync()
    {
        if (card is null) return false;
        if (filesChecked) return filesWritable;
        var check = await card.Client.CheckAsync();
        filesChecked = true;
        filesWritable = check.Ok;
        if (!check.Ok)
        {
            App.Log($"Card: the data partition did not check clean: {string.Join("; ", check.Problems)}");
            Show(InfoBarSeverity.Error, S.FsErrors);
        }
        return filesWritable;
    }

    Border Summary(OpenCard open)
    {
        var facts = new Grid { ColumnSpacing = 24 };
        var installed = info?.UserPackages.Count ?? 0;
        var freeText = info is { UserDataFreeBytes: { } userFree } currentInfo
            ? S.StorageV2FreeSummary(S.Size(userFree), S.Size(currentInfo.FreeBytes))
            : S.Size(info?.FreeBytes ?? 0);
        var systemSummary = info?.Device?.Base ?? S.NotKnown;
        if (info?.Device?.SystemChannel is { Length: > 0 } sysCh)
        {
            systemSummary = $"{systemSummary} · {S.Channel(ReleaseChannels.Parse(sysCh))}";
        }
        (string Label, string Value)[] items =
        [
            (S.HandheldLabel, info?.Device?.Model ?? open.Disk.Boot.Model ?? S.NotKnown),
            (S.SystemLabel, systemSummary),
            (S.InstalledCount, S.Count(installed)),
            (S.FreeSpace, freeText),
        ];
        for (var i = 0; i < items.Length; i++) facts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var cells = new List<StackPanel>(items.Length);
        for (var i = 0; i < items.Length; i++)
        {
            var value = Ui.Strong(items[i].Value, wrap: items[i].Label == S.FreeSpace && info?.UserDataFreeBytes is not null);
            if (items[i].Label == S.FreeSpace) Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(value, "CardFreeSpace");
            var cell = Ui.Stack(2, Ui.Secondary(items[i].Label), value);
            Grid.SetColumn(cell, i);
            facts.Children.Add(cell);
            cells.Add(cell);
        }
        bool? twoByTwo = null;
        facts.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var narrow = args.NewSize.Width < 560;
            if (twoByTwo == narrow) return;
            twoByTwo = narrow;
            var cols = narrow ? 2 : items.Length;
            facts.ColumnDefinitions.Clear();
            for (var i = 0; i < cols; i++) facts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < cells.Count; i++)
            {
                Grid.SetRow(cells[i], narrow ? i / 2 : 0);
                Grid.SetColumn(cells[i], narrow ? i % 2 : i);
            }
            facts.RowSpacing = narrow ? 12 : 0;
        };
        var panel = Ui.Stack(12, Ui.Strong(open.Disk.Title), facts);
        if (Results() is { } results) panel.Children.Add(results);
        return Ui.Card(panel);
    }

    /// <summary>The last plan's results as the handheld wrote them, or that it waits for the handheld.</summary>
    FrameworkElement? Results()
    {
        if (info?.Results is { } results && results.Results.Count > 0)
        {
            var lines = Ui.Stack(2, Ui.Text(S.LastChanges(results.DoneCount, results.RejectedCount, results.DeferredCount)));
            foreach (var failed in results.Results.Where(r => r.Status != CardResult.Done))
            {
                var name = failed.Op == PlanChange.System ? $"{S.BoardName("")} {failed.Tag}" : $"{NameOf(failed.Id)} {failed.Version}".TrimEnd();
                var when = results.Finished ?? results.Started;
                lines.Children.Add(Ui.Secondary(S.Reason(name, S.ResultCode(failed.Code)) + (when is { } at ? $" · {S.RanAt(at)}" : "")));
            }
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(lines);
            if (results.RejectedCount > 0)
            {
                var badge = Ui.Badge(S.FailedCount(results.RejectedCount));
                Grid.SetColumn(badge, 1);
                row.Children.Add(badge);
            }
            return row;
        }
        if (Editor?.Existing is not null) return Ui.Secondary(S.ChangesWaiting, "BodyTextBlockStyle");
        return null;
    }

    string NameOf(string? id) => info?.Packages.FirstOrDefault(p => p.Id == id)?.NameIn(S.Language)
        ?? Launcher.Settings.StoreFavorites.GetValueOrDefault(id ?? "")?.NameIn(S.Language) ?? id ?? "";

    StackPanel? Notices(OpenCard open)
    {
        var panel = new StackPanel { Spacing = 8 };
        void Add(InfoBarSeverity severity, string message) =>
            panel.Children.Add(new InfoBar { Severity = severity, Message = message, IsOpen = true, IsClosable = false });
        if (Editor is { Blocked: true }) Add(InfoBarSeverity.Warning, S.PlanUnreadable);
        if (Editor is { NeedsInboxUpgrade: true }) Add(InfoBarSeverity.Warning, S.CardInboxUpgradeRequired);
        if (openState?.State == CardOpenState.Interrupted) Add(InfoBarSeverity.Warning, S.Interrupted);
        else if (openState?.State == CardOpenState.Errors) Add(InfoBarSeverity.Error, S.FsErrors);
        else if (openState is { Writable: false }) Add(InfoBarSeverity.Warning, S.WriteProtected);
        else if (!open.Disk.Boot.Manageable) Add(InfoBarSeverity.Informational, S.OldCard);
        // Services and the system wait on the card for the handheld; app changes an earlier write left there are offered in the changes bar.
        if (Manageable && Editor is { Existing: not null, Summary.OnCard: > 0 } && info?.Results?.Plan != Editor.Existing.Id) Add(InfoBarSeverity.Informational, S.PendingOnCard);
        if (open.Disk.Boot.HasStorageV2 && open.Disk.Disk.HasUserDataVolume) Add(InfoBarSeverity.Informational, S.CardStorageV2Notice);
        return panel.Children.Count > 0 ? panel : null;
    }

    StackPanel SystemSection(OpenCard open)
    {
        var current = info?.Device?.Base;
        var key = ImageKey();
        var board = key?.Board;
        var channel = key?.Channel ?? SelectedChannel;
        var image = Launcher.Flash.ActiveImage();
        var pending = Editor?.System;
        var stagedImage = pending is { Directory: not null } ? Launcher.Flash.StagedSystemImage : null;
        // The newest release downloading for the selected OS image track, offered already: Update system waits for it and says so.
        var coming = Launcher.Flash.CardImages.Work(key) is { Kind: not CardImageWorkKind.Checking, Tag: { } comingTag } ? comingTag : null;
        // A system update the card's plan holds, whether or not this PC has that release: shown, undone, and
        // put back as it is, kept in the inbox.
        var onCard = open.Disk.Boot.Manageable ? Editor?.CardSystem : null;
        var cardChannel = CardCurrentChannel(info?.Device);
        string title, detail;
        UIElement? action = null;
        Border? tag = null;
        Border? systemOnCard = null;
        string? targetTagForSwitch = null;
        if ((image is not null || coming is not null) && !open.Disk.Boot.Manageable)
        {
            var displayBoard = board ?? image?.Key.Board ?? "";
            var displayChannel = key?.Channel ?? image?.Key.Channel ?? SelectedChannel;
            var to = coming ?? image!.Value.Image.Tag!;
            targetTagForSwitch = to;
            title = S.SystemUpgrade(current ?? S.NotKnown, to, displayBoard, displayChannel);
            detail = coming is null ? S.SystemKeeps : S.Downloading;
            // An older system: updated at once, then its apps can be changed in this same opening.
            var update = Ui.Button(S.UpdateSystemEllipsis, () => _ = UpdateOldCardAsync(), accent: true);
            update.IsEnabled = running is null && Writable && !open.Session.Busy;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(update, "CardSystem");
            action = update;
        }
        // A pending update always shows, with Undo, even when the image it came from cannot be found now.
        else if (open.Disk.Boot.Manageable && (image is not null || coming is not null || onCard is not null || pending is not null))
        {
            var to = pending?.Tag ?? coming ?? image?.Image.Tag ?? onCard!.Tag;
            var displayBoard = pending is not null ? (stagedImage?.Key.Board ?? "") : (board ?? image?.Key.Board ?? "");
            var displayChannel = pending is not null
                ? (stagedImage?.Key.Channel ?? ReleaseChannels.Of(to))
                : (key?.Channel ?? image?.Key.Channel ?? ReleaseChannels.Of(to));
            targetTagForSwitch = to;
            title = S.SystemUpgrade(current ?? S.NotKnown, to, displayBoard, displayChannel);
            var stagedBoardName = pending is { Directory: not null } ? BoardDisplayName(activeCatalog, Launcher.Flash.StagedSystemBoardSelection) : null;
            detail = pending is not null
                ? (pending.Directory is null ? S.KeepsData : stagedBoardName is not null ? $"{S.SystemKeeps} · {stagedBoardName}" : S.SystemKeeps)
                : coming is not null ? S.Downloading
                : image is null && onCard is not null ? S.SystemOnCard : S.SystemKeeps;
            // Written to the card already, waiting for the handheld: outlined, not as a change made here.
            if (pending is { Directory: null })
            {
                systemOnCard = Ui.OutlinedBadge(S.OnCardSystem);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(systemOnCard, "CardOnCard:system");
            }
            else if (pending is not null) tag = Ui.Badge(S.WillUpdateSystem, accent: true);
            var toggle = Ui.Button(pending is not null ? S.Undo : S.UpdateSystem, () => _ = ToggleSystemAsync(open));
            if (pending is { Directory: null }) ToolTipService.SetToolTip(toggle, S.UndoOnCardTip);
            // Offered whenever there is a system to go to: asked when it cannot start, it says why.
            toggle.IsEnabled = running is null && Manageable;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(toggle, "CardSystem");
            action = toggle;
        }
        else
        {
            title = $"{S.BoardChannelName(board ?? "", channel)} {current ?? ""}".TrimEnd();
            detail = S.SystemNoImage(board, channel);
        }
        var row = Item(Ui.AppIcon(null, "#1D1D1F", "g", 40), title, detail, tag, action is null ? [] : [action], onCard: systemOnCard);
        var content = Ui.Stack(12, row);
        if (pending is null)
        {
            var pickerEnabled = running is null && (open.Disk.Boot.Manageable ? Manageable : Writable && !open.Session.Busy);
            if (BuildOsImagePicker(pickerEnabled, "CardBoard") is { } osPicker)
            {
                content.Children.Add(osPicker);
                content.Children.Add(BuildChannelPicker(pickerEnabled, "CardManageChannel", board));
            }
            if (BuildMemoryVariantWarning(open.Disk, board) is { } mismatchWarning) content.Children.Add(mismatchWarning);
            if (cardChannel is { } fromCh && targetTagForSwitch is not null && ReleaseChannels.Of(targetTagForSwitch) is var toCh && toCh != fromCh)
            {
                content.Children.Add(Looks.Notice(S.UpdateChannelSwitchNote(fromCh, toCh), toCh == ReleaseChannel.Dev ? Looks.Tone.Caution : Looks.Tone.Success));
            }
            if (BuildImageStartBoardPanel(pickerEnabled, "CardManageStartBoard", forUpdate: true) is { } dtbPicker) content.Children.Add(dtbPicker);
        }
        else if (cardChannel is { } pendingFromCh && targetTagForSwitch is not null && ReleaseChannels.Of(targetTagForSwitch) is var pendingToCh && pendingToCh != pendingFromCh)
        {
            content.Children.Add(Looks.Notice(S.UpdateChannelSwitchNote(pendingFromCh, pendingToCh), pendingToCh == ReleaseChannel.Dev ? Looks.Tone.Caution : Looks.Tone.Success));
        }
        // The newest being looked for or downloaded, with its progress, or why it could not be had, with Try again.
        if (ImageStatusView(key, showCurrent: false) is { } imageStatus) content.Children.Add(imageStatus);
        return Ui.Stack(8, Ui.Subtitle(S.SystemLabel), Ui.Card(content, 12));
    }

    /// <summary>
    /// The System row's Update system, or its Undo: writes the selected OS image track and Start board with its
    /// release's Runtime and Launcher (downloaded first when they are not here); when no local image is
    /// present, puts back a system update already on the card.
    /// </summary>
    async Task ToggleSystemAsync(OpenCard open)
    {
        if (Editor is not { } edit || card != open) return;
        if (edit.System is not null)
        {
            edit.SetSystem(null);
            Launcher.Flash.StagedSystemImage = null;
            Launcher.Flash.StagedSystemBoardSelection = null;
            Build();
            return;
        }
        App.Log($"Card: Update system requested for the open disk {open.Disk.Disk.Number}.");
        var activeKey = ImageKey();
        if (Launcher.Flash.CardImages.Work(activeKey) is not null)
        {
            Refuse(SystemUpdateRefusal.ImageComing, open.Disk);
            return;
        }
        var image = Launcher.Flash.ActiveImage();
        var onCard = edit.CardSystem;
        if (image is { } found)
        {
            var dir = Launcher.Flash.Images.CachedSystem(found.Key.Board, found.Key.Channel, found.Image.Tag!);
            if (dir is null)
            {
                await Launcher.Flash.DownloadSystemAsync(found.Key);
                dir = Launcher.Flash.Images.CachedSystem(found.Key.Board, found.Key.Channel, found.Image.Tag!);
            }
            if (card != open || Editor != edit) return;
            if (dir is null)
            {
                Refuse(SystemUpdateRefusal.NoSystemFiles, open.Disk);
                return;
            }
            var catalog = await ResolveCatalogForImageAsync(found.Image.Path, CancellationToken.None);
            if (card != open || Editor != edit) return;
            var targetKey = activeKey ?? found.Key;
            var selection = catalog?.ResolveUpdateSelection(UpdateSelectedDtb);
            if (CardCurrentChannel(info?.Device) is { } fromCh
                && ReleaseChannels.Of(found.Image.Tag!) is var toCh
                && toCh != fromCh)
            {
                var body = $"{S.UpdateCardBodyWithTarget(DescribeTargetImage(targetKey.Board, targetKey.Channel, found.Image.Tag!, catalog, selection))}\n\n{S.UpdateChannelSwitchNote(fromCh, toCh)}";
                if (!await Ui.ConfirmAsync(XamlRoot, S.SwitchChannelConfirmTitle(toCh), body, S.Update) || card != open || Editor != edit) return;
            }
            Launcher.Flash.StagedSystemImage = (targetKey, found.Image);
            Launcher.Flash.StagedSystemBoardSelection = selection;
            edit.SetSystem(new SystemSource(found.Image.Tag!, dir, OsImages.FolderBytes(dir)));
            Build();
            return;
        }
        if (onCard is not null)
        {
            Launcher.Flash.StagedSystemImage = null;
            Launcher.Flash.StagedSystemBoardSelection = null;
            edit.SetSystem(onCard);
            Build();
            return;
        }
        Refuse(SystemRefusal(opened: true, needsSystemFiles: true) ?? SystemUpdateRefusal.NoImage, open.Disk);
    }

    /// <summary>One row: an icon, a name and what it is, a pending-change tag and its buttons.</summary>
    /// <param name="onCard">A change already written to the card, waiting for the handheld: under the name and detail.</param>
    static Grid Item(FrameworkElement icon, string title, string detail, Border? tag, UIElement[] actions, bool dim = false, Border? onCard = null)
    {
        var grid = new Grid { ColumnSpacing = 16, Opacity = dim ? 0.55 : 1 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);
        UIElement name = tag is not null ? Ui.InlineTitle(Ui.Strong(title, wrap: false), tag) : Ui.Strong(title, wrap: false);
        var text = Ui.Stack(2, name, Ui.Secondary(detail, wrap: false));
        if (onCard is not null)
        {
            onCard.Margin = new Thickness(0, 4, 0, 0);
            text.Children.Add(onCard);
        }
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var buttons = Ui.Row(8, actions);
        buttons.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);
        return grid;
    }

    static string Kind(string kind, string? category) => kind == "service" ? S.Service : kind == "runtime" ? S.RuntimeKind : category == "game" ? S.Game : S.App;

    /// <summary><c>owner/repo</c> for a GitHub gizlet; a hosted one's whole <c>gizlet.io/…</c> key.</summary>
    static string RepoName(string repo) => RepoKey.TryParse(repo, out var key) ? key.Display : repo;

    StackPanel AppsSection()
    {
        var list = new StackPanel { Spacing = 4 };
        var packages = info?.UserPackages ?? [];
        if (packages.Count == 0) list.Children.Add(Ui.Card(Ui.Secondary(S.NoCardApps, "BodyTextBlockStyle"), 16));
        foreach (var package in packages)
        {
            var name = package.NameIn(S.Language);
            var origin = info!.OriginFor(package.Id);
            var update = UpdateFor(package);
            var pending = Editor?.PendingFor(package.Id) ?? Pending.None;
            var parts = new List<string> { package.Version, Kind(package.Kind, package.Category), origin is null ? S.FromFile : RepoName(origin.Repo) };
            if (package.InstalledAssets is { Count: > 0 } instDlcs) parts.Add(S.InstalledDlcsCount(instDlcs.Count));
            if (update is { } u && pending != Pending.Update) parts.Add(S.NewVersion(u.Version));
            var (tag, onCard) = PendingTags(package.Id, pending);
            var actions = new List<UIElement>();
            if (Manageable)
            {
                if (fetching.Contains(package.Id)) actions.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20 });
                if (pending != Pending.None) actions.Add(UndoAction(package.Id));
                else
                {
                    if (update is { } offer && !fetching.Contains(package.Id)) actions.Add(Action(S.Update, $"CardUpdate:{package.Id}", () => _ = UpdateAsync(package, offer)));
                    actions.Add(Action(S.Uninstall, $"CardUninstall:{package.Id}", () => Uninstall(package.Id)));
                }
            }
            var icon = Ui.DevMarked(Ui.AppIcon(null, package.Color, name, 40), origin?.UpdateChannel == ReleaseChannel.Dev);
            list.Children.Add(Ui.Card(Item(icon, name, string.Join(" · ", parts), tag, [.. actions], dim: !Manageable, onCard), 12));
        }
        return Ui.Stack(8, Ui.Subtitle(S.CardApps), list);
    }

    StackPanel? RuntimesSection()
    {
        var runtimes = info?.RuntimePackages ?? [];
        if (runtimes.Count == 0) return null;
        var list = new StackPanel { Spacing = 4 };
        foreach (var runtime in runtimes)
        {
            var name = runtime.NameIn(S.Language);
            var origin = info!.OriginFor(runtime.Id);
            var update = UpdateFor(runtime);
            var pending = Editor?.PendingFor(runtime.Id) ?? Pending.None;
            var parts = new List<string> { runtime.Version, S.RuntimeKind, origin is null ? S.FromFile : RepoName(origin.Repo) };
            if (runtime.Dependents.Count > 0) parts.Add(S.UsedByApps(runtime.Dependents.Count));
            if (update is { } u && pending != Pending.Update) parts.Add(S.NewVersion(u.Version));
            var (tag, onCard) = PendingTags(runtime.Id, pending);
            var actions = new List<UIElement>();
            if (Manageable)
            {
                if (fetching.Contains(runtime.Id)) actions.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20 });
                if (pending != Pending.None) actions.Add(UndoAction(runtime.Id));
                else
                {
                    if (update is { } offer && !fetching.Contains(runtime.Id)) actions.Add(Action(S.Update, $"CardUpdate:{runtime.Id}", () => _ = UpdateAsync(runtime, offer)));
                    var uninstall = Action(S.Uninstall, $"CardUninstall:{runtime.Id}", () => Uninstall(runtime.Id));
                    if (runtime.Dependents.Count > 0) uninstall.IsEnabled = false;
                    actions.Add(uninstall);
                }
            }
            var icon = Ui.DevMarked(Ui.AppIcon(null, runtime.Color, name, 40), origin?.UpdateChannel == ReleaseChannel.Dev);
            list.Children.Add(Ui.Card(Item(icon, name, string.Join(" · ", parts), tag, [.. actions], dim: !Manageable, onCard), 12));
        }
        return Ui.Stack(8, Ui.Subtitle(S.SharedRuntimes), list);
    }

    /// <summary>
    /// The tags of the change pending for <paramref name="id"/>: a change the next write makes (made on this PC,
    /// or an app change an earlier write left on the card) is filled, in the accent colour, beside the name; a
    /// service change already written to the card, waiting for the handheld, is outlined under the row
    /// (<see cref="CardEditor.OnCard"/>).
    /// </summary>
    (Border? Tag, Border? OnCard) PendingTags(string id, Pending pending)
    {
        if (pending == Pending.None || Editor is not { } edit) return (null, null);
        var version = edit.InstallOf(id)?.Change.Version ?? "";
        if (edit.OnCard(id))
        {
            var badge = Ui.OutlinedBadge(pending switch { Pending.Uninstall => S.OnCardUninstall, Pending.Update => S.OnCardUpdate(version), _ => S.OnCardInstall });
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(badge, $"CardOnCard:{id}");
            return (null, badge);
        }
        return (pending switch
        {
            Pending.Uninstall => Ui.Badge(S.WillUninstall, accent: true),
            Pending.Update => Ui.Badge(S.WillUpdate(version), accent: true),
            _ => Ui.Badge(S.WillInstall, accent: true),
        }, null);
    }

    /// <summary>Undo for a pending change; for one already on the card, it says the change goes off the card when changes are written.</summary>
    Button UndoAction(string id)
    {
        var undo = Action(S.Undo, $"CardUndo:{id}", () => Undo(id));
        if (Editor is { } edit && (edit.OnCard(id) || edit.Waiting(id))) ToolTipService.SetToolTip(undo, S.UndoOnCardTip);
        return undo;
    }

    Button Action(string text, string id, Action click)
    {
        var button = Ui.Button(text, click);
        button.IsEnabled = running is null;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    void Undo(string id)
    {
        Editor?.Undo(id);
        Build();
    }

    void Uninstall(string id)
    {
        Editor?.Uninstall(id);
        Build();
    }

    /// <summary>The favorites of the current profile that may go on a handheld card.</summary>
    IEnumerable<(string Id, string Name, string Kind, string? Category, string? Color, bool FullOnly, bool Handheld)> Favorites()
    {
        foreach (var id in Launcher.Settings.Favorites)
        {
            if (Launcher.Settings.StoreFavorites.TryGetValue(id, out var favorite))
            {
                if (favorite.Kind == "runtime") continue;
                yield return (id, favorite.NameIn(S.Language), favorite.Kind, favorite.Category, favorite.Color, favorite.FullOnly, favorite.Handheld);
            }
            else if (Launcher.Library.Find(id) is { Origin: not null } app)
            {
                yield return (id, app.Manifest.NameIn(S.Language), "app", null, app.Manifest.Color, false, true);
            }
        }
    }

    StackPanel? FavoritesSection()
    {
        if (!Manageable) return null;
        var list = new StackPanel { Spacing = 4 };
        var target = Target;
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var favorite in Favorites().Where(f => !(info?.Packages.Any(p => p.Id == f.Id) ?? false)))
        {
            if (!favorite.Handheld) continue;
            var hh = Launcher.Handhelds.For(favorite.Id);
            var (state, error, cached) = (hh.Status, hh.Error, hh.Package);
            var pending = Editor?.PendingFor(favorite.Id) ?? Pending.None;
            // Its row shows its install only with a package of this PC it can take; otherwise it is listed below.
            if (pending == Pending.Install && (cached is null || !target.Runs(cached.Target) || !target.RunsTier(cached.Tier))) continue;
            shown.Add(favorite.Id);
            var icon = Ui.AppIcon(null, cached?.Color ?? favorite.Color, favorite.Name, 40);
            string detail;
            var (tag, onCard) = PendingTags(favorite.Id, pending);
            var actions = new List<UIElement>();
            var dim = false;
            if (cached is not null && !target.Runs(cached.Target))
            {
                detail = S.NotForThisHandheld;
                tag = Ui.Badge(S.CannotInstallHere);
                dim = true;
            }
            else if ((cached is not null && !target.RunsTier(cached.Tier)) || (cached is null && favorite.FullOnly && target.Tier != "full"))
            {
                detail = S.NeedsFull;
                tag = Ui.Badge(S.CannotInstallHere);
                dim = true;
            }
            else if (cached is not null)
            {
                if (cached.IsRuntime) continue;
                var breakdown = BreakdownFor(cached);
                var sizeText = breakdown.HasMissingRuntimes
                    ? S.WriteBreakdown(breakdown.AppBytes, breakdown.RuntimeBytes, breakdown.RuntimeCount, breakdown.UnknownRuntimeCount)
                    : S.Size(breakdown.AppBytes);
                detail = string.Join(" · ", cached.Version, Kind(cached.Kind, cached.Category), sizeText);
                if (pending == Pending.Install) actions.Add(UndoAction(favorite.Id));
                else if (fetching.Contains(favorite.Id)) actions.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20 });
                else actions.Add(Action(S.Get, $"CardInstall:{favorite.Id}", () => _ = AddFavoriteAsync(cached)));
            }
            else if (state == Handhelds.Status.Downloading)
            {
                detail = S.HandheldCompactProgress(hh.Progress);
                actions.Add(new ProgressRing { IsActive = true, Width = 20, Height = 20 });
            }
            else if (state == Handhelds.Status.NoPackage)
            {
                detail = S.NoHandheldVersion;
                dim = true;
            }
            else if (state == Handhelds.Status.Cancelled)
            {
                detail = S.HandheldCancelled;
                dim = true;
            }
            else
            {
                detail = error is null ? S.OfflineNotDownloaded : S.HandheldFailed(error);
                tag = Ui.Badge(S.DownloadsWhenOnline);
                dim = true;
            }
            list.Children.Add(Ui.Card(Item(icon, cached?.NameIn(S.Language) ?? favorite.Name, detail, tag, [.. actions], dim, onCard), 12));
        }
        // Every other new install pending: added from a file, staged on an earlier visit, by another profile
        // or another PC. Each can be undone.
        foreach (var install in Editor?.Installs.Where(i => !shown.Contains(i.Id) && !(info?.Packages.Any(p => p.Id == i.Id) ?? false)) ?? [])
        {
            var name = install.InInbox ? NameOf(install.Id) : install.Name;
            // One already on the card says so under its row.
            var source = install.InInbox || install.Change.IsStore ? null : S.FromFile;
            var (installTag, installOnCard) = PendingTags(install.Id, Editor!.PendingFor(install.Id));
            var detail = string.Join(" · ", new[] { install.Change.Version, install.Change.Kind == "service" ? S.Service : install.Change.Kind == "runtime" ? S.RuntimeKind : S.App, S.Size(install.AddedInboxBytes > 0 ? install.AddedInboxBytes : install.Change.Size), source }.OfType<string>());
            list.Children.Add(Ui.Card(Item(Ui.AppIcon(null, null, name, 40), name, detail,
                installTag, [UndoAction(install.Id)], onCard: installOnCard), 12));
        }
        if (list.Children.Count == 0) list.Children.Add(Ui.Card(Ui.Secondary(S.NoFavoritesForCard, "BodyTextBlockStyle"), 16));
        var openFile = Ui.Button(S.OpenGzl, () => _ = OpenPackageAsync(), "\uE8E5");
        openFile.IsEnabled = running is null;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(openFile, "CardOpenGzl");
        return Ui.Stack(8, Ui.Subtitle(S.AddFromFavorites), list, Ui.Row(8, openFile));
    }

    RuntimeResolver.WriteSizeBreakdown BreakdownFor(CachedPackage cached)
    {
        var edit = Editor;
        return RuntimeResolver.ComputeBreakdown(
            [cached],
            Launcher.Handhelds.Cache,
            Target,
            onCard: (spec, minVersion) =>
                info?.FindRuntime(spec, minVersion) is { } installedRuntime && edit?.PendingFor(installedRuntime.Id) != Pending.Uninstall
                    ? installedRuntime.RuntimeDependencies
                    : null,
            staged: edit is null ? null : (spec, minVersion) => edit.Installs.FirstOrDefault(i => i.MatchesRuntime(spec, minVersion)),
            language: S.Language);
    }

    Task<IReadOnlyList<InstallSource>> ResolveCardRuntimesAsync(IReadOnlyList<string> specs, List<StoreRuntimePackage>? offers, OpenCard open, CardEditor edit)
    {
        if (specs.Count == 0 && (offers?.Count ?? 0) == 0) return Task.FromResult<IReadOnlyList<InstallSource>>([]);
        var target = Target;
        return RuntimeResolver.ResolveAsync(
            specs,
            offers,
            Launcher.Handhelds.Cache,
            target,
            onCard: (spec, minVersion) =>
                open == card && info?.FindRuntime(spec, minVersion) is { } installedRuntime && edit.PendingFor(installedRuntime.Id) != Pending.Uninstall
                    ? installedRuntime.RuntimeDependencies
                    : null,
            staged: (spec, minVersion) => edit.Installs.FirstOrDefault(i => i.MatchesRuntime(spec, minVersion)),
            fetch: (spec, offer, t, ct) => Launcher.Handhelds.EnsureRuntimeAsync(spec, offer, t, ct),
            language: S.Language);
    }

    async Task AddFavoriteAsync(CachedPackage cached)
    {
        if (card is not { } open || Editor is not { } edit || !fetching.Add(cached.Id)) return;
        Build();
        var name = cached.NameIn(S.Language);
        try
        {
            if (cached.IsService)
            {
                if (!await ConfirmServiceAsync(name, Unprivileged, cached.Capabilities)) return;
                Launcher.Flash.Consent.Confirm(cached.Sha256);
            }
            if (card != open || Editor != edit) return;
            var specs = cached.RuntimeDeps
                ?? (await Task.Run(() => HandheldPackage.Read(cached.Path, Target))).RuntimeDependencies.ToList();
            var runtimes = await ResolveCardRuntimesAsync(specs, cached.Runtimes, open, edit);
            if (card != open || Editor != edit) return;
            var installSource = cached.Source(favorite: true, S.Language);
            if (info is not null) installSource = installSource.WithCardReuse(info);
            edit.Install(installSource, runtimes);
        }
        catch (Exception e)
        {
            if (card == open) Show(InfoBarSeverity.Error, S.RuntimeRequired(name, S.Error(e)));
        }
        finally
        {
            fetching.Remove(cached.Id);
            Build();
        }
    }

    /// <summary>
    /// Reads each package again from its own file, as the handheld checks it: one that is a background
    /// service and was not confirmed as one (nor is one on the card already, <paramref name="onCard"/>) is
    /// confirmed now, or <paramref name="drop"/> leaves it out. The handheld does not ask again for a service
    /// put in its inbox. Returns what was read of those kept: their kind decides where each goes.
    /// <paramref name="unprivileged"/> is whether the card's system runs services without root (false for a
    /// new card, whose system has not said yet).
    /// </summary>
    async Task<IReadOnlyList<(T Item, HandheldPackageInfo Package)>> ConsentAsync<T>(IReadOnlyList<T> items, Func<T, string> path, HandheldTarget target, bool unprivileged,
        Action<T> drop, CancellationToken token, Func<T, bool>? onCard = null)
    {
        var read = await Task.Run(() => ServiceConsent.Read(items, path, target, token), token);
        var kept = new List<(T, HandheldPackageInfo)>();
        foreach (var (item, package) in read)
        {
            if (package.Kind == "service" && !Launcher.Flash.Consent.IsConfirmed(package.Sha256) && onCard?.Invoke(item) != true)
            {
                App.Log($"Card: {package.Id} {package.Version} is a service that was not confirmed as one.");
                if (await ConfirmServiceAsync(package.NameIn(S.Language), unprivileged, package.Capabilities)) Launcher.Flash.Consent.Confirm(package.Sha256);
                else
                {
                    drop(item);
                    continue;
                }
            }
            kept.Add((item, package));
        }
        return kept;
    }

    /// <summary>Whether the open card's system runs services without root (<c>device/info.json</c>).</summary>
    bool Unprivileged => info?.Device?.Unprivileged == true;

    /// <summary>
    /// Asks to confirm a service: on a system that runs services without root (<paramref name="unprivileged"/>),
    /// with the <paramref name="capabilities"/> it declares; otherwise, or when they are not known, as running as root.
    /// </summary>
    async Task<bool> ConfirmServiceAsync(string name, bool unprivileged, IReadOnlyList<string>? capabilities)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = S.ServiceTitle(name),
            Content = Ui.Stack(12, Ui.Text(S.ServiceBody(unprivileged, capabilities)), Ui.Secondary(S.ServiceNote, "BodyTextBlockStyle")),
            PrimaryButtonText = S.AddToChanges,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>A local .gzl, checked as the handheld checks it before it goes into the changes.</summary>
    async Task OpenPackageAsync()
    {
        var picker = new FileOpenPicker(Window.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add(".gzl");
        var file = await picker.PickSingleFileAsync();
        if (file?.Path is not { Length: > 0 } path) return;
        if (card is not { } open || Editor is not { } edit) return;
        try
        {
            var target = Target;
            var package = await Task.Run(() => HandheldPackage.ReadWithAssets(path, assets: null, target, resolveSiblingAssets: true));
            if (card != open || Editor != edit) return;
            var name = package.NameIn(S.Language);
            if (package.Kind == "service")
            {
                if (!await ConfirmServiceAsync(name, Unprivileged, package.Capabilities)) return;
                Launcher.Flash.Consent.Confirm(package.Sha256);
            }
            if (card != open || Editor != edit) return;
            IReadOnlyList<InstallSource> runtimes = [];
            if (package.RuntimeDependencies.Count > 0)
            {
                fetching.Add(package.Id);
                Build();
                try
                {
                    runtimes = await ResolveCardRuntimesAsync(package.RuntimeDependencies, null, open, edit);
                }
                catch (Exception e)
                {
                    if (card == open) Show(InfoBarSeverity.Error, S.RuntimeRequired(name, S.Error(e)));
                    return;
                }
                finally
                {
                    fetching.Remove(package.Id);
                    Build();
                }
            }
            if (card != open || Editor != edit) return;
            var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
            // Only transfer hosted (.gzla) packs actually present beside the .gzl; NEVER copy local disk directories.
            var hostedOnDisk = package.Assets
                .Where(a => a.Download && File.Exists(Path.Combine(folder, Core.Packages.PackageManifest.AssetFileName(package.Id, a.Name))))
                .ToList();
            var inboxAssets = hostedOnDisk.Select(a =>
                new InboxAsset(a.Name, a.Mount, a.Size, a.Sha256, File: Core.Packages.PackageManifest.AssetFileName(package.Id, a.Name), Reuse: false)).ToList();
            var installAssets = hostedOnDisk.Select(a =>
                new InstallAsset(a.Name, a.Mount, a.Size, a.Sha256,
                    Source: Path.Combine(folder, Core.Packages.PackageManifest.AssetFileName(package.Id, a.Name)),
                    UnpackedBytes: package.AssetUnpackedBytes.GetValueOrDefault(a.Name, a.Size))).ToList();
            var change = new PlanChange
            {
                Op = PlanChange.Install,
                File = package.File,
                Id = package.Id,
                Version = package.Version,
                Kind = package.Kind,
                Size = package.Size,
                Sha256 = package.Sha256,
                Assets = inboxAssets,
            };
            var installSource = new InstallSource(change, path, Math.Max(package.UnpackedBytes, package.Size), name)
            {
                Assets = installAssets,
            };
            if (info is not null) installSource = installSource.WithCardReuse(info);
            edit.Install(installSource, runtimes);
            Build();
        }
        catch (Exception e)
        {
            Show(InfoBarSeverity.Error, S.PackageRefused(S.Error(e)));
        }
    }

    /// <summary>Puts a newer package of an installed app into the changes, downloading it when it is not on this PC.</summary>
    /// <remarks>
    /// An update that turns an app into a background service is confirmed as a service install is. The
    /// download is bound to the card it was asked for: when that card is no longer open, it is dropped.
    /// </remarks>
    async Task UpdateAsync(CardPackage package, (string Version, CachedPackage? Cached, StoreUpdate? Update) offer)
    {
        if (card is not { } open || Editor is null || info?.OriginFor(package.Id) is not { } origin) return;
        if (!fetching.Add(package.Id)) return;
        Build();
        var channel = origin.UpdateChannel.Name();
        var wasService = package.Kind == "service";
        var target = Target;
        string? file = null;
        var downloadedAssetFiles = new List<string>();
        var kept = false;
        try
        {
            var storePackage = offer.Update?.Package;
            if (offer.Cached is null && storePackage is null) return;

            // Resolve optional hosted DLC selections BEFORE branching into cached vs uncached updates
            // so updating a starred cached app preserves or lets the user select optional DLCs.
            // NEVER copy download=false local disk directories onto the TF card.
            HashSet<string>? selectedOptional = null;
            if (storePackage is { OptionalHostedAssets.Count: > 0 })
            {
                var preselected = storePackage.OptionalHostedAssets
                    .Where(a => package.IsHostedAssetInstalled(a.Name))
                    .Select(a => a.Name)
                    .ToHashSet(StringComparer.Ordinal);
                selectedOptional = await AppAssetsSection.SelectOptionalDlcsAsync(
                    XamlRoot,
                    package.NameIn(S.Language),
                    storePackage.OptionalHostedAssets,
                    hasLocalAssets: storePackage.LocalAssets.Count > 0,
                    preselected);
                if (selectedOptional is null || card != open || Editor is null) return;
            }

            var folder = Path.Combine(Launcher.Layout.Downloads, "card");
            if (offer.Cached is { } cached)
            {
                var name = package.NameIn(S.Language);
                if (cached.IsService && !wasService)
                {
                    if (!await ConfirmServiceAsync(name, Unprivileged, cached.Capabilities) || card != open || Editor is null) return;
                    Launcher.Flash.Consent.Confirm(cached.Sha256);
                }
                if (card != open || Editor is not { } edit) return;

                if (storePackage is { OptionalHostedAssets.Count: > 0 })
                {
                    var selectedCachedStoreAssets = storePackage.Assets
                        .Where(a => a.Download && (a.Required || (selectedOptional?.Contains(a.Name) == true)))
                        .ToList();
                    var (checkedCached, cachedInboxAssets, cachedInstallAssets) = await ResolveCardSplitPackageAsync(
                        cached.Path,
                        package.Id,
                        selectedCachedStoreAssets,
                        target,
                        folder,
                        downloadedAssetFiles);
                    if (checkedCached.Id != package.Id) throw new GizletException(GizletError.HandheldBadId, checkedCached.Id);
                    if (card != open || Editor != edit) return;
                    var cachedRuntimeOffers = offer.Update?.Runtimes is { Count: > 0 } updRuntimes ? updRuntimes : cached.Runtimes;
                    var cachedRuntimes = await ResolveCardRuntimesAsync(checkedCached.RuntimeDependencies, cachedRuntimeOffers, open, edit);
                    if (card != open || Editor != edit) return;
                    var cachedPlanChange = new PlanChange
                    {
                        Op = PlanChange.Install,
                        File = checkedCached.File,
                        Id = checkedCached.Id,
                        Version = checkedCached.Version,
                        Kind = checkedCached.Kind,
                        Size = checkedCached.Size,
                        Sha256 = checkedCached.Sha256,
                        Repo = origin.Repo,
                        RepositoryId = cached.RepositoryId ?? offer.Update?.RepositoryId ?? origin.RepositoryId,
                        Channel = channel,
                        Assets = cachedInboxAssets,
                    };
                    var cachedUpdatedSource = new InstallSource(cachedPlanChange, cached.Path, Math.Max(checkedCached.UnpackedBytes, checkedCached.Size), name)
                    {
                        Assets = cachedInstallAssets,
                        StoreAssets = storePackage.Assets,
                    }.WithCardReuse(edit.Card);
                    edit.Install(cachedUpdatedSource, cachedRuntimes);
                    foreach (var assetFile in downloadedAssetFiles) Launcher.Flash.CardDownloads.Add(Path.GetFullPath(assetFile));
                    kept = true;
                    return;
                }

                var cachedPkgInfo = await Task.Run(() => HandheldPackage.Read(cached.Path, target));
                if (card != open || Editor != edit) return;
                var specs = cached.RuntimeDeps ?? cachedPkgInfo.RuntimeDependencies.ToList();
                var runtimeOffers = offer.Update?.Runtimes is { Count: > 0 } updateRuntimes ? updateRuntimes : cached.Runtimes;
                var runtimes = await ResolveCardRuntimesAsync(specs, runtimeOffers, open, edit);
                if (card != open || Editor != edit) return;
                var baseSource = cached.Source(favorite: false, S.Language);
                // Offline cached update of a Schema 5 package: preserve installed optional hosted DLCs that
                // can be reused in place on the card or loaded from the local content-addressed asset cache.
                if (cachedPkgInfo.OptionalHostedAssets.Count > 0)
                {
                    var extraInstall = new List<InstallAsset>(baseSource.Assets);
                    var extraInbox = new List<InboxAsset>(baseSource.Change.Assets);
                    var extraUnpacked = baseSource.UnpackedBytes;
                    var existingNames = extraInstall.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
                    foreach (var opt in cachedPkgInfo.OptionalHostedAssets)
                    {
                        if (existingNames.Contains(opt.Name) || !package.IsHostedAssetInstalled(opt.Name)) continue;
                        if (edit.Card.CanReuseAsset(package.Id, opt))
                        {
                            extraInstall.Add(new InstallAsset(opt.Name, opt.Mount, opt.Size, opt.Sha256, Source: null, Inbox: null, Reuse: true));
                            extraInbox.Add(new InboxAsset(opt.Name, opt.Mount, opt.Size, opt.Sha256, File: null, Reuse: true));
                        }
                        else if (Launcher.Handhelds.Cache.FindAsset(opt.Sha256, opt.Size) is { } cachedOptPath)
                        {
                            var optFile = Core.Packages.PackageManifest.AssetFileName(package.Id, opt.Name);
                            extraInstall.Add(new InstallAsset(opt.Name, opt.Mount, opt.Size, opt.Sha256, Source: cachedOptPath, UnpackedBytes: opt.Size));
                            extraInbox.Add(new InboxAsset(opt.Name, opt.Mount, opt.Size, opt.Sha256, File: optFile, Reuse: false));
                            extraUnpacked += opt.Size;
                        }
                    }
                    baseSource = baseSource with
                    {
                        Change = baseSource.Change with { Assets = extraInbox, Raw = null },
                        Assets = extraInstall,
                        UnpackedBytes = extraUnpacked,
                    };
                }
                var change = baseSource.Change with { Channel = channel, Repo = origin.Repo, RepositoryId = cached.RepositoryId ?? offer.Update?.RepositoryId ?? origin.RepositoryId };
                var updatedSource = (baseSource with { Change = change, Name = name, StoreAssets = storePackage?.Assets ?? [] }).WithCardReuse(edit.Card);
                edit.Install(updatedSource, runtimes);
                return;
            }
            if (offer.Update is not { } update || storePackage is null) return;
            var selectedStoreAssets = storePackage.Assets
                .Where(a => a.Download && (a.Required || (selectedOptional?.Contains(a.Name) == true)))
                .ToList();

            file = await Launcher.Store.DownloadAsync(storePackage, folder);

            HandheldPackageInfo checkedPackage;
            List<InboxAsset> inboxAssets;
            List<InstallAsset> installAssets;
            if (!storePackage.IsSplit)
            {
                checkedPackage = await Task.Run(() => HandheldPackage.Read(file, target));
                inboxAssets = [];
                installAssets = [];
            }
            else
            {
                (checkedPackage, inboxAssets, installAssets) = await ResolveCardSplitPackageAsync(
                    file,
                    package.Id,
                    selectedStoreAssets,
                    target,
                    folder,
                    downloadedAssetFiles);
            }
            if (checkedPackage.Id != package.Id) throw new GizletException(GizletError.HandheldBadId, checkedPackage.Id);
            if (card != open || Editor is not { } editNow) return;
            if (checkedPackage.Kind == "service" && !wasService)
            {
                if (!await ConfirmServiceAsync(package.NameIn(S.Language), Unprivileged, checkedPackage.Capabilities) || card != open || Editor != editNow) return;
                Launcher.Flash.Consent.Confirm(checkedPackage.Sha256);
            }
            var resolvedRuntimes = await ResolveCardRuntimesAsync(checkedPackage.RuntimeDependencies, update.Runtimes, open, editNow);
            if (card != open || Editor != editNow) return;
            var planChange = new PlanChange
            {
                Op = PlanChange.Install,
                File = checkedPackage.File,
                Id = checkedPackage.Id,
                Version = checkedPackage.Version,
                Kind = checkedPackage.Kind,
                Size = checkedPackage.Size,
                Sha256 = checkedPackage.Sha256,
                Repo = origin.Repo,
                RepositoryId = update.RepositoryId ?? origin.RepositoryId,
                Channel = channel,
                Assets = inboxAssets,
            };
            editNow.Install(new InstallSource(planChange, file, Math.Max(checkedPackage.UnpackedBytes, checkedPackage.Size), package.NameIn(S.Language))
            {
                Assets = installAssets,
                StoreAssets = storePackage.Assets,
            }, resolvedRuntimes);
            // Removed once no pending change names it (undone, written, or the card closed).
            Launcher.Flash.CardDownloads.Add(Path.GetFullPath(file));
            foreach (var assetFile in downloadedAssetFiles) Launcher.Flash.CardDownloads.Add(Path.GetFullPath(assetFile));
            kept = true;
        }
        catch (Exception e)
        {
            if (card == open) Show(InfoBarSeverity.Error, S.HandheldFailed(S.Error(e)));
        }
        finally
        {
            // Not used: refused, declined, or its card gone.
            if (!kept)
            {
                if (file is not null)
                {
                    try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { App.Log(e); }
                }
                foreach (var assetFile in downloadedAssetFiles)
                {
                    try { File.Delete(assetFile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { App.Log(e); }
                }
            }
            fetching.Remove(package.Id);
            Build();
        }
    }

    async Task<(HandheldPackageInfo Package, List<InboxAsset> InboxAssets, List<InstallAsset> InstallAssets)> ResolveCardSplitPackageAsync(
        string codeFilePath,
        string appId,
        List<StoreAsset> selectedStoreAssets,
        HandheldTarget target,
        string downloadFolder,
        List<string> downloadedAssetFiles)
    {
        var inboxAssets = new List<InboxAsset>(selectedStoreAssets.Count);
        var installAssets = new List<InstallAsset>(selectedStoreAssets.Count);
        var assetInputs = new List<Core.Packages.AssetInput>(selectedStoreAssets.Count);
        var assetPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        var reusedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var storeAsset in selectedStoreAssets)
        {
            if (info is { } cardInfo && cardInfo.CanReuseAsset(appId, storeAsset.ToManifestAsset()))
            {
                reusedNames.Add(storeAsset.Name);
                assetInputs.Add(new Core.Packages.AssetInput(storeAsset.Name, storeAsset.Mount, storeAsset.Size, storeAsset.Sha256, FilePath: null, Reuse: true));
            }
            else if (Launcher.Handhelds.Cache.FindAsset(storeAsset.Sha256, storeAsset.Size) is { } cachedAssetPath)
            {
                assetPaths[storeAsset.Name] = cachedAssetPath;
                assetInputs.Add(new Core.Packages.AssetInput(storeAsset.Name, storeAsset.Mount, storeAsset.Size, storeAsset.Sha256, FilePath: cachedAssetPath));
            }
            else
            {
                var downloadedAsset = await Launcher.Store.DownloadAssetAsync(storeAsset, downloadFolder);
                downloadedAssetFiles.Add(downloadedAsset);
                assetPaths[storeAsset.Name] = downloadedAsset;
                assetInputs.Add(new Core.Packages.AssetInput(storeAsset.Name, storeAsset.Mount, storeAsset.Size, storeAsset.Sha256, FilePath: downloadedAsset));
            }
        }
        var checkedPackage = await Task.Run(() => HandheldPackage.ReadWithAssets(codeFilePath, assetInputs, target));
        foreach (var storeAsset in selectedStoreAssets)
        {
            if (reusedNames.Contains(storeAsset.Name))
            {
                inboxAssets.Add(new InboxAsset(storeAsset.Name, storeAsset.Mount, storeAsset.Size, storeAsset.Sha256, File: null, Reuse: true));
                installAssets.Add(new InstallAsset(storeAsset.Name, storeAsset.Mount, storeAsset.Size, storeAsset.Sha256, Source: null, Inbox: null, Reuse: true));
            }
            else
            {
                var assetFileName = !string.IsNullOrEmpty(storeAsset.File)
                    ? storeAsset.File
                    : Core.Packages.PackageManifest.AssetFileName(checkedPackage.Id, storeAsset.Name);
                var localPath = assetPaths[storeAsset.Name];
                inboxAssets.Add(new InboxAsset(storeAsset.Name, storeAsset.Mount, storeAsset.Size, storeAsset.Sha256, File: assetFileName, Reuse: false));
                installAssets.Add(new InstallAsset(storeAsset.Name, storeAsset.Mount, storeAsset.Size, storeAsset.Sha256,
                    Source: localPath,
                    UnpackedBytes: checkedPackage.AssetUnpackedBytes.GetValueOrDefault(storeAsset.Name, storeAsset.Size)));
            }
        }
        return (checkedPackage, inboxAssets, installAssets);
    }

    Border ChangesBar(Button eject)
    {
        var bar = new Grid { ColumnSpacing = 12 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        string summary, space;
        // Nothing changed here, only app changes an earlier write left on the card: writing installs them now.
        var write = Ui.Button(Editor is { Changed: true, Summary.OnlyWaiting: true } && Manageable ? S.InstallNow : S.WriteChanges, () => _ = WriteAsync(), accent: true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(write, "CardWrite");
        if (Editor is null || !Manageable)
        {
            summary = S.NoChanges;
            space = S.SpaceFree(info?.FreeBytes ?? 0);
            write.IsEnabled = false;
        }
        else
        {
            // Changes made here apart from those already on the card; with none made, how many wait on it.
            summary = S.ChangesBar(Editor.Summary, Editor.Changed);
            var check = Editor.Space();
            space = Editor.NeedsInboxUpgrade ? S.CardInboxUpgradeRequired
                : !check.Fits ? S.SpaceShort(check.Missing)
                : check.Adding > 0 ? S.SpaceNeeded(check.Adding, check.Free) : S.SpaceFree(check.Free);
            var stagedBreakdown = RuntimeResolver.ComputeStagedBreakdown(Editor);
            if (!Editor.NeedsInboxUpgrade && stagedBreakdown.RuntimeCount > 0 && stagedBreakdown.AppBytes > 0)
            {
                space = $"{S.StagedWriteBreakdown(stagedBreakdown.AppBytes, stagedBreakdown.RuntimeBytes, stagedBreakdown.RuntimeCount)} · {space}";
            }
            write.IsEnabled = running is null && card?.Session.Busy != true && !Editor.Blocked && !Editor.NeedsInboxUpgrade && Editor.Changed && check.Fits;
        }
        var summaryText = Ui.Strong(summary);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(summaryText, "CardChangesSummary");
        var text = Ui.Stack(2, summaryText, Ui.Secondary(space));
        text.VerticalAlignment = VerticalAlignment.Center;
        bar.Children.Add(text);
        var buttons = Ui.Wrap(8, write, eject);
        Grid.SetColumn(buttons, 1);
        bar.Children.Add(buttons);
        bool? stacked = null;
        bar.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var narrow = args.NewSize.Width < 520;
            if (stacked == narrow) return;
            stacked = narrow;
            Grid.SetColumnSpan(text, narrow ? 2 : 1);
            Grid.SetRow(buttons, narrow ? 1 : 0);
            Grid.SetColumn(buttons, narrow ? 0 : 1);
            Grid.SetColumnSpan(buttons, narrow ? 2 : 1);
            bar.RowSpacing = narrow ? 10 : 0;
        };
        return Ui.Card(bar, 12);
    }
}
