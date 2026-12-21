using System.Text;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;
using Gizlet.Launcher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

using static Gizlet.Launcher.Pages.Looks;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// The Members sheet of one of the account's LANs: its join code (copy, reset, and whether people may ask to join
/// with it), inviting by @handle, and everyone in it or on the way in or out, each with what they are, whether a
/// device of theirs is on the LAN while it is hosted here, and what the owner can do: remove a member (confirmed),
/// approve or reject a request, cancel an invite, invite someone removed again. Every change is a gizlet.io call;
/// a removed member's devices leave within 45 seconds, at the host's next heartbeat. While it is open its members are
/// read again with every list, so each row offers what fits its member now; a removal goes only to someone still as
/// their row showed them, and says so when they changed meanwhile.
/// </summary>
sealed class LanMembersDialog
{
    readonly VirtualLanService lan;
    readonly string host;
    readonly ContentDialog dialog = new() { CloseButtonText = S.LanDone, DefaultButton = ContentDialogButton.Close };
    readonly TextBlock subtitle = Ui.Secondary("");
    readonly Border code = Ui.Card(new Grid(), 14);
    readonly StackPanel problems = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    readonly StackPanel list = new();
    readonly TextBox invite = new() { MinWidth = 200, MaxLength = 40 };
    readonly Grid inviteRow = new() { ColumnSpacing = 8 };
    GatewaySummary current;
    GatewayMembers? members;
    string? error;
    string? changed;
    string? done;
    string? rendered;
    bool busy;
    bool closed;

    public LanMembersDialog(VirtualLanService lan, GatewaySummary gateway, string host)
    {
        this.lan = lan;
        this.host = host;
        current = gateway;
        members = lan.Members.GetValueOrDefault(gateway.Id);
        invite.PlaceholderText = S.LanInvitePlaceholder;
        Ui.AutomationName(invite, S.LanInvitePlaceholder);
        AutomationProperties.SetAutomationId(invite, "LanInviteHandle");
        invite.KeyDown += (_, e) =>
        {
            if (e.Key != global::Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            _ = InviteAsync();
        };
        var send = Ui.Button(S.LanInvite, () => _ = InviteAsync(), "\uE8FA", accent: true);
        AutomationProperties.SetAutomationId(send, "LanInvite");
        inviteRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inviteRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inviteRow.Children.Add(invite);
        Grid.SetColumn(send, 1);
        inviteRow.Children.Add(send);
    }

    public async Task ShowAsync(FrameworkElement owner)
    {
        dialog.XamlRoot = owner.XamlRoot;
        dialog.RequestedTheme = owner.ActualTheme;
        dialog.Title = Ui.Stack(2, Ui.Subtitle(S.LanMembersTitle(current.Name)), subtitle);
        dialog.Resources["ContentDialogMaxWidth"] = 640.0;
        AutomationProperties.SetAutomationId(dialog, "LanMembersDialog");
        dialog.Content = Ui.Stack(14, code, inviteRow, problems, Ui.Card(list, 0), Ui.Secondary(S.LanKickNote));
        dialog.Opened += (_, _) => _ = LoadAsync();
        lan.Changed += OnChanged;
        // Read again with every list from now on, until it closes.
        lan.OpenMembers(current.Id);
        Render();
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            closed = true;
            lan.Changed -= OnChanged;
            lan.CloseMembers(current.Id);
        }
    }

    void OnChanged(object? sender, EventArgs e)
    {
        if (closed) return;
        if (lan.List?.Gateways.FirstOrDefault(gateway => gateway.Id == current.Id) is { } fresh) current = fresh;
        if (lan.Members.GetValueOrDefault(current.Id) is { } read) members = read;
        Render();
    }

    async Task LoadAsync()
    {
        try
        {
            members = await lan.MembersAsync(current.Id);
            error = null;
        }
        catch (PublishException e)
        {
            error = S.LanError(e, host);
        }
        Render();
    }

