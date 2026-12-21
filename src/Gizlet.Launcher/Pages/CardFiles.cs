using Gizlet.Core.Card;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// The files of each profile's home folder on an open card (<c>/home</c> on the handheld), and
/// nothing else of the card: copy files or folders in, export to this PC, delete. Each operation goes
/// to the card at once. Links and special files are never shown; copies skip them and say how many.
/// Each operation holds the card (<see cref="CardSession.RunAsync"/>) for its whole length, so the page's
/// Eject, Write changes and closing wait for it; after a copy in or a delete the card's info is read
/// again, so the free space shown here, on the Apps tab and in its space check follows. The first profile
/// is chosen at once; a card without profiles says so, and one whose files cannot be changed says why at
/// the top, with what to do (an older card's Update system).
/// </summary>
sealed class CardFiles : UserControl
{
    readonly CardClient client;
    readonly CardSession session;
    readonly IReadOnlyList<CardProfile> profiles;
    readonly bool writable;
    readonly Func<Task<bool>> checkBeforeWrite;
    readonly Func<Task<long?>> changed;
    readonly ListView profileList = new() { SelectionMode = ListViewSelectionMode.Single, MinWidth = 160 };
    readonly ListView entries = new() { SelectionMode = ListViewSelectionMode.Extended, IsMultiSelectCheckBoxEnabled = false };
    /// <summary>The path's parts, the profile first: each goes there, and the last lists it again.</summary>
    readonly StackPanel crumbs = new() { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
    readonly Button retry;
    readonly TextBlock free = Ui.Secondary("");
    readonly TextBlock empty = Ui.Secondary(S.EmptyFolder, "BodyTextBlockStyle");
    readonly Grid emptyRow = new() { ColumnSpacing = 12, Visibility = Visibility.Collapsed };
    readonly InfoBar result = Ui.InfoBar();
    readonly ProgressBar progress = new() { Visibility = Visibility.Collapsed, Maximum = 100 };
    readonly TextBlock progressText = Ui.Secondary("");
    readonly StackPanel progressPanel;
    readonly Button up;
    readonly DropDownButton add;
    readonly Button export;
    readonly Button delete;
    /// <summary>Where the pane is, and the rules that always leave it a way out (<see cref="CardFolderNavigation"/>).</summary>
    readonly CardFolderNavigation where = new();
    Listing? listed;
    bool busy;
    bool locked;

    /// <summary>Another operation on the card runs (a write, an eject): nothing is started here meanwhile.</summary>
    public bool Locked
    {
        get => locked;
        set
        {
            locked = value;
            Update();
        }
    }

    /// <summary>
    /// The entries shown and the profile and folder they were listed from: every action on them goes
    /// there, whatever is chosen meanwhile.
    /// </summary>
    sealed record Listing(CardProfile Profile, IReadOnlyList<string> Path, IReadOnlyList<CardEntry> Entries)
    {
        public string At(params string[] more) => Profile.Home([.. Path, .. more]);
    }

    /// <summary>Why the card's files cannot be changed, shown at the top, with a button that does something about it.</summary>
    public sealed record Notice(string Message, string? Action = null, Action? Click = null);

    /// <param name="changed">After files were copied in or deleted: reads the card's info again and gives its free bytes.</param>
    /// <param name="notice">Why files cannot be changed on this card, when they cannot.</param>
    public CardFiles(CardSession session, IReadOnlyList<CardProfile> profiles, long freeBytes, bool writable, Notice? notice, Func<Task<bool>> checkBeforeWrite, Func<Task<long?>> changed)
    {
        this.session = session;
        client = session.Client;
        this.profiles = profiles;
        this.writable = writable;
        this.checkBeforeWrite = checkBeforeWrite;
        this.changed = changed;
        free.Text = S.PartitionFree(freeBytes);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(free, "CardFilesFree");
        up = Ui.Button(S.Up, () =>
        {
            if (where.Parent is { } parent) Go(where.Profile, parent);
        }, "\uE74A");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(up, "CardFilesUp");
        retry = Ui.Button(S.TryAgain, () =>
        {
            if (!busy && !locked && where.Reload() is { } token) _ = LoadAsync(token);
        }, "\uE72C");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(retry, "CardFilesRetry");
        retry.Visibility = Visibility.Collapsed;
        var addMenu = new MenuFlyout();
        var addFiles = new MenuFlyoutItem { Text = S.AddFilesMenu, Icon = new FontIcon { Glyph = "\uE8E5" } };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(addFiles, "CardAddFilesItem");
        addFiles.Click += (_, _) => _ = AddAsync(folder: false);
        var addFolder = new MenuFlyoutItem { Text = S.AddFolderMenu, Icon = new FontIcon { Glyph = "\uE8F4" } };
        addFolder.Click += (_, _) => _ = AddAsync(folder: true);
        addMenu.Items.Add(addFiles);
        addMenu.Items.Add(addFolder);
        add = new DropDownButton { Content = S.AddFiles, Flyout = addMenu };
        Ui.AutomationName(add, S.AddFiles);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(add, "CardAddFiles");
        export = Ui.Button(S.ExportTo, () => _ = ExportAsync(), "\uEDE1");
        delete = Ui.Button(S.Delete, () => _ = DeleteAsync(), "\uE74D");
        entries.SelectionChanged += (_, _) => Update();

        foreach (var p in profiles)
        {
            var item = new ListViewItem
            {
                Content = Ui.LeadingRow(8, Ui.Glyph("\uE77B", 14), Ui.Text(p.Name, wrap: false)),
                Tag = p,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            Ui.AutomationName(item, p.Name);
            profileList.Items.Add(item);
        }
        profileList.SelectionChanged += (_, _) =>
        {
            if ((profileList.SelectedItem as ListViewItem)?.Tag is CardProfile chosen && chosen != where.Profile) Go(chosen, []);
        };

        var header = new Grid { ColumnSpacing = 12, Padding = new Thickness(16, 0, 16, 0) };
        Columns(header);
        AddCell(header, Ui.Secondary(S.NameColumn), 0);
        AddCell(header, Ui.Secondary(S.SizeColumn), 1);
        AddCell(header, Ui.Secondary(S.ModifiedColumn), 2);

        var crumbsScroll = new ScrollViewer
        {
            Content = crumbs,
            HorizontalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var toolbar = new Grid { ColumnSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        toolbar.Children.Add(up);
        Grid.SetColumn(crumbsScroll, 1);
        toolbar.Children.Add(crumbsScroll);
        var actions = Ui.Wrap(8, add, export, delete);
        Grid.SetColumn(actions, 2);
        toolbar.Children.Add(actions);
        bool? toolbarStacked = null;
        toolbar.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var narrow = args.NewSize.Width < 560;
            if (toolbarStacked == narrow) return;
            toolbarStacked = narrow;
            Grid.SetColumnSpan(crumbsScroll, narrow ? 2 : 1);
            Grid.SetRow(actions, narrow ? 1 : 0);
            Grid.SetColumn(actions, narrow ? 0 : 2);
            Grid.SetColumnSpan(actions, narrow ? 3 : 1);
            toolbar.RowSpacing = narrow ? 8 : 0;
        };

        var foot = new Grid { ColumnSpacing = 12 };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foot.Children.Add(Ui.Secondary(S.DoubleClickHint));
        Grid.SetColumn(free, 1);
        foot.Children.Add(free);

        entries.MinHeight = 240;
        entries.MaxHeight = 460;
        empty.VerticalAlignment = VerticalAlignment.Center;
        emptyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        emptyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        emptyRow.Children.Add(empty);
        retry.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(retry, 1);
        emptyRow.Children.Add(retry);
        progressPanel = Ui.Stack(4, progressText, progress);
        progressPanel.Visibility = Visibility.Collapsed;
        var main = Ui.Stack(8, toolbar, header, entries, emptyRow, progressPanel, foot);
        var side = Ui.Stack(8, Ui.Strong(S.Profiles_), profileList);
        var layout = new Grid { ColumnSpacing = 16 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(side);
        Grid.SetColumn(main, 1);
        layout.Children.Add(main);
        bool? layoutStacked = null;
        layout.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var narrow = args.NewSize.Width < 620;
            if (layoutStacked == narrow) return;
            layoutStacked = narrow;
            layout.ColumnDefinitions[0].Width = narrow ? new GridLength(0) : GridLength.Auto;
            Grid.SetColumnSpan(side, narrow ? 2 : 1);
            Grid.SetRow(main, narrow ? 1 : 0);
            Grid.SetColumn(main, narrow ? 0 : 1);
            Grid.SetColumnSpan(main, narrow ? 2 : 1);
            layout.ColumnSpacing = narrow ? 0 : 16;
            layout.RowSpacing = narrow ? 12 : 0;
        };
        var bar = NoticeBar(notice) ?? (writable ? null : new InfoBar { Severity = InfoBarSeverity.Informational, Message = S.FilesReadOnly, IsOpen = true, IsClosable = false });
        if (profiles.Count == 0)
        {
            var none = Ui.Card(Ui.Secondary(S.NoCardProfiles, "BodyTextBlockStyle"), 24);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(none, "CardFilesNoProfiles");
            Content = bar is null ? none : Ui.Stack(12, bar, none);
            return;
        }
        var panel = Ui.Stack(12, result, Ui.Card(layout));
        if (bar is not null) panel.Children.Insert(0, bar);
        Content = panel;
        // The first profile at once, listed now: the pane is never left empty waiting for a choice.
        var first = where.Go(profiles[0], []);
        profileList.SelectedIndex = 0;
        _ = LoadAsync(first);
    }

    static InfoBar? NoticeBar(Notice? notice)
    {
        if (notice is null) return null;
        var bar = new InfoBar { Severity = InfoBarSeverity.Warning, Message = notice.Message, IsOpen = true, IsClosable = false };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(bar, "CardFilesNotice");
        if (notice is { Action: { } action, Click: { } click })
        {
            var button = new Button { Content = action };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, "CardFilesUpdateSystem");
            button.Click += (_, _) => click();
            bar.ActionButton = button;
        }
        return bar;
    }

    static void Columns(Grid grid)
    {
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
    }

    static void AddCell(Grid grid, FrameworkElement cell, int column)
    {
        cell.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(cell, column);
        grid.Children.Add(cell);
    }

    void Go(CardProfile? profile, IReadOnlyList<string> next)
    {
        if (profile is null || busy || locked) return;
        _ = LoadAsync(where.Go(profile, next));
    }

    /// <summary>The path's parts as buttons, the profile first; they stay enabled whatever the listing did.</summary>
    void ShowCrumbs()
    {
        crumbs.Children.Clear();
        var parts = where.Crumbs;
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0) crumbs.Children.Add(Ui.Secondary("›", "BodyTextBlockStyle"));
            var (name, to) = parts[i];
            var button = new HyperlinkButton { Content = Ui.Text(name, wrap: false), Padding = new Thickness(4, 2, 4, 2) };
            Ui.AutomationName(button, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, i == 0 ? "CardFilesHome" : $"CardFilesCrumb:{i}");
            var profile = where.Profile;
            button.Click += (_, _) => Go(profile, to);
            crumbs.Children.Add(button);
        }
    }

