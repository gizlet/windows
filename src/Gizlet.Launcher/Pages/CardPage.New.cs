using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
using Gizlet.Launcher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// "Erase and write…": the image (downloaded Gizlet OS or a file on this PC), the card, and the
/// favorite apps written with it. The card is confirmed by typing its name; the helper checks it
/// again, writes the image and reads it back, grows the data partition, then puts the apps in the
/// inbox for the handheld's first start.
/// </summary>
sealed partial class CardPage
{
    // The image controls are made new by each build (BuildNew), so none is ever moved between layouts;
    // the choice they show lives in these fields.
    RadioButtons imageChoice = new();
    ComboBox cachedChoice = new();
    TextBlock localName = Ui.Secondary(S.NoFileChosen);
    bool useOfficial = true;
    string? cachedBoard;
    /// <summary>A board was picked in the list; until then the newest release's (<see cref="CardImagePlan.EraseBoard"/>).</summary>
    bool boardPicked;
    StackPanel officialStatus = new();
    StackPanel eraseBoardPanel = new() { Spacing = 4, Visibility = Visibility.Collapsed };
    string? localImage;
    string? eraseCatalogPath;
    BoardCatalog? eraseCatalog;
    string eraseBoardSelection = BoardSelection.Auto;
    int eraseCatalogGeneration;
    bool shipFavorites = true;
    readonly HashSet<string> shipped = new(StringComparer.Ordinal);
    readonly HashSet<string> declined = new(StringComparer.Ordinal);

    sealed record CachedChoice(string Board, string Name);

    bool Official => useOfficial;
    Button? eraseWrite;

    /// <summary>The board whose image Erase and write uses: the one picked, else the selected Gizlet card's board, else the newest release's.</summary>
    string? EraseBoard()
    {
        var preferred = boardPicked ? cachedBoard : (selected is { IsGizlet: true } disk ? BoardFor(disk) : null);
        return Launcher.Flash.EraseBoard(preferred);
    }

    /// <summary>The downloaded image of that board, falling back to a compatible legacy alias on the same SoC.</summary>
    CardImage? CachedImage => EraseBoard() is { } board ? Launcher.Flash.CachedImageFor(board) : null;

    /// <summary>
    /// Whether an image is chosen and may be written: a downloaded one while the newest is not being looked
    /// for or downloaded, its Runtime and Launcher included (<see cref="EraseCheck"/>), or a file on this PC.
    /// </summary>
    bool ImageReady => useOfficial ? EraseCheck.Check(true, Launcher.Flash.CardImages.Work(EraseBoard()), CachedImage is not null) is null : localImage is not null;

    /// <summary>Why Erase and write waits for its image now; null when it does not.</summary>
    string? EraseWait() => EraseCheck.Check(useOfficial, Launcher.Flash.CardImages.Work(EraseBoard()), hasImage: true) is EraseRefusal.ImageComing
        ? S.EraseWaits(Launcher.Flash.CardImages.Work(EraseBoard())!)
        : null;

    /// <summary>
    /// After the confirmation, right before writing: why the downloaded <paramref name="image"/> chosen before
    /// it is not written (the newest is still coming, or another is ready now); null when it is still the one.
    /// A file chosen on this PC is written as chosen.
    /// </summary>
    string? EraseImageChange(CardImage image)
    {
        if (!image.Official) return null;
        var work = Launcher.Flash.CardImages.Work(EraseBoard());
        return CardImagePlan.AfterConfirmation(image.Tag, CachedImage?.Tag, work) switch
        {
            CardImageChange.Coming => S.EraseWaits(work!),
            CardImageChange.Changed => S.EraseImageChanged(CachedImage?.Tag),
            _ => null,
        };
    }

    void GoNew()
    {
        view = View.New;
        boardPicked = false;
        status.IsOpen = false;
        Build();
        // Erase and write gets the newest image by itself.
        _ = RefreshImageAsync("Erase and write");
    }