    /// <summary>What the sheet shows, so it is built again only when that changed.</summary>
    string Key()
    {
        var status = lan.StatusOf(current.Id);
        var key = new StringBuilder().Append(current).Append('|').Append(error).Append('|').Append(changed).Append('|').Append(done).Append('|')
            .Append(lan.MyUserId).Append('\n');
        if (members is not null)
        {
            foreach (var member in members.Members) key.Append(member).Append(LanView.DeviceOnline(member, status)).Append('\n');
        }
        return key.ToString();
    }

    void Render()
    {
        if (closed) return;
        var key = Key();
        if (key == rendered) return;
        rendered = key;
        subtitle.Text = S.LanMembersSub(current.MemberCount, current.MaxDevices);
        code.Child = JoinCode();
        problems.Children.Clear();
        if (error is not null) problems.Children.Add(Notice(error, Tone.Critical, "\uE783"));
        else if (changed is not null) problems.Children.Add(Notice(changed, Tone.Caution));
        else if (done is not null) problems.Children.Add(Notice(done, Tone.Success, "\uE73E"));
        problems.Visibility = problems.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        list.Children.Clear();
        if (members is null)
        {
            var loading = Ui.Row(12, new ProgressRing { IsActive = true, Width = 20, Height = 20 }, Ui.Text(S.Loading));
            loading.Margin = new Thickness(16, 12, 16, 12);
            list.Children.Add(loading);
            return;
        }
        var status = lan.StatusOf(current.Id);
        foreach (var member in LanView.MemberOrder(members.Members))
        {
            if (list.Children.Count > 0) list.Children.Add(Divider(16));
            list.Children.Add(MemberRow(member, status));
        }
    }

