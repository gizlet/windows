using System.Runtime.InteropServices;
using Gizlet.Core;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;
using Gizlet.Core.Store;
using Gizlet.Launcher.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using static Gizlet.Launcher.Pages.Looks;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// One of the account's handhelds, opened over Wi-Fi: the steps of opening it (found on this network,
/// confirmed with gizlet.io, an encrypted connection), or why it cannot be opened, including the alarm
/// for a key that is not the one gizlet.io recorded; once open, its Apps (install from favorites or a
/// .gzl, update from the Store, uninstall), Files (its places, folders, upload, download, new folder,
/// delete) and System (versions and storage, restarts, a runtime or Launcher from a file, the log).
/// Every change happens on the handheld at once.
/// </summary>
sealed class HandheldPage : LauncherPage
{
    const string Prefix = "handheld:";
    static readonly TimeSpan StatusPollInterval = TimeSpan.FromSeconds(15);

    readonly string id;
    readonly LanHandhelds lan;
    readonly StackPanel body = new() { Spacing = 16 };
    readonly InfoBar message = Ui.InfoBar();
    readonly TransferBar transferBar = new();
    readonly Dictionary<string, (string Version, ReleaseChannel Channel)> updates = new(StringComparer.Ordinal);
    /// <summary>The channel the handheld follows for each Store install, from its <c>origins.json</c>.</summary>
    Dictionary<string, ReleaseChannel> channels = new(StringComparer.Ordinal);
    readonly HashSet<string> busy = new(StringComparer.Ordinal);
    readonly List<(string Id, string Path, TextBlock Value)> systemStorageTexts = [];
    ConnectStep step;
    bool connecting;
    bool removing;
    bool closed;
    bool pageVisible;
    bool pollingInfo;
    Microsoft.UI.Dispatching.DispatcherQueueTimer? statusTimer;
    Panel? headerChips;
    Exception? failure;
    string tab = "apps";
    HandheldInfo? info;
    HandheldPrograms? programs;
    string? programsError;
    HandheldFolder? folder;
    string? folderPath;
    string? folderError;
    string logUnit = HandheldLogs.AllUnit;
    string? rawLogs;
    string? clearedLogSnapshot;
    string? logs;
    bool logsLoading;
    bool pendingLogScrollToBottom;
    int logLoads;
    TextBox? logBox;
    TextBlock? logHint;
    Button? logShowButton;
    Button? logClearButton;
    Button? logCopyButton;
    ListView? entries;
    int loads;
    int listings;

    /// <summary>The upload or download running, which Cancel on the transfer bar stops.</summary>
    CancellationTokenSource? transfer;

    public HandheldPage(Services.Launcher launcher, string id) : base(launcher)
    {
        this.id = id;
        lan = launcher.Lan;
        var page = Ui.Page(Ui.Stack(16, message, body));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(page, "HandheldScroll");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(transferBar, "HandheldTransferBar");
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(page);
        Grid.SetRow(transferBar, 1);
        root.Children.Add(transferBar);
        Content = root;
        Unloaded += (_, _) =>
        {
            pageVisible = false;
            StopStatusPolling();
        };
    }

    /// <summary>The window's tag for the page of handheld <paramref name="id"/>.</summary>
    public static string TagFor(string id) => Prefix + id;

    /// <summary>The handheld a tag names, if it is one of these pages'.</summary>
    public static string? IdOf(string tag) => tag.StartsWith(Prefix, StringComparison.Ordinal) ? tag[Prefix.Length..] : null;

    HandheldClient? Client => lan.Connected(id);

    public override void Shown()
    {
        pageVisible = true;
        lan.Changed -= OnChanged;
        lan.Changed += OnChanged;
        Render();
        if (Client is null && !connecting && !closed) _ = ConnectAsync();
        else if (Client is not null && info is null) _ = LoadAsync();
        else if (Client is not null) _ = PollStatusAsync();
        SyncStatusPolling();
    }

    public override void Hidden()
    {
        pageVisible = false;
        StopStatusPolling();
        lan.Changed -= OnChanged;
    }

    public override void Refresh()
    {
        if (Client is null)
        {
            _ = ConnectAsync();
            return;
        }
        _ = LoadAsync();
    }