    /// <summary>The image section as the choice is now, with new controls.</summary>
    Border ImageSection()
    {
        // The boards downloaded and those of the newest release, which download when chosen.
        var options = Launcher.Flash.EraseBoards()
            .Select(board => new CachedChoice(board, $"{S.BoardName(board)} {Launcher.Flash.Cached.GetValueOrDefault(board)?.Tag ?? Launcher.Flash.Releases.GetValueOrDefault(board)?.Tag ?? Launcher.Flash.CachedImageFor(board)?.Tag}".TrimEnd())).ToList();
        cachedBoard = EraseBoard();
        imageChoice = new RadioButtons { IsEnabled = running is null };
        imageChoice.Items.Add(S.OfficialImage);
        imageChoice.Items.Add(S.LocalImage);
        imageChoice.SelectedIndex = useOfficial ? 0 : 1;
        Ui.AutomationName(imageChoice, S.ChooseImage);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(imageChoice, "CardImageChoice");
        cachedChoice = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = "Name",
            SelectedValuePath = "Board",
            ItemsSource = options,
            SelectedItem = options.FirstOrDefault(option => option.Board == cachedBoard),
            IsEnabled = running is null,
        };
        localName = Ui.Secondary("");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(localName, "CardLocalImage");
        var choice = imageChoice;
        var board = cachedChoice;
        choice.SelectionChanged += (_, _) =>
        {
            if (choice != imageChoice) return;
            useOfficial = choice.SelectedIndex == 0;
            UpdateImage();
        };
        board.SelectionChanged += (_, _) =>
        {
            if (board != cachedChoice || board.SelectedValue is not string picked || picked == cachedBoard) return;
            cachedBoard = picked;
            boardPicked = true;
            // The board picked gets its newest image too.
            _ = RefreshImageAsync($"{picked} chosen for Erase and write");
            UpdateImage();
        };
        var browse = Ui.Button(S.Browse, () => _ = BrowseAsync(), "\uE8E5");
        browse.IsEnabled = running is null;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(browse, "CardBrowse");
        officialStatus = new StackPanel();
        if (ImageStatusView(EraseBoard()) is { } imageStatus) officialStatus.Children.Add(imageStatus);
        eraseBoardPanel = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
        return Ui.Card(Ui.Stack(8, imageChoice, cachedChoice, officialStatus, Ui.Row(12, browse, localName), eraseBoardPanel));
    }

    /// <summary>The image controls and the write button as the choice is now: called from every selection and the file picker.</summary>
    void UpdateImage()
    {
        cachedChoice.Visibility = useOfficial && cachedChoice.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        officialStatus.Visibility = useOfficial ? Visibility.Visible : Visibility.Collapsed;
        // What the status above says is not said again.
        localName.Text = useOfficial ? (CachedImage is null && officialStatus.Children.Count == 0 ? S.NoImageYet : "") : localImage is null ? S.NoFileChosen : Path.GetFileName(localImage);
        if (eraseWrite is not null) eraseWrite.IsEnabled = running is null && selected is not null && ImageReady;
        RefreshEraseBoardCatalog();
    }

    void RefreshEraseBoardCatalog()
    {
        var imagePath = useOfficial ? CachedImage?.Path : localImage;
        if (string.Equals(imagePath, eraseCatalogPath, StringComparison.OrdinalIgnoreCase))
        {
            RenderEraseBoardPanel();
            return;
        }
        eraseCatalogPath = imagePath;
        eraseCatalog = null;
        eraseBoardSelection = BoardSelection.Auto;
        RenderEraseBoardPanel();
        if (string.IsNullOrEmpty(imagePath)) return;
        var generation = ++eraseCatalogGeneration;
        _ = Task.Run(() => Fat16Boot.ReadBoardCatalogFromFile(imagePath)).ContinueWith(t =>
        {
            var loaded = t.IsCompletedSuccessfully ? t.Result : null;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (generation != eraseCatalogGeneration || !string.Equals(imagePath, eraseCatalogPath, StringComparison.OrdinalIgnoreCase)) return;
                eraseCatalog = loaded;
                if (loaded is null || !loaded.Boards.Any(b => string.Equals(b.Dtb, eraseBoardSelection, StringComparison.OrdinalIgnoreCase)))
                {
                    eraseBoardSelection = BoardSelection.Auto;
                }
                RenderEraseBoardPanel();
            });
        }, TaskScheduler.Default);
    }

    void RenderEraseBoardPanel()
    {
        eraseBoardPanel.Children.Clear();
        if (eraseCatalog is not { Boards.Count: > 0 } catalog)
        {
            eraseBoardPanel.Visibility = Visibility.Collapsed;
            return;
        }
        var items = new List<BoardSelectionItem> { new(BoardSelection.Auto, S.StartBoardAuto) };
        foreach (var board in catalog.Boards)
        {
            var dtb = board.Dtb.ToLowerInvariant();
            var hint = board.LocalizedHint(S.Language);
            items.Add(new BoardSelectionItem(dtb, hint.Length > 0 ? $"{board.Name} — {hint}" : board.Name));
        }
        var combo = new ComboBox
        {
            ItemsSource = items,
            DisplayMemberPath = "Label",
            SelectedItem = items.FirstOrDefault(i => string.Equals(i.Value, eraseBoardSelection, StringComparison.OrdinalIgnoreCase)) ?? items[0],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = running is null,
        };
        Ui.AutomationName(combo, S.StartBoardLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(combo, "CardEraseStartBoard");
        var hintText = Ui.Secondary(string.Equals(eraseBoardSelection, BoardSelection.Auto, StringComparison.OrdinalIgnoreCase)
            ? S.StartBoardEraseAutoHint
            : S.StartBoardEraseManualHint(eraseBoardSelection));
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not BoardSelectionItem chosen) return;
            eraseBoardSelection = chosen.Value;
            hintText.Text = string.Equals(eraseBoardSelection, BoardSelection.Auto, StringComparison.OrdinalIgnoreCase)
                ? S.StartBoardEraseAutoHint
                : S.StartBoardEraseManualHint(eraseBoardSelection);
        };
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var label = Ui.Text(S.StartBoardLabel, wrap: false);
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        Grid.SetColumn(combo, 1);
        row.Children.Add(combo);
        eraseBoardPanel.Children.Add(row);
        eraseBoardPanel.Children.Add(hintText);
        eraseBoardPanel.Visibility = Visibility.Visible;
    }

    async Task BrowseAsync()
    {
        var picker = new FileOpenPicker(Window.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add(".img");
        picker.FileTypeFilter.Add(".gz");
        var file = await picker.PickSingleFileAsync();
        if (file?.Path is not { Length: > 0 } path) return;
        localImage = path;
        useOfficial = false;
        imageChoice.SelectedIndex = 1;
        UpdateImage();
    }

    /// <summary>The favorites' packages that can go on a new card, and whether each is chosen.</summary>
    List<(string Id, string Name, CachedPackage? Package, string? Why, string? Color)> ShipChoices()
    {
        var target = HandheldTarget.R36;
        var choices = new List<(string, string, CachedPackage?, string?, string?)>();
        foreach (var favorite in Favorites().Where(f => f.Handheld))
        {
            var (state, _, cached) = Launcher.Handhelds.For(favorite.Id);
            if (cached?.IsRuntime == true) continue;
            string? why = cached is null
                ? state == Handhelds.Status.Downloading ? S.HandheldDownloading : state == Handhelds.Status.NoPackage ? S.NoHandheldVersion : favorite.FullOnly ? S.NeedsFull : S.OfflineNotDownloaded
                : !target.Runs(cached.Target) ? S.NotForThisHandheld : !target.RunsTier(cached.Tier) ? S.NeedsFull : null;
            if (cached is not null && why is null && !cached.IsService && !declined.Contains(favorite.Id)) shipped.Add(favorite.Id);
            if (why is not null) shipped.Remove(favorite.Id);
            choices.Add((favorite.Id, cached?.NameIn(S.Language) ?? favorite.Name, why is null ? cached : null, why, cached?.Color ?? favorite.Color));
        }
        return choices;
    }

    StackPanel BuildNew()
    {
        var imageCard = ImageSection();
        var back = Ui.Button(S.Back, () =>
        {
            view = View.Pick;
            Build();
        }, "\uE72B");
        var panel = Ui.Stack(16, back, Ui.Stack(8, Ui.Subtitle(S.ImageSection), imageCard), Ui.Stack(8, Ui.Subtitle(S.Cards), CardList()));

        var choices = ShipChoices();
        var list = new StackPanel { Spacing = 4 };
        var toggle = new ToggleSwitch { IsOn = shipFavorites, OnContent = "", OffContent = "", MinWidth = 0 };
        Ui.AutomationName(toggle, S.WriteFavorites);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(toggle, "CardShipFavorites");
        toggle.Toggled += (_, _) =>
        {
            shipFavorites = toggle.IsOn;
            DispatcherQueue.TryEnqueue(Build);
        };
        var head = new Grid { ColumnSpacing = 12 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(Ui.Stack(2, Ui.Strong(S.WriteFavorites), Ui.Secondary(S.WriteFavoritesHint)));
        Grid.SetColumn(toggle, 1);
        head.Children.Add(toggle);
        list.Children.Add(Ui.Card(head, 12));
        toggle.IsEnabled = running is null;
        var count = 0;
        var chosenForSize = new List<CachedPackage>();
        foreach (var (id, name, package, why, color) in choices)
        {
            var box = new CheckBox { IsChecked = package is not null && shipped.Contains(id), IsEnabled = package is not null && shipFavorites && running is null, MinWidth = 0 };
            Ui.AutomationName(box, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(box, $"CardShip:{id}");
            if (package is not null && shipped.Contains(id) && shipFavorites)
            {
                count++;
                chosenForSize.Add(package);
            }
            box.Checked += async (_, _) =>
            {
                if (package is null || shipped.Contains(id)) return;
                // The new card's system says whether it runs services as root only once it has started.
                if (package.IsService && !await ConfirmServiceAsync(name, unprivileged: false, package.Capabilities))
                {
                    box.IsChecked = false;
                    return;
                }
                if (package.IsService) Launcher.Flash.Consent.Confirm(package.Sha256);
                shipped.Add(id);
                declined.Remove(id);
                DispatcherQueue.TryEnqueue(Build);
            };
            box.Unchecked += (_, _) =>
            {
                if (!shipped.Remove(id)) return;
                declined.Add(id);
                DispatcherQueue.TryEnqueue(Build);
            };
            string? sizeLabel = null;
            if (package is not null)
            {
                var rowBreakdown = RuntimeResolver.ComputeBreakdown([package], Launcher.Handhelds.Cache, HandheldTarget.R36, language: S.Language);
                sizeLabel = rowBreakdown.HasMissingRuntimes
                    ? S.WriteBreakdown(rowBreakdown.AppBytes, rowBreakdown.RuntimeBytes, rowBreakdown.RuntimeCount, rowBreakdown.UnknownRuntimeCount)
                    : S.Size(rowBreakdown.AppBytes);
            }
            var detail = why ?? string.Join(" · ", new[] { package!.IsService ? S.Service : null, package.Version, sizeLabel, package.IsService ? S.ConfirmWhenChecked : null }.OfType<string>());
            var tag = why is null ? Ui.Badge(S.SystemDownloaded) : why == S.NeedsFull || why == S.NotForThisHandheld ? Ui.Badge(S.CannotInstallHere) : null;
            var row = new Grid { ColumnSpacing = 12, Opacity = package is null || !shipFavorites ? 0.55 : 1 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(box);
            var item = Item(Ui.AppIcon(null, color, name, 32), name, detail, tag, []);
            Grid.SetColumn(item, 1);
            row.Children.Add(item);
            list.Children.Add(Ui.Card(row, 8));
        }
        var eraseBreakdown = shipFavorites && chosenForSize.Count > 0
            ? RuntimeResolver.ComputeBreakdown(chosenForSize, Launcher.Handhelds.Cache, HandheldTarget.R36, language: S.Language)
            : new RuntimeResolver.WriteSizeBreakdown(0, 0, 0, 0);
        var more = new HyperlinkButton { Content = S.MoreInStore, Padding = new Thickness(0) };
        more.Click += (_, _) => Window.Navigate("discover");
        var sum = new Grid();
        sum.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sum.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var sumText = !shipFavorites ? S.NoAppsWritten
            : eraseBreakdown.HasMissingRuntimes ? S.SelectedAppsWithRuntimes(count, eraseBreakdown.AppBytes, eraseBreakdown.RuntimeBytes, eraseBreakdown.RuntimeCount, eraseBreakdown.UnknownRuntimeCount)
            : S.SelectedApps(count, eraseBreakdown.TotalBytes);
        sum.Children.Add(Ui.Secondary(sumText, "BodyTextBlockStyle"));
        Grid.SetColumn(more, 1);
        sum.Children.Add(more);
        list.Children.Add(sum);
        panel.Children.Add(Ui.Stack(8, Ui.Subtitle(S.ShipApps), list));

        var write = Ui.Button(S.WriteCard, () => _ = EraseAsync(), "\uE88E");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(write, "CardEraseWrite");
        eraseWrite = write;
        panel.Children.Add(WithHint(write, S.NewCardHint));
        UpdateImage();
        return panel;
    }

    /// <summary>
    /// Erases the chosen card and writes the image, then, with favorites chosen, installs the apps on it
    /// and puts the services in its inbox, in the same helper session; with an image whose system predates
    /// <see cref="BootInfo.CardInstall"/>, the apps go in its inbox too, starred at its first start. <see cref="running"/> is set for the
    /// whole flow and always reset.
    /// </summary>
    async Task EraseAsync()
    {
        if (selected is not { } disk || running is not null) return;
        // Not while the newest image is looked for or downloaded: an older one is not written meanwhile.
        if (EraseWait() is { } wait)
        {
            App.Log($"Card: Erase and write of disk {disk.Disk.Number} waits for the image.");
            Show(InfoBarSeverity.Informational, wait);
            return;
        }
        running = new CancellationTokenSource();
        var token = running.Token;
        var useOfficial = Official;
        var localPath = localImage;
        var selectedBoard = eraseCatalog is not null ? eraseBoardSelection : null;
        OpenCard? open = null;
        var state = new CardWriteState();
        try
        {
            var chosen = shipFavorites ? ShipChoices().Where(c => c.Package is not null && shipped.Contains(c.Id)).Select(c => c.Package!).ToList() : [];
            // Kept in the handheld cache while this write reads them.
            erasing = chosen.SelectMany(p => new[] { p.Path }.Concat(p.Assets?.Select(a => a.Path) ?? [])).ToList();
            status.IsOpen = false;
            timer.Stop();
            Build();
            CardImage image;
            if (useOfficial)
            {
                image = CachedImage ?? throw new InvalidOperationException(S.EraseNoImage(ImageProblem(EraseBoard())));
            }
            else
            {
                Report(S.PreparingImage, null);
                image = await Launcher.Flash.Images.LocalAsync(localPath!, new Progress<(string Stage, double Fraction)>(p => Report(S.PreparingImage, p.Fraction)), token);
                EndReport();
            }
            // Read again from their own files right before anything is erased: a service not confirmed as
            // one (a refresh turned a chosen app into a service) is confirmed now, or left out. Each goes the
            // way its own manifest says: an app onto the card, a service into its inbox.
            var verified = await ConsentAsync(chosen.ToList(), p => p.Path, HandheldTarget.R36, unprivileged: false, p =>
            {
                chosen.Remove(p);
                shipped.Remove(p.Id);
                declined.Add(p.Id);
            }, token);
            var kinds = verified.ToDictionary(read => read.Item.Id, read => read.Package.Kind, StringComparer.Ordinal);
            var verifiedPackages = verified.ToDictionary(read => read.Item.Id, read => read.Package, StringComparer.Ordinal);
            if (chosen.Count == 0)
            {
                // No apps to put in: the helper's write mode, as before.
                await FlashWriteAsync(disk, image, selectedBoard, token);
                return;
            }
            var resolvedRuntimes = new List<InstallSource>();
            var stagedRuntimes = new Dictionary<string, InstallSource>(StringComparer.Ordinal);
            foreach (var pkg in chosen)
            {
                var deps = verifiedPackages[pkg.Id].RuntimeDependencies;
                if (deps.Count == 0 && (pkg.Runtimes?.Count ?? 0) == 0) continue;
                var resolved = await RuntimeResolver.ResolveAsync(
                    deps,
                    pkg.Runtimes,
                    Launcher.Handhelds.Cache,
                    HandheldTarget.R36,
                    onCard: null,
                    staged: (spec, minVersion) => stagedRuntimes.Values.FirstOrDefault(i => i.MatchesRuntime(spec, minVersion)),
                    fetch: (spec, offer, target, ct) => Launcher.Handhelds.EnsureRuntimeAsync(spec, offer, target, ct),
                    language: S.Language,
                    cancellationToken: token);
                foreach (var rt in resolved)
                {
                    if (stagedRuntimes.TryAdd(rt.Id, rt)) resolvedRuntimes.Add(rt);
                }
                erasing = chosen.SelectMany(p => new[] { p.Path }.Concat(p.Assets?.Select(a => a.Path) ?? []))
                    .Concat(resolvedRuntimes.Select(r => r.Path).OfType<string>()).ToList();
            }
            // Apps go in the inbox only for a system that reads it: checked before anything is erased.
            var imageFeatures = await Task.Run(() =>
            {
                using var stream = File.OpenRead(image.Path);
                return BootInfo.ImageFeatures(stream);
            }, token);
            if (!imageFeatures.Contains(BootInfo.CardInbox)) throw new InvalidOperationException(S.ImageWithoutInbox);
            // The card as it is now, confirmed by typing its name.
            var now = (await source.ListAsync()).FirstOrDefault(d => d.SameCard(disk));
            if (now is null)
            {
                Show(InfoBarSeverity.Warning, S.CardChanged);
                return;
            }
            if (DiskRules.Refusal(now.Disk, image.Size) is not null && source is ReaderCards) throw new GizletException(GizletError.ImageTooLarge, $"{image.Size} bytes");
            if (!await ConfirmEraseAsync(now, keepData: false)) throw new OperationCanceledException(S.NothingWritten);
            // Right before writing: a newer image may have come, or started coming, while the dialog was up.
            if (EraseImageChange(image) is { } changed) throw new OperationCanceledException(changed);
            var after = (await source.ListAsync()).FirstOrDefault(d => d.Disk.Number == now.Disk.Number);
            if (after is null || !after.SameCard(now))
            {
                Show(InfoBarSeverity.Warning, S.CardChanged);
                return;
            }

            Launcher.Flash.CardWriting = true;
            var sources = resolvedRuntimes
                .Concat(chosen.Select(p =>
                {
                    var src = p.Source(favorite: true, S.Language);
                    var kind = kinds.GetValueOrDefault(p.Id, p.Kind);
                    return src.Change.Kind == kind ? src : src with { Change = src.Change with { Kind = kind } };
                }))
                .ToList();
            // An image whose system takes the stars of apps installed before its first start gets its apps
            // installed now; an older one (v0.5.0, v0.5.1) gets them in its inbox, starred at its first start.
            CardEditor Changes(CardInfo info)
            {
                var edit = CardEditor.For(info, imageFeatures);
                foreach (var source in sources) edit.Install(source);
                return edit;
            }
            List<string> names = [S.StepImage, S.StepCheck, .. WriteSteps(Changes(new CardInfo())), S.StepCheckAgain, S.StepEject];
            BeginSteps(S.WritingCard(now.Name), names);
            Report(S.AskingCardPermission, null);
            App.Log($"Card: erasing disk {now.Disk.Number} (board={selectedBoard ?? "default"}) with {chosen.Count} favorite apps{(resolvedRuntimes.Count > 0 ? $", {resolvedRuntimes.Count} runtimes" : "")}, {(imageFeatures.Contains(BootInfo.CardInstall) ? "installed on the card" : "through the inbox")}.");
            open = await source.OpenAsync(now, () => { }, token);
            card = open;
            Launcher.Flash.Card = open;
            EndReport();
            await open.Client.WriteImageAsync(image, StepProgress(), selectedBoard, token);
            StepTo(1);
            open.Disk = open.Disk with { Boot = open.Disk.Boot with { Features = await Task.Run(() => { using var stream = File.OpenRead(image.Path); return BootInfo.ImageFeatures(stream); }, CancellationToken.None) } };
            openState = open.State = await open.Client.OpenAsync(CancellationToken.None);
            var fresh = await open.Client.InfoAsync(CancellationToken.None);
            var check = await open.Client.CheckAsync(CancellationToken.None);
            if (!check.Ok) throw new CardToolException(CardToolException.FsErrors, string.Join("; ", check.Problems));
            StepTo(2);
            var edit = Changes(fresh);
            var space = edit.Space();
            if (!space.Fits) throw new CardToolException(CardToolException.NoSpace, "") { Needed = space.Missing + space.Free, Free = space.Free };
            // Starred in the profile the handheld makes at its first start (device/inbox-stars on a new card).
            var made = await CardWrite.RunAsync(open.Client, edit, From, (step, i) => StepTo(2 + WriteStepAt(edit, step, i)), StepProgress(), state, CancellationToken.None);
            var at = 2 + WriteSteps(edit).Count;
            StepTo(at);
            doneApps = made.Select(d => (d.Change.Id, AppLine(d))).ToList();
            var closed = await open.Session.CloseAsync();
            if (!closed.Ok) throw new CardToolException(CardToolException.FsErrors, string.Join("; ", closed.Problems));
            StepTo(++at);
            // Written and checked: whatever the eject does now, the write ends as written.
            card = null;
            var written = open;
            open = null;
            var ejected = await EjectAfterWriteAsync(written);
            App.Log($"Card: written, {made.Count} favorite apps installed, {edit.InboxChanges.Count} changes staged for the handheld, checked{(ejected ? " and ejected" : ", not ejected")}.");
            doneTitle = S.ChangesWritten(now.Name);
            doneText = HandheldText(edit.InboxChanges);
            view = View.Done;
        }
        catch (Exception e) when (open is not null && (e is AppsStoppedException || state.Made.Count > 0))
        {
            // The image and the apps before it were written: the card is closed as checked, so it is not left half-written.
            App.Log($"Installing the favorites on the new card stopped after {state.Made.Count}", e);
            var written = open;
            open = null;
            if (!written.Client.IsClosed)
            {
                try
                {
                    await written.Session.CloseAsync();
                }
                catch (Exception closing) when (closing is CardToolException or OperationCanceledException)
                {
                    App.Log(closing);
                }
            }
            card = null;
            CloseOpen(written);
            doneApps = [];
            view = View.New;
            Show(InfoBarSeverity.Error, WriteFailed(e, state, listed: false, S.FlashFailed));
        }
        catch (Exception e)
        {
            App.Log("Erasing and writing the card failed", e);
            doneApps = [];
            if (open is not null)
            {
                card = null;
                CloseOpen(open);
            }
            view = View.New;
            var cancelled = e is OperationCanceledException;
            Show(cancelled ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                cancelled ? (string.IsNullOrEmpty(e.Message) || e.Message == new OperationCanceledException().Message ? S.NothingWritten : e.Message) : S.FlashFailed(S.CardError(e)));
        }
        finally
        {
            EndReport();
            Launcher.Flash.CardWriting = false;
            erasing = [];
            running.Dispose();
            running = null;
            disks = [];
            timer.Start();
            Build();
            _ = ListAsync(force: true);
        }
    }

    /// <summary>A new card without apps: the helper's write mode, which writes the image and reads it back. Run inside <see cref="EraseAsync"/>.</summary>
    async Task FlashWriteAsync(CardDisk disk, CardImage image, string? boardSelection, CancellationToken token)
    {
        var now = (await FlashSession.CardsAsync()).FirstOrDefault(d => DiskIdentity.Of(d).SameAs(DiskIdentity.Of(disk.Disk)))
            ?? throw new GizletException(GizletError.DiskChanged, "before confirmation");
        if (DiskRules.Refusal(now, image.Size) is not null) throw new GizletException(GizletError.ImageTooLarge, $"{image.Size} bytes");
        if (!await ConfirmEraseAsync(disk with { Disk = now }, keepData: false)) throw new OperationCanceledException(S.NothingWritten);
        // Right before writing: a newer image may have come, or started coming, while the dialog was up.
        if (EraseImageChange(image) is { } changed) throw new OperationCanceledException(changed);
        var identity = DiskIdentity.Of(now);
        var after = (await FlashSession.CardsAsync()).FirstOrDefault(d => d.Number == now.Number);
        if (after is null || !DiskIdentity.Of(after).SameAs(identity))
        {
            Show(InfoBarSeverity.Warning, S.CardChanged);
            return;
        }
        App.Log($"Flash: confirmed disk {identity.Number}, image size {image.Size} bytes, board={boardSelection ?? "default"}.");
        await Launcher.Flash.WriteAsync(identity, image, keepData: false, flashEvent => DispatcherQueue.TryEnqueue(() =>
        {
            double? fraction = flashEvent.Total > 0 ? (double)flashEvent.Done / flashEvent.Total : null;
            switch (flashEvent.Stage)
            {
                case FlashStage.Checking: Report(S.StageChecking, fraction); break;
                case FlashStage.Writing: Report($"{S.StageWriting} {S.Size(flashEvent.Done)} / {S.Size(flashEvent.Total)}", fraction); break;
                case FlashStage.Verifying: Report($"{S.StageVerifying} {S.Size(flashEvent.Done)} / {S.Size(flashEvent.Total)}", fraction); break;
            }
        }), () => DispatcherQueue.TryEnqueue(() => Report(S.AskingPermission, null)), boardSelection, token);
        App.Log("Flash: card written and verified.");
        Show(InfoBarSeverity.Success, S.FlashDone);
        view = View.Pick;
    }

    /// <summary>Names the card, warns about large and stock cards, and asks for its name typed out.</summary>
    async Task<bool> ConfirmEraseAsync(CardDisk disk, bool keepData)
    {
        var name = S.Disk(disk.Disk.Number);
        var body = Ui.Stack(12, Ui.Text(keepData ? S.UpdateCardBody : S.EraseBody), Ui.Card(Describe(disk), 12));
        if (disk.Disk.Size > DiskRules.LargeCard) body.Children.Add(new InfoBar { Severity = InfoBarSeverity.Warning, Message = S.LargeDisk, IsOpen = true, IsClosable = false });
        if (!keepData && disk.Disk.LooksLikeStockCard) body.Children.Add(new InfoBar { Severity = InfoBarSeverity.Warning, Message = S.StockCard, IsOpen = true, IsClosable = false });
        var typed = new TextBox { Header = S.TypeToConfirm(name), PlaceholderText = name };
        body.Children.Add(typed);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = keepData ? S.UpdateCard : S.EraseTitle,
            Content = body,
            PrimaryButtonText = keepData ? S.Update : S.Erase,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
        };
        typed.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = string.Equals(typed.Text.Trim(), name, StringComparison.OrdinalIgnoreCase);
        return await dialog.ShowAsync() == ContentDialogResult.Primary
            && string.Equals(typed.Text.Trim(), name, StringComparison.OrdinalIgnoreCase);
    }
}