    /// <summary>The join code with Copy and Reset, and whether people may ask to join with it.</summary>
    StackPanel JoinCode()
    {
        var value = Ui.Text(current.JoinCode ?? "—", "SubtitleTextBlockStyle", wrap: false);
        value.FontFamily = Mono();
        value.IsTextSelectionEnabled = true;
        AutomationProperties.SetAutomationId(value, "LanJoinCodeValue");
        var copy = Ui.Button(S.Copy, Copy, "\uE8C8");
        copy.IsEnabled = current.JoinCode is { Length: > 0 };
        var reset = Ui.Button(S.LanReset, () => _ = ChangeAsync(new GatewayChange { ResetJoinCode = true }), "\uE72C");
        AutomationProperties.SetAutomationId(reset, "LanResetJoinCode");
        var top = new Grid { ColumnSpacing = 12 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = Ui.Stack(2, Ui.Secondary(S.LanJoinCode), value);
        label.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(label);
        var buttons = Ui.Row(8, copy, reset);
        buttons.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(buttons, 1);
        top.Children.Add(buttons);
        var accepting = current.AcceptApplies;
        var applies = new ToggleSwitch { IsOn = accepting, OnContent = null, OffContent = null, MinWidth = 0 };
        Ui.AutomationName(applies, S.LanAcceptApplies);
        AutomationProperties.SetAutomationId(applies, "LanAcceptApplies");
        applies.Toggled += (_, _) =>
        {
            if (applies.IsOn != accepting) _ = ChangeAsync(new GatewayChange { AcceptApplies = applies.IsOn });
        };
        return Ui.Stack(10, top, Ui.LeadingRow(10, applies, Ui.Text(S.LanAcceptApplies)));
    }

    Grid MemberRow(GatewayMember member, LanHostStatus? status)
    {
        var name = Ui.Strong(member.Handle is { Length: > 0 } handle ? $"@{handle}" : member.Name, wrap: false);
        var (tag, tone) = member switch
        {
            { IsAdmin: true, Status: GatewayMember.Active } => (S.LanTagOwner, Tone.Accent),
            { Status: GatewayMember.Active } => (S.LanTagMember, Tone.Neutral),
            { Status: GatewayMember.PendingAdmin } => (S.LanTagApplied, Tone.Caution),
            { Status: GatewayMember.PendingUser } => (S.LanTagInvited, Tone.Neutral),
            _ => (S.LanTagKicked, Tone.Critical),
        };
        var line = Ui.Row(8, Pill(tag, tone));
        if (LanView.DeviceOnline(member, status))
        {
            var online = Ui.Row(5, Dot(Tone.Success), Ui.Secondary(S.LanDeviceOnline, wrap: false));
            online.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(online);
        }
        var buttons = Ui.Row(8);
        foreach (var action in LanView.Actions(member, lan.MyUserId)) buttons.Children.Add(ActionButton(member, action));
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(16, 10, 12, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var info = Ui.Stack(4, name, line);
        info.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(info);
        buttons.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);
        return grid;
    }

    Button ActionButton(GatewayMember member, LanMemberAction action)
    {
        var button = action switch
        {
            LanMemberAction.Approve => Ui.Button(S.LanApprove, () => _ = ActAsync(() => lan.ApproveAsync(current.Id, member.UserId)), accent: true),
            LanMemberAction.Reject => Ui.Button(S.LanReject, () => _ = RemoveAsync(member, GatewayMember.PendingAdmin)),
            LanMemberAction.RevokeInvite => Ui.Button(S.LanRevokeInvite, () => _ = RemoveAsync(member, GatewayMember.PendingUser)),
            LanMemberAction.Reinvite => Ui.Button(S.LanReinvite, () => _ = ActAsync(() => lan.InviteAsync(current.Id, member.Handle ?? ""))),
            _ => KickButton(member),
        };
        AutomationProperties.SetAutomationId(button, $"LanMember{action}:{member.UserId}");
        return button;
    }

    /// <summary>Remove, confirmed in a flyout: a second dialog cannot open over this one.</summary>
    Button KickButton(GatewayMember member)
    {
        var flyout = new Flyout();
        var confirm = Ui.Button(S.LanKick, () =>
        {
            flyout.Hide();
            _ = RemoveAsync(member, GatewayMember.Active);
        }, accent: true);
        var content = Ui.Stack(10, Ui.Strong(S.LanKickTitle(member.Shown)), Ui.Text(S.LanKickNote), confirm);
        content.MaxWidth = 320;
        flyout.Content = content;
        var kick = new Button { Content = S.LanKick, Flyout = flyout };
        Ui.AutomationName(kick, S.LanKick);
        return kick;
    }

    void Copy()
    {
        if (current.JoinCode is not { Length: > 0 } text) return;
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
        Clipboard.Flush();
        error = null;
        changed = null;
        done = S.Copied;
        Render();
    }

    async Task ChangeAsync(GatewayChange change)
    {
        if (busy) return;
        busy = true;
        changed = null;
        done = null;
        try
        {
            current = await lan.UpdateAsync(current.Id, change);
            error = null;
        }
        catch (PublishException e)
        {
            error = S.LanError(e, host);
            rendered = null;
        }
        finally
        {
            busy = false;
        }
        Render();
    }

    async Task InviteAsync()
    {
        if (busy) return;
        changed = null;
        done = null;
        if (GatewayInput.Handle(invite.Text) is not { } handle)
        {
            error = S.LanErrBadHandle;
            Render();
            return;
        }
        busy = true;
        try
        {
            await lan.InviteAsync(current.Id, handle);
            invite.Text = "";
            error = null;
            members = await lan.MembersAsync(current.Id);
        }
        catch (PublishException e)
        {
            error = S.LanError(e, host, invitee: handle);
        }
        finally
        {
            busy = false;
        }
        Render();
    }

    /// <summary>
    /// Rejects a request, cancels an invite or removes a member (confirmed already), only while they are still
    /// <paramref name="status"/>, as their row showed them; when they changed meanwhile, says so, and the row follows.
    /// </summary>
    Task RemoveAsync(GatewayMember member, string status) => ActAsync(async () =>
    {
        if (!await lan.RemoveIfAsync(current.Id, member.UserId, status)) changed = S.LanMemberChanged(member.Shown);
    });

    async Task ActAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        changed = null;
        done = null;
        try
        {
            await action();
            error = null;
            members = await lan.MembersAsync(current.Id);
        }
        catch (PublishException e)
        {
            error = S.LanError(e, host);
        }
        finally
        {
            busy = false;
        }
        Render();
    }
}