    void OnChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        // Opened or closed elsewhere (the Publish page, signing out): what is shown follows.
        if (Client is null && info is not null)
        {
            info = null;
            ResetLogs();
        }
        SyncStatusPolling();
        Render();
    });

    void SyncStatusPolling()
    {
        if (!pageVisible || Client is null)
        {
            StopStatusPolling();
            return;
        }
        if (statusTimer is null)
        {
            statusTimer = DispatcherQueue.CreateTimer();
            statusTimer.Interval = StatusPollInterval;
            statusTimer.IsRepeating = true;
            statusTimer.Tick += (_, _) => _ = PollStatusAsync();
        }
        if (!statusTimer.IsRunning) statusTimer.Start();
    }

    void StopStatusPolling() => statusTimer?.Stop();

    void ResetLogs()
    {
        logLoads++;
        logUnit = HandheldLogs.AllUnit;
        rawLogs = null;
        clearedLogSnapshot = null;
        logs = null;
        logsLoading = false;
        pendingLogScrollToBottom = false;
    }

    /// <summary>
    /// Refreshes battery and storage from <c>/api/info</c> in place while the page is visible,
    /// without clearing the visual tree or disrupting active selections, menus, or log scrolling.
    /// </summary>
    async Task PollStatusAsync()
    {
        if (!pageVisible || pollingInfo || connecting || transfer is not null) return;
        if (Client is not { } client || info is null) return;
        pollingInfo = true;
        var load = loads;
        try
        {
            var fresh = await client.InfoAsync();
            if (!pageVisible || load != loads || !ReferenceEquals(Client, client)) return;
            var changed = HandheldLogs.StatusChanged(info.System, fresh.System);
            info = fresh;
            if (!changed) return;
            if (headerChips is not null) PopulateStatusChips(headerChips, fresh);
            if (tab == "system") UpdateSystemStorageInPlace(fresh);
        }
        catch (HandheldException)
        {
            // Transient background poll failures stay quiet; explicit actions or Refresh surface disconnects.
        }
        finally
        {
            pollingInfo = false;
        }
    }

    void UpdateSystemStorageInPlace(HandheldInfo fresh)
    {
        var storages = fresh.System.Storage;
        if (storages.Count == systemStorageTexts.Count)
        {
            var sameLayout = true;
            for (var i = 0; i < storages.Count; i++)
            {
                if (!string.Equals(storages[i].Id, systemStorageTexts[i].Id, StringComparison.Ordinal)
                    || !string.Equals(storages[i].Path, systemStorageTexts[i].Path, StringComparison.Ordinal))
                {
                    sameLayout = false;
                    break;
                }
            }
            if (sameLayout)
            {
                for (var i = 0; i < storages.Count; i++)
                {
                    var storage = storages[i];
                    systemStorageTexts[i].Value.Text = S.StorageLine(S.Size(storage.Free), S.Size(storage.Total), storage.Fs ?? "");
                }
                return;
            }
        }
        // Storage volumes changed (for example, TF2 inserted or ejected): rebuild unless the user is selecting log text.
        if (logBox is not { SelectionLength: > 0 }) Render();
    }

    void Say(string text, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        message.Severity = severity;
        message.Message = text;
        message.ActionButton = null;
        message.IsOpen = true;
    }

    void FailLocalTransfer(string operation, LocalTransferException error)
    {
        App.Log($"Handheld: {operation} failed", error);
        Say(S.LocalTransferError(error), InfoBarSeverity.Error);
    }

    void FailLocalTransfer(string operation, LocalTransferStage stage, string localPath, Exception error) =>
        FailLocalTransfer(operation, LocalTransferException.From(stage, localPath, error));

    void CancelTransfer() => transfer?.Cancel();

    /// <summary>Runs an upload or download that Cancel on the transfer bar can stop; one at a time.</summary>
    async Task TransferAsync(Func<CancellationToken, Task> run)
    {
        if (transfer is not null) return;
        using var cancel = new CancellationTokenSource();
        transfer = cancel;
        try
        {
            await run(cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Say(S.TransferCancelled, InfoBarSeverity.Warning);
        }
        finally
        {
            transfer = null;
            transferBar.Update(null, immediate: true);
        }
    }

    // --- Opening -------------------------------------------------------------------------------

    async Task ConnectAsync()
    {
        if (connecting || lan.Find(id) is not { } device) return;
        connecting = true;
        closed = false;
        failure = null;
        step = ConnectStep.Finding;
        Render();
        try
        {
            await lan.ConnectAsync(device, new Progress<ConnectStep>(s =>
            {
                if (s <= step) return;
                step = s;
                Render();
            }));
        }
        catch (Exception e) when (e is HandheldException or GizletException or HttpRequestException or IOException)
        {
            failure = e;
        }
        finally
        {
            connecting = false;
        }
        Render();
        if (Client is not null) await LoadAsync();
    }

    async Task DisconnectAsync()
    {
        transfer?.Cancel();
        closed = true;
        StopStatusPolling();
        info = null;
        programs = null;
        channels = new(StringComparer.Ordinal);
        folder = null;
        ResetLogs();
        await lan.DisconnectAsync(id);
        Render();
    }

    /// <summary>The handheld, then what the tab shown needs.</summary>
    async Task LoadAsync()
    {
        if (Client is not { } client) return;
        var load = ++loads;
        try
        {
            info = await client.InfoAsync();
            if (load != loads) return;
            SyncStatusPolling();
            Render();
            switch (tab)
            {
                case "files":
                    await OpenFolderAsync(folderPath ?? info.Places.FirstOrDefault()?.Path ?? "/");
                    break;
                case "system":
                    break;
                default:
                    await LoadProgramsAsync();
                    break;
            }
        }
        catch (HandheldException e)
        {
            Lost(e);
        }
    }

    /// <summary>A request that found nothing there any more: the handheld is opened again on Try again.</summary>
    void Lost(HandheldException e)
    {
        // Closed here (Disconnect, signing out): the page already says so.
        if (e.Code == HandheldException.Closed)
        {
            Render();
            return;
        }
        if (e.Code == HandheldException.Network || e.IsUnauthorized)
        {
            StopStatusPolling();
            failure = e;
            _ = lan.DisconnectAsync(id);
            info = null;
            ResetLogs();
            Render();
            return;
        }
        Say(S.HandheldError(e), InfoBarSeverity.Error);
    }

    // --- Rendering -------------------------------------------------------------------------------

    void Render()
    {
        headerChips = null;
        systemStorageTexts.Clear();
        logBox = null;
        logHint = null;
        logShowButton = null;
        logClearButton = null;
        logCopyButton = null;
        body.Children.Clear();
        if (lan.Find(id) is not { } device)
        {
            body.Children.Add(Ui.Card(Ui.Stack(12, Ui.Text(lan.SignedIn ? S.HandheldGone : S.FindHandheldsBody),
                Ui.Button(S.AllHandhelds, () => Window.Navigate("handhelds"), "\uE7FC"))));
            return;
        }
        body.Children.Add(Header(device));
        if (Client is null)
        {
            body.Children.Add(failure is HandheldIdentityException mismatch ? Alarm(device, mismatch)
                : connecting ? Steps(device)
                : Unopened(device));
            return;
        }
        body.Children.Add(Tabs());
        body.Children.Add(tab switch
        {
            "files" => FilesTab(),
            "system" => SystemTab(),
            _ => AppsTab(),
        });
    }

    StackPanel Header(AccountDevice device)
    {
        var usb = lan.UsbFor(device);
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tile = Tile("\uE7FC", Tone.Neutral, 60);
        grid.Children.Add(tile);
        var meta = Ui.Secondary(string.Join(" · ", new[] { HandheldsPage.Meta(device), lan.AddressOf(device)?.ToString() ?? "" }.Where(s => s.Length > 0)), wrap: false);
        meta.FontFamily = Mono();
        UIElement titleRow = usb switch
        {
            { GamepadActive: true } => Ui.InlineTitle(Ui.Title(device.Shown), Pill("USB", Tone.Accent), Pill(S.UsbGamepadChip, Tone.Success)),
            not null => Ui.InlineTitle(Ui.Title(device.Shown), Pill("USB", Tone.Accent)),
            null => Ui.Title(device.Shown),
        };
        var info = Ui.Stack(4, titleRow, meta);
        if (Client is not null)
        {
            var chips = Ui.Wrap(6);
            PopulateStatusChips(chips, this.info);
            headerChips = chips;
            info.Children.Add(chips);
        }
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);
        if (Client is not null)
        {
            var disconnect = Ui.Button(S.Disconnect, () => _ = DisconnectAsync(), "\uE8CD");
            disconnect.VerticalAlignment = VerticalAlignment.Top;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(disconnect, "HandheldDisconnect");
            Grid.SetColumn(disconnect, 2);
            grid.Children.Add(disconnect);
        }
        var header = Ui.Stack(10, grid);
        if (usb is not null)
        {
            var bar = new Grid { ColumnSpacing = 12 };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            bar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var usbStatus = Ui.LeadingRow(8, ToneGlyph("\uE88E", Tone.Accent), Ui.Text(S.UsbStatus(lan.ShareInternetOverUsb, usb.GamepadActive)));
            usbStatus.VerticalAlignment = VerticalAlignment.Center;
            bar.Children.Add(usbStatus);
            var shareToggle = new ToggleSwitch
            {
                IsOn = lan.ShareInternetOverUsb,
                OnContent = null,
                OffContent = null,
                MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Ui.AutomationName(shareToggle, S.SharePcInternet);
            shareToggle.Toggled += (_, _) => lan.SetShareInternetOverUsb(shareToggle.IsOn);
            var shareRow = Ui.Row(8, Ui.Secondary(S.SharePcInternet, wrap: false), shareToggle);
            FrameworkElement rightControls;
            if (usb.GamepadAvailable)
            {
                var gpToggle = new ToggleSwitch
                {
                    IsOn = usb.GamepadActive,
                    OnContent = null,
                    OffContent = null,
                    MinWidth = 0,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Ui.AutomationName(gpToggle, S.UseAsGamepad);
                gpToggle.Toggled += (_, _) => lan.SetGamepadModeOverUsb(usb.Id, gpToggle.IsOn);
                var gpRow = Ui.Row(8, ToneGlyph("\uE7FC", usb.GamepadActive ? Tone.Success : Tone.Neutral), Ui.Secondary(S.UseAsGamepad, wrap: false), gpToggle);
                rightControls = Ui.Wrap(16, gpRow, shareRow);
            }
            else
            {
                rightControls = shareRow;
            }
            rightControls.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(rightControls, 1);
            bar.Children.Add(rightControls);
            bool? stacked = null;
            bar.SizeChanged += (_, args) =>
            {
                if (args.NewSize.Width <= 0) return;
                var narrow = args.NewSize.Width < 640;
                if (stacked == narrow) return;
                stacked = narrow;
                Grid.SetColumnSpan(usbStatus, narrow ? 2 : 1);
                Grid.SetRow(rightControls, narrow ? 1 : 0);
                Grid.SetColumn(rightControls, narrow ? 0 : 1);
                Grid.SetColumnSpan(rightControls, narrow ? 2 : 1);
                bar.ColumnSpacing = narrow ? 0 : 12;
                bar.RowSpacing = narrow ? 8 : 0;
            };
            header.Children.Add(Ui.Card(bar, 12));
        }
        return header;
    }

    /// <summary>The three steps of opening it, done, going on or to come.</summary>
    Border Steps(AccountDevice device)
    {
        var list = Ui.Stack(0);
        var address = lan.AddressOf(device)?.ToString();
        (string Text, string Detail)[] steps =
        [
            (address is null ? S.StepFinding(device.Shown) : S.StepFound(device.Shown), address is null ? "mDNS" : $"mDNS · {address}"),
            (S.StepConfirming, "gizlet.io"),
            (S.StepSecuring, "TLS"),
        ];
        for (var i = 0; i < steps.Length; i++)
        {
            var at = (int)step;
            UIElement mark = i < at ? Tile("\uE73E", Tone.Success, 22)
                : i == at ? new ProgressRing { IsActive = true, Width = 18, Height = 18, Margin = new Thickness(2) }
                : Tile("", Tone.Neutral, 22);
            var text = i > at ? Ui.Secondary(steps[i].Text, "BodyTextBlockStyle", wrap: false) : Ui.Text(steps[i].Text, wrap: false);
            var detail = Ui.Secondary(steps[i].Detail, wrap: false);
            detail.FontFamily = Mono();
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(16, 11, 16, 11) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(mark);
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            Grid.SetColumn(detail, 2);
            row.Children.Add(detail);
            if (list.Children.Count > 0) list.Children.Add(Divider(50));
            list.Children.Add(row);
        }
        var card = Ui.Card(list, 0);
        card.MaxWidth = 620;
        card.HorizontalAlignment = HorizontalAlignment.Left;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(card, "HandheldConnecting");
        return card;
    }

    /// <summary>Why it is not open: what the list says of it, a failure, or closed here.</summary>
    Border Unopened(AccountDevice device)
    {
        var state = lan.StateOf(device);
        var (title, text, tone) = failure is { } e ? (S.CannotOpen, S.HandheldError(e), Tone.Critical)
            : closed ? (S.Disconnected, S.DisconnectedBody, Tone.Neutral)
            : state switch
            {
                HandheldState.AccessOff => (S.WifiAccessOff, S.TurnOnWifiAccess, Tone.Caution),
                HandheldState.NeedsUpdate => (S.UpdateGizletOs, S.UpdateGizletOsHint, Tone.Caution),
                HandheldState.NotOnNetwork => (S.NotOnThisNetwork, S.NotOnThisNetworkBody, Tone.Neutral),
                _ => (S.Searching, "", Tone.Neutral),
            };
        var stack = Ui.Stack(10, Ui.Subtitle(title));
        if (text.Length > 0) stack.Children.Add(Notice(text, tone, tone == Tone.Neutral ? "\uE946" : "\uE7BA"));
        var again = Ui.Button(closed ? S.Connect : S.Retry, () =>
        {
            closed = false;
            _ = ConnectAsync();
        }, "\uE72C", accent: closed);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(again, "HandheldConnect");
        if (closed)
        {
            stack.Children.Add(again);
        }
        else
        {
            var remove = Ui.Button(S.RemoveHandheldFromAccount, () => _ = RemoveAsync(device), "\uE74D");
            remove.IsEnabled = !removing;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(remove, "HandheldRemove");
            stack.Children.Add(Ui.Wrap(8, again, remove));
        }
        var card = Ui.Card(stack, 20);
        card.MaxWidth = 620;
        card.HorizontalAlignment = HorizontalAlignment.Left;
        return card;
    }

    /// <summary>Something answered at its address with another key: nothing was sent to it.</summary>
    Border Alarm(AccountDevice device, HandheldIdentityException mismatch)
    {
        var heading = Ui.LeadingRow(10, ToneGlyph("\uE83D", Tone.Critical), Ui.Subtitle(S.CannotConfirmTitle));
        var address = lan.Found.Presence.GetValueOrDefault(device.Id)?.Address?.ToString() ?? "";
        var keys = new Grid { ColumnSpacing = 16, RowSpacing = 4 };
        keys.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        keys.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keys.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        keys.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var (row, label, key) in new[] { (0, S.RecordedKey, mismatch.Expected), (1, S.PresentedKey, mismatch.Presented) })
        {
            var name = Ui.Secondary(label, wrap: false);
            Grid.SetRow(name, row);
            keys.Children.Add(name);
            // What answered instead is in the critical tone, as a {ThemeResource} so it follows the theme.
            var value = row == 1 ? Ui.Themed<TextBlock>("TextBlock", $"Foreground=\"{{ThemeResource {Brushes(Tone.Critical).Text}}}\"") : new TextBlock();
            value.Text = $"sha256/{Short(key)}";
            value.Style = Ui.Resource<Style>("BodyTextBlockStyle");
            value.TextWrapping = TextWrapping.NoWrap;
            value.FontFamily = Mono();
            value.IsTextSelectionEnabled = true;
            Grid.SetRow(value, row);
            Grid.SetColumn(value, 1);
            keys.Children.Add(value);
            ToolTipService.SetToolTip(value, key);
        }
        var again = Ui.Button(S.Retry, () => _ = RetryIdentityAsync(), "\uE72C");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(again, "HandheldConnect");
        var remove = Ui.Button(S.RemoveHandheldFromAccount, () => _ = RemoveAsync(device), "\uE74D");
        remove.IsEnabled = !removing;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(remove, "HandheldRemove");
        var stack = Ui.Stack(12, heading, Ui.Text(S.CannotConfirmBody(address, device.Shown)), Inset(keys), Ui.Secondary(S.CannotConfirmHint, "BodyTextBlockStyle"), Ui.Wrap(8, again, remove));
        var box = Ui.Themed<Border>("Border", $"Background=\"{{ThemeResource {Brushes(Tone.Critical).Fill}}}\" BorderBrush=\"{{ThemeResource CardStrokeColorDefaultBrush}}\"");
        box.Child = stack;
        box.Padding = new Thickness(22);
        box.CornerRadius = new CornerRadius(8);
        box.BorderThickness = new Thickness(1);
        box.MaxWidth = 620;
        box.HorizontalAlignment = HorizontalAlignment.Left;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(box, "HandheldMismatch");
        return box;
    }

    static Border Inset(UIElement child)
    {
        var box = Ui.Themed<Border>("Border", "Background=\"{ThemeResource CardBackgroundFillColorDefaultBrush}\" BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\"");
        box.Child = child;
        box.Padding = new Thickness(10, 8, 10, 8);
        box.BorderThickness = new Thickness(1);
        box.CornerRadius = new CornerRadius(6);
        return box;
    }

    static string Short(string key) => key.Length > 12 ? $"{key[..4]}…{key[^4..]}" : key;

    async Task RetryIdentityAsync()
    {
        failure = null;
        await lan.RefreshAsync(force: true);
        await ConnectAsync();
    }

    async Task RemoveAsync(AccountDevice device)
    {
        if (removing) return;
        if (!await Ui.ConfirmAsync(XamlRoot, S.RemoveHandheldTitle(device.Shown), S.RemoveHandheldBody, S.RemoveHandheldFromAccount, destructive: true)) return;
        removing = true;
        Render();
        try
        {
            if (await lan.RemoveDeviceAsync(device.Id))
            {
                Window.Page<HandheldsPage>("handhelds").ShowNotice(S.HandheldRemoved(device.Shown));
            }
        }
        catch (PublishException e)
        {
            Say(S.PublishError(e, host: Launcher.Site.Host), InfoBarSeverity.Error);
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            Say(S.Error(e), InfoBarSeverity.Error);
        }
        finally
        {
            removing = false;
            if (lan.Find(id) is not null) Render();
        }
    }

    SelectorBar Tabs()
    {
        var bar = new SelectorBar();
        foreach (var (key, label, glyph) in new[] { ("apps", S.Apps, "\uE71D"), ("files", S.FilesTab, "\uE8B7"), ("system", S.SystemTab, "\uE770") })
        {
            var item = new SelectorBarItem { Text = label, Tag = key, IsSelected = tab == key, Icon = new FontIcon { Glyph = glyph } };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, $"HandheldTab:{key}");
            bar.Items.Add(item);
        }
        bar.SelectionChanged += (sender, args) =>
        {
            if (sender.SelectedItem?.Tag is not string chosen || chosen == tab) return;
            tab = chosen;
            DispatcherQueue.TryEnqueue(() =>
            {
                Render();
                if (tab == "apps" && programs is null) _ = LoadProgramsAsync();
                if (tab == "files" && folder is null) _ = OpenFolderAsync(folderPath ?? info?.Places.FirstOrDefault()?.Path ?? "/");
            });
        };
        return bar;
    }

    static StackPanel Spinner() => Ui.Row(12, new ProgressRing { IsActive = true, Width = 20, Height = 20 }, Ui.Text(S.Loading));

    // --- Apps -------------------------------------------------------------------------------------

    async Task LoadProgramsAsync()
    {
        if (Client is not { } client) return;
        try
        {
            programs = await client.ProgramsAsync();
            programsError = null;
        }
        catch (HandheldException e)
        {
            programsError = S.HandheldError(e);
            if (e.Code == HandheldException.Network || e.IsUnauthorized) Lost(e);
        }
        Render();
        if (programs is null) return;
        // What the Store has newer, for everything installed from it, on the channel the handheld keeps for each.
        var channels = await ChannelsAsync(client);
        if (Client != client) return;
        this.channels = channels;
        if (tab == "apps") Render();
        var asked = programs.Programs.Where(p => p.Source is not null).ToList();
        foreach (var batch in asked.Chunk(4))
        {
            if (Client != client) return;
            var answers = await Task.WhenAll(batch.Select(async p => (p, await lan.StoreUpdateAsync(p, channels.TryGetValue(p.Id, out var kept) ? kept : null))));
            foreach (var (program, update) in answers)
            {
                if (update is { } found) updates[program.Id] = found;
                else updates.Remove(program.Id);
            }
            if (tab == "apps") Render();
        }
    }

    /// <summary>
    /// The update channel the handheld keeps for each Store install, from its <c>device/store/origins.json</c>
    /// (<c>"channel": "dev"</c>, missing meaning stable); none when it cannot be read.
    /// </summary>
    async Task<Dictionary<string, ReleaseChannel>> ChannelsAsync(HandheldClient client)
    {
        var device = info is null ? "/data/device" : LanHandhelds.DevicePlace(info);
        try
        {
            using var file = new MemoryStream();
            await client.DownloadAsync(HandheldPaths.Join(device, HandheldOrigins.File), file);
            if (file.Length <= 4 << 20) return HandheldOrigins.Channels(file.ToArray());
        }
        catch (HandheldException)
        {
        }
        return new Dictionary<string, ReleaseChannel>(StringComparer.Ordinal);
    }

    StackPanel AppsTab()
    {
        var fromFavorites = new DropDownButton { Content = Ui.Row(8, Ui.Glyph("\uE734", 14), new TextBlock { Text = S.InstallFromFavorites }) };
        Ui.AutomationName(fromFavorites, S.InstallFromFavorites);
        var menu = new MenuFlyout();
        menu.Opening += (_, _) => FillFavorites(menu);
        fromFavorites.Flyout = menu;
        var fromFile = Ui.Button(S.InstallGzl, () => _ = InstallFileAsync(), "\uE8E5");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(fromFile, "HandheldInstallFile");
        var bar = Ui.Row(8, fromFavorites, fromFile);
        bar.HorizontalAlignment = HorizontalAlignment.Right;
        var stack = Ui.Stack(12, bar);
        if (programs is null)
        {
            stack.Children.Add(programsError is { } error ? Notice(error, Tone.Critical, "\uE783") : Spinner());
            return stack;
        }
        var rows = new StackPanel();
        foreach (var program in programs.Programs)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(66));
            rows.Children.Add(ProgramRow(program));
        }
        if (rows.Children.Count == 0) rows.Children.Add(Ui.Secondary(S.NoProgramsOnHandheld, "BodyTextBlockStyle"));
        stack.Children.Add(Ui.Card(rows, rows.Children.Count == 1 && programs.Programs.Count == 0 ? 16 : 0));
        if (programs.ServicesProblem is { } problem) stack.Children.Add(Notice(problem));
        return stack;
    }

    Grid ProgramRow(HandheldProgram program)
    {
        var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 10, 16, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = Ui.DevMarked(Ui.AppIcon(null, program.Color, program.Shown, 36), GizletVersion.IsPrerelease(program.Version));
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);
        var badges = new List<UIElement>();
        if (program.IsService) badges.Add(Pill(S.Service, Tone.Neutral));
        // The handheld follows the dev channel for it.
        if (HandheldOrigins.FollowsDev(channels, program.Id))
        {
            var dev = Pill(S.ChannelDev, Tone.Caution);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(dev.Child, $"HandheldDev:{program.Id}");
            badges.Add(dev);
        }
        UIElement name = badges.Count > 0
            ? Ui.InlineTitle(Ui.Strong(program.Shown, wrap: false), [.. badges])
            : Ui.Strong(program.Shown, wrap: false);
        var meta = Ui.Secondary(string.Join(" · ", new[]
        {
            program.Id,
            program.Version,
            program.Size is { } size ? S.Size(size) : "",
            program.Source is { } source ? source.Replace("github.com/", "", StringComparison.Ordinal) : S.LocalPackage,
        }.Where(s => s.Length > 0)), wrap: false);
        meta.FontFamily = Mono();
        var info = Ui.Stack(2, name, meta);
        info.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);
        var actions = Ui.Row(8);
        var working = busy.Contains(program.Id);
        if (updates.TryGetValue(program.Id, out var update) && program.Source is { } repo)
        {
            var updateButton = Ui.Button(S.UpdateTo(update.Version), () => _ = UpdateAsync(program, repo, update.Channel), accent: true);
            updateButton.IsEnabled = !working;
            actions.Children.Add(updateButton);
        }
        var uninstall = Ui.Button(S.Uninstall, () => _ = UninstallAsync(program));
        uninstall.IsEnabled = !working;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(uninstall, $"HandheldUninstall:{program.Id}");
        actions.Children.Add(uninstall);
        if (working) actions.Children.Insert(0, new ProgressRing { IsActive = true, Width = 16, Height = 16 });
        actions.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        return grid;
    }

    void FillFavorites(MenuFlyout menu)
    {
        menu.Items.Clear();
        // This profile's favorites only, as on the TF card page: the cache holds every profile's.
        var favorites = Launcher.Settings.Favorites.ToHashSet(StringComparer.Ordinal);
        var cached = Launcher.Handhelds.Cache.List().Where(p => !p.IsRuntime && favorites.Contains(p.Id)).ToList();
        foreach (var package in cached.OrderBy(p => p.NameIn(S.Language), StringComparer.CurrentCultureIgnoreCase))
        {
            var item = new MenuFlyoutItem { Text = $"{package.NameIn(S.Language)} · {package.Version}" };
            // A favorite stays a Store install on the handheld, on its channel, as it does on a card.
            var manifestAssets = package.Assets is { Count: > 0 }
                ? package.Assets.Select(a => new Core.Packages.ManifestAsset(a.Name, a.Mount, a.Size, a.Sha256)).ToList()
                : null;
            var origin = new HandheldOrigin(package.Repo, package.RepositoryId, package.Version, $"v{package.Version}", package.Sha256,
                package.Channel == "dev" ? ReleaseChannel.Dev : ReleaseChannel.Stable, package.Category, manifestAssets);
            item.Click += (_, _) => _ = InstallPathAsync(package.Path, package.NameIn(S.Language), (package.Id, origin), package);
            menu.Items.Add(item);
        }
        if (cached.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = S.NoFavoritePackages, IsEnabled = false });
    }

    async Task InstallFileAsync()
    {
        var picker = new FileOpenPicker(Window.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add(".gzl");
        PickFileResult? file;
        try
        {
            file = await picker.PickSingleFileAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException)
        {
            if (!LocalTransferException.IsCancelledError(e)) FailLocalTransfer("package picker", LocalTransferStage.Scan, "", e);
            return;
        }
        if (file is null) return;
        if (string.IsNullOrEmpty(file.Path))
        {
            FailLocalTransfer("package picker", LocalTransferException.VirtualSource());
            return;
        }
        await InstallPathAsync(file.Path, Path.GetFileNameWithoutExtension(file.Path));
    }

    /// <param name="store">For a favorite's package: its app ID and Store origin, recorded once it is installed.</param>
    async Task InstallPathAsync(string path, string name, (string Id, HandheldOrigin Origin)? store = null, Core.Card.CachedPackage? cachedPackage = null)
    {
        if (Client is not { } client || info is not { } handheld) return;
        await TransferAsync(async token =>
        {
            transferBar.Update(new TransferBarState(S.UploadingFileTitle(name), null, null, null, null, null, null, null, null, CancelTransfer), immediate: true);
            try
            {
                var companions = cachedPackage is not null
                    ? HandheldClient.CompanionsFor(cachedPackage)
                    : await Task.Run(() => HandheldClient.ResolveSiblingCompanions(path), token);
                var size = LocalTransferException.ReadFileLength(path) + companions.Sum(c => LocalTransferException.ReadFileLength(c.LocalPath));
                var meter = new TransferMeter(size, 1 + companions.Count);
                meter.BeginItem(1, name);
                var installing = false;
                var done = false;
                transferBar.Update(TransferBarState.From(S.UploadingFileTitle(name), meter.Snapshot(), CancelTransfer), immediate: true);
                var progress = new Progress<long>(n =>
                {
                    meter.Advance(n);
                    if (done || installing) return;
                    transferBar.Update(TransferBarState.From(S.UploadingFileTitle(name), meter.Snapshot(), CancelTransfer));
                });
                var stage = new Progress<HandheldInstallStage>(s =>
                {
                    if (done) return;
                    if (s == HandheldInstallStage.Installing)
                    {
                        installing = true;
                        transferBar.Update(new TransferBarState(S.InstallingOnHandheldStage(name), null, null, null, null, null, null, null, null, CancelTransfer), immediate: true);
                    }
                });
                var companionList = companions.Count > 0 ? companions : null;
                HandheldInstalled installed;
                try
                {
                    installed = store is { } origin
                        ? await client.InstallStoreFileAsync(path, handheld.Uploads, LanHandhelds.DevicePlace(handheld), origin.Id, origin.Origin, companionList, progress, stage, token)
                        : await client.InstallFileAsync(path, handheld.Uploads, companionList, progress, stage, token);
                }
                finally
                {
                    done = true;
                }
                Say(S.InstalledOnHandheld(installed.Name, installed.Version));
            }
            catch (HandheldException e)
            {
                App.Log($"Handheld: package install failed on remote ({e.Code}, status={e.Status})", e);
                // Says why, or shows the handheld as not answering.
                Lost(e);
            }
            catch (GizletException e)
            {
                App.Log("Handheld: package install failed", e);
                Say(S.Error(e), InfoBarSeverity.Error);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                FailLocalTransfer("package install", LocalTransferStage.Open, path, e);
            }
        });
        await LoadProgramsAsync();
        _ = PollStatusAsync();
    }

    async Task UpdateAsync(HandheldProgram program, string repo, ReleaseChannel channel)
    {
        if (Client is not { } client || !busy.Add(program.Id)) return;
        Render();
        Say(S.InstallingOn(program.Shown, 0), InfoBarSeverity.Informational);
        var installing = false;
        var done = false;
        try
        {
            var progress = new Progress<double>(p =>
            {
                if (done || installing) return;
                Say(S.InstallingOn(program.Shown, p), InfoBarSeverity.Informational);
            });
            var stage = new Progress<HandheldInstallStage>(s =>
            {
                if (done) return;
                if (s == HandheldInstallStage.Installing)
                {
                    installing = true;
                    Say(S.InstallingOnHandheldStage(program.Shown), InfoBarSeverity.Informational);
                }
            });
            HandheldInstalled installed;
            try
            {
                installed = await lan.InstallFromStoreAsync(
                    client,
                    repo,
                    channel,
                    progress,
                    selectOptionalAssets: async pkg => await AppAssetsSection.SelectOptionalDlcsAsync(
                        XamlRoot,
                        program.Shown,
                        pkg.OptionalHostedAssets,
                        hasLocalAssets: pkg.LocalAssets.Count > 0),
                    stage: stage);
            }
            finally
            {
                done = true;
            }
            updates.Remove(program.Id);
            Say(S.InstalledOnHandheld(installed.Name, installed.Version));
        }
        catch (OperationCanceledException)
        {
            message.IsOpen = false;
        }
        catch (HandheldException e)
        {
            Say(S.HandheldError(e), InfoBarSeverity.Error);
        }
        catch (Exception e) when (e is GizletException or HttpRequestException or IOException)
        {
            Say(S.Error(e), InfoBarSeverity.Error);
        }
        finally
        {
            busy.Remove(program.Id);
        }
        await LoadProgramsAsync();
        _ = PollStatusAsync();
    }

    async Task UninstallAsync(HandheldProgram program)
    {
        if (Client is not { } client) return;
        if (!await Ui.ConfirmAsync(XamlRoot, S.UninstallTitle(program.Shown), S.UninstallFromHandheldBody, S.Uninstall, destructive: true)) return;
        if (!busy.Add(program.Id)) return;
        Render();
        try
        {
            await client.UninstallAsync(program.Id);
            Say(S.UninstalledFromHandheld(program.Shown));
        }
        catch (HandheldException e)
        {
            Say(S.HandheldError(e), InfoBarSeverity.Error);
        }
        finally
        {
            busy.Remove(program.Id);
        }
        await LoadProgramsAsync();
        _ = PollStatusAsync();
    }

    // --- Files ------------------------------------------------------------------------------------

    /// <summary>
    /// Lists <paramref name="path"/>. What was shown goes at once, with its selection, so nothing acts on it
    /// while the new folder loads; an answer for a folder asked before another is dropped.
    /// </summary>
    async Task OpenFolderAsync(string path)
    {
        if (Client is not { } client) return;
        var listing = ++listings;
        folderPath = path;
        folder = null;
        entries = null;
        folderError = null;
        Render();
        try
        {
            var listed = await client.ListAsync(path);
            if (listing != listings) return;
            folder = listed;
            folderPath = listed.Path;
        }
        catch (HandheldException e)
        {
            if (listing != listings) return;
            folderError = S.HandheldError(e);
            if (e.Code == HandheldException.Network || e.IsUnauthorized) Lost(e);
        }
        if (tab == "files") Render();
    }

    /// <summary>Whether <paramref name="listed"/> is still the folder shown, with nothing else asked for since.</summary>
    bool Showing(HandheldFolder listed) => ReferenceEquals(folder, listed);

    StackPanel FilesTab()
    {
        var places = Ui.Wrap(6);
        foreach (var place in info?.Places ?? [])
        {
            var chosen = folderPath is { } at && (at == place.Path || place.Path != "/" && at.StartsWith(place.Path + "/", StringComparison.Ordinal));
            var button = new ToggleButton { Content = S.Place(place.Id), IsChecked = chosen };
            button.Click += (_, _) => _ = OpenFolderAsync(place.Path);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, $"HandheldPlace:{place.Id}");
            places.Children.Add(button);
        }
        var path = folderPath ?? "/";
        var up = Ui.Button(S.Up, () => _ = OpenFolderAsync(HandheldPaths.Parent(path)), "\uE74A");
        up.IsEnabled = path != "/";
        var shown = Ui.Text(path, wrap: false);
        shown.FontFamily = Mono();
        shown.IsTextSelectionEnabled = true;
        var space = folder is { Free: { } free } ? Ui.Secondary(S.FreeOf(S.Size(free), folder.Fs ?? ""), wrap: false) : Ui.Secondary("");
        var location = new Grid { ColumnSpacing = 12 };
        location.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        location.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        location.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        location.Children.Add(up);
        shown.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(shown, 1);
        location.Children.Add(shown);
        space.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(space, 2);
        location.Children.Add(space);

        var writable = folder is { Readonly: false };
        var addMenu = new MenuFlyout();
        var addFilesItem = new MenuFlyoutItem { Text = S.AddFilesMenu, Icon = new FontIcon { Glyph = "\uE8E5" } };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(addFilesItem, "HandheldAddFilesItem");
        addFilesItem.Click += (_, _) => _ = UploadPickerAsync(folderMode: false);
        var addFolderItem = new MenuFlyoutItem { Text = S.AddFolderMenu, Icon = new FontIcon { Glyph = "\uE8F4" } };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(addFolderItem, "HandheldAddFolderItem");
        addFolderItem.Click += (_, _) => _ = UploadPickerAsync(folderMode: true);
        addMenu.Items.Add(addFilesItem);
        addMenu.Items.Add(addFolderItem);
        var upload = new DropDownButton
        {
            Content = Ui.Row(8, Ui.Glyph("\uE898", 14), new TextBlock { Text = S.AddFiles }),
            Flyout = addMenu,
            IsEnabled = writable,
        };
        Ui.AutomationName(upload, S.AddFiles);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(upload, "HandheldAddFiles");
        var mkdir = Ui.Button(S.NewFolder, () => _ = NewFolderAsync(), "\uE8F4");
        mkdir.IsEnabled = writable;
        var download = Ui.Button(S.DownloadTo, () => _ = DownloadAsync(), "\uE896");
        download.IsEnabled = folder is not null;
        var delete = Ui.Button(S.Delete, () => _ = DeleteAsync(), "\uE74D");
        delete.IsEnabled = writable;
        var tools = Ui.Wrap(8, upload, mkdir, download, delete);

        var stack = Ui.Stack(12, places, location, tools);
        if (folderError is { } error)
        {
            stack.Children.Add(Notice(error, Tone.Critical, "\uE783"));
            return stack;
        }
        if (folder is null)
        {
            stack.Children.Add(Spinner());
            return stack;
        }
        if (folder.Readonly) stack.Children.Add(Notice(S.FolderReadOnly, Tone.Neutral, "\uE72E"));
        // A click selects, so a folder can be downloaded or deleted; a double-click or Enter opens it.
        var listed = folder;
        entries = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 560 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(entries, "HandheldFiles");
        foreach (var entry in listed.Entries.Where(e => !e.Hidden && !e.Special).OrderBy(e => !e.Dir).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var row = EntryRow(entry);
            if (entry.Dir) row.DoubleTapped += (_, _) => _ = OpenFolderAsync(HandheldPaths.Join(listed.Path, entry.Name));
            entries.Items.Add(row);
        }
        entries.KeyDown += (sender, e) =>
        {
            if (e.Key != VirtualKey.Enter || Selected() is not [{ Dir: true } only]) return;
            e.Handled = true;
            _ = OpenFolderAsync(HandheldPaths.Join(listed.Path, only.Name));
        };

        var dropOverlay = TransferBar.CreateDropOverlay(S.DropToUpload(listed.Path), out _);
        Border surfaceCard;
        if (entries.Items.Count == 0)
        {
            var emptyText = Ui.Secondary(listed.Readonly ? S.FolderEmpty : S.FolderEmptyDropHint, "BodyTextBlockStyle");
            emptyText.VerticalAlignment = VerticalAlignment.Center;
            surfaceCard = Ui.Card(emptyText);
            surfaceCard.MinHeight = 140;
        }
        else
        {
            surfaceCard = Ui.Card(entries, 4);
        }

        var dropZone = new Grid
        {
            AllowDrop = true,
            Background = new SolidColorBrush(Colors.Transparent),
        };
        dropZone.Children.Add(surfaceCard);
        dropZone.Children.Add(dropOverlay);
        dropZone.DragOver += (_, e) =>
        {
            if (!listed.Readonly && transfer is null && e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
                e.DragUIOverride.Caption = S.DropToUpload(listed.Path);
                e.DragUIOverride.IsCaptionVisible = true;
                e.DragUIOverride.IsGlyphVisible = true;
                dropOverlay.Visibility = Visibility.Visible;
            }
            else
            {
                e.AcceptedOperation = DataPackageOperation.None;
                dropOverlay.Visibility = Visibility.Collapsed;
            }
        };
        dropZone.DragLeave += (_, _) => dropOverlay.Visibility = Visibility.Collapsed;
        dropZone.Drop += async (_, e) =>
        {
            dropOverlay.Visibility = Visibility.Collapsed;
            if (listed.Readonly || transfer is not null || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var deferral = e.GetDeferral();
            List<string> paths = [];
            var itemCount = 0;
            Exception? dropError = null;
            try
            {
                var items = await e.DataView.GetStorageItemsAsync();
                itemCount = items.Count;
                foreach (var item in items)
                {
                    if (item.Path is { Length: > 0 } p) paths.Add(p);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
            {
                dropError = ex;
            }
            catch (Exception ex)
            {
                App.Log("Reading dropped files failed", ex);
            }
            finally
            {
                deferral.Complete();
            }
            if (!Showing(listed)) return;
            if (dropError is not null)
            {
                if (!LocalTransferException.IsCancelledError(dropError))
                {
                    FailLocalTransfer("drag-and-drop", LocalTransferStage.Scan, "", dropError);
                }
                return;
            }
            if (paths.Count == 0)
            {
                if (itemCount > 0) FailLocalTransfer("drag-and-drop", LocalTransferException.VirtualSource());
                return;
            }
            _ = UploadPathsAsync(paths, listed);
        };

        stack.Children.Add(dropZone);
        if (entries.Items.Count > 0)
        {
            stack.Children.Add(Ui.Secondary(listed.Readonly ? S.OpenFolderHint : S.OpenFolderOrDropHint));
        }
        return stack;
    }

    static Grid EntryRow(HandheldEntry entry)
    {
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 4, 0, 4), Tag = entry };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        var glyph = Ui.Glyph(entry.Dir ? "\uE8B7" : entry.Link is not null ? "\uE71B" : "\uE8A5", 16);
        glyph.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(glyph);
        var name = Ui.Text(entry.Name, wrap: false);
        name.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(name, 1);
        grid.Children.Add(name);
        var size = Ui.Secondary(entry.Dir ? entry.Items is { } items ? S.Items(items) : "" : entry.Size is { } bytes ? S.FileSize(bytes) : "", wrap: false);
        size.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(size, 2);
        grid.Children.Add(size);
        var modified = Ui.Secondary(entry.Modified is { } at ? S.DayTime(at) : "", wrap: false);
        modified.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(modified, 3);
        grid.Children.Add(modified);
        Ui.AutomationName(grid, entry.Name);
        return grid;
    }

    List<HandheldEntry> Selected() => entries?.SelectedItems.OfType<FrameworkElement>().Select(e => e.Tag).OfType<HandheldEntry>().ToList() ?? [];

    enum ConflictDecision { Replace, Skip, Cancel }
    enum ConflictPolicy { Ask, ReplaceAll, SkipAll }

    static void SeedAncestors(HashSet<string> knownDirs, string posixPath)
    {
        var current = "/" + posixPath.Trim('/');
        while (true)
        {
            knownDirs.Add(current);
            if (current == "/") break;
            current = HandheldPaths.Parent(current);
        }
    }

    async Task<(ConflictDecision Decision, bool ApplyToAll)> AskConflictAsync(string remotePath, bool showApplyAll, CancellationToken cancellationToken)
    {
        var leaf = remotePath.Contains('/') ? remotePath[(remotePath.LastIndexOf('/') + 1)..] : remotePath;
        var applyAll = new CheckBox { Content = S.ApplyToRemainingConflicts };
        var content = showApplyAll
            ? Ui.Stack(12, Ui.Text(S.ReplaceConflictBody(remotePath)), applyAll)
            : (UIElement)Ui.Text(S.ReplaceConflictBody(remotePath));
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = Ui.ThemeOf(XamlRoot),
            Title = S.ReplaceTitle(leaf),
            Content = content,
            PrimaryButtonText = S.Replace,
            SecondaryButtonText = S.Skip,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };
        using var cancelRegistration = cancellationToken.Register(() => DispatcherQueue.TryEnqueue(dialog.Hide));
        var result = await dialog.ShowAsync();
        var decision = result switch
        {
            ContentDialogResult.Primary => ConflictDecision.Replace,
            ContentDialogResult.Secondary => ConflictDecision.Skip,
            _ => ConflictDecision.Cancel,
        };
        return (decision, showApplyAll && applyAll.IsChecked == true);
    }

    async Task UploadPickerAsync(bool folderMode)
    {
        if (Client is null || folder is not { Readonly: false } into || transfer is not null) return;
        List<string> paths;
        try
        {
            if (folderMode)
            {
                var picked = await new FolderPicker(Window.AppWindow.Id).PickSingleFolderAsync();
                if (picked is null) return;
                if (string.IsNullOrEmpty(picked.Path))
                {
                    if (Showing(into)) FailLocalTransfer("folder picker", LocalTransferException.VirtualSource());
                    return;
                }
                paths = [picked.Path];
            }
            else
            {
                var picker = new FileOpenPicker(Window.AppWindow.Id);
                picker.FileTypeFilter.Add("*");
                var picked = await picker.PickMultipleFilesAsync();
                if (picked.Count == 0) return;
                paths = picked.Select(f => f.Path).Where(p => p.Length > 0).ToList();
                if (paths.Count == 0)
                {
                    if (Showing(into)) FailLocalTransfer("file picker", LocalTransferException.VirtualSource());
                    return;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException)
        {
            if (!LocalTransferException.IsCancelledError(e) && Showing(into))
            {
                FailLocalTransfer(folderMode ? "folder picker" : "file picker", LocalTransferStage.Scan, "", e);
            }
            return;
        }
        if (paths.Count == 0 || !Showing(into)) return;
        await UploadPathsAsync(paths, into);
    }

    async Task UploadPathsAsync(List<string> paths, HandheldFolder into)
    {
        if (Client is not { } client || into.Readonly || transfer is not null) return;
        long uploadedFiles = 0;
        var createdFolders = 0;
        var skippedConflicts = 0;
        var skippedLinks = 0;
        var skippedOther = 0;
        var failed = false;
        var cancelled = false;

        await TransferAsync(async token =>
        {
            transferBar.Update(new TransferBarState(S.ScanningFiles, null, null, null, null, null, null, null, null, CancelTransfer), immediate: true);
            LocalTransferPlan plan;
            try
            {
                plan = await Task.Run(() => LocalTransferScan.Build(paths, token), token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                FailLocalTransfer("file upload", LocalTransferStage.Scan, paths.FirstOrDefault() ?? "", e);
                failed = true;
                return;
            }

            skippedLinks = plan.Skipped.Count(s => s.Reason is LocalTransferScan.ReasonLink or LocalTransferScan.ReasonSpecial);
            skippedOther = plan.Skipped.Count - skippedLinks;
            if (plan.IsEmpty) return;

            var meter = new TransferMeter(plan.TotalBytes, plan.Files.Count);
            var knownDirs = new HashSet<string>(StringComparer.Ordinal);
            SeedAncestors(knownDirs, into.Path);
            var policy = ConflictPolicy.Ask;
            var currentLocalPath = "";

            try
            {
                for (var i = 0; i < plan.Files.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var item = plan.Files[i];
                    currentLocalPath = item.LocalPath;
                    var remote = HandheldPaths.Join(into.Path, item.RelativePath);
                    meter.BeginItem(i + 1, item.RelativePath);
                    void Publish(bool immediate = false) =>
                        transferBar.Update(TransferBarState.From(S.UploadingFileTitle(item.RelativePath), meter.Snapshot(), CancelTransfer), immediate);
                    Publish(immediate: true);
                    var progress = new Progress<long>(delta =>
                    {
                        meter.Advance(delta);
                        Publish();
                    });

                    var replace = policy == ConflictPolicy.ReplaceAll;
                    try
                    {
                        await client.UploadAsync(item.LocalPath, remote, replace, progress, token);
                    }
                    catch (HandheldException e) when (e.Code == HandheldException.Exists && !replace)
                    {
                        if (policy == ConflictPolicy.SkipAll)
                        {
                            meter.AdjustTotalBytes(-item.Size);
                            meter.CompleteItem();
                            skippedConflicts++;
                            Publish(immediate: true);
                            continue;
                        }
                        meter.Pause();
                        var (decision, applyAll) = await AskConflictAsync(remote, showApplyAll: plan.Files.Count > 1 && i < plan.Files.Count - 1, token);
                        meter.Resume();
                        token.ThrowIfCancellationRequested();
                        if (decision == ConflictDecision.Cancel)
                        {
                            cancelled = true;
                            CancelTransfer();
                            token.ThrowIfCancellationRequested();
                        }
                        if (decision == ConflictDecision.Skip)
                        {
                            if (applyAll) policy = ConflictPolicy.SkipAll;
                            meter.AdjustTotalBytes(-item.Size);
                            meter.CompleteItem();
                            skippedConflicts++;
                            Publish(immediate: true);
                            continue;
                        }
                        if (applyAll) policy = ConflictPolicy.ReplaceAll;
                        await client.UploadAsync(item.LocalPath, remote, replace: true, progress, token);
                    }

                    meter.CompleteItem();
                    uploadedFiles++;
                    SeedAncestors(knownDirs, HandheldPaths.Parent(remote));
                    Publish();
                }

                for (var i = 0; i < plan.EmptyDirectories.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var emptyDir = plan.EmptyDirectories[i];
                    var remoteDir = HandheldPaths.Join(into.Path, emptyDir);
                    if (plan.Files.Count == 0)
                    {
                        meter.BeginItem(i + 1, emptyDir, plan.EmptyDirectories.Count);
                    }
                    transferBar.Update(TransferBarState.From(S.UploadingFileTitle(emptyDir), meter.Snapshot(), CancelTransfer), immediate: true);
                    await client.EnsureDirectoryAsync(remoteDir, knownDirs, token);
                    if (plan.Files.Count == 0) meter.CompleteItem();
                    createdFolders++;
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }
            catch (HandheldException e)
            {
                App.Log($"Handheld: file upload failed on remote ({e.Code}, status={e.Status})", e);
                failed = true;
                Lost(e);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed = true;
                FailLocalTransfer("file upload", LocalTransferStage.Read, currentLocalPath, e);
            }
        });

        if (!failed && !cancelled)
        {
            var parts = new List<string>(3);
            if (uploadedFiles > 0 && createdFolders > 0) parts.Add(S.CopiedFilesAndFolders(uploadedFiles, createdFolders));
            else if (uploadedFiles > 0) parts.Add(S.CopiedFiles(uploadedFiles));
            else if (createdFolders > 0) parts.Add(S.CreatedFolders(createdFolders));
            if (skippedConflicts > 0) parts.Add(S.SkippedConflictFiles(skippedConflicts));
            var skippedScanText = S.SkippedFiles(skippedLinks, skippedOther);
            if (skippedScanText.Length > 0) parts.Add(skippedScanText);
            if (parts.Count == 0)
            {
                Say(S.NothingCopied, InfoBarSeverity.Informational);
            }
            else
            {
                var hasWarnings = skippedConflicts > 0 || skippedLinks + skippedOther > 0;
                Say(string.Join(" ", parts), hasWarnings ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
            }
        }
        if (Client is not null && string.Equals(folderPath, into.Path, StringComparison.Ordinal))
        {
            await OpenFolderAsync(into.Path);
        }
        _ = PollStatusAsync();
    }

    async Task NewFolderAsync()
    {
        if (Client is not { } client || folder is not { } into) return;
        var name = await Ui.AskAsync(XamlRoot, S.NewFolder, S.FolderName, "", S.Create);
        if (name is null || !Showing(into)) return;
        name = name.Trim();
        if (!HandheldPaths.IsName(name))
        {
            Say(S.BadFolderName, InfoBarSeverity.Warning);
            return;
        }
        try
        {
            await client.MkdirAsync(HandheldPaths.Join(into.Path, name));
        }
        catch (HandheldException e)
        {
            Say(S.HandheldError(e), InfoBarSeverity.Error);
        }
        await OpenFolderAsync(into.Path);
    }

    async Task DownloadAsync()
    {
        if (Client is not { } client || folder is not { } from) return;
        var chosen = Selected();
        if (chosen.Count == 0)
        {
            Say(S.ChooseFilesFirst, InfoBarSeverity.Warning);
            return;
        }
        PickFolderResult? picked;
        try
        {
            picked = await new FolderPicker(Window.AppWindow.Id).PickSingleFolderAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException)
        {
            if (!LocalTransferException.IsCancelledError(e) && Showing(from))
            {
                FailLocalTransfer("download folder picker", LocalTransferStage.Write, "", e);
            }
            return;
        }
        if (picked is null || !Showing(from)) return;
        if (string.IsNullOrEmpty(picked.Path))
        {
            FailLocalTransfer("download folder picker", LocalTransferException.VirtualSource());
            return;
        }
        var target = picked.Path;
        var done = 0;
        var failed = false;
        var cancelled = false;
        await TransferAsync(async token =>
        {
            long? totalBytes = chosen.All(e => !e.Dir && e.Size is >= 0) ? chosen.Sum(e => e.Size!.Value) : null;
            var meter = new TransferMeter(totalBytes, chosen.Count);
            for (var i = 0; i < chosen.Count; i++)
            {
                var entry = chosen[i];
                var name = Core.Card.HostNames.ForWindows(entry.Dir ? entry.Name + ".zip" : entry.Name);
                var path = Unique(Path.Combine(target, name));
                meter.BeginItem(i + 1, entry.Name);
                void Publish(bool immediate = false) =>
                    transferBar.Update(TransferBarState.From(S.DownloadingFileTitle(entry.Name), meter.Snapshot(), CancelTransfer), immediate);
                Publish(immediate: true);
                var progress = new Progress<long>(n =>
                {
                    meter.Advance(n);
                    Publish();
                });
                // Only a file this download made is taken away again when it fails: never one made meanwhile by something else.
                var created = false;
                try
                {
                    await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                    {
                        created = true;
                        var source = HandheldPaths.Join(from.Path, entry.Name);
                        if (entry.Dir) await client.ZipAsync(source, output, progress, token);
                        else await client.DownloadAsync(source, output, progress, token);
                    }
                    meter.CompleteItem();
                    done++;
                    Publish();
                }
                catch (Exception e) when (e is HandheldException or IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    if (created) DeleteQuietly(path);
                    if (e is OperationCanceledException)
                    {
                        cancelled = true;
                        throw;
                    }
                    if (e is HandheldException h)
                    {
                        App.Log($"Handheld: file download failed on remote ({h.Code}, status={h.Status})", h);
                        Lost(h);
                    }
                    else
                    {
                        FailLocalTransfer("file download", LocalTransferStage.Write, path, e);
                    }
                    failed = true;
                    return;
                }
            }
        });
        if (!failed && !cancelled && done > 0) Say(S.CopiedFiles(done));
    }

    static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    static string Unique(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var folder = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({n}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    async Task DeleteAsync()
    {
        if (Client is not { } client || folder is not { } from) return;
        var chosen = Selected();
        if (chosen.Count == 0)
        {
            Say(S.ChooseFilesFirst, InfoBarSeverity.Warning);
            return;
        }
        if (!await Ui.ConfirmAsync(XamlRoot, S.DeleteTitle(chosen.Count), S.DeleteOnHandheldBody, S.Delete, destructive: true) || !Showing(from)) return;
        try
        {
            var deleted = await client.DeleteAsync(chosen.Select(e => HandheldPaths.Join(from.Path, e.Name)).ToList());
            Say(S.DeletedItems(deleted));
        }
        catch (HandheldException e)
        {
            Say(S.HandheldError(e), InfoBarSeverity.Error);
        }
        await OpenFolderAsync(from.Path);
        _ = PollStatusAsync();
    }

    // --- System -----------------------------------------------------------------------------------

    StackPanel SystemTab()
    {
        var stack = Ui.Stack(16);
        if (info is not { System: var system })
        {
            stack.Children.Add(Spinner());
            return stack;
        }
        var facts = new Grid { ColumnSpacing = 24, RowSpacing = 8 };
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        facts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var row = 0;
        void Fact(string label, string? value)
        {
            if (value is not { Length: > 0 }) return;
            facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = Ui.Secondary(label, "BodyTextBlockStyle", wrap: false);
            Grid.SetRow(name, row);
            facts.Children.Add(name);
            var text = Ui.Text(value, wrap: false);
            text.IsTextSelectionEnabled = true;
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 1);
            facts.Children.Add(text);
            row++;
        }
        Fact(S.Model, system.Model);
        Fact(S.GizletOsLauncher, system.Launcher);
        Fact(S.Runtime, system.Runtime);
        Fact(S.BaseSystem, system.Base);
        Fact(S.Kernel, system.Kernel);
        Fact(S.UpdateChannel, system.Channel switch { "dev" => S.ChannelDev, "stable" => S.ChannelStable, var other => other });
        var hasTf1 = system.Storage.Any(s => s.IsTf1);
        foreach (var storage in system.Storage)
        {
            var label = S.StorageLabel(storage, hasTf1);
            var line = S.StorageLine(S.Size(storage.Free), S.Size(storage.Total), storage.Fs ?? "");
            facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = Ui.Secondary(label, "BodyTextBlockStyle", wrap: false);
            Grid.SetRow(name, row);
            facts.Children.Add(name);
            var text = Ui.Text(line, wrap: false);
            text.IsTextSelectionEnabled = true;
            Grid.SetRow(text, row);
            Grid.SetColumn(text, 1);
            facts.Children.Add(text);
            systemStorageTexts.Add((storage.Id, storage.Path, text));
            row++;
        }
        stack.Children.Add(Ui.Card(facts, 20));

        var restartLauncher = Ui.Button(S.RestartLauncher, () => _ = PowerAsync(launcher: true), "\uE777");
        var reboot = Ui.Button(S.RestartHandheld, () => _ = PowerAsync(launcher: false), "\uE7E8");
        stack.Children.Add(Ui.Card(Ui.Stack(10, Ui.Subtitle(S.Restart), Ui.Secondary(S.RestartBody, "BodyTextBlockStyle"), Ui.Wrap(8, restartLauncher, reboot)), 20));

        var launcherFile = Ui.Button(S.UpdateLauncherFile, () => _ = UpdateFromFileAsync("launcher", ".gizlet"), "\uE896");
        var runtimeFile = Ui.Button(S.UpdateRuntimeFile, () => _ = UpdateFromFileAsync("runtime", ".sqfs"), "\uE896");
        stack.Children.Add(Ui.Card(Ui.Stack(10, Ui.Subtitle(S.UpdateFromFile), Ui.Secondary(S.UpdateFromFileBody, "BodyTextBlockStyle"), Ui.Wrap(8, launcherFile, runtimeFile)), 20));

        var sources = LogSources();
        var unitPicker = new ComboBox { MinWidth = 220 };
        Ui.AutomationName(unitPicker, S.LogSource);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(unitPicker, "HandheldLogSource");
        var selectedIndex = 0;
        for (var i = 0; i < sources.Count; i++)
        {
            unitPicker.Items.Add(new ComboBoxItem { Content = sources[i].Label, Tag = sources[i].Unit });
            if (string.Equals(sources[i].Unit, logUnit, StringComparison.Ordinal)) selectedIndex = i;
        }
        unitPicker.SelectedIndex = selectedIndex;
        unitPicker.SelectionChanged += (_, _) =>
        {
            if (unitPicker.SelectedItem is not ComboBoxItem { Tag: string chosen } || string.Equals(chosen, logUnit, StringComparison.Ordinal)) return;
            var wasLoading = logsLoading;
            logUnit = chosen;
            clearedLogSnapshot = null;
            rawLogs = null;
            logsLoading = false;
            logLoads++;
            if (logs is not null || wasLoading)
            {
                if (logs is not null)
                {
                    logs = "";
                    pendingLogScrollToBottom = false;
                    if (logBox is not null) logBox.Text = "";
                }
                UpdateLogControls();
                DispatcherQueue.TryEnqueue(() => _ = LoadLogsAsync());
            }
        };

        logShowButton = Ui.Button(logs is null ? S.ShowLog : S.Refresh, () => _ = LoadLogsAsync(), "\uE9D9");
        logShowButton.IsEnabled = !logsLoading;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(logShowButton, "HandheldShowLog");
        var logButtons = Ui.Wrap(8, unitPicker, logShowButton);
        if (logs is not null)
        {
            logClearButton = Ui.Button(S.ClearLogs, ClearLogs, "\uE74D");
            logClearButton.IsEnabled = !logsLoading && logs.Length > 0;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(logClearButton, "HandheldClearLog");
            logButtons.Children.Add(logClearButton);

            logCopyButton = Ui.Button(S.CopyLogs, CopyLogs, "\uE8C8");
            logCopyButton.IsEnabled = logs.Length > 0;
            logButtons.Children.Add(logCopyButton);
        }

        logHint = Ui.Secondary(clearedLogSnapshot is not null ? S.HandheldLogClearedHint : S.HandheldLogEmpty);
        logHint.Visibility = logs is { Length: 0 } ? Visibility.Visible : Visibility.Collapsed;

        logBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = Mono(),
            TextWrapping = TextWrapping.NoWrap,
            Height = 320,
            Text = logs ?? "",
            Visibility = logs is null ? Visibility.Collapsed : Visibility.Visible,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(logBox, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(logBox, ScrollBarVisibility.Auto);
        Ui.AutomationName(logBox, S.HandheldLog);
        var box = logBox;
        box.Loaded += (_, _) =>
        {
            if (pendingLogScrollToBottom && box.Text.Length > 0) ScrollLogToBottom(box);
        };
        stack.Children.Add(Ui.Card(Ui.Stack(10, Ui.Subtitle(S.HandheldLog), logButtons, logHint, logBox), 20));
        return stack;
    }

    static void PopulateStatusChips(Panel chips, HandheldInfo? current)
    {
        chips.Children.Clear();
        chips.Children.Add(Pill(S.ConnectedEncrypted, Tone.Success));
        var storages = current?.System.Storage ?? [];
        var hasTf1 = storages.Any(s => s.IsTf1);
        foreach (var storage in storages)
        {
            chips.Children.Add(Pill(S.FreeOn(S.StorageLabel(storage, hasTf1), S.Size(storage.Free)), Tone.Neutral));
        }
        // Gizlet OS releases that report the battery; older ones say nothing, and no pill is shown.
        if (current?.System.Battery is { } battery)
        {
            var level = Pill(S.Battery(battery.Shown, battery.Charging), Tone.Neutral);
            // On its text: a pill's Border has no automation peer of its own.
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(level.Child, "HandheldBattery");
            chips.Children.Add(level);
        }
    }

    List<(string Unit, string Label)> LogSources()
    {
        var list = new List<(string Unit, string Label)>
        {
            (HandheldLogs.AllUnit, S.LogSourceAll),
            (HandheldLogs.SessionUnit, S.LogSourceSession),
            (HandheldLogs.PowerUnit, S.LogSourcePower),
            (HandheldLogs.RemoteUnit, S.LogSourceRemote),
            (HandheldLogs.AiUnit, S.LogSourceAi),
        };
        if (programs is not null)
        {
            foreach (var service in programs.Programs.Where(p => p.IsService))
            {
                var unit = HandheldLogs.ServiceUnit(service);
                if (!list.Any(s => string.Equals(s.Unit, unit, StringComparison.Ordinal)))
                {
                    list.Add((unit, S.LogSourceService(service.Shown)));
                }
            }
        }
        if (!list.Any(s => string.Equals(s.Unit, logUnit, StringComparison.Ordinal)))
        {
            list.Add((logUnit, logUnit));
        }
        return list;
    }

    async Task PowerAsync(bool launcher)
    {
        if (Client is not { } client) return;
        if (!await Ui.ConfirmAsync(XamlRoot, launcher ? S.RestartLauncherTitle : S.RestartHandheldTitle,
                launcher ? S.RestartLauncherBody : S.RestartHandheldBody, launcher ? S.RestartLauncher : S.RestartHandheld, destructive: !launcher)) return;
        try
        {
            if (launcher) await client.RestartLauncherAsync();
            else await client.RebootAsync();
            Say(launcher ? S.LauncherRestarting : S.HandheldRestarting, InfoBarSeverity.Informational);
            if (!launcher)
            {
                // Its sessions go with it: opened again on Try again once it is back.
                await DisconnectAsync();
                closed = false;
                failure = null;
                Render();
            }
        }
        catch (HandheldException e)
        {
            Say(S.HandheldError(e), InfoBarSeverity.Error);
        }
    }

    async Task UpdateFromFileAsync(string what, string extension)
    {
        if (Client is not { } client || info is null) return;
        var picker = new FileOpenPicker(Window.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add(extension);
        PickFileResult? file;
        try
        {
            file = await picker.PickSingleFileAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException)
        {
            if (!LocalTransferException.IsCancelledError(e)) FailLocalTransfer($"system {what} picker", LocalTransferStage.Scan, "", e);
            return;
        }
        if (file is null) return;
        if (!ReferenceEquals(Client, client) || info is not { } currentInfo) return;
        if (string.IsNullOrEmpty(file.Path))
        {
            FailLocalTransfer($"system {what} picker", LocalTransferException.VirtualSource());
            return;
        }
        var path = file.Path;
        var name = Path.GetFileName(path);
        var uploads = currentInfo.Uploads;
        await TransferAsync(async token =>
        {
            transferBar.Update(new TransferBarState(S.UploadingFileTitle(name), null, null, null, null, null, null, null, null, CancelTransfer), immediate: true);
            try
            {
                var size = LocalTransferException.ReadFileLength(path);
                var meter = new TransferMeter(size, 1);
                meter.BeginItem(1, name);
                var applying = false;
                var done = false;
                transferBar.Update(TransferBarState.From(S.UploadingFileTitle(name), meter.Snapshot(), CancelTransfer), immediate: true);
                var progress = new Progress<long>(n =>
                {
                    meter.Advance(n);
                    if (done || applying) return;
                    transferBar.Update(TransferBarState.From(S.UploadingFileTitle(name), meter.Snapshot(), CancelTransfer));
                });
                var stage = new Progress<HandheldInstallStage>(s =>
                {
                    if (done) return;
                    if (s == HandheldInstallStage.Installing)
                    {
                        applying = true;
                        transferBar.Update(new TransferBarState(S.ApplyingOnHandheld(name), null, null, null, null, null, null, null, null, CancelTransfer), immediate: true);
                    }
                });
                string output;
                try
                {
                    output = await client.UpdateSystemFromFileAsync(what, path, uploads, progress, stage, token);
                }
                finally
                {
                    done = true;
                }
                Say(output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? S.Done);
                info = await client.InfoAsync(token);
                Render();
            }
            catch (HandheldException e)
            {
                App.Log($"Handheld: system {what} update failed on remote ({e.Code}, status={e.Status})", e);
                Lost(e);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                FailLocalTransfer($"system {what} update", LocalTransferStage.Open, path, e);
            }
        });
    }

    async Task LoadLogsAsync()
    {
        if (Client is not { } client) return;
        var load = ++logLoads;
        var unit = logUnit;
        logsLoading = true;
        UpdateLogControls();
        try
        {
            var fetched = await client.LogsAsync(HandheldLogs.DefaultLines, unit);
            if (load != logLoads || !ReferenceEquals(Client, client) || !string.Equals(logUnit, unit, StringComparison.Ordinal)) return;
            var wasHidden = logs is null;
            rawLogs = fetched;
            logs = HandheldLogs.AfterCheckpoint(clearedLogSnapshot, fetched);
            pendingLogScrollToBottom = logs.Length > 0;
            logsLoading = false;
            if (wasHidden || logBox is null)
            {
                Render();
            }
            else
            {
                logBox.Text = logs;
                UpdateLogControls();
                if (logs.Length > 0) ScrollLogToBottom(logBox);
            }
        }
        catch (HandheldException e)
        {
            if (load != logLoads) return;
            logsLoading = false;
            if (e.Code == HandheldException.Network || e.IsUnauthorized)
            {
                Lost(e);
            }
            else
            {
                Say(S.HandheldError(e), InfoBarSeverity.Error);
                UpdateLogControls();
            }
        }
    }

    void ClearLogs()
    {
        if (logs is null) return;
        clearedLogSnapshot = rawLogs ?? clearedLogSnapshot ?? "";
        logs = "";
        pendingLogScrollToBottom = false;
        if (logBox is not null)
        {
            logBox.Text = "";
            UpdateLogControls();
        }
        else
        {
            Render();
        }
    }

    void CopyLogs()
    {
        if (logs is not { Length: > 0 }) return;
        var data = new DataPackage();
        data.SetText(logs);
        Clipboard.SetContent(data);
        Clipboard.Flush();
        Say(S.Copied);
    }

    void UpdateLogControls()
    {
        if (logShowButton is not null) logShowButton.IsEnabled = !logsLoading;
        if (logClearButton is not null) logClearButton.IsEnabled = !logsLoading && logs is { Length: > 0 };
        if (logCopyButton is not null) logCopyButton.IsEnabled = logs is { Length: > 0 };
        if (logHint is not null)
        {
            logHint.Text = clearedLogSnapshot is not null ? S.HandheldLogClearedHint : S.HandheldLogEmpty;
            logHint.Visibility = logs is { Length: 0 } ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    void ScrollLogToBottom(TextBox box)
    {
        void TryScroll(int retriesLeft)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!pageVisible || !ReferenceEquals(logBox, box) || !box.IsLoaded) return;
                box.UpdateLayout();
                if (FindDescendant<ScrollViewer>(box) is { } scroller)
                {
                    scroller.UpdateLayout();
                    if (scroller.ScrollableHeight > 0)
                    {
                        scroller.ChangeView(null, scroller.ScrollableHeight, null, disableAnimation: true);
                        pendingLogScrollToBottom = false;
                        return;
                    }
                }
                if (retriesLeft > 0) TryScroll(retriesLeft - 1);
                else pendingLogScrollToBottom = false;
            });
        }
        TryScroll(3);
    }

    static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
