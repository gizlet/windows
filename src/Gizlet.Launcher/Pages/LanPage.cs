using System.Globalization;
using System.Text;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;
using Gizlet.Launcher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using static Gizlet.Launcher.Pages.Looks;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// Virtual LAN: the account's LANs from gizlet.io. Its own LANs, each with a switch that hosts it on this PC
/// (several at once, each on its own 10.199.n.0/24), its status page in the browser, its members and its
/// settings; other people's LANs it joined or asked to join; invites and requests to join waiting for it. Every
/// change is a gizlet.io API call, as on the website. Hosting goes through the gizlet-lan background service,
/// started with one UAC prompt the first time it is needed. Signed out, it asks to sign in to gizlet.io.
/// </summary>
sealed class LanPage : LauncherPage
{
    const double CompactWidth = 760;

    readonly VirtualLanService lan;
    readonly StackPanel body = new() { Spacing = 20 };
    readonly InfoBar message = Ui.InfoBar();
    readonly TextBlock summary = Ui.Secondary("", "BodyTextBlockStyle");
    readonly TextBox joinCode = new() { MinWidth = 210, MaxLength = 32 };
    readonly Button request;
    readonly Ui.WrapPanel actions;
    readonly StackPanel titleStack;
    readonly Grid header = new() { ColumnSpacing = 16 };
    string? rendered;
    bool shown;
    bool compact;
    bool dialogOpen;

