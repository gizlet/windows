using System.Net;
using Gizlet.Core.Lan;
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
    readonly InfoBar message = new() { IsClosable = true, IsOpen = false };
    readonly StackPanel actions;

    public HandheldsPage(Services.Launcher launcher) : base(launcher)
    {
        lan = launcher.Lan;
        var typed = Ui.Button(S.EnterAddress, () => _ = EnterAddressAsync());
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(typed, "HandheldsAddress");
        var again = Ui.Button(S.SearchAgain, () => _ = lan.RefreshAsync(force: true), "\uE72C");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(again, "HandheldsSearch");
        actions = Ui.Row(8, typed, again);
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

    void OnChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Render);

    void Render()
    {
        body.Children.Clear();
        actions.Visibility = lan.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        if (!lan.SignedIn)
        {
            body.Children.Add(Launcher.Publishing.Pending is { } pending ? CodePanel(pending) : SignInPanel());
            return;
        }
        if (lan.Devices is not { } devices)
        {
            body.Children.Add(lan.Error is { } error
                ? Ui.Card(Ui.Stack(12, Ui.Text(error), Ui.Button(S.Retry, () => _ = lan.RefreshAsync(force: true), "\uE72C")))
                : Ui.Row(12, new ProgressRing { IsActive = true, Width = 20, Height = 20 }, Ui.Text(S.Loading)));
            return;
        }
        if (devices.Count == 0)
        {
            body.Children.Add(NoneYet());
            return;
        }
        var summary = Ui.Row(8);
        if (lan.Searching) summary.Children.Add(new ProgressRing { IsActive = true, Width = 14, Height = 14 });
        summary.Children.Add(Ui.Secondary(lan.Searching ? $"{S.HandheldsOnAccount(devices.Count)} · {S.SearchingNetwork}" : S.HandheldsOnAccount(devices.Count), "BodyTextBlockStyle"));
        body.Children.Add(summary);
        if (lan.Error is { } failed) body.Children.Add(Notice(failed, Tone.Critical, "\uE783"));
        var rows = new StackPanel();
        foreach (var device in devices)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(70));
            rows.Children.Add(Row(device));
        }
        body.Children.Add(Ui.Card(rows, 0));
        if (lan.Found.Others > 0)
        {
            var others = Ui.Row(8, ToneGlyph("\uE946", Tone.Neutral), Ui.Secondary(S.OtherHandhelds(lan.Found.Others)));
            others.Margin = new Thickness(4, 0, 0, 0);
            body.Children.Add(others);
        }
    }

    Grid Row(AccountDevice device)
    {
        var state = lan.StateOf(device);
        var grid = new Grid { ColumnSpacing = 14, Padding = new Thickness(16, 12, 16, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(grid, Tile("\uE7FC", Tone.Neutral, 40), 0);
        var info = Ui.Stack(2, Ui.Strong(device.Shown, wrap: false), Ui.Secondary(Meta(device), wrap: false));
        if (Hint(state) is { } hint)
        {
            var line = Ui.Secondary(hint);
            line.Margin = new Thickness(0, 2, 0, 0);
            info.Children.Add(line);
        }
        Place(grid, info, 1);
        Place(grid, Status(device, state), 2);
        var open = Ui.Button(S.Open, () => Window.Navigate(HandheldPage.TagFor(device.Id)), accent: state == HandheldState.OnNetwork);
        open.IsEnabled = state is HandheldState.OnNetwork or HandheldState.Mismatch;
        open.MinWidth = 76;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(open, $"HandheldOpen:{device.Id}");
        Place(grid, open, 3);
        return grid;
    }

    /// <summary>Model and Gizlet OS version.</summary>
    internal static string Meta(AccountDevice device) => string.Join(" · ", new[]
    {
        device.Model ?? "",
        device.OsVersion is { Length: > 0 } version ? S.GizletOsVersion(version) : "",
    }.Where(part => part.Length > 0));

    StackPanel Status(AccountDevice device, HandheldState state)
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
        var label = tone == Tone.Neutral ? Ui.Secondary(text, wrap: false) : ToneText(text, tone);
        var row = Ui.Row(7, state == HandheldState.Searching ? new ProgressRing { IsActive = true, Width = 10, Height = 10 } : Dot(tone), label);
        row.VerticalAlignment = VerticalAlignment.Center;
        return row;
    }

    static TextBlock ToneText(string text, Tone tone)
    {
        var block = Ui.Themed<TextBlock>("TextBlock", $"Foreground=\"{{ThemeResource {Brushes(tone).Text}}}\"");
        block.Text = text;
        block.Style = Ui.Resource<Style>("CaptionTextBlockStyle");
        block.TextWrapping = TextWrapping.NoWrap;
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
            steps.Children.Add(Ui.Row(10, Pill($"{n++}", Tone.Neutral), Ui.Text(step)));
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
}
