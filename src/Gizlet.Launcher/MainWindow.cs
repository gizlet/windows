using System.Runtime.InteropServices;
using Gizlet.Core.Profiles;
using Gizlet.Launcher.Pages;
using Gizlet.Launcher.Services;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace Gizlet.Launcher;

/// <summary>
/// The window: Mica behind a title bar of its own, a Fluent side bar (Discover, Games, Apps,
/// Library, Updates, TF card, Virtual LAN with how many LANs this PC hosts, Gizlets, Logs, the
/// account's handhelds, the current profile and Settings) and the Launcher update banner.
/// </summary>
sealed partial class MainWindow : Window
{
    readonly Services.Launcher launcher;
    readonly TrayIcon trayIcon;
    readonly Grid root;
    readonly bool customTitleBar;
    readonly NavigationView navigation = new();
    readonly InfoBar updateBar = Ui.InfoBar();
    readonly Dictionary<string, LauncherPage> pages = [];
    readonly List<object> handheldItems = [];
    string? handheldsShown;
    NavigationViewItem? lanItem;
    int lanBadge = -1;
    readonly TextBlock titleText = new();
    Grid? titleBarGrid;
    bool dpiSubscribed;
    string current = "apps";
    Core.SemVersion? dismissedUpdate;
    bool quitting;

