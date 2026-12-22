using System.Net;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;
using Gizlet.Launcher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Gizlet.Launcher.Pages.Looks;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// The account's handhelds: each with whether it is on this network (and where), not on it, has Wi-Fi
/// access turned off, or runs a Gizlet OS without it; Open for those on this network. Handhelds of other
/// accounts on the network are only counted. Signed out, it asks to sign in to gizlet.io.
/// </summary>
sealed class HandheldsPage : LauncherPage
{
    readonly LanHandhelds lan;
    readonly StackPanel body = new() { Spacing = 16 };
    readonly InfoBar message = Ui.InfoBar();
    readonly StackPanel actions;
    readonly HashSet<string> removing = new(StringComparer.Ordinal);

    public HandheldsPage(Services.Launcher launcher) : base(launcher)
    {
        lan = launcher.Lan;
        var typed = Ui.Button(S.EnterAddress, () => _ = EnterAddressAsync());
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(typed, "HandheldsAddress");
        var again = Ui.Button(S.SearchAgain, () => _ = lan.RefreshAsync(force: true), "\uE72C");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(again, "HandheldsSearch");
        actions = Ui.Row(8, typed, again);
        actions.VerticalAlignment = VerticalAlignment.Center;
        var title = new Grid { ColumnSpacing = 16 };
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.Children.Add(Ui.Title(S.Handhelds));
        Grid.SetColumn(actions, 1);
        title.Children.Add(actions);
        var page = Ui.Page(Ui.Stack(16, title, message, body));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(page, "HandheldsScroll");
        Content = page;
    }

    public override void Shown()
    {
        lan.Changed -= OnChanged;
        lan.Changed += OnChanged;
        Launcher.Publishing.Changed -= OnChanged;
        Launcher.Publishing.Changed += OnChanged;
        Render();
        if (lan.SignedIn && !lan.Searching) _ = lan.RefreshAsync();
    }

    public override void Hidden()
    {
        lan.Changed -= OnChanged;
        Launcher.Publishing.Changed -= OnChanged;
    }

    public override void Refresh() => _ = lan.RefreshAsync(force: true);

    public void ShowNotice(string text, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        message.Severity = severity;
        message.Message = text;
        message.IsOpen = true;
    }