    /// <summary>
    /// Lists the folder chosen now. The entries shown before go at once, so nothing is done to them while
    /// another profile or folder loads, and a listing that comes back after a newer one started is dropped.
    /// </summary>
    /// <param name="token">From <see cref="CardFolderNavigation.Go"/>: the folder to list.</param>
    async Task LoadAsync(int token)
    {
        if (where.Profile is not { } from) return;
        var at = where.Path;
        listed = null;
        entries.Items.Clear();
        empty.Text = S.Loading;
        empty.Visibility = Visibility.Visible;
        ShowCrumbs();
        Update();
        List<CardEntry> found;
        try
        {
            // A card that does not answer is said, as a failure, and the pane can still go elsewhere.
            found = (await client.ListAsync(from.Home([.. at])).WaitAsync(CardFolderNavigation.ListTimeout))
                .OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception e)
        {
            var reason = e is TimeoutException ? S.CardNoAnswer : S.CardError(e);
            if (!where.Fail(token, reason)) return;
            App.Log($"Card: listing {from.Home([.. at])} failed", e);
            empty.Text = S.FolderUnreadable(reason);
            empty.Visibility = Visibility.Visible;
            Update();
            return;
        }
        if (!where.Done(token)) return;
        var listing = new Listing(from, at, found);
        listed = listing;
        foreach (var entry in found)
        {
            var row = new Grid { ColumnSpacing = 12 };
            Columns(row);
            AddCell(row, Ui.LeadingRow(8, Ui.Glyph(entry.IsDirectory ? "\uE8B7" : "\uE8A5", 16), Ui.Text(entry.Name, wrap: false)), 0);
            AddCell(row, Ui.Secondary(entry.IsDirectory ? "—" : S.FileSize(entry.Bytes)), 1);
            AddCell(row, Ui.Secondary(S.Day(entry.Modified)), 2);
            var item = new ListViewItem { Content = row, Tag = entry, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            Ui.AutomationName(item, entry.Name);
            if (entry.IsDirectory) item.DoubleTapped += (_, _) =>
            {
                if (listed == listing && where.Profile == listing.Profile) Go(listing.Profile, [.. listing.Path, entry.Name]);
            };
            entries.Items.Add(item);
        }
        empty.Text = S.EmptyFolder;
        empty.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Update();
    }

    /// <summary>The listing shown and the entries selected in it.</summary>
    (Listing From, List<CardEntry> Entries)? Selected() =>
        listed is { } listing && entries.SelectedItems.OfType<ListViewItem>().Select(i => (CardEntry)i.Tag).ToList() is { Count: > 0 } chosen ? (listing, chosen) : null;

    void Update()
    {
        // Going elsewhere needs nothing but no operation running: never a listing that came back.
        var navigate = CardFolderNavigation.CanNavigate(busy || locked);
        var ready = where.CanAct(busy || locked || session.Busy) && listed is not null;
        var any = ready && entries.SelectedItems.Count > 0;
        up.IsEnabled = navigate && where.Parent is not null;
        foreach (var part in crumbs.Children.OfType<HyperlinkButton>()) part.IsEnabled = navigate;
        retry.Visibility = where.State == CardFolderState.Failed ? Visibility.Visible : Visibility.Collapsed;
        retry.IsEnabled = navigate;
        emptyRow.Visibility = empty.Visibility == Visibility.Visible || retry.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        add.IsEnabled = ready && writable;
        export.IsEnabled = any;
        delete.IsEnabled = any && writable;
        profileList.IsEnabled = entries.IsEnabled = navigate;
    }

    /// <summary>
    /// One operation, holding the card until it and the listing after it are done; with
    /// <paramref name="changes"/> (a copy in or a delete) the card's info is read again first.
    /// </summary>
    async Task RunAsync(Func<Task> work, bool changes)
    {
        if (busy || locked || session.Busy) return;
        busy = true;
        result.IsOpen = false;
        Update();
        try
        {
            await session.RunAsync(async () =>
            {
                try
                {
                    await work();
                }
                catch (Exception e)
                {
                    Say(InfoBarSeverity.Error, S.CardError(e));
                }
                progress.Visibility = Visibility.Collapsed;
                progressText.Text = "";
                progressPanel.Visibility = Visibility.Collapsed;
                if (changes)
                {
                    try
                    {
                        if (await changed() is { } bytes) free.Text = S.PartitionFree(bytes);
                    }
                    catch (Exception e)
                    {
                        App.Log(e);
                    }
                }
                if (where.Reload() is { } token) await LoadAsync(token);
            });
        }
        finally
        {
            busy = false;
            Update();
        }
    }

    void Say(InfoBarSeverity severity, string message)
    {
        result.Severity = severity;
        result.Message = message;
        result.IsOpen = true;
    }

    Progress<CardProgress> Progress(string name) => new Progress<CardProgress>(p =>
    {
        progressPanel.Visibility = Visibility.Visible;
        progress.Visibility = Visibility.Visible;
        progress.IsIndeterminate = p.Total <= 0;
        if (p.Total > 0) progress.Value = Math.Clamp((double)p.Done / p.Total * 100, 0, 100);
        progressText.Text = S.Copying(p.Name is { Length: > 0 } n && n is not ("preparing" or "copying") ? n : name);
    });

    /// <summary>Copies files, or a folder, of this PC into the folder shown. A name taken gets " (2)".</summary>
    async Task AddAsync(bool folder)
    {
        if (listed is not { } into || !writable) return;
        var window = App.Current!.Window!.AppWindow.Id;
        List<string> sources;
        if (folder)
        {
            var picked = await new FolderPicker(window).PickSingleFolderAsync();
            sources = picked?.Path is { Length: > 0 } p ? [p] : [];
        }
        else
        {
            var picker = new FileOpenPicker(window);
            picker.FileTypeFilter.Add("*");
            sources = (await picker.PickMultipleFilesAsync()).Select(f => f.Path).Where(p => p.Length > 0).ToList();
        }
        if (sources.Count == 0) return;
        await RunAsync(async () =>
        {
            if (!await checkBeforeWrite()) return;
            long files = 0;
            int links = 0, other = 0;
            foreach (var source in sources)
            {
                var copied = await client.PutAsync(source, into.At(), Progress(Path.GetFileName(source)));
                files += copied.Files;
                links += copied.Skipped.Count(s => s.Reason is "link" or "special");
                other += copied.Skipped.Count(s => s.Reason is not ("link" or "special"));
            }
            Say(links + other > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success, $"{S.CopiedFiles(files)} {S.SkippedFiles(links, other)}".Trim());
        }, changes: true);
    }

    /// <summary>Copies what is selected to a folder of this PC, renamed as Windows needs.</summary>
    async Task ExportAsync()
    {
        if (Selected() is not ({ } from, { } chosen)) return;
        var picked = await new FolderPicker(App.Current!.Window!.AppWindow.Id).PickSingleFolderAsync();
        if (picked?.Path is not { Length: > 0 } folder) return;
        await RunAsync(async () =>
        {
            long files = 0, skipped = 0;
            foreach (var entry in chosen)
            {
                var destination = Core.Card.HostNames.Unique(folder, Core.Card.HostNames.ForWindows(entry.Name));
                var copied = await client.GetAsync(from.At(entry.Name), destination, Progress(entry.Name));
                files += copied.Files;
                skipped += copied.Skipped.Count;
            }
            Say(skipped > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success, $"{S.CopiedFiles(files)} {S.SkippedFiles((int)skipped, 0)}".Trim());
        }, changes: false);
    }

    async Task DeleteAsync()
    {
        if (Selected() is not ({ } from, { } chosen) || !writable) return;
        var title = chosen.Count == 1 ? S.DeleteFromCard(chosen[0].Name) : S.DeleteItems(chosen.Count);
        if (!await Ui.ConfirmAsync(XamlRoot, title, S.DeleteCannotUndo, S.Delete, destructive: true)) return;
        await RunAsync(async () =>
        {
            if (!await checkBeforeWrite()) return;
            foreach (var entry in chosen) await client.RemoveAsync(from.At(entry.Name));
        }, changes: true);
    }
}