    public LanPage(Services.Launcher launcher) : base(launcher)
    {
        lan = launcher.VirtualLan;
        joinCode.PlaceholderText = S.LanJoinPlaceholder;
        Ui.AutomationName(joinCode, S.LanJoinPlaceholder);
        AutomationProperties.SetAutomationId(joinCode, "LanJoinCode");
        joinCode.KeyDown += (_, e) =>
        {
            if (e.Key != global::Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            _ = JoinAsync();
        };
        request = Ui.Button(S.LanRequestToJoin, () => _ = JoinAsync());
        AutomationProperties.SetAutomationId(request, "LanRequestToJoin");
        var create = Ui.Button(S.LanNew, () => _ = NewAsync(), "\uE710", accent: true);
        AutomationProperties.SetAutomationId(create, "LanNew");
        actions = Ui.Wrap(8, joinCode, request, create);
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        titleStack = Ui.Stack(2, Ui.Title(S.VirtualLan), summary);
        header.Children.Add(titleStack);
        header.Children.Add(actions);
        PlaceActions(narrow: false);
        header.SizeChanged += (_, args) =>
        {
            var narrow = args.NewSize.Width < CompactWidth;
            if (narrow != compact && args.NewSize.Width > 0) PlaceActions(narrow);
        };
        var page = Ui.Page(Ui.Stack(16, header, message, body));
        AutomationProperties.SetAutomationId(page, "LanScroll");
        Content = page;
    }

    public override void Shown()
    {
        if (shown) return;
        shown = true;
        lan.Changed += OnChanged;
        lan.TakeoverNeeded += OnTakeoverNeeded;
        Launcher.Publishing.Changed += OnChanged;
        Rerender();
        lan.Shown();
    }

    public override void Hidden()
    {
        if (!shown) return;
        shown = false;
        lan.Changed -= OnChanged;
        lan.TakeoverNeeded -= OnTakeoverNeeded;
        Launcher.Publishing.Changed -= OnChanged;
        lan.Hidden();
    }

    public override void Refresh() => _ = lan.RefreshAsync();

    void OnChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(Render);

    /// <summary>The join code and buttons beside the title, or under it in a narrow window.</summary>
    void PlaceActions(bool narrow)
    {
        compact = narrow;
        Grid.SetColumnSpan(titleStack, narrow ? 2 : 1);
        Grid.SetRow(actions, narrow ? 1 : 0);
        Grid.SetColumn(actions, narrow ? 0 : 1);
        Grid.SetColumnSpan(actions, narrow ? 2 : 1);
        header.ColumnSpacing = narrow ? 0 : 16;
        header.RowSpacing = narrow ? 12 : 0;
        actions.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        actions.VerticalAlignment = VerticalAlignment.Center;
    }

    void Rerender()
    {
        rendered = null;
        Render();
    }

    /// <summary>What the page shows, so it is built again only when that changed (focus stays where it is).</summary>
    string Key()
    {
        var publishing = Launcher.Publishing;
        var key = new StringBuilder();
        key.Append(publishing.SignedIn).Append('|').Append(publishing.Pending?.UserCode).Append('|').Append(lan.ListError).Append('|')
            .Append(lan.DaemonReachable).Append('|').Append(lan.Enabling).Append('|').Append(lan.DaemonError).Append('\n');
        if (lan.List is { } list)
        {
            var kept = lan.KeptNets();
            foreach (var gateway in list.Gateways) key.Append(gateway).Append(gateway.IsAdmin ? lan.Row(gateway, kept) : null).Append('\n');
            foreach (var invite in list.Invites) key.Append(invite).Append('\n');
            foreach (var asked in list.Applications) key.Append(asked).Append('\n');
            foreach (var waiting in LanView.Waiting(list, lan.Members)) key.Append(waiting).Append('\n');
        }
        return key.ToString();
    }

    void Render()
    {
        if (!shown) return;
        var key = Key();
        if (key == rendered) return;
        rendered = key;
        body.Children.Clear();
        var publishing = Launcher.Publishing;
        actions.Visibility = publishing.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        summary.Visibility = publishing.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        if (!publishing.SignedIn)
        {
            body.Children.Add(publishing.Pending is { } pending ? CodePanel(pending) : SignInPanel());
            return;
        }
        if (lan.List is not { } list)
        {
            summary.Text = "";
            body.Children.Add(lan.ListError is { } error
                ? Ui.Card(Ui.Stack(12, Ui.Text(error), Ui.Button(S.Retry, () => _ = lan.RefreshAsync(), "\uE72C")))
                : Ui.Row(12, new ProgressRing { IsActive = true, Width = 20, Height = 20 }, Ui.Text(S.Loading)));
            return;
        }
        var kept = lan.KeptNets();
        var owned = LanView.Owned(list).Select(gateway => (Gateway: gateway, State: lan.Row(gateway, kept))).ToList();
        var (lans, devices) = LanView.Hosting(owned.Select(row => row.State));
        summary.Text = lans > 0 ? S.LanSummaryHosting(lans, devices) : S.LanSummaryIdle;
        if (lan.ListError is { } stale) body.Children.Add(Notice(stale, Tone.Critical, "\uE783"));
        if (owned.Count > 0 && !lan.DaemonReachable) body.Children.Add(ServiceCard());
        var waiting = LanView.Waiting(list, lan.Members);
        if (waiting.Count > 0) body.Children.Add(Section(S.LanWaitingHeader, null, waiting.Count, WaitingRows(waiting)));
        body.Children.Add(Section(S.LanOwnedHeader, S.LanOwnedSub, 0, owned.Count == 0 ? EmptyRow(S.LanEmptyOwned) : OwnedRows(owned)));
        var joined = LanView.Joined(list);
        body.Children.Add(Section(S.LanJoinedHeader, S.LanJoinedSub, 0, joined.Count == 0 ? EmptyRow(S.LanEmptyJoined) : JoinedRows(joined)));
    }

    // --- Sections ----------------------------------------------------------------------------------------

    /// <summary>A list's title (with how many it holds, for what waits) and note, over its card.</summary>
    static StackPanel Section(string title, string? help, int count, FrameworkElement content)
    {
        var line = Ui.Row(8, Ui.Subtitle(title));
        if (count > 0) line.Children.Add(Pill(count.ToString(CultureInfo.CurrentCulture), Tone.Caution));
        var top = Ui.Stack(2, line);
        if (help is not null) top.Children.Add(Ui.Secondary(help));
        top.Margin = new Thickness(2, 0, 0, 0);
        return Ui.Stack(8, top, Ui.Card(content, 0));
    }

    static Grid EmptyRow(string text)
    {
        var grid = new Grid { Padding = new Thickness(16, 14, 16, 14) };
        grid.Children.Add(Ui.Secondary(text, "BodyTextBlockStyle"));
        return grid;
    }

    /// <summary>A row: what it is on the left, its buttons on the right.</summary>
    static Grid RowGrid(FrameworkElement info, FrameworkElement buttons, Thickness? padding = null)
    {
        var grid = new Grid { ColumnSpacing = 12, Padding = padding ?? new Thickness(16, 12, 12, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(grid, info, 0);
        Place(grid, buttons, 1);
        return grid;
    }

    static void Place(Grid grid, FrameworkElement element, int column)
    {
        Grid.SetColumn(element, column);
        element.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(element);
    }

    /// <summary>Hosting needs the background service: what it is, why it did not start, and Enable.</summary>
    Border ServiceCard()
    {
        var text = Ui.Stack(4, Ui.Secondary(S.VirtualLanIntro, "BodyTextBlockStyle"));
        if (lan.DaemonError is { } error) text.Children.Add(ToneText(error, Tone.Critical, wrap: true));
        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Place(grid, Tile("\uE968", Tone.Accent, 40), 0);
        Place(grid, text, 1);
        FrameworkElement action;
        if (lan.Enabling)
        {
            action = Ui.Row(8, new ProgressRing { IsActive = true, Width = 16, Height = 16 }, Ui.Secondary(S.VirtualLanStarting, wrap: false));
        }
        else
        {
            var enable = Ui.Button(S.VirtualLanEnable, () => _ = lan.EnableDaemonAsync(), accent: true);
            AutomationProperties.SetAutomationId(enable, "LanEnable");
            action = enable;
        }
        Place(grid, action, 2);
        return Ui.Card(grid);
    }

    StackPanel WaitingRows(IReadOnlyList<LanWaiting> waiting)
    {
        var rows = new StackPanel();
        foreach (var item in waiting)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(16));
            var invite = item.Kind == LanWaitingKind.Invite;
            var info = Ui.Stack(2,
                Ui.Strong(invite ? S.LanInviteRow(item.Who, item.GatewayName) : S.LanApplicationRow(item.Who, item.GatewayName)),
                Ui.Secondary(invite ? S.LanInviteSub : S.LanApplicationSub));
            Button no;
            Button yes;
            if (invite)
            {
                no = Ui.Button(S.LanDecline, () => _ = RunAsync(() => lan.LeaveAsync(item.GatewayId, GatewayMember.PendingUser)));
                yes = Ui.Button(S.LanAccept, () => _ = RunAsync(() => lan.AcceptInviteAsync(item.GatewayId)), accent: true);
            }
            else
            {
                var userId = item.UserId ?? "";
                no = Ui.Button(S.LanReject, () => _ = RunAsync(() => RejectAsync(item, userId)));
                yes = Ui.Button(S.LanApprove, () => _ = RunAsync(() => lan.ApproveAsync(item.GatewayId, userId)), accent: true);
            }
            AutomationProperties.SetAutomationId(no, $"LanWaitingNo:{item.GatewayId}:{item.UserId}");
            AutomationProperties.SetAutomationId(yes, $"LanWaitingYes:{item.GatewayId}:{item.UserId}");
            rows.Children.Add(RowGrid(info, Ui.Row(8, no, yes)));
        }
        return rows;
    }

    StackPanel OwnedRows(List<(GatewaySummary Gateway, LanRowState State)> owned)
    {
        var rows = new StackPanel();
        foreach (var (gateway, state) in owned)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(16));
            rows.Children.Add(OwnedRow(gateway, state));
        }
        return rows;
    }

    /// <summary>
    /// One of the account's LANs: its name and requests waiting, how it is hosted, its members; Status page while it
    /// is hosted here (the row opens it too), Members, ⋯ (settings, delete) and the hosting switch.
    /// </summary>
    Grid OwnedRow(GatewaySummary gateway, LanRowState state)
    {
        FrameworkElement title = gateway.PendingCount > 0
            ? Ui.InlineTitle(Ui.Strong(gateway.Name, wrap: false), Pill(S.LanRequestCount(gateway.PendingCount), Tone.Caution))
            : Ui.Strong(gateway.Name, wrap: false);
        var info = Ui.Stack(3, title, StateLine(gateway, state));
        FrameworkElement left = info;
        if (state.HostedHere)
        {
            var open = Ui.Themed<Button>("Button", "Background=\"{ThemeResource SubtleFillColorTransparentBrush}\" BorderBrush=\"{ThemeResource SubtleFillColorTransparentBrush}\"");
            open.HorizontalAlignment = open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            open.Padding = new Thickness(8, 4, 8, 4);
            open.Content = info;
            open.Click += (_, _) => OpenStatusPage(gateway);
            ToolTipService.SetToolTip(open, S.LanStatusPage);
            Ui.AutomationName(open, $"{gateway.Name}, {S.LanStatusPage}");
            AutomationProperties.SetAutomationId(open, $"LanOpen:{gateway.Id}");
            left = open;
        }
        else
        {
            info.Margin = new Thickness(9, 5, 9, 5);
        }
        var buttons = Ui.Wrap(6);
        if (state.HostedHere)
        {
            var status = new HyperlinkButton { Content = $"{S.LanStatusPage} ↗", VerticalAlignment = VerticalAlignment.Center };
            status.Click += (_, _) => OpenStatusPage(gateway);
            AutomationProperties.SetAutomationId(status, $"LanStatus:{gateway.Id}");
            buttons.Children.Add(status);
        }
        var members = Ui.Button(S.LanMembers, () => _ = MembersAsync(gateway));
        members.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(members, $"LanMembers:{gateway.Id}");
        buttons.Children.Add(members);
        var more = MoreButton(gateway);
        more.VerticalAlignment = VerticalAlignment.Center;
        buttons.Children.Add(more);
        buttons.Children.Add(HostSwitch(gateway, state));
        var grid = RowGrid(left, buttons, new Thickness(8, 8, 12, 8));
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        bool? stacked = null;
        grid.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width <= 0) return;
            var narrow = args.NewSize.Width < 600;
            if (stacked == narrow) return;
            stacked = narrow;
            Grid.SetColumnSpan(left, narrow ? 2 : 1);
            Grid.SetRow(buttons, narrow ? 1 : 0);
            Grid.SetColumn(buttons, narrow ? 0 : 1);
            Grid.SetColumnSpan(buttons, narrow ? 2 : 1);
            grid.ColumnSpacing = narrow ? 0 : 12;
            buttons.Margin = narrow ? new Thickness(8, 6, 0, 2) : new Thickness(0);
        };
        return grid;
    }

    /// <summary>
    /// How a LAN of the account's is hosted, then how many members it has. Beside its dot and state, the rest wraps
    /// when the row is narrow rather than being cut off, as the hosting row's longer line was.
    /// </summary>
    static Grid StateLine(GatewaySummary gateway, LanRowState state)
    {
        var members = S.LanMemberCount(gateway.MemberCount);
        FrameworkElement mark;
        TextBlock label;
        TextBlock? details = null;
        switch (state.Kind)
        {
            case LanRowKind.Failed or LanRowKind.Ended:
                var tone = state.Kind == LanRowKind.Failed ? Tone.Critical : Tone.Caution;
                mark = Dot(tone);
                // A reason can be long: it takes the whole line.
                label = ToneText($"{Reason(state)} · {members}", tone, wrap: true);
                var detail = state.Message is { Length: > 0 } msg
                    ? (state.Code is { Length: > 0 } code ? $"{code}: {msg}" : msg)
                    : state.Code;
                if (!string.IsNullOrWhiteSpace(detail)) ToolTipService.SetToolTip(label, detail);
                Grid.SetColumnSpan(label, 2);
                break;
            case LanRowKind.Hosting:
                mark = Dot(Tone.Success);
                label = ToneText(S.LanStateHosting, Tone.Success);
                details = Details(state.Net, S.LanDevicesOnline(state.Devices), members);
                break;
            case LanRowKind.Starting or LanRowKind.Stopping:
                mark = new ProgressRing { IsActive = true, Width = 16, Height = 16 };
                label = Ui.Secondary(state.Kind == LanRowKind.Starting ? S.LanStarting : S.LanStopping, wrap: false);
                details = Details(state.Net, null, members);
                break;
            case LanRowKind.Elsewhere:
                mark = Dot(Tone.Accent);
                label = Ui.Secondary(S.LanHostedElsewhere, wrap: false);
                details = Details(null, null, members);
                break;
            default:
                mark = Dot(Tone.Neutral);
                label = Ui.Secondary(S.LanNotHosted, wrap: false);
                details = Details(state.Net, null, members);
                break;
        }
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        // Level with the first line of text, however many lines it wraps to.
        mark.VerticalAlignment = VerticalAlignment.Top;
        mark.Margin = new Thickness(0, mark is ProgressRing ? 0 : 4, 0, 0);
        grid.Children.Add(mark);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        if (details is not null)
        {
            Grid.SetColumn(details, 2);
            grid.Children.Add(details);
        }
        return grid;
    }

    /// <summary>The subnet (monospaced), the devices online and the members after a state, in one text that wraps.</summary>
    static TextBlock Details(int? net, string? devices, string members)
    {
        var text = Ui.Secondary("");
        text.Inlines.Clear();
        if (net is { } n) text.Inlines.Add(new Run { Text = LanNets.Subnet(n), FontFamily = Mono() });
        text.Inlines.Add(new Run { Text = (net is null ? "· " : " · ") + (devices is null ? members : $"{devices} · {members}") });
        return text;
    }

    /// <summary>Why a LAN could not start, or stopped on its own.</summary>
    static string Reason(LanRowState state) => state.Failure switch
    {
        LanFailureKind.Conflict => S.LanFailConflict,
        LanFailureKind.Port => S.LanFailPort(state.Port),
        LanFailureKind.Tun => S.LanFailTun,
        LanFailureKind.Auth => S.LanFailAuth,
        LanFailureKind.NotFound => S.LanFailNotFound,
        LanFailureKind.Network => S.LanFailNetwork,
        LanFailureKind.TakenOver => S.LanEndedTakenOver,
        LanFailureKind.Deleted => S.LanEndedDeleted,
        LanFailureKind.NoNet => S.LanNoFreeSubnet,
        _ => S.LanFailGeneric(state.Message ?? state.Code ?? ""),
    };

    static TextBlock ToneText(string text, Tone tone, bool wrap = false)
    {
        var block = Ui.Themed<TextBlock>("TextBlock", $"Foreground=\"{{ThemeResource {Brushes(tone).Text}}}\"");
        block.Text = text;
        block.Style = Ui.Resource<Style>("CaptionTextBlockStyle");
        block.TextWrapping = wrap ? TextWrapping.WrapWholeWords : TextWrapping.NoWrap;
        return block;
    }

    Button MoreButton(GatewaySummary gateway)
    {
        var settings = new MenuFlyoutItem { Text = S.LanSettingsMenu, Icon = new FontIcon { Glyph = "\uE713" } };
        settings.Click += (_, _) => _ = SettingsAsync(gateway);
        AutomationProperties.SetAutomationId(settings, $"LanSettings:{gateway.Id}");
        var delete = new MenuFlyoutItem { Text = S.LanDelete, Icon = new FontIcon { Glyph = "\uE74D" } };
        delete.Click += (_, _) => _ = DeleteAsync(gateway);
        AutomationProperties.SetAutomationId(delete, $"LanDelete:{gateway.Id}");
        var menu = new MenuFlyout();
        menu.Items.Add(settings);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(delete);
        var more = new Button { Content = Ui.Glyph("\uE712", 14), Flyout = menu };
        Ui.AutomationName(more, S.LanMore);
        ToolTipService.SetToolTip(more, S.LanMore);
        AutomationProperties.SetAutomationId(more, $"LanMore:{gateway.Id}");
        return more;
    }

    ToggleSwitch HostSwitch(GatewaySummary gateway, LanRowState state)
    {
        var toggle = new ToggleSwitch
        {
            IsOn = state.SwitchOn,
            IsEnabled = !state.Busy,
            OnContent = null,
            OffContent = null,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Ui.AutomationName(toggle, S.LanHostToggle(gateway.Name));
        AutomationProperties.SetAutomationId(toggle, $"LanHost:{gateway.Id}");
        toggle.Toggled += (_, _) =>
        {
            if (toggle.IsOn != state.SwitchOn) _ = ToggleAsync(gateway, toggle.IsOn);
        };
        return toggle;
    }

    StackPanel JoinedRows(IReadOnlyList<LanJoined> joined)
    {
        var rows = new StackPanel();
        foreach (var item in joined)
        {
            if (rows.Children.Count > 0) rows.Children.Add(Divider(16));
            Grid line;
            Button button;
            if (item.Pending)
            {
                line = Ui.LeadingRow(6, Dot(Tone.Caution), Ui.Secondary(S.LanRequested(item.Owner), wrap: false));
                button = Ui.Button(S.LanWithdraw, () => _ = RunAsync(() => lan.LeaveAsync(item.GatewayId, GatewayMember.PendingAdmin)));
            }
            else
            {
                line = Ui.LeadingRow(6, Dot(item.Online ? Tone.Success : Tone.Neutral),
                    Ui.Secondary($"{(item.Online ? S.LanOnline : S.LanOffline)} · {S.LanCreatedBy(item.Owner)}", wrap: false));
                button = Ui.Button(S.LanLeave, () => _ = LeaveAsync(item));
            }
            AutomationProperties.SetAutomationId(button, $"LanLeave:{item.GatewayId}");
            rows.Children.Add(RowGrid(Ui.Stack(3, Ui.Strong(item.Name, wrap: false), line), button));
        }
        return rows;
    }

    // --- Signed out ----------------------------------------------------------------------------------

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
        AutomationProperties.SetAutomationId(signIn, "LanSignIn");
        return Centered(Tile("\uE968", Tone.Accent, 64), Ui.Secondary(S.LanSignedOut, "BodyTextBlockStyle"), signIn);
    }

    Border CodePanel(DeviceAuthorization pending)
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

    // --- Actions -------------------------------------------------------------------------------------

    void Say(string text, InfoBarSeverity severity)
    {
        message.Severity = severity;
        message.Title = "";
        message.Message = text;
        message.IsOpen = true;
    }

    /// <summary>A gizlet.io request from a row; what went wrong shows above the lists.</summary>
    async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (PublishException e)
        {
            Say(S.LanError(e, Launcher.Site.Host), InfoBarSeverity.Error);
        }
    }

    /// <summary>Rejects a request to join only while it still waits: one approved meanwhile is not turned into a removal.</summary>
    async Task RejectAsync(LanWaiting asked, string userId)
    {
        if (!await lan.RemoveIfAsync(asked.GatewayId, userId, GatewayMember.PendingAdmin)) Say(S.LanMemberChanged(asked.Who), InfoBarSeverity.Warning);
    }

    async Task JoinAsync()
    {
        if (GatewayInput.JoinCode(joinCode.Text) is not { } code)
        {
            Say(S.LanErrBadJoinCode, InfoBarSeverity.Warning);
            return;
        }
        request.IsEnabled = false;
        try
        {
            var joined = await lan.ApplyAsync(code);
            joinCode.Text = "";
            Say(joined.Joined ? S.LanJoinedNotice(joined.GatewayName) : S.LanApplied(joined.GatewayName), InfoBarSeverity.Success);
        }
        catch (PublishException e)
        {
            Say(S.LanError(e, Launcher.Site.Host, joining: true), InfoBarSeverity.Error);
        }
        finally
        {
            request.IsEnabled = true;
        }
    }

    async Task ToggleAsync(GatewaySummary gateway, bool on)
    {
        // gizlet.io says another computer hosts it: ask before taking it over.
        if (on && lan.Row(gateway, lan.KeptNets()).Kind == LanRowKind.Elsewhere)
        {
            if (await ConfirmAsync(S.LanTakeoverTitle(gateway.Name), S.LanTakeoverBody, S.LanTakeoverConfirm)) await lan.SetHostingAsync(gateway, on: true, takeover: true);
        }
        else
        {
            await lan.SetHostingAsync(gateway, on);
        }
        // The switch shows what happened, not what was asked.
        Rerender();
    }

    void OnTakeoverNeeded(object? sender, string gatewayId)
    {
        if (!shown || lan.List?.Gateways.FirstOrDefault(gateway => gateway.Id == gatewayId && gateway.IsAdmin) is not { } found) return;
        _ = TakeOverAsync(found);
    }

    /// <summary>Started without taking over, it met the computer hosting it: take it over when asked to.</summary>
    async Task TakeOverAsync(GatewaySummary gateway)
    {
        if (await ConfirmAsync(S.LanTakeoverTitle(gateway.Name), S.LanTakeoverBody, S.LanTakeoverConfirm)) await lan.SetHostingAsync(gateway, on: true, takeover: true);
        Rerender();
    }

    void OpenStatusPage(GatewaySummary gateway) => lan.OpenStatusPage(gateway.Id, ActualTheme == ElementTheme.Dark);

    /// <summary>One dialog at a time: WinUI shows only one, so another asked for meanwhile is not shown.</summary>
    async Task<bool> ConfirmAsync(string title, string text, string primary, bool destructive = false)
    {
        if (dialogOpen || XamlRoot is null) return false;
        dialogOpen = true;
        try
        {
            return await Ui.ConfirmAsync(XamlRoot, title, text, primary, destructive);
        }
        finally
        {
            dialogOpen = false;
        }
    }

    async Task ShowDialogAsync(ContentDialog dialog)
    {
        dialogOpen = true;
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            dialogOpen = false;
        }
    }

    async Task LeaveAsync(LanJoined joined)
    {
        if (await ConfirmAsync(S.LanLeaveTitle(joined.Name), S.LanLeaveBody, S.LanLeave, destructive: true)) await RunAsync(() => lan.LeaveAsync(joined.GatewayId, GatewayMember.Active));
    }

    async Task DeleteAsync(GatewaySummary gateway)
    {
        if (await ConfirmAsync(S.LanDeleteTitle(gateway.Name), S.LanDeleteBody, S.Delete, destructive: true)) await RunAsync(() => lan.DeleteAsync(gateway.Id));
    }

    async Task MembersAsync(GatewaySummary gateway)
    {
        if (dialogOpen || XamlRoot is null) return;
        dialogOpen = true;
        try
        {
            await new LanMembersDialog(lan, gateway, Launcher.Site.Host).ShowAsync(this);
        }
        finally
        {
            dialogOpen = false;
        }
    }

    static TextBlock ErrorText()
    {
        var text = Ui.Themed<TextBlock>("TextBlock", "Foreground=\"{ThemeResource SystemFillColorCriticalBrush}\"");
        text.TextWrapping = TextWrapping.WrapWholeWords;
        text.Visibility = Visibility.Collapsed;
        return text;
    }

    static void Show(TextBlock error, string text)
    {
        error.Text = text;
        error.Visibility = Visibility.Visible;
    }

    async Task NewAsync()
    {
        if (dialogOpen || XamlRoot is null) return;
        if (lan.List is { } list && LanView.Owned(list).Count >= GatewayInput.MaxGatewaysPerAccount)
        {
            Say(S.LanTooMany, InfoBarSeverity.Warning);
            return;
        }
        var name = new TextBox { Header = S.LanName, MaxLength = GatewayInput.MaxNameLength };
        AutomationProperties.SetAutomationId(name, "LanNewName");
        var error = ErrorText();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = S.LanNew,
            Content = Ui.Stack(12, Ui.Text(S.LanNewBody), name, error),
            PrimaryButtonText = S.LanCreate,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (!GatewayInput.IsName(name.Text))
            {
                args.Cancel = true;
                Show(error, S.LanBadName);
                return;
            }
            var deferral = args.GetDeferral();
            try
            {
                await lan.CreateAsync(GatewayInput.CleanName(name.Text));
            }
            catch (PublishException e)
            {
                args.Cancel = true;
                Show(error, S.LanError(e, Launcher.Site.Host));
            }
            finally
            {
                deferral.Complete();
            }
        };
        await ShowDialogAsync(dialog);
    }

    async Task SettingsAsync(GatewaySummary gateway)
    {
        if (dialogOpen || XamlRoot is null) return;
        var name = new TextBox { Header = S.LanName, Text = gateway.Name, MaxLength = GatewayInput.MaxNameLength };
        var devices = new TextBox { Header = S.LanMaxDevices, Text = gateway.MaxDevices.ToString(CultureInfo.InvariantCulture), MaxLength = 3 };
        var error = ErrorText();
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = S.LanSettingsTitle(gateway.Name),
            Content = Ui.Stack(12, name, devices, error),
            PrimaryButtonText = S.LanSave,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (!GatewayInput.IsName(name.Text))
            {
                args.Cancel = true;
                Show(error, S.LanBadName);
                return;
            }
            if (!int.TryParse(devices.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var max) || !GatewayInput.IsMaxDevices(max))
            {
                args.Cancel = true;
                Show(error, S.LanBadMaxDevices);
                return;
            }
            var cleaned = GatewayInput.CleanName(name.Text);
            var change = new GatewayChange
            {
                Name = cleaned == gateway.Name ? null : cleaned,
                MaxDevices = max == gateway.MaxDevices ? null : max,
            };
            if (change.Name is null && change.MaxDevices is null) return;
            var deferral = args.GetDeferral();
            try
            {
                await lan.UpdateAsync(gateway.Id, change);
            }
            catch (PublishException e)
            {
                args.Cancel = true;
                Show(error, S.LanError(e, Launcher.Site.Host));
            }
            finally
            {
                deferral.Complete();
            }
        };
        await ShowDialogAsync(dialog);
    }
}