    void OnChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Render);

    void Render()
    {
        body.Children.Clear();
        actions.Visibility = lan.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        var unmatchedUsb = lan.UnmatchedUsbHandhelds;
        if (!lan.SignedIn)
        {
            if (unmatchedUsb.Count > 0) body.Children.Add(UsbSection(unmatchedUsb));
            body.Children.Add(Launcher.Publishing.Pending is { } pending ? CodePanel(pending) : SignInPanel());
            return;
        }
        if (lan.Devices is not { } devices)
        {
            if (unmatchedUsb.Count > 0) body.Children.Add(UsbSection(unmatchedUsb));
            body.Children.Add(lan.Error is { } error
                ? Ui.Card(Ui.Stack(12, Ui.Text(error), Ui.Button(S.Retry, () => _ = lan.RefreshAsync(force: true), "\uE72C")))
                : Ui.Row(12, new ProgressRing { IsActive = true, Width = 20, Height = 20 }, Ui.Text(S.Loading)));
            return;
        }
        if (devices.Count == 0)
        {
            if (unmatchedUsb.Count > 0) body.Children.Add(UsbSection(unmatchedUsb));
            body.Children.Add(NoneYet());
            return;
        }
        var summaryText = Ui.Secondary(lan.Searching ? $"{S.HandheldsOnAccount(devices.Count)} · {S.SearchingNetwork}" : S.HandheldsOnAccount(devices.Count), "BodyTextBlockStyle");
        UIElement summary = lan.Searching
            ? Ui.LeadingRow(8, new ProgressRing { IsActive = true, Width = 16, Height = 16 }, summaryText)
            : summaryText;
        body.Children.Add(summary);
        if (lan.Error is { } failed) body.Children.Add(Notice(failed, Tone.Critical, "\uE783"));
        if (unmatchedUsb.Count > 0) body.Children.Add(UsbSection(unmatchedUsb));
        var rows = new StackPanel();
        foreach (var device in devices)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(70));
            rows.Children.Add(Row(device));
        }
        body.Children.Add(Ui.Card(rows, 0));
        if (lan.Found.Others > 0)
        {
            var others = Ui.LeadingRow(8, ToneGlyph("\uE946", Tone.Neutral), Ui.Secondary(S.OtherHandhelds(lan.Found.Others)));
            others.Margin = new Thickness(4, 0, 0, 0);
            body.Children.Add(others);
        }
    }

    StackPanel UsbSection(IReadOnlyList<UsbHandheld> items)
    {
        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = Ui.LeadingRow(8, ToneGlyph("\uE88E", Tone.Accent), Ui.Strong(S.ConnectedViaUsb, wrap: false));
        heading.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(heading);
        var shareRow = ShareInternetRow();
        shareRow.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(shareRow, 1);
        header.Children.Add(shareRow);
        bool? stacked = null;
        header.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var narrow = args.NewSize.Width < 520;
            if (stacked == narrow) return;
            stacked = narrow;
            Grid.SetColumnSpan(heading, narrow ? 2 : 1);
            Grid.SetRow(shareRow, narrow ? 1 : 0);
            Grid.SetColumn(shareRow, narrow ? 0 : 1);
            Grid.SetColumnSpan(shareRow, narrow ? 2 : 1);
            header.ColumnSpacing = narrow ? 0 : 12;
            header.RowSpacing = narrow ? 6 : 0;
        };

        var rows = new StackPanel();
        foreach (var usb in items)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(70));
            rows.Children.Add(UsbRow(usb));
        }
        return Ui.Stack(8, header, Ui.Card(rows, 0));
    }

    StackPanel UsbRow(UsbHandheld usb)
    {
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var tile = Tile("\uE7FC", Tone.Accent, 40);
        Place(grid, tile, 0);
        var titleRow = usb.GamepadActive
            ? Ui.InlineTitle(Ui.Strong(usb.DisplayName, wrap: false), Pill("USB", Tone.Accent), Pill(S.UsbGamepadChip, Tone.Success))
            : Ui.InlineTitle(Ui.Strong(usb.DisplayName, wrap: false), Pill("USB", Tone.Accent));
        var info = Ui.Stack(3, titleRow);
        if (usb.Model.Length > 0 && !string.Equals(usb.Model, usb.DisplayName, StringComparison.Ordinal))
        {
            info.Children.Add(Ui.Secondary(usb.Model, wrap: false));
        }
        var hint = !lan.SignedIn ? S.UsbSignedOutHint : !usb.SignedIn ? S.UsbHandheldUnsignedHint : S.UsbOtherAccountHint;
        info.Children.Add(Ui.Secondary(hint));
        Place(grid, info, 1);
        var statusText = S.UsbStatus(lan.ShareInternetOverUsb, usb.GamepadActive);
        var status = Ui.LeadingRow(7, Dot(Tone.Success), ToneText(statusText, Tone.Success, wrap: true));
        Place(grid, status, 2);
        bool? stacked = null;
        grid.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var narrow = args.NewSize.Width < 620;
            if (stacked == narrow) return;
            stacked = narrow;
            Grid.SetRowSpan(tile, narrow ? 2 : 1);
            Grid.SetColumnSpan(info, narrow ? 2 : 1);
            Grid.SetRow(status, narrow ? 1 : 0);
            Grid.SetColumn(status, narrow ? 1 : 2);
            Grid.SetColumnSpan(status, narrow ? 2 : 1);
            grid.RowSpacing = narrow ? 6 : 0;
        };

        var wrapper = new StackPanel { Spacing = 8, Padding = new Thickness(16, 12, 16, 12) };
        wrapper.Children.Add(grid);
        if (usb.GamepadAvailable)
        {
            var controls = GamepadModeRow(usb);
            controls.Margin = new Thickness(54, 0, 0, 0);
            wrapper.Children.Add(controls);
        }
        return wrapper;
    }

    StackPanel GamepadModeRow(UsbHandheld usb)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = usb.GamepadActive,
            OnContent = null,
            OffContent = null,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Ui.AutomationName(toggle, S.UseAsGamepad);
        toggle.Toggled += (_, _) => lan.SetGamepadModeOverUsb(usb.Id, toggle.IsOn);
        return Ui.Row(8, ToneGlyph("\uE7FC", usb.GamepadActive ? Tone.Success : Tone.Neutral), Ui.Secondary(S.UseAsGamepad, wrap: false), toggle);
    }

    StackPanel ShareInternetRow()
    {
        var toggle = new ToggleSwitch
        {
            IsOn = lan.ShareInternetOverUsb,
            OnContent = null,
            OffContent = null,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Ui.AutomationName(toggle, S.SharePcInternet);
        toggle.Toggled += (_, _) => lan.SetShareInternetOverUsb(toggle.IsOn);
        return Ui.Row(8, Ui.Secondary(S.SharePcInternet, wrap: false), toggle);
    }

    StackPanel Row(AccountDevice device)
    {
        var state = lan.StateOf(device);
        var usb = lan.UsbFor(device);
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var tile = Tile("\uE7FC", Tone.Neutral, 40);
        Place(grid, tile, 0);
        UIElement titleRow = usb switch
        {
            { GamepadActive: true } => Ui.InlineTitle(Ui.Strong(device.Shown, wrap: false), Pill("USB", Tone.Accent), Pill(S.UsbGamepadChip, Tone.Success)),
            not null => Ui.InlineTitle(Ui.Strong(device.Shown, wrap: false), Pill("USB", Tone.Accent)),
            null => Ui.Strong(device.Shown, wrap: false),
        };
        var info = Ui.Stack(2, titleRow, Ui.Secondary(Meta(device), wrap: false));
        if (Hint(state) is { } hint)
        {
            var line = Ui.Secondary(hint);
            line.Margin = new Thickness(0, 2, 0, 0);
            info.Children.Add(line);
        }
        Place(grid, info, 1);
        var status = Status(device, state);
        Place(grid, status, 2);
        var open = Ui.Button(S.Open, () => Window.Navigate(HandheldPage.TagFor(device.Id)), accent: state == HandheldState.OnNetwork);
        open.IsEnabled = state is HandheldState.OnNetwork or HandheldState.Mismatch;
        open.MinWidth = 76;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(open, $"HandheldOpen:{device.Id}");
        var remove = Ui.Button(S.Remove, () => _ = RemoveAsync(device), "\uE74D");
        remove.IsEnabled = !removing.Contains(device.Id);
        ToolTipService.SetToolTip(remove, S.RemoveHandheldFromAccount);
        Ui.AutomationName(remove, S.RemoveHandheldFromAccount);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(remove, $"HandheldRemove:{device.Id}");
        var rowActions = Ui.Row(8, open, remove);
        Place(grid, rowActions, 3);
        bool? stacked = null;
        grid.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var narrow = args.NewSize.Width < 620;
            if (stacked == narrow) return;
            stacked = narrow;
            Grid.SetRowSpan(tile, narrow ? 2 : 1);
            Grid.SetRowSpan(rowActions, narrow ? 2 : 1);
            Grid.SetColumnSpan(info, narrow ? 2 : 1);
            Grid.SetRow(status, narrow ? 1 : 0);
            Grid.SetColumn(status, narrow ? 1 : 2);
            Grid.SetColumnSpan(status, narrow ? 2 : 1);
            grid.RowSpacing = narrow ? 6 : 0;
        };

        var wrapper = new StackPanel { Spacing = 8, Padding = new Thickness(16, 12, 16, 12) };
        wrapper.Children.Add(grid);
        if (usb is not null)
        {
            var usbBar = new Grid { ColumnSpacing = 12, Margin = new Thickness(54, 0, 0, 0) };
            usbBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            usbBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            usbBar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            usbBar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var usbStatus = Ui.LeadingRow(6, ToneGlyph("\uE88E", Tone.Accent), Ui.Secondary(S.UsbStatus(lan.ShareInternetOverUsb, usb.GamepadActive)));
            usbStatus.VerticalAlignment = VerticalAlignment.Center;
            usbBar.Children.Add(usbStatus);
            FrameworkElement toggles = usb.GamepadAvailable
                ? Ui.Wrap(16, GamepadModeRow(usb), ShareInternetRow())
                : ShareInternetRow();
            toggles.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(toggles, 1);
            usbBar.Children.Add(toggles);
            bool? barStacked = null;
            usbBar.SizeChanged += (_, args) =>
            {
                if (args.NewSize.Width <= 0) return;
                var narrow = args.NewSize.Width < 580;
                if (barStacked == narrow) return;
                barStacked = narrow;
                Grid.SetColumnSpan(usbStatus, narrow ? 2 : 1);
                Grid.SetRow(toggles, narrow ? 1 : 0);
                Grid.SetColumn(toggles, narrow ? 0 : 1);
                Grid.SetColumnSpan(toggles, narrow ? 2 : 1);
                usbBar.ColumnSpacing = narrow ? 0 : 12;
                usbBar.RowSpacing = narrow ? 6 : 0;
            };
            wrapper.Children.Add(usbBar);
        }
        return wrapper;
    }

    /// <summary>Model and Gizlet OS version.</summary>
    internal static string Meta(AccountDevice device) => string.Join(" · ", new[]
    {
        device.Model ?? "",
        device.OsVersion is { Length: > 0 } version ? S.GizletOsVersion(version) : "",
    }.Where(part => part.Length > 0));

    Grid Status(AccountDevice device, HandheldState state)
    {
        var (text, tone) = state switch
        {
            HandheldState.OnNetwork => (lan.AddressOf(device) is { } address ? $"{S.OnThisNetwork} · {address}" : S.OnThisNetwork, Tone.Success),
            HandheldState.NotOnNetwork => (device.LastActiveAt is { } seen ? $"{S.NotOnThisNetwork} · {S.LastOnline(seen)}" : S.NotOnThisNetwork, Tone.Neutral),
            HandheldState.AccessOff => (S.WifiAccessOff, Tone.Caution),
            HandheldState.NeedsUpdate => (S.UpdateGizletOs, Tone.Caution),
            HandheldState.Mismatch => (S.CannotConfirmShort, Tone.Critical),
            _ => (S.Searching, Tone.Neutral),
        };
        var label = tone == Tone.Neutral ? Ui.Secondary(text) : ToneText(text, tone, wrap: true);
        FrameworkElement mark = state == HandheldState.Searching ? new ProgressRing { IsActive = true, Width = 16, Height = 16 } : Dot(tone);
        var row = Ui.LeadingRow(7, mark, label);
        row.VerticalAlignment = VerticalAlignment.Center;
        return row;
    }

    static TextBlock ToneText(string text, Tone tone, bool wrap = false)
    {
        var block = Ui.Themed<TextBlock>("TextBlock", $"Foreground=\"{{ThemeResource {Brushes(tone).Text}}}\"");
        block.Text = text;
        block.Style = Ui.Resource<Style>("CaptionTextBlockStyle");
        block.TextWrapping = wrap ? TextWrapping.WrapWholeWords : TextWrapping.NoWrap;
        return block;
    }

    static string? Hint(HandheldState state) => state switch
    {
        HandheldState.AccessOff => S.TurnOnWifiAccess,
        HandheldState.NeedsUpdate => S.UpdateGizletOsHint,
        _ => null,
    };

    static void Place(Grid grid, FrameworkElement element, int column)
    {
        Grid.SetColumn(element, column);
        element.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(element);
    }

    static Border Centered(params UIElement[] children)
    {
        var stack = Ui.Stack(12, children);
        stack.HorizontalAlignment = HorizontalAlignment.Center;
        stack.MaxWidth = 520;
        foreach (var child in children)
        {
            if (child is FrameworkElement element && element is not StackPanel) element.HorizontalAlignment = HorizontalAlignment.Center;
            if (child is TextBlock text) text.TextAlignment = TextAlignment.Center;
        }
        return Ui.Card(stack, 32);
    }

    Border SignInPanel()
    {
        var signIn = Ui.Button(S.SignInGizlet, () => _ = Launcher.Publishing.SignInAsync(), "\uE77B", accent: true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(signIn, "HandheldsSignIn");
        return Centered(Tile("\uE7FC", Tone.Accent, 64), Ui.Subtitle(S.FindHandheldsTitle), Ui.Secondary(S.FindHandheldsBody, "BodyTextBlockStyle"), signIn);
    }

    Border CodePanel(Core.Publish.DeviceAuthorization pending)
    {
        var code = Ui.Text(pending.UserCode, "TitleLargeTextBlockStyle", wrap: false);
        code.FontFamily = Mono();
        code.IsTextSelectionEnabled = true;
        code.CharacterSpacing = 120;
        var publishing = Launcher.Publishing;
        var page = pending.VerificationUri is { } uri ? uri.Host + uri.AbsolutePath : publishing.Host + "/device";
        var waiting = Ui.Row(8, new ProgressRing { IsActive = true, Width = 16, Height = 16 }, Ui.Secondary(S.WaitingForConfirm, "BodyTextBlockStyle"));
        var buttons = Ui.Row(8, Ui.Button(S.OpenBrowserAgain, publishing.OpenVerification, "\uE774"), Ui.Button(S.Cancel, publishing.CancelSignIn));
        return Centered(Ui.Subtitle(S.ConfirmCodeTitle), code, Ui.Secondary(S.ConfirmCodeBody(page), "BodyTextBlockStyle"), waiting, buttons);
    }

    static Border NoneYet()
    {
        var steps = Ui.Stack(6);
        var n = 1;
        foreach (var step in S.NoHandheldsSteps)
        {
            steps.Children.Add(Ui.LeadingRow(10, Pill($"{n++}", Tone.Neutral), Ui.Text(step)));
        }
        steps.HorizontalAlignment = HorizontalAlignment.Left;
        return Centered(Tile("\uE7FC", Tone.Neutral, 64), Ui.Subtitle(S.NoHandheldsTitle), Ui.Secondary(S.NoHandheldsBody, "BodyTextBlockStyle"), steps);
    }

    async Task EnterAddressAsync()
    {
        var text = await Ui.AskAsync(XamlRoot, S.EnterAddressTitle, S.AddressLabel, "", S.Find);
        if (text is null) return;
        if (!IPAddress.TryParse(text.Trim(), out var address))
        {
            message.Severity = InfoBarSeverity.Warning;
            message.Message = S.NotAnAddress(text.Trim());
            message.IsOpen = true;
            return;
        }
        message.IsOpen = false;
        await lan.AddAddressAsync(address);
    }

    async Task RemoveAsync(AccountDevice device)
    {
        if (removing.Contains(device.Id)) return;
        if (!await Ui.ConfirmAsync(XamlRoot, S.RemoveHandheldTitle(device.Shown), S.RemoveHandheldBody, S.RemoveHandheldFromAccount, destructive: true)) return;
        if (!removing.Add(device.Id)) return;
        Render();
        try
        {
            if (await lan.RemoveDeviceAsync(device.Id))
            {
                ShowNotice(S.HandheldRemoved(device.Shown));
            }
        }
        catch (PublishException e)
        {
            ShowNotice(S.PublishError(e, host: Launcher.Site.Host), InfoBarSeverity.Error);
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            ShowNotice(S.Error(e), InfoBarSeverity.Error);
        }
        finally
        {
            removing.Remove(device.Id);
            Render();
        }
    }
}