    public MainWindow(Services.Launcher launcher)
    {
        this.launcher = launcher;
        if (MicaController.IsSupported())
        {
            root = new Grid();
            SystemBackdrop = new MicaBackdrop();
        }
        else
        {
            // Mica requires Windows 11; paint the window surface with the matching Fluent theme brush on Windows 10.
            root = Ui.Themed<Grid>("Grid", "Background=\"{ThemeResource SolidBackgroundFillColorBaseBrush}\"");
        }
        customTitleBar = AppWindowTitleBar.IsCustomizationSupported();
        var tallTitleBar = false;
        if (customTitleBar)
        {
            ExtendsContentIntoTitleBar = true;
            try
            {
                AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
                tallTitleBar = true;
            }
            catch (COMException)
            {
            }
            catch (NotImplementedException)
            {
            }
        }
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "gizlet.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        ApplyMinimumSize();

        Grid? titleBar = null;
        if (customTitleBar)
        {
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(tallTitleBar ? 48 : 32) });
            titleBar = TitleBar();
            titleBarGrid = titleBar;
            root.Children.Add(titleBar);
        }
        else
        {
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(0) });
        }
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        updateBar.Margin = new Thickness(16, 0, 16, 8);
        Grid.SetRow(updateBar, 1);
        root.Children.Add(updateBar);
        Grid.SetRow(navigation, 2);
        root.Children.Add(navigation);
        root.Loaded += (_, _) =>
        {
            ApplyMinimumSize();
            UpdateTitleBarInsets();
            if (!dpiSubscribed && root.XamlRoot is { } xamlRoot)
            {
                dpiSubscribed = true;
                xamlRoot.Changed += (_, _) =>
                {
                    ApplyMinimumSize();
                    UpdateTitleBarInsets();
                };
            }
        };
        Content = root;
        if (titleBar is not null) SetTitleBar(titleBar);

        navigation.PaneDisplayMode = NavigationViewPaneDisplayMode.Auto;
        // Stay in the 48px Compact icon rail instead of Minimal mode so the floating hamburger never overlaps page titles.
        navigation.CompactModeThresholdWidth = 0;
        navigation.IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed;
        navigation.IsSettingsVisible = false;
        navigation.OpenPaneLength = 260;
        navigation.SelectionChanged += (_, e) =>
        {
            var tag = (e.SelectedItem as NavigationViewItem)?.Tag as string;
            if (tag is not null && tag != current) Navigate(tag);
        };
        navigation.ItemInvoked += (_, e) =>
        {
            if (e.InvokedItemContainer?.Tag is "profile") Navigate("settings");
        };
        AddAccelerators();

        updateBar.Closed += (_, _) =>
        {
            dismissedUpdate = launcher.Updates.Available?.Version;
            launcher.Updates.Dismiss();
        };
        launcher.Updates.Changed += (_, _) => DispatcherQueue.TryEnqueue(ShowUpdate);
        launcher.SiteChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            dismissedUpdate = null;
            ShowUpdate();
        });
        launcher.ProfileChanged += (_, _) => Rebuild();
        launcher.Lan.Changed += (_, _) => DispatcherQueue.TryEnqueue(ShowHandhelds);
        launcher.VirtualLan.Changed += (_, _) => ShowLanBadge();
        // Quit Gizlet in the tray's menu ends an upload, which can go on later; never a card write.
        trayIcon = new TrayIcon(Handle, () => App.Current?.BringToFront(), () =>
        {
            quitting = true;
            Close();
        });
        launcher.Publishing.Changed += (_, _) => trayIcon.SetTip(launcher.Publishing.TrayText);
        launcher.Publishing.Progressed += (_, _) => trayIcon.SetTip(launcher.Publishing.TrayText);
        launcher.Publishing.Noticed += (_, notice) => DispatcherQueue.TryEnqueue(() => trayIcon.Notify(S.Publish, notice.Text));
        Closed += (_, e) =>
        {
            // Keep the window open while a data-folder migration is active so it can finish or cancel cleanly.
            if (launcher.DataFolderMigrating)
            {
                quitting = false;
                e.Handled = true;
                return;
            }
            // A card write must finish, and an upload or its checks go on; the window only hides until then.
            if (launcher.Flash.Busy || launcher.Publishing.Busy && !quitting)
            {
                quitting = false;
                e.Handled = true;
                AppWindow.Hide();
            }
            else
            {
                trayIcon.Dispose();
                launcher.Dispose();
            }
        };
        Rebuild();
    }

    public nint Handle => Win32Interop.GetWindowFromWindowId(AppWindow.Id);

    public void Show(bool minimized)
    {
        if (!AppWindow.IsVisible)
        {
            // 1180 x 780 at this monitor's scale, but never larger than its work area: centred on it.
            var scale = GetDpiForWindow(Handle) / 96.0;
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            var width = Math.Min((int)(1180 * scale), area.Width);
            var height = Math.Min((int)(780 * scale), area.Height);
            AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        }
        Activate();
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            if (minimized) presenter.Minimize();
            else if (presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
        }
        if (!minimized) Services.Native.Focus(Handle);
    }

    void ApplyMinimumSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        var scale = WindowScale();
        presenter.PreferredMinimumWidth = (int)Math.Ceiling(720 * scale);
        presenter.PreferredMinimumHeight = (int)Math.Ceiling(520 * scale);
    }

    double WindowScale()
    {
        var dpi = GetDpiForWindow(Handle);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    void UpdateTitleBarInsets()
    {
        if (!customTitleBar || titleBarGrid is null) return;
        try
        {
            var scale = WindowScale();
            var left = Math.Max(16, AppWindow.TitleBar.LeftInset / scale);
            var right = AppWindow.TitleBar.RightInset > 0 ? AppWindow.TitleBar.RightInset / scale : 140;
            titleBarGrid.Padding = new Thickness(left, 0, right, 0);
        }
        catch (COMException)
        {
        }
        catch (NotImplementedException)
        {
        }
    }

    Grid TitleBar()
    {
        var bar = new Grid { Padding = new Thickness(16, 0, 140, 0) };
        var icon = new Image { Width = 16, Height = 16, Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "gizlet-32.png"))) };
        titleText.Style = Ui.Resource<Style>("CaptionTextBlockStyle");
        titleText.VerticalAlignment = VerticalAlignment.Center;
        bar.Children.Add(Ui.Row(12, icon, titleText));
        return bar;
    }

    /// <summary>Builds every page again, in the profile's language and theme.</summary>
    void Rebuild()
    {
        foreach (var page in pages.Values) page.Hidden();
        pages.Clear();
        Title = S.AppName;
        titleText.Text = S.AppName;
        root.RequestedTheme = launcher.Settings.Theme switch
        {
            ThemeChoice.Light => ElementTheme.Light,
            ThemeChoice.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        if (customTitleBar)
        {
            try
            {
                AppWindow.TitleBar.PreferredTheme = launcher.Settings.Theme switch
                {
                    ThemeChoice.Light => TitleBarTheme.Light,
                    ThemeChoice.Dark => TitleBarTheme.Dark,
                    _ => TitleBarTheme.UseDefaultAppMode,
                };
            }
            catch (COMException)
            {
            }
            catch (NotImplementedException)
            {
            }
        }

        navigation.MenuItems.Clear();
        navigation.MenuItems.Add(Item("discover", S.Discover, "\uE734"));
        navigation.MenuItems.Add(Item("games", S.Games, "\uE7FC"));
        navigation.MenuItems.Add(Item("store-apps", S.Apps, "\uE71D"));
        navigation.MenuItems.Add(new NavigationViewItemHeader { Content = S.OnThisPc });
        navigation.MenuItems.Add(Item("apps", S.Library, "\uE8F1"));
        navigation.MenuItems.Add(Item("updates", S.Updates, "\uE895"));
        navigation.MenuItems.Add(Item("flash", S.Flash, "\uE88E"));
        lanItem = Item("lan", S.VirtualLan, "\uE968");
        lanBadge = -1;
        ShowLanBadge();
        navigation.MenuItems.Add(lanItem);
        navigation.MenuItems.Add(Item("logs", S.Logs, "\uE9D9"));
        navigation.MenuItems.Add(new NavigationViewItemHeader { Content = S.Developer });
        navigation.MenuItems.Add(Item("publish", S.Publish, "\uE7B8"));
        handheldItems.Clear();
        handheldsShown = null;
        ShowHandhelds();
        navigation.FooterMenuItems.Clear();
        var profile = Item("profile", launcher.Profile.Name, "\uE77B");
        profile.SelectsOnInvoked = false;
        ToolTipService.SetToolTip(profile, S.Profiles);
        navigation.FooterMenuItems.Add(profile);
        navigation.FooterMenuItems.Add(Item("settings", S.Settings, "\uE713"));
        Navigate(current);
        ShowUpdate();
    }

    /// <summary>
    /// The side bar's Handhelds group: All handhelds and each of the account's handhelds with a dot for
    /// how it stands, or Find handhelds when signed out. Built again whenever the list changes.
    /// </summary>
    void ShowHandhelds()
    {
        var lan = launcher.Lan;
        var unmatchedUsb = lan.UnmatchedUsbHandhelds.Count;
        // Only when what it shows changed: looking again changes nothing here most of the time.
        var shown = lan.SignedIn
            ? $"usb:{unmatchedUsb}\n" + string.Join('\n', (lan.Devices ?? []).Select(d => $"{d.Id}\t{d.Shown}\t{lan.StateOf(d)}"))
            : $"signed out:{lan.UsbHandhelds.Count}";
        if (shown == handheldsShown && handheldItems.Count > 0) return;
        handheldsShown = shown;
        foreach (var old in handheldItems) navigation.MenuItems.Remove(old);
        handheldItems.Clear();
        handheldItems.Add(new NavigationViewItemHeader { Content = S.Handhelds });
        if (!lan.SignedIn)
        {
            var findItem = Item("handhelds", S.FindHandhelds, "\uE721");
            if (lan.UsbHandhelds.Count > 0) findItem.InfoBadge = new InfoBadge { Value = lan.UsbHandhelds.Count };
            handheldItems.Add(findItem);
        }
        else
        {
            var allItem = Item("handhelds", S.AllHandhelds, "\uE7FC");
            if (unmatchedUsb > 0) allItem.InfoBadge = new InfoBadge { Value = unmatchedUsb };
            handheldItems.Add(allItem);
            foreach (var device in lan.Devices ?? [])
            {
                var state = lan.StateOf(device);
                var tag = HandheldPage.TagFor(device.Id);
                var item = new NavigationViewItem { Content = device.Shown, Tag = tag, Icon = StateDot(state) };
                Ui.AutomationName(item, device.Shown);
                ToolTipService.SetToolTip(item, S.HandheldState(state));
                handheldItems.Add(item);
            }
        }
        foreach (var item in handheldItems) navigation.MenuItems.Add(item);
        var selected = navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item => item.Tag as string == current);
        if (selected is not null && !ReferenceEquals(navigation.SelectedItem, selected)) navigation.SelectedItem = selected;
    }

    /// <summary>How many LANs this PC hosts, on the side bar's Virtual LAN item.</summary>
    void ShowLanBadge()
    {
        var hosted = launcher.VirtualLan.HostedHere;
        if (lanItem is null || hosted == lanBadge) return;
        lanBadge = hosted;
        lanItem.InfoBadge = hosted > 0 ? new InfoBadge { Value = hosted } : null;
    }

    /// <summary>A dot in the color of a handheld's state: success on this network, caution when it needs something, grey otherwise.</summary>
    static PathIcon StateDot(Core.Lan.HandheldState state)
    {
        var brush = state switch
        {
            Core.Lan.HandheldState.OnNetwork => "SystemFillColorSuccessBrush",
            Core.Lan.HandheldState.AccessOff or Core.Lan.HandheldState.NeedsUpdate => "SystemFillColorCautionBrush",
            Core.Lan.HandheldState.Mismatch => "SystemFillColorCriticalBrush",
            _ => "TextFillColorTertiaryBrush",
        };
        var dot = Ui.Themed<PathIcon>("PathIcon", $"Foreground=\"{{ThemeResource {brush}}}\"");
        dot.Data = new EllipseGeometry { Center = new global::Windows.Foundation.Point(8, 8), RadiusX = 4.5, RadiusY = 4.5 };
        return dot;
    }

    static NavigationViewItem Item(string tag, string text, string glyph)
    {
        var item = new NavigationViewItem { Content = text, Tag = tag, Icon = new FontIcon { Glyph = glyph } };
        Ui.AutomationName(item, text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, $"Nav:{tag}");
        return item;
    }

    public void Navigate(string tag)
    {
        if (tag == "store") tag = "discover";
        if (pages.TryGetValue(current, out var old) && current != tag) old.Hidden();
        current = tag;
        if (!pages.TryGetValue(tag, out var page))
        {
            page = tag switch
            {
                "discover" => new StorePage(launcher, StoreMode.Discover),
                "games" => new StorePage(launcher, StoreMode.Games),
                "store-apps" => new StorePage(launcher, StoreMode.Apps),
                "updates" => new UpdatesPage(launcher),
                "flash" => new CardPage(launcher),
                "lan" => new LanPage(launcher),
                "publish" => new PublishPage(launcher),
                "logs" => new LogsPage(launcher),
                "settings" => new SettingsPage(launcher),
                "controllers" => new ControllersPage(launcher),
                "handhelds" => new HandheldsPage(launcher),
                _ when HandheldPage.IdOf(tag) is { } id => new HandheldPage(launcher, id),
                _ => new AppsPage(launcher),
            };
            pages[tag] = page;
        }
        navigation.Content = page;
        page.Shown();
        var selected = navigation.MenuItems.Concat(navigation.FooterMenuItems)
            .OfType<NavigationViewItem>().FirstOrDefault(item => item.Tag as string == tag);
        if (!ReferenceEquals(navigation.SelectedItem, selected)) navigation.SelectedItem = selected;
    }

    public T Page<T>(string tag) where T : LauncherPage
    {
        if (tag == "store") tag = "discover";
        Navigate(tag);
        return (T)pages[tag];
    }

    void AddAccelerators()
    {
        void Add(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, e) =>
            {
                action();
                e.Handled = true;
            };
            root.KeyboardAccelerators.Add(accelerator);
        }
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Add(VirtualKey.Number1, VirtualKeyModifiers.Control, () => Navigate("apps"));
        Add(VirtualKey.Number2, VirtualKeyModifiers.Control, () => Navigate("discover"));
        Add(VirtualKey.Number3, VirtualKeyModifiers.Control, () => Navigate("flash"));
        Add(VirtualKey.Number4, VirtualKeyModifiers.Control, () => Navigate("logs"));
        Add(VirtualKey.Number5, VirtualKeyModifiers.Control, () => Navigate("updates"));
        Add(VirtualKey.Number6, VirtualKeyModifiers.Control, () => Navigate("publish"));
        Add(VirtualKey.Number7, VirtualKeyModifiers.Control, () => Navigate("handhelds"));
        Add((VirtualKey)188, VirtualKeyModifiers.Control, () => Navigate("settings"));
        Add(VirtualKey.F, VirtualKeyModifiers.Control, () =>
        {
            if (!pages.TryGetValue(current, out var page) || !page.FocusSearch()) Page<StorePage>("discover").FocusSearch();
        });
        Add(VirtualKey.O, VirtualKeyModifiers.Control, () => _ = Page<AppsPage>("apps").ImportAsync());
        Add(VirtualKey.F5, VirtualKeyModifiers.None, () =>
        {
            if (pages.TryGetValue(current, out var page)) page.Refresh();
        });
    }

    /// <summary>The banner for a new Launcher: its version and notes, and what the update is doing.</summary>
    void ShowUpdate()
    {
        var updates = launcher.Updates;
        var update = updates.Available;
        updateBar.ActionButton = null;
        switch (updates.State)
        {
            case UpdateState.Available when update is not null && update.Version != dismissedUpdate:
                updateBar.Severity = InfoBarSeverity.Informational;
                updateBar.Title = S.NewLauncher(update.Version.ToString());
                updateBar.Message = update.Manifest.NotesIn(S.Language);
                updateBar.ActionButton = Ui.Button(S.InstallUpdate, () => _ = updates.InstallAsync(), accent: true);
                updateBar.IsOpen = true;
                break;
            case UpdateState.Downloading:
                updateBar.Severity = InfoBarSeverity.Informational;
                updateBar.Title = S.UpdateDownloading;
                updateBar.Message = $"{updates.Progress:P0}";
                updateBar.IsOpen = true;
                break;
            case UpdateState.Verifying or UpdateState.Installing:
                updateBar.Severity = InfoBarSeverity.Informational;
                updateBar.Title = S.UpdateVerifying;
                updateBar.Message = "";
                updateBar.IsOpen = true;
                break;
            case UpdateState.WaitingForFlash or UpdateState.WaitingForGames:
                updateBar.Severity = InfoBarSeverity.Warning;
                updateBar.Title = updates.State == UpdateState.WaitingForFlash ? S.UpdateWaitsForFlash : S.UpdateWaitsForApps;
                updateBar.Message = "";
                updateBar.IsOpen = true;
                break;
            case UpdateState.Failed:
                updateBar.Severity = InfoBarSeverity.Error;
                updateBar.Title = S.UpdateFailed(updates.Failure ?? "");
                updateBar.Message = "";
                updateBar.ActionButton = Ui.Button(S.Retry, () => _ = updates.InstallAsync());
                updateBar.IsOpen = true;
                break;
            default:
                updateBar.IsOpen = false;
                break;
        }
        if (pages.TryGetValue("updates", out var page)) ((UpdatesPage)page).ShowLauncherUpdate();
        if (pages.TryGetValue("settings", out var settings)) ((SettingsPage)settings).ShowLauncherUpdate();
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);
}
