using System.Globalization;
using Gizlet.Core;
using Gizlet.Core.Flash;
using Gizlet.Core.Profiles;
using Gizlet.Core.Store;

namespace Gizlet.Launcher;

/// <summary>
/// The language follows the current profile and changes at once: pages read these when rebuilt.
/// </summary>
static class S
{
    public static string Language { get; private set; } = "en";
    public static string OpenLauncher => T("Open Gizlet", "打开 Gizlet", "Gizlet を開く", "開啟 Gizlet");
    public static string QuitLauncher => T("Quit Gizlet", "退出 Gizlet", "Gizlet を終了", "結束 Gizlet");
    public static string InstallerLanguage => Language switch
    {
        "zh-CN" => "zh",
        "zh-TW" => "zhtw",
        _ => Language,
    };
    public static string HelperConnectionTimeout => T("The card writer did not connect. Open Logs for details.",
        "写卡助手未连接，请打开「日志」查看详情。", "カード書き込みツールに接続できませんでした。詳細はログを開いて確認してください。", "寫卡助手未連線，請開啟「日誌」查看詳情。");

    public static void Use(string choice) => Language = ProfileLanguage.Resolve(choice, CultureInfo.CurrentUICulture);

    static string T(string english, string simplified, string japanese, string traditional) => Language switch
    {
        "zh-CN" => simplified,
        "ja" => japanese,
        "zh-TW" => traditional,
        _ => english,
    };

    /// <summary>A count in English, its noun singular for one and plural otherwise: "1 LAN", "2 LANs", "0 LANs".</summary>
    static string EnglishCount(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

    public static string AppName => T("Gizlet Launcher", "Gizlet 启动器", "Gizletランチャー", "Gizlet 啟動器");
    public static string Discover => T("Discover", "发现", "見つける", "發現");
    public static string Games => T("Games", "游戏", "ゲーム", "遊戲");
    public static string Apps => T("Apps", "应用", "アプリ", "應用");
    public static string OnThisPc => T("On This PC", "本机", "この PC", "本機");
    public static string Library => T("Library", "游戏库", "ライブラリ", "遊戲庫");
    public static string Store => T("Store", "商店", "ストア", "商店");
    public static string Flash => T("TF card", "TF 卡", "TFカード", "TF 卡");
    public static string VirtualLan => T("Virtual LAN", "虚拟局域网", "仮想 LAN", "虛擬區域網路");

    // Virtual LAN: the background service that hosts this PC's LANs (one UAC prompt per Launcher run)
    public static string VirtualLanEnable => T("Enable Virtual LAN Service", "启用虚拟局域网服务", "仮想 LAN サービスを有効化", "啟用虛擬區域網路服務");
    public static string VirtualLanIntro => T(
        "To host a LAN, Gizlet starts its verified gizlet-lan background service with administrator permission. Each LAN you host gets its own Wintun network adapter (10.199.n.1); the service stops when Gizlet quits.",
        "要托管局域网，Gizlet 会以管理员权限启动经过校验的 gizlet-lan 后台服务。每个托管的局域网有自己的 Wintun 虚拟网卡（10.199.n.1）；退出 Gizlet 时服务随之停止。",
        "LAN をホストするため、Gizlet は検証済みの gizlet-lan バックグラウンドサービスを管理者権限で起動します。ホストする LAN ごとに Wintun ネットワークアダプタ（10.199.n.1）が作られ、Gizlet を終了するとサービスも停止します。",
        "要託管區域網路，Gizlet 會以系統管理員權限啟動經過校驗的 gizlet-lan 背景服務。每個託管的區域網路有自己的 Wintun 虛擬網卡（10.199.n.1）；結束 Gizlet 時服務隨之停止。");
    public static string VirtualLanStarting => T("Starting Virtual LAN service…", "正在启动虚拟局域网服务…", "仮想 LAN サービスを起動中…", "正在啟動虛擬區域網路服務…");
    public static string VirtualLanNotRunning => T("The Virtual LAN background service is not running", "虚拟局域网后台服务没有运行", "仮想 LAN のバックグラウンドサービスが動いていません", "虛擬區域網路背景服務沒有執行");
    public static string VirtualLanPermissionDenied => T("Administrator permission was not given, so the background service did not start.", "没有获得管理员权限，后台服务没有启动。",
        "管理者権限が許可されなかったため、バックグラウンドサービスは起動しませんでした。", "沒有獲得系統管理員權限，背景服務沒有啟動。");

    // Virtual LAN page
    public static string LanSummaryHosting(int lans, int devices) => T(
        $"This computer is hosting {EnglishCount(lans, "LAN", "LANs")} · {EnglishCount(devices, "device", "devices")} online",
        $"这台电脑正在托管 {lans} 个局域网 · {devices} 台设备在线",
        $"このコンピュータは {lans} 個の LAN をホスト中 · {devices} 台がオンライン",
        $"這台電腦正在託管 {lans} 個區域網路 · {devices} 台裝置在線上");
    public static string LanSummaryIdle => T("This computer isn't hosting a LAN", "这台电脑没有在托管局域网", "このコンピュータは LAN をホストしていません", "這台電腦沒有在託管區域網路");
    public static string LanJoinPlaceholder => T("Join code GW-XXXX-XXXX", "申请码 GW-XXXX-XXXX", "参加コード GW-XXXX-XXXX", "申請碼 GW-XXXX-XXXX");
    public static string LanRequestToJoin => T("Request to join", "申请加入", "参加を申請", "申請加入");
    public static string LanNew => T("New LAN", "新建局域网", "新しい LAN", "新增區域網路");
    public static string LanWaitingHeader => T("Waiting for you", "待处理", "対応待ち", "待處理");
    public static string LanInviteRow(string owner, string name) => T($"@{owner} invited you to “{name}”", $"@{owner} 邀请你加入「{name}」", $"@{owner} さんが「{name}」に招待しています", $"@{owner} 邀請你加入「{name}」");
    public static string LanInviteSub => T("Accept to let your handhelds join this LAN", "接受后，你的掌机就能连这个局域网", "承諾すると、ハンドヘルドからこの LAN に接続できます", "接受後，你的掌機就能連這個區域網路");
    public static string LanAccept => T("Accept", "接受", "承諾", "接受");
    public static string LanDecline => T("Decline", "拒绝", "拒否", "拒絕");
    public static string LanApplicationRow(string user, string name) => T($"@{user} asked to join “{name}”", $"@{user} 申请加入「{name}」", $"@{user} さんが「{name}」への参加を申請しています", $"@{user} 申請加入「{name}」");
    public static string LanApplicationSub => T("Used the join code", "用申请码申请", "参加コードで申請", "用申請碼申請");
    public static string LanApprove => T("Approve", "批准", "承認", "批准");
    public static string LanReject => T("Reject", "拒绝", "拒否", "拒絕");
    public static string LanOwnedHeader => T("My LANs", "我建的局域网", "自分の LAN", "我建立的區域網路");
    public static string LanOwnedSub => T("Hosted by this computer; several can run at once", "由这台电脑托管，可以同时开好几个", "このコンピュータでホストします。複数同時に動かせます", "由這台電腦託管，可以同時開好幾個");
    public static string LanJoinedHeader => T("LANs I joined", "我加入的局域网", "参加している LAN", "我加入的區域網路");
    public static string LanJoinedSub => T("Join them from a handheld; this computer stays out", "用掌机连，电脑不连进去", "ハンドヘルドから接続します。このコンピュータは参加しません", "用掌機連線，電腦不連進去");
    public static string LanStateHosting => T("Hosting", "托管中", "ホスト中", "託管中");
    public static string LanDevicesOnline(int count) => T($"{EnglishCount(count, "device", "devices")} online",$"{count} 台设备在线", $"{count} 台がオンライン", $"{count} 台裝置在線上");
    public static string LanStarting => T("Starting…", "正在启动…", "起動中…", "正在啟動…");
    public static string LanStopping => T("Stopping…", "正在停止…", "停止中…", "正在停止…");
    public static string LanNotHosted => T("Not hosted", "未托管", "ホストしていません", "未託管");
    public static string LanHostedElsewhere => T("Hosted on another computer", "在另一台电脑上托管", "別のコンピュータでホスト中", "在另一台電腦上託管");
    public static string LanMemberCount(int count) => T(EnglishCount(count, "member", "members"), $"{count} 位成员", $"メンバー {count} 人", $"{count} 位成員");
    public static string LanRequestCount(int count) => T(EnglishCount(count, "request", "requests"), $"{count} 个申请", $"申請 {count} 件", $"{count} 個申請");
    public static string LanStatusPage => T("Status page", "状态页", "状態ページ", "狀態頁");
    public static string LanMembers => T("Members", "成员", "メンバー", "成員");
    public static string LanMore => T("More", "更多", "その他", "更多");
    public static string LanSettingsMenu => T("LAN settings…", "局域网设置…", "LAN の設定…", "區域網路設定…");
    public static string LanDelete => T("Delete LAN", "删除局域网", "LAN を削除", "刪除區域網路");
    public static string LanHostToggle(string name) => T($"Host “{name}”", $"托管「{name}」", $"「{name}」をホスト", $"託管「{name}」");
    public static string LanFailConflict => T("Another computer is hosting it", "另一台电脑正在托管它", "別のコンピュータがホストしています", "另一台電腦正在託管它");
    public static string LanFailPort(int port) => T($"Port {port} is used by another program", $"端口 {port} 被别的程序占用", $"ポート {port} が別のプログラムで使われています", $"連接埠 {port} 被其他程式佔用");
    public static string LanFailTun => T("Couldn't create the virtual network adapter", "建不了虚拟网卡", "仮想ネットワークアダプタを作成できません", "無法建立虛擬網卡");
    public static string LanFailAuth => T("Your sign-in expired; sign in again", "登录已失效，请重新登录", "サインインの有効期限が切れました。もう一度サインインしてください", "登入已失效，請重新登入");
    public static string LanFailNotFound => T("This LAN no longer exists", "这个局域网已经不存在", "この LAN はもう存在しません", "這個區域網路已不存在");
    public static string LanFailNetwork => T("Can't reach gizlet.io", "连不上 gizlet.io", "gizlet.io に接続できません", "連不上 gizlet.io");
    public static string LanFailGeneric(string message) => T($"Couldn't start: {message}", $"启动失败：{message}", $"起動できません：{message}", $"啟動失敗：{message}");
    public static string LanNoFreeSubnet => T("Couldn't start: every subnet from 10.199.1.0/24 to 10.199.255.0/24 is in use on this computer",
        "启动失败：这台电脑上 10.199.1.0/24 到 10.199.255.0/24 都被占用了",
        "起動できません：このコンピュータでは 10.199.1.0/24〜10.199.255.0/24 がすべて使われています",
        "啟動失敗：這台電腦上 10.199.1.0/24 到 10.199.255.0/24 都被佔用了");
    public static string LanEndedTakenOver => T("Another computer took over hosting", "改在另一台电脑上托管了", "別のコンピュータがホストを引き継ぎました", "改在另一台電腦上託管了");
    public static string LanEndedDeleted => T("This LAN was deleted", "这个局域网已经被删除", "この LAN は削除されました", "這個區域網路已被刪除");
    public static string LanOnline => T("Online", "在线", "オンライン", "在線");
    public static string LanOffline => T("Offline", "离线", "オフライン", "離線");
    public static string LanCreatedBy(string owner) => T($"Created by @{owner}", $"@{owner} 建的", $"@{owner} さんが作成", $"@{owner} 建立的");
    public static string LanRequested(string owner) => T($"Requested · waiting for @{owner}", $"已申请 · 等 @{owner} 批准", $"申請済み · @{owner} さんの承認待ち", $"已申請 · 等 @{owner} 批准");
    public static string LanLeave => T("Leave", "退出", "退出", "退出");
    public static string LanWithdraw => T("Withdraw", "撤回申请", "申請を取り消す", "撤回申請");
    public static string LanEmptyOwned => T("No LANs yet. Choose New LAN to create one.", "还没有局域网。点「新建局域网」建一个。", "まだ LAN がありません。「新しい LAN」で作成してください。", "還沒有區域網路。點「新增區域網路」建立一個。");
    public static string LanEmptyJoined => T("You haven't joined anyone's LAN. Enter a join code at the top to ask.", "还没有加入别人的局域网。拿到申请码后在上方输入。",
        "他の人の LAN には参加していません。参加コードを上で入力してください。", "還沒有加入別人的區域網路。拿到申請碼後在上方輸入。");
    public static string LanTakeoverTitle(string name) => T($"“{name}” is hosted on another computer", $"「{name}」正在另一台电脑上托管", $"「{name}」は別のコンピュータでホスト中です", $"「{name}」正在另一台電腦上託管");
    public static string LanTakeoverBody => T("If this computer takes over, the other one stops hosting and connected handhelds reconnect here.",
        "改在这台电脑上托管后，那台电脑停止托管，连着的掌机断开后重新连到这台电脑。",
        "このコンピュータでホストすると、もう一方はホストを停止し、接続中のハンドヘルドはこちらに接続し直します。",
        "改在這台電腦上託管後，那台電腦停止託管，連著的掌機斷開後重新連到這台電腦。");
    public static string LanTakeoverConfirm => T("Host on this computer", "在这台电脑上托管", "このコンピュータでホスト", "在這台電腦上託管");
    public static string LanNewBody => T("After creating it, turn on hosting so members' handhelds can join.", "建好后打开它的托管开关，成员的掌机就能连进来。",
        "作成したらホストをオンにすると、メンバーのハンドヘルドが接続できます。", "建立後開啟它的託管開關，成員的掌機就能連進來。");
    public static string LanName => T("Name", "名称", "名前", "名稱");
    public static string LanCreate => T("Create", "新建", "作成", "建立");
    public static string LanBadName => T("Use 1 to 48 characters", "名称 1 到 48 个字", "1〜48 文字で入力してください", "名稱 1 到 48 個字");
    public static string LanTooMany => T("Each account can create up to 16 LANs", "每个账号最多建 16 个局域网", "1 アカウントで作成できる LAN は 16 個までです", "每個帳號最多建立 16 個區域網路");
    public static string LanSettingsTitle(string name) => T($"“{name}” settings", $"「{name}」设置", $"「{name}」の設定", $"「{name}」設定");
    public static string LanMaxDevices => T("Devices online at once (2–253)", "最多同时在线设备（2–253）", "同時接続できる端末数（2〜253）", "最多同時在線裝置（2–253）");
    public static string LanBadMaxDevices => T("Enter a number from 2 to 253", "设备数在 2 到 253 之间", "2〜253 の数を入力してください", "裝置數在 2 到 253 之間");
    public static string LanSave => T("Save", "保存", "保存", "儲存");
    public static string LanDeleteTitle(string name) => T($"Delete “{name}”?", $"删除「{name}」？", $"「{name}」を削除しますか？", $"刪除「{name}」？");
    public static string LanDeleteBody => T("Its members are removed too, and no one's handhelds can join it anymore.", "删除后成员关系一起删掉，所有人的掌机都连不进来了。",
        "メンバーも削除され、誰のハンドヘルドも接続できなくなります。", "刪除後成員關係一併刪除，所有人的掌機都連不進來了。");
    public static string LanMembersTitle(string name) => T($"{name} · Members", $"{name} · 成员", $"{name} · メンバー", $"{name} · 成員");
    public static string LanMembersSub(int members, int devices) => T(
        $"{EnglishCount(members, "member", "members")} · up to {devices} devices online at once",
        $"{members} 位成员 · 最多 {devices} 台设备同时在线",
        $"メンバー {members} 人 · 同時接続は最大 {devices} 台",
        $"{members} 位成員 · 最多 {devices} 台裝置同時在線");
    public static string LanJoinCode => T("Join code", "申请码", "参加コード", "申請碼");
    public static string LanReset => T("Reset", "重置", "リセット", "重設");
    public static string LanAcceptApplies => T("Let people ask to join with the join code", "允许别人用申请码申请加入", "参加コードでの参加申請を受け付ける", "允許別人用申請碼申請加入");
    public static string LanInvitePlaceholder => T("@handle", "@用户名", "@ハンドル", "@使用者名稱");
    public static string LanInvite => T("Invite", "邀请", "招待", "邀請");
    public static string LanTagOwner => T("Owner", "创建者", "作成者", "建立者");
    public static string LanTagMember => T("Member", "成员", "メンバー", "成員");
    public static string LanTagApplied => T("Asked to join", "申请加入", "参加申請", "申請加入");
    public static string LanTagInvited => T("Invited, waiting", "已邀请，等对方接受", "招待済み・承諾待ち", "已邀請，等對方接受");
    public static string LanTagKicked => T("Removed", "已踢出", "削除済み", "已踢出");
    public static string LanKick => T("Remove", "踢出", "削除", "踢出");
    public static string LanRevokeInvite => T("Cancel invite", "撤回邀请", "招待を取り消す", "撤回邀請");
    public static string LanReinvite => T("Invite again", "重新邀请", "再招待", "重新邀請");
    public static string LanDeviceOnline => T("Device online", "设备在线", "端末オンライン", "裝置在線上");
    public static string LanKickNote => T("Removing someone disconnects all their devices within 45 seconds.", "踢出后，这个账号的所有设备最多 45 秒内断开。",
        "削除すると、そのアカウントのすべての端末が 45 秒以内に切断されます。", "踢出後，這個帳號的所有裝置最多 45 秒內斷線。");
    public static string LanDone => T("Done", "完成", "完了", "完成");
    public static string LanKickTitle(string handle) => T($"Remove @{handle}?", $"踢出 @{handle}？", $"@{handle} さんを削除しますか？", $"踢出 @{handle}？");
    public static string LanLeaveTitle(string name) => T($"Leave “{name}”?", $"退出「{name}」？", $"「{name}」から退出しますか？", $"退出「{name}」？");
    public static string LanLeaveBody => T("Your handhelds can't join it after you leave. To come back, ask again or wait for an invite.",
        "退出后，你的掌机连不进这个局域网；想再加入，要重新申请或等对方邀请。",
        "退出するとハンドヘルドから接続できなくなります。戻るには再度申請するか招待を待ってください。",
        "退出後，你的掌機連不進這個區域網路；想再加入，要重新申請或等對方邀請。");
    public static string LanErrJoinNotFound => T("No LAN uses that join code", "没有这个申请码对应的局域网", "その参加コードの LAN はありません", "沒有這個申請碼對應的區域網路");
    public static string LanErrKicked => T("You were removed from this LAN", "你被这个局域网移出了", "この LAN から削除されています", "你被這個區域網路移出了");
    public static string LanErrAppliesClosed => T("This LAN isn't taking requests", "这个局域网现在不接受申请", "この LAN は参加申請を受け付けていません", "這個區域網路現在不接受申請");
    public static string LanErrAlreadyMember => T("You're already a member", "你已经是成员了", "すでにメンバーです", "你已經是成員了");
    public static string LanErrAlreadyPending => T("Your request is waiting for approval", "你的申请还在等批准", "申請は承認待ちです", "你的申請還在等批准");
    public static string LanErrBadJoinCode => T("Check the join code", "申请码格式不对", "参加コードを確認してください", "申請碼格式不對");
    public static string LanErrUserNotFound => T("No account has that handle", "没有这个用户名的账号", "そのハンドルのアカウントはありません", "沒有這個使用者名稱的帳號");
    public static string LanErrChanged => T("This just changed, so nothing was done. Check it again.", "刚刚有了变化，这次没有改动。请再确认一下。",
        "ちょうど状態が変わったため、何も変更していません。もう一度確認してください。", "剛剛有了變化，這次沒有變更。請再確認一下。");
    public static string LanErrAlreadyInvited => T("Already invited; waiting for them", "已经邀请过了，等对方接受", "招待済みです。承諾を待っています", "已經邀請過了，等對方接受");
    public static string LanErrSelfInvite => T("You can't invite yourself", "不能邀请自己", "自分は招待できません", "不能邀請自己");
    public static string LanErrBadHandle => T("Check the handle", "用户名格式不对", "ハンドルを確認してください", "使用者名稱格式不對");
    public static string LanErrInviteeMember(string handle) => T($"@{handle} is already a member", $"@{handle} 已经是成员了", $"@{handle} さんはすでにメンバーです", $"@{handle} 已經是成員了");
    public static string LanMemberChanged(string handle) => T(
        $"@{handle}'s status just changed, so nothing was done. Check it again.",
        $"@{handle} 的状态刚刚变了，这次没有改动。请再确认一下。",
        $"@{handle} さんの状態が変わったため、何も変更していません。もう一度確認してください。",
        $"@{handle} 的狀態剛剛變了，這次沒有變更。請再確認一下。");
    public static string LanApplied(string name) => T($"Asked to join “{name}”; waiting for approval", $"已申请加入「{name}」，等对方批准", $"「{name}」に参加を申請しました。承認を待っています", $"已申請加入「{name}」，等對方批准");
    public static string LanJoinedNotice(string name) => T($"Joined “{name}”", $"已加入「{name}」", $"「{name}」に参加しました", $"已加入「{name}」");
    public static string LanSignedOut => T("Sign in to Gizlet to manage and host LANs.", "登录 Gizlet 后才能管理和托管局域网。", "LAN の管理とホストには Gizlet へのサインインが必要です。", "登入 Gizlet 後才能管理和託管區域網路。");

    /// <summary>
    /// A gizlet.io gateway error in the page's words: <paramref name="joining"/> for a join code, <paramref name="invitee"/>
    /// for an invite; other errors as the publish console says them.
    /// </summary>
    public static string LanError(Core.Publish.PublishException e, string? host, bool joining = false, string? invitee = null) => e.Code switch
    {
        "bad_name" => LanBadName,
        "too_many_gateways" => LanTooMany,
        "bad_join_code" => LanErrBadJoinCode,
        "kicked" => LanErrKicked,
        "applies_closed" => LanErrAppliesClosed,
        "already_member" => invitee is null ? LanErrAlreadyMember : LanErrInviteeMember(invitee),
        "already_pending" => LanErrAlreadyPending,
        "bad_handle" => LanErrBadHandle,
        "user_not_found" => LanErrUserNotFound,
        "self_invite" => LanErrSelfInvite,
        "already_invited" => LanErrAlreadyInvited,
        "status_changed" => LanErrChanged,
        "not_found" => joining ? LanErrJoinNotFound : LanFailNotFound,
        _ => PublishError(e, host: host),
    };
    public static string Settings => T("Settings", "设置", "設定", "設定");
    public static string Cancel => T("Cancel", "取消", "キャンセル", "取消");
    public static string Close => T("Close", "关闭", "閉じる", "關閉");
    public static string Retry => T("Try again", "重试", "再試行", "重試");
    public static string Refresh => T("Refresh", "刷新", "更新", "刷新");
    public static string Delete => T("Delete", "删除", "削除", "刪除");
    public static string Remove => T("Remove", "移除", "削除", "移除");
    public static string Rename => T("Rename", "重命名", "名前を変更", "重新命名");
    public static string Save => T("Save", "保存", "保存", "保存");
    public static string Loading => T("Loading…", "加载中…", "読み込み中…", "加載中…");

    // Apps
    public static string Favorites => T("Favorites", "收藏", "お気に入り", "收藏");
    public static string Reorder => T("Reorder", "排序", "並べ替え", "排序");
    public static string ReorderFavorites => T("Reorder favorites", "收藏排序", "お気に入りの並べ替え", "收藏排序");
    public static string NoInstalledFavorites => T("None of your favorites are installed on this PC.", "这台电脑上还没有安装已收藏的应用。",
        "この PC にインストール済みのお気に入りはありません。", "這台電腦尚未安裝已收藏的應用。");
    public static string NotInstalled => T("Not installed", "未安装", "未インストール", "未安裝");
    public static string DragToReorder => T("Drag to reorder", "拖动排序", "ドラッグして並べ替え", "拖曳排序");
    public static string MoveToTop => T("Move to top", "置顶", "先頭へ", "置頂");
    public static string MoveUp => T("Move up", "上移", "上へ移動", "上移");
    public static string MoveDown => T("Move down", "下移", "下へ移動", "下移");
    public static string FavoriteOrderFailed => T("Couldn't save the order. Your changes are still here. Try again.",
        "保存排序失败。已保留本次修改，请重试。", "並び順を保存できませんでした。変更内容は残っています。もう一度お試しください。", "儲存排序失敗。已保留本次修改，請重試。");
    public static string AllApps => T("All apps", "全部应用", "すべてのアプリ", "全部應用");
    public static string ImportPackage => T("Import .gzl", "导入 .gzl", ".gzlをインポート", "導入 .gzl");
    public static string CheckAppUpdates => T("Check for updates", "检查更新", "更新を確認", "檢查更新");
    public static string Open => T("Open", "打开", "開く", "開啟");
    public static string Running => T("Running", "运行中", "実行中", "運行中");
    public static string AddFavorite => T("Add to favorites", "加入收藏", "お気に入りに追加", "加入收藏");
    public static string RemoveFavorite => T("Remove from favorites", "取消收藏", "お気に入りから削除", "取消收藏");
    public static string Update => T("Update", "更新", "更新", "更新");
    public static string Uninstall => T("Uninstall", "卸载", "アンインストール", "解除安裝");
    public static string UpdateAvailable => T("Update available", "有更新", "更新あり", "有更新");
    public static string NoApps => T("No apps yet. Find some in the Store, or import a .gzl package.", "还没有应用。去商店看看，或导入一个 .gzl 安装包。", "アプリはまだありません。ストアから入手するか、.gzlパッケージをインポートしてください。", "還沒有應用。去商店看看，或導入一個 .gzl 安裝包。");
    public static string GoToStore => T("Open the Store", "打开商店", "ストアを開く", "開啟商店");
    public static string Installing => T("Installing…", "正在安装…", "インストール中…", "正在安裝…");
    public static string Downloading => T("Downloading…", "正在下载…", "ダウンロード中…", "正在下載…");
    public static string DownloadCenter => T("Download Center", "下载中心", "ダウンロードセンター", "下載中心");
    public static string NoDownloads => T("No downloads", "没有下载任务", "ダウンロードはありません", "沒有下載任務");
    public static string CancelDownload => T("Cancel download", "取消下载", "ダウンロードをキャンセル", "取消下載");
    public static string DownloadCancelling => T("Cancelling…", "正在取消…", "キャンセル中…", "正在取消…");
    public static string DownloadCancelled => T("Download cancelled", "已取消下载", "ダウンロードをキャンセルしました", "已取消下載");
    public static string GizletSite => T("Gizlet Site", "Gizlet 站点", "Gizlet サイト", "Gizlet 站點");
    public static string SiteRegion => T("Region", "地区", "地域", "地區");
    public static string SiteRegionAutomatic => T("Automatic (by public IP)", "自动（按公网 IP）", "自動（パブリックIPによる）", "自動（依公網 IP）");
    public static string SiteEffectiveRegion => T("Effective region", "生效地区", "適用中の地域", "生效地區");
    public static string SiteOfficialMirror => T("Official mirror", "官方镜像", "公式ミラー", "官方鏡像");
    public static string SiteMirrorAutomatic => T("Automatic (by region)", "自动（按地区）", "自動（地域による）", "自動（依地區）");
    public static string SiteEffectiveSite => T("Effective site", "生效站点", "適用中のサイト", "生效站點");
    public static string SiteRefresh => T("Refresh detection and site list", "刷新网络检测和站点列表", "地域検出とサイト一覧を更新", "重新整理網路偵測與站點清單");
    public static string SiteDetecting => T("Detecting…", "检测中…", "検出中…", "偵測中…");
    public static string SiteUnavailable => T("Unavailable", "无法获取", "取得できません", "無法取得");
    public static string SiteSharedHelp => T("The Store, Launcher updates and OS images all use this site, shared by every profile.",
        "Store、Launcher 更新和 OS 镜像都从这个站点取，所有 Profile 共用。",
        "ストア、ランチャーの更新、OSイメージはすべてこのサイトから取得され、すべてのプロフィールで共有されます。",
        "Store、Launcher 更新和 OS 映像檔都從這個站點取得，所有 Profile 共用。");
    public static string Installed(string name) => T($"{name} is installed.", $"已安装 {name}。", $"{name}をインストールしました。", $"已安裝 {name}。");
    public static string UninstallTitle(string name) => T($"Uninstall {name}?", $"卸载 {name}？", $"{name}をアンインストールしますか？", $"解除安裝 {name}？");
    public static string UninstallBody => T("The app is removed for every profile. Each profile keeps its saves, so installing it again carries on from there.",
        "应用会从所有 Profile 中移除。每个 Profile 的存档都会保留，重新安装后可以接着玩。", "すべてのプロフィールからアプリが削除されます。セーブデータはプロフィールごとに残るため、再インストール後に続きから利用できます。", "應用會從所有 Profile 中移除。每個 Profile 的存檔都會保留，重新安裝後可以接著玩。");
    public static string AppsUpToDate => T("All apps are up to date.", "所有应用都是最新版本。", "アプリはすべて最新です。", "所有應用都是最新版本。");
    public static string UpdatesFound(int count) => T(count == 1 ? "1 app can be updated." : $"{count} apps can be updated.",
        $"{count} 个应用可以更新。", $"{count}件のアプリを更新できます。", $"{count} 個應用程式可以更新。");
    public static string LocalPackage => T("Installed from a file", "从文件安装", "ファイルからインストール済み", "從檔案安裝");
    public static string Version(string version) => T($"Version {version}", $"版本 {version}", $"バージョン {version}", $"版本 {version}");
    public static string PackageFilter => T("Gizlet package", "Gizlet 安装包", "Gizletパッケージ", "Gizlet 安裝包");

    // Update channels
    /// <summary>The marker on the icon of an app that follows the dev channel, as on Gizlet OS.</summary>
    public static string DevMarker => "DEV";
    public static string UpdateChannel => T("Update channel", "更新通道", "更新チャンネル", "更新通道");
    public static string UpdateChannelIs(ReleaseChannel channel) => T($"Update channel: {Channel(channel)}", $"更新通道：{Channel(channel)}", $"更新チャンネル：{Channel(channel)}", $"更新通道：{Channel(channel)}");
    public static string ChannelStable => T("Stable", "稳定版", "安定版", "穩定版");
    public static string ChannelDev => T("Dev", "开发版", "開発版", "開發版");
    public static string Channel(ReleaseChannel channel) => channel == ReleaseChannel.Dev ? ChannelDev : ChannelStable;
    /// <summary>A channel and the version it installs, when known.</summary>
    public static string ChannelRelease(ReleaseChannel channel, string? version) => version is null ? Channel(channel) : $"{Channel(channel)} {version}";
    public static string NoStableRelease => T("Stable: no release yet", "稳定版：还没有发布", "安定版：まだリリースがありません", "穩定版：還沒有發佈");
    public static string DevOnly => T("Dev only", "只有开发版", "開発版のみ", "只有開發版");
    public static string InstallDev => T("Install dev version", "安装开发版", "開発版をインストール", "安裝開發版");
    public static string UpdateTo(string version) => T($"Update to {version}", $"更新到 {version}", $"{version} に更新", $"更新到 {version}");
    public static string SwitchBackToStable => T("Switch back to stable", "切回稳定版", "安定版に戻す", "切回穩定版");
    public static string SwitchBackToStableVersion(string version) => T($"Switch back to stable {version}", $"切回稳定版 {version}", $"安定版 {version} に戻す", $"切回穩定版 {version}");
    public static string StableAvailable => T("Stable available", "有稳定版", "安定版あり", "有穩定版");
    public static string ChannelSet(string name, ReleaseChannel channel) => T($"{name} now follows the {Channel(channel)} channel.", $"{name} 已切换到{Channel(channel)}通道。",
        $"{name}を{Channel(channel)}チャンネルに切り替えました。", $"{name} 已切換到{Channel(channel)}通道。");
    public static string ChannelOffers(string version) => T($"{version} is available.", $"可以安装 {version}。", $"{version} をインストールできます。", $"可以安裝 {version}。");
    public static string ChannelDowngrade(string version) => T($"Switch back to stable to install {version}.", $"切回稳定版即可安装 {version}。",
        $"安定版に戻すと {version} がインストールされます。", $"切回穩定版即可安裝 {version}。");
    public static string ChannelKeeps => T("The installed version stays until this channel has a newer one.", "已安装的版本会保留，直到这个通道有更新的版本。",
        "このチャンネルに新しいバージョンが出るまで、インストール済みのバージョンを使います。", "已安裝的版本會保留，直到這個通道有更新的版本。");
    /// <summary>What a channel's update check found, after switching to it.</summary>
    public static string ChannelChecked(StoreUpdate? update) => update switch
    {
        { Downgrade: true } => ChannelDowngrade(update.Version ?? ""),
        not null => ChannelOffers(update.Version ?? ""),
        null => ChannelKeeps,
    };
    public static string ChannelCheckFailed(string why) => T($"Could not check this channel for updates: {why}.", $"无法检查这个通道的更新：{why}。",
        $"このチャンネルの更新を確認できませんでした：{why}。", $"無法檢查這個通道的更新：{why}。");

    // Store
    public static string SearchStore => T("Search the Store", "搜索商店", "ストアを検索", "搜尋商店");
    public static string Featured => T("Featured", "精选", "注目", "精選");
    public static string PreviousSlide => T("Previous", "上一张", "前へ", "上一張");
    public static string NextSlide => T("Next", "下一张", "次へ", "下一張");
    public static string Results(string query) => T($"Results for “{query}”", $"“{query}”的搜索结果", $"「{query}」の検索結果", $"“{query}”的搜尋結果");
    public static string NothingFound => T("Nothing found.", "没有找到。", "見つかりませんでした。", "沒有找到。");
    public static string NothingForWindows => T("The Store has nothing yet.", "商店里暂时还没有作品。", "ストアにはまだ何もありません。", "商店裡暫時還沒有作品。");
    public static string StoreOffline => T("The Store cannot be reached. Check the internet connection.", "无法连接商店，请检查网络。", "ストアに接続できません。ネットワーク接続を確認してください。", "無法連接商店，請檢查網路。");
    public static string Get => T("Install", "安装", "インストール", "安裝");
    public static string InstalledBadge => T("Installed", "已安装", "インストール済み", "已安裝");
    public static string Back => T("Back", "返回", "戻る", "返回");
    public static string Screenshots => T("Screenshots", "截图", "スクリーンショット", "螢幕截圖");
    public static string PreviewVideos => T("Preview videos", "实机视频", "プレイ動画", "實機影片");
    public static string VideoClip(int index) => T($"Clip {index}", $"视频 {index}", $"動画 {index}", $"影片 {index}");
    public static string Controls => T("Controls", "操作", "操作方法", "操作");
    public static string Details => T("Details", "详情", "詳細", "詳情");
    public static string License => T("License", "许可证", "ライセンス", "許可證");
    public static string Developer => T("Developer", "开发者", "開発者", "開發者");
    public static string ViewOnWeb => T("View on gizlet.io", "在 gizlet.io 查看", "gizlet.ioで見る", "在 gizlet.io 查看");
    public static string LoadMore => T("Load more", "加载更多", "さらに読み込む", "加載更多");
    public static string Game => T("Game", "游戏", "ゲーム", "遊戲");
    public static string App => T("App", "应用", "アプリ", "應用");
    public static string AllPlatforms => T("All", "全部", "すべて", "全部");
    public static string PlatformLabel => T("Platform", "平台", "プラットフォーム", "平台");
    public static string RequiredRuntimes => T("Required runtimes", "所需运行时", "必要なランタイム", "所需執行時期");
    public static string NoGamesOnPlatform(string platform) => T($"No {platform} games yet.", $"还没有 {platform} 游戏。", $"{platform} のゲームはまだありません。", $"還沒有 {platform} 遊戲。");
    public static string NoAppsOnPlatform(string platform) => T($"No {platform} apps yet.", $"还没有 {platform} 应用。", $"{platform} のアプリはまだありません。", $"還沒有 {platform} 應用。");
    public static string GamePlatform(string platform)
    {
        if (string.IsNullOrWhiteSpace(platform)) return platform;
        var normalized = platform.Trim().ToLowerInvariant();
        if (normalized == StoreGamePlatforms.Native) return T("Native", "原生", "ネイティブ", "原生");
        if (normalized == StoreGamePlatforms.Port) return T("Port", "移植", "移植", "移植");
        return StorePlatformCatalog.Current.DisplayName(platform, Language);
    }

    public static string SubcategoriesLabel => T("Subcategories", "子分类", "サブカテゴリ", "子分類");
    public static string Subcategory(string subcategory) => subcategory.Trim().ToLowerInvariant() switch
    {
        StoreSubcategories.Installer => T("Installers", "安装器", "インストーラー", "安裝器"),
        StoreSubcategories.Launcher => T("Launchers", "启动器", "ランチャー", "啟動器"),
        StoreSubcategories.Action => T("Action", "动作", "アクション", "動作"),
        StoreSubcategories.Adventure => T("Adventure", "冒险", "アドベンチャー", "冒險"),
        StoreSubcategories.Arcade => T("Arcade & retro", "街机与复古", "アーケード・レトロ", "街機與復古"),
        StoreSubcategories.Puzzle => T("Puzzle", "益智", "パズル", "益智"),
        StoreSubcategories.Platformer => T("Platformer", "平台跳跃", "プラットフォーマー", "平台跳躍"),
        StoreSubcategories.Rpg => T("RPG & roguelike", "角色扮演与肉鸽", "RPG・ローグライク", "角色扮演與肉鴿"),
        StoreSubcategories.Racing => T("Racing", "竞速", "レース", "競速"),
        StoreSubcategories.Shooter => T("Shooter", "射击", "シューティング", "射擊"),
        StoreSubcategories.Strategy => T("Strategy & cards", "策略与卡牌", "ストラテジー・カード", "策略與卡牌"),
        StoreSubcategories.Sports => T("Sports", "体育", "スポーツ", "體育"),
        StoreSubcategories.Simulation => T("Simulation", "模拟经营", "シミュレーション", "模擬經營"),
        StoreSubcategories.Casual => T("Casual & family", "休闲与亲子", "カジュアル・ファミリー", "休閒與親子"),
        StoreSubcategories.Emulator => T("Emulators", "模拟器", "エミュレーター", "模擬器"),
        StoreSubcategories.Media => T("Music & media", "音乐与影音", "音楽・メディア", "音樂與影音"),
        StoreSubcategories.Reading => T("Reading", "阅读", "読書", "閱讀"),
        StoreSubcategories.Productivity => T("Productivity", "效率", "仕事効率化", "效率"),
        StoreSubcategories.Learning => T("Learning", "学习", "学習", "學習"),
        StoreSubcategories.Utility => T("Utilities", "实用工具", "ユーティリティ", "實用工具"),
        StoreSubcategories.Developer => T("Developer tools", "开发者工具", "開発ツール", "開發者工具"),
        StoreSubcategories.Network => T("Network & remote", "网络与远程", "ネットワーク・リモート", "網路與遠端"),
        StoreSubcategories.Sync => T("Sync & backup", "同步与备份", "同期・バックアップ", "同步與備份"),
        StoreSubcategories.Server => T("Servers", "服务器", "サーバー", "伺服器"),
        _ => subcategory,
    };

    public static string PermissionsLabel => T("Permissions", "权限", "権限", "權限");
    public static string PermissionsNote => T(
        "Installing grants none of them: on Gizlet OS each profile turns them on, one by one, in the app's details.",
        "安装后均为关闭：在质子 OS 上，每位用户在应用详情里逐项开启。",
        "インストールしただけではどれも許可されません。Gizlet OS ではプロファイルごとに、アプリの詳細で 1 つずつオンにします。",
        "安裝後皆為關閉：在質子 OS 上，每位使用者在應用程式詳細資訊裡逐項開啟。");
    public static string? PermissionDescription(string permission) => permission.Trim().ToLowerInvariant() switch
    {
        StorePermissions.AppsRead => T("Read installed apps", "读取本机应用库", "インストール済みアプリの読み取り", "讀取本機應用程式庫"),
        StorePermissions.AppsLaunch => T("Start other apps", "交权启动应用", "ほかのアプリの起動", "交權啟動應用程式"),
        StorePermissions.StatusRead => T("Read device and playback status", "读取设备与播放状态", "端末と再生状態の読み取り", "讀取裝置與播放狀態"),
        StorePermissions.SystemOpen => T("Open system pages", "跳转内置系统页面", "システム画面を開く", "開啟內建系統頁面"),
        StorePermissions.DeviceControl => T("Control volume, brightness, playback and sleep", "调节音量、亮度、播放与休眠", "音量・明るさ・再生・スリープの操作", "調整音量、亮度、播放與休眠"),
        StorePermissions.FsExternal => T("Manage files on external storage", "管理存储卡与外部存储文件", "外部ストレージのファイル管理", "管理儲存卡與外接儲存檔案"),
        StorePermissions.SavesManage => T("Back up, restore and clear saves", "备份、还原与清空存档", "セーブのバックアップ・復元・消去", "備份、還原與清除存檔"),
        StorePermissions.PackagesManage => T("Install and uninstall apps", "本地安装与卸载应用", "アプリのインストールとアンインストール", "本機安裝與解除安裝應用程式"),
        StorePermissions.AssetsScan => T("Scan local game files and ROMs", "扫描本地游戏资源与 ROM", "ローカルのゲームファイルと ROM をスキャン", "掃描本機遊戲資源與 ROM"),
        StorePermissions.StoreInstall => T("Request installing apps from the Store", "请求从商店安装应用", "ストアからのアプリインストールを要求", "請求從商店安裝應用程式"),
        _ => null,
    };
    public static string Permission(string permission) => PermissionDescription(permission) ?? permission;

    public static string WriteBreakdown(long appBytes, long runtimeBytes, int runtimeCount, int unknownRuntimeCount)
    {
        var app = Size(appBytes);
        if (runtimeBytes > 0 && unknownRuntimeCount > 0)
        {
            var rt = Size(runtimeBytes);
            var total = Size(appBytes + runtimeBytes);
            return T(
                $"App {app} + {runtimeCount} missing runtimes {rt} (+{unknownRuntimeCount} to download) = {total}+",
                $"本体 {app} + 缺失运行时 {rt}（另 {unknownRuntimeCount} 个待下载）= {total}+",
                $"本体 {app} + 不足ランタイム {rt}（他 {unknownRuntimeCount} 件ダウンロード）= {total}+",
                $"本體 {app} + 缺失執行時期 {rt}（另 {unknownRuntimeCount} 個待下載）= {total}+");
        }
        if (runtimeBytes > 0)
        {
            var rt = Size(runtimeBytes);
            var total = Size(appBytes + runtimeBytes);
            return T(
                $"App {app} + {runtimeCount} missing {(runtimeCount == 1 ? "runtime" : "runtimes")} {rt} = {total}",
                $"本体 {app} + 缺失运行时 {rt}（{runtimeCount} 个）= {total}",
                $"本体 {app} + 不足ランタイム {rt}（{runtimeCount} 件）= {total}",
                $"本體 {app} + 缺失執行時期 {rt}（{runtimeCount} 個）= {total}");
        }
        if (unknownRuntimeCount > 0)
        {
            return T(
                $"App {app} + {unknownRuntimeCount} missing {(unknownRuntimeCount == 1 ? "runtime" : "runtimes")} to download",
                $"本体 {app} + 缺失 {unknownRuntimeCount} 个运行时（写入时下载）",
                $"本体 {app} + 不足ランタイム {unknownRuntimeCount} 件（書き込み時にダウンロード）",
                $"本體 {app} + 缺失 {unknownRuntimeCount} 個執行時期（寫入時下載）");
        }
        return app;
    }

    public static string StagedWriteBreakdown(long appBytes, long runtimeBytes, int runtimeCount)
    {
        var app = Size(appBytes);
        var rt = Size(runtimeBytes);
        var total = Size(appBytes + runtimeBytes);
        return T(
            $"Write size: apps {app} + {runtimeCount} {(runtimeCount == 1 ? "runtime" : "runtimes")} {rt} = {total}",
            $"写入体积：本体 {app} + 缺失运行时 {rt}（{runtimeCount} 个）= {total}",
            $"書き込みサイズ：本体 {app} + ランタイム {rt}（{runtimeCount} 件）= {total}",
            $"寫入體積：本體 {app} + 缺失執行時期 {rt}（{runtimeCount} 個）= {total}");
    }

    public static string SelectedAppsWithRuntimes(int count, long appBytes, long runtimeBytes, int runtimeCount, int unknownRuntimeCount)
    {
        var breakdown = WriteBreakdown(appBytes, runtimeBytes, runtimeCount, unknownRuntimeCount);
        return T(
            count == 1 ? $"1 selected ({breakdown})" : $"{count} selected ({breakdown})",
            $"已选 {count} 个（{breakdown}）",
            $"{count} 件選択中（{breakdown}）",
            $"已選 {count} 個（{breakdown}）");
    }

    // Settings
    public static string Profiles => T("Profiles", "Profiles", "プロフィール", "Profiles");
    public static string ProfilesHelp => T("Everyone on this PC can have a profile. Apps are shared; saves, favorites, language and appearance belong to each profile.",
        "这台电脑上的每个人都可以有自己的 Profile。应用是共享的，存档、收藏、语言和外观各自独立。", "PCを使う人ごとにプロフィールを作成できます。アプリは共有され、セーブデータ、お気に入り、言語、外観はプロフィールごとに保存されます。", "這台電腦上的每個人都可以有自己的 Profile。應用是共享的，存檔、收藏、語言和外觀各自獨立。");
    public static string CurrentProfile => T("Current", "当前", "使用中", "目前");
    public static string SwitchTo => T("Switch", "切换", "切り替える", "切換");
    public static string NewProfile => T("New profile", "新建 Profile", "新規プロフィール", "新建 Profile");
    public static string ProfileName => T("Name", "名称", "名前", "名稱");
    public static string DefaultProfileName => T("Default", "默认", "デフォルト", "預設");
    public static string DeleteProfileTitle(string name) => T($"Delete {name}?", $"删除 {name}？", $"{name}を削除しますか？", $"刪除 {name}？");
    public static string DeleteProfileBody => T("All of this profile's saves, favorites and settings are deleted. This cannot be undone.", "这个 Profile 的所有存档、收藏和设置都会被删除，无法恢复。", "このプロフィールのセーブデータ、お気に入り、設定がすべて削除されます。この操作は取り消せません。", "這個 Profile 的所有存檔、收藏和設定都會被刪除，無法恢復。");
    public static string CloseAppsFirst => T("Close the running apps before switching profiles.", "切换 Profile 前请先关闭正在运行的应用。", "プロフィールを切り替える前に、起動中のアプリを終了してください。", "切換 Profile 前請先關閉正在運行的應用。");
    public static string Language_ => T("Language", "语言", "言語", "語言");
    public static string FollowWindows => T("Use Windows' language", "跟随 Windows", "Windowsの言語に従う", "跟隨 Windows");
    public static string Appearance => T("Appearance", "外观", "外観", "外觀");
    public static string ThemeSystem => T("Use Windows' setting", "跟随 Windows", "Windowsの設定に従う", "跟隨 Windows");
    public static string ThemeLight => T("Light", "浅色", "ライト", "淺色");
    public static string ThemeDark => T("Dark", "深色", "ダーク", "深色");
    public static string LauncherUpdates => T("Launcher updates", "启动器更新", "ランチャーの更新", "啟動器更新");
    public static string SystemUpdates => T("System Updates", "系统更新", "システムアップデート", "系統更新");
    public static string OsImagesTitle => T("Gizlet OS Images", "质子 OS 镜像", "Gizlet OS イメージ", "質子 OS 映像檔");
    public static string OsImagesSubtitle => T(
        "Grouped by chip · Stable and Dev tracks are cached independently",
        "按芯片分组 · 稳定版与开发版独立缓存",
        "チップ別表示・安定版と開発版は独立してキャッシュされます",
        "依晶片分組 · 穩定版與開發版獨立快取");
    public static string OsChannelLabel => T("Release channel", "版本通道", "リリースチャンネル", "版本通道");
    public static string OsStableTrackDesc => T(
        "Official release (recommended for daily use)",
        "正式发布版本（推荐日常使用）",
        "公式リリース版（日常利用におすすめ）",
        "正式發佈版本（推薦日常使用）");
    public static string OsDevTrackDesc => T(
        "Latest main build for early testing",
        "main 分支最新构建（抢先体验与实板测试）",
        "main ブランチの最新ビルド（先行テスト向け）",
        "main 分支最新建置（搶先體驗與實板測試）");
    public static string OsDevTrackHint => T(
        "Dev builds come from the latest main branch for early testing and may be unstable.",
        "开发版来自 main 分支最新构建，适合抢先体验与测试，可能存在不稳定问题。",
        "開発版は最新の main ブランチから自動ビルドされ、先行テスト向けのため不安定な場合があります。",
        "開發版來自 main 分支最新建置，適合搶先體驗與測試，可能存在不穩定問題。");
    public static string SameAsStable => T("Same as Stable", "与稳定版一致", "安定版と同じ", "與穩定版一致");
    public static string OsTrackReady(string tag) => T($"{tag} · Up to date", $"{tag} 已是最新版本", $"{tag} は最新です", $"{tag} 已是最新版本");
    public static string OsTrackUpdateAvailable(string tag) => T($"{tag} available", $"{tag} 可更新", $"{tag} に更新可能", $"{tag} 可更新");
    public static string OsTrackDownloadAvailable(string tag) => T($"{tag} available", $"{tag} 可下载", $"{tag} をダウンロード可能", $"{tag} 可下載");
    public static string OsTrackCachedLocal(string tag, string size) => T($"Cached {tag} ({size})", $"本机版本 {tag}（{size}）", $"キャッシュ済み {tag}（{size}）", $"本機版本 {tag}（{size}）");
    public static string OsTrackCachedSize(string size) => T($"Cached {size}", $"本机已缓存 {size}", $"キャッシュ済み {size}", $"本機已快取 {size}");
    public static string OsTrackChipCached(string size) => T($"Cached {size}", $"本机已存 {size}", $"保存済み {size}", $"本機已存 {size}");
    public static string OsTrackNoImageInRelease => T(
        "No card image in the latest release yet.",
        "当前版本尚未包含卡镜像。",
        "最新リリースにはまだカードイメージが含まれていません。",
        "目前版本尚未包含卡映像檔。");
    public static string OsTrackStateReady(string tag) => T($"Ready on this PC · {tag}", $"本机已就绪 · {tag}", $"PC に準備済み・{tag}", $"本機已就緒 · {tag}");
    public static string OsTrackStateUpdate(string local, string newest) => T($"Cached {local} · update to {newest}", $"本机 {local} · 可更新到 {newest}", $"PC に {local}・{newest} に更新可", $"本機 {local} · 可更新到 {newest}");
    public static string OsTrackStateNotDownloaded(string newest) => T($"Not downloaded · {newest}", $"未下载 · 可获取 {newest}", $"未ダウンロード・{newest}", $"未下載 · 可取得 {newest}");
    public static string OsTrackStateDownloading(double? fraction)
    {
        var percent = fraction is { } f ? string.Create(CultureInfo.CurrentCulture, $" {f:P0}") : "";
        return T($"Downloading…{percent}", $"正在下载…{percent}", $"ダウンロード中…{percent}", $"正在下載…{percent}");
    }
    public static string OsTrackStateOffline(string? local) => local is not null
        ? T($"Offline · {local}", $"离线 · 本机 {local}", $"オフライン・{local}", $"離線 · 本機 {local}")
        : T("Offline · not downloaded", "离线 · 未下载", "オフライン・未ダウンロード", "離線 · 未下載");
    public static string OsTrackNoImage(string board, ReleaseChannel channel)
    {
        var os = BoardChannelName(board, channel);
        return T(
            $"The latest {Channel(channel)} release does not include a card image for {os} yet.",
            $"当前{Channel(channel)}发布尚未包含 {os} 卡镜像。",
            $"最新の{Channel(channel)}リリースにはまだ {os} のカードイメージが含まれていません。",
            $"目前{Channel(channel)}發佈尚未包含 {os} 卡映像檔。");
    }
    public static string DownloadImage => T("Download", "下载", "ダウンロード", "下載");
    public static string UpdateImageTo(string tag) => T($"Update to {tag}", $"更新到 {tag}", $"{tag} に更新", $"更新到 {tag}");
    public static string DownloadImageTag(string tag) => T($"Download {tag}", $"下载 {tag}", $"{tag} をダウンロード", $"下載 {tag}");
    public static string DeleteOsImageTitle(string name, string tag) => T($"Delete {name} {tag}?", $"删除 {name} {tag}？", $"{name} {tag} を削除しますか？", $"刪除 {name} {tag}？");
    public static string DeleteOsImageBody(string size) => T($"Removes the downloaded image ({size}) from this PC. You can download it again anytime.",
        $"将从这台电脑删除已下载的镜像（{size}）。之后可以随时重新下载。",
        $"ダウンロード済みのイメージ（{size}）をこのPCから削除します。いつでも再ダウンロードできます。",
        $"將從這台電腦刪除已下載的映像檔（{size}）。之後可以隨時重新下載。");
    public static string DeleteOsImageFailed(string name, string why) => T($"Could not delete {name}: {why}", $"无法删除{name}：{why}", $"{name}を削除できませんでした：{why}", $"無法刪除{name}：{why}");
    public static string DeleteOsImageProtectedTip => T("In use by a pending card system update.", "正被卡上待执行的系统更新使用。", "カードで待機中のシステム更新が使用中です。", "正被卡上待執行的系統更新使用。");
    public static string DeleteOsImageBusyTip => T("Wait until the card operation finishes.", "请等待卡片操作完成。", "カードの操作が終わるまでお待ちください。", "請等待卡片操作完成。");
    public static string NotDownloaded => T("Not downloaded", "尚未下载", "未ダウンロード", "尚未下載");
    public static string BoardModelName(string board) => board switch
    {
        Core.Flash.OsImages.H700 => "H700 LPDDR4",
        Core.Flash.OsImages.H700Lpddr3 => "H700 LPDDR3",
        _ => board.Split('/')[^1].ToUpperInvariant(),
    };
    public static string BoardName(string board)
    {
        if (board.Length == 0) return T("Gizlet OS", "质子 OS", "Gizlet OS", "質子 OS");
        var model = BoardModelName(board);
        return T($"Gizlet OS ({model})", $"质子 OS（{model}）", $"Gizlet OS ({model})", $"質子 OS（{model}）");
    }
    public static string BoardChannelName(string board, ReleaseChannel channel)
    {
        var ch = Channel(channel);
        if (board.Length == 0) return T($"Gizlet OS ({ch})", $"质子 OS（{ch}）", $"Gizlet OS ({ch})", $"質子 OS（{ch}）");
        var model = BoardModelName(board);
        return T($"Gizlet OS ({model} · {ch})", $"质子 OS（{model} · {ch}）", $"Gizlet OS ({model}・{ch})", $"質子 OS（{model} · {ch}）");
    }
    static string OsDisplay(string? board, ReleaseChannel? channel) =>
        channel is { } ch ? BoardChannelName(board ?? "", ch) : BoardName(board ?? "");
    public static string AvailableImage(string name, string tag) => T($"{name} {tag} is available", $"{name} {tag} 可下载", $"{name} {tag}をダウンロードできます", $"{name} {tag} 可下載");
    public static string NoImageYet => T("No Gizlet OS image is on this PC yet. Download it first or choose a local image file.",
        "这台电脑上还没有质子 OS 镜像。请先下载镜像，或选择本地镜像文件。",
        "このPCにはまだGizlet OSイメージがありません。先にダウンロードするか、ローカルのイメージファイルを選んでください。",
        "這台電腦上還沒有質子 OS 映像檔。請先下載映像檔，或選擇本地映像檔檔案。");
    public static string Updates => T("Updates", "更新", "更新", "更新");
    public static string LatestOsRelease(string tag) => T($"Latest release: {tag}", $"最新发布版本：{tag}", $"最新リリース：{tag}", $"最新發佈版本：{tag}");
    public static string OsCheckFailed => T("Could not check for Gizlet OS updates.", "无法检查质子 OS 更新。", "Gizlet OSの更新を確認できませんでした。", "無法檢查質子 OS 更新。");
    public static string OsCheckFailedChannel(ReleaseChannel channel) => channel == ReleaseChannel.Dev
        ? T("Could not check for Gizlet OS (Dev) updates.", "无法检查质子 OS 开发版更新。", "Gizlet OS（開発版）の更新を確認できませんでした。", "無法檢查質子 OS 開發版更新。")
        : OsCheckFailed;
    public static string OpenFlash => T("Open TF card", "前往 TF 卡", "TFカードを開く", "前往 TF 卡");
    public static string CurrentVersion(string version) => T($"Gizlet Launcher {version}", $"Gizlet 启动器 {version}", $"Gizletランチャー {version}", $"Gizlet 啟動器 {version}");
    public static string CheckNow => T("Check now", "立即检查", "今すぐ確認", "立即檢查");
    public static string Checking => T("Checking…", "正在检查…", "確認中…", "正在檢查…");
    public static string UpToDate => T("You have the latest version.", "已是最新版本。", "最新バージョンを使用しています。", "已是最新版本。");
    public static string LastChecked(DateTimeOffset when) => T($"Last checked {when.LocalDateTime:t}", $"上次检查 {when.LocalDateTime:t}", $"最終確認：{when.LocalDateTime:t}", $"上次檢查 {when.LocalDateTime:t}");
    public static string UpdateCheckFailed => T("Could not check for updates. The Launcher keeps working; it will try again shortly.", "检查更新失败。启动器可以照常使用，稍后会再试。", "更新を確認できませんでした。ランチャーは引き続き使用できます。しばらくしてから再試行します。", "檢查更新失敗。啟動器可以照常使用，稍後會再試。");
    public static string StartWithWindows => T("Open Gizlet Launcher when I sign in to Windows", "登录 Windows 后打开 Gizlet 启动器", "Windowsへのサインイン時にGizletランチャーを開く", "登入 Windows 後開啟 Gizlet 啟動器");
    public static string DataFolder => T("Data folder", "数据文件夹", "データフォルダー", "資料夾");
    public static string OpenFolder => T("Open folder", "打开文件夹", "フォルダーを開く", "開啟資料夾");
    public static string ChangeFolderEllipsis => T("Change folder…", "更改位置…", "フォルダーを変更…", "變更位置…");
    public static string DataFolderEnvOverride => T(
        "Controlled by the GIZLET_PREFIX environment variable.",
        "当前由环境变量 GIZLET_PREFIX 指定，无法在设置中修改。",
        "環境変数 GIZLET_PREFIX で指定されているため、設定から変更できません。",
        "目前由環境變數 GIZLET_PREFIX 指定，無法於設定中修改。");
    public static string DataFolderBusy => T(
        "Close running apps and finish active downloads, card operations, scans or updates before changing the data folder.",
        "更改数据文件夹前，请先关闭正在运行的应用，并等待当前下载、写卡/读卡、扫描或更新任务完成。",
        "データフォルダーを変更する前に、実行中のアプリを閉じ、ダウンロード・カード操作・スキャン・更新の完了をお待ちください。",
        "變更資料夾前，請先關閉執行中的應用程式，並等待目前的下載、寫卡／讀卡、掃描或更新任務完成。");
    public static string DataFolderInvalidPath => T(
        "Choose a regular folder on a local drive (for example, D:\\Gizlet), not a drive root, system folder, or network path.",
        "请选择本地磁盘上的普通子文件夹（例如 D:\\Gizlet），不能选择磁盘根目录、系统文件夹或网络路径。",
        "ローカルドライブ上の通常サブフォルダー（例：D:\\Gizlet）を選択してください。ドライブのルート、システムフォルダー、ネットワークパスは使用できません。",
        "請選擇本機磁碟上的一般子資料夾（例如 D:\\Gizlet），不可選擇磁碟根目錄、系統資料夾或網路路徑。");
    public static string DataFolderSame => T(
        "That folder is already the current data folder.",
        "该目录已是当前的数据文件夹。",
        "このフォルダーはすでに現在のデータフォルダーです。",
        "該目錄已是目前的資料夾。");
    public static string DataFolderOverlapsCurrent => T(
        "The new data folder cannot be inside or contain the current data folder.",
        "新数据文件夹不能位于当前数据文件夹内部，也不能包含当前数据文件夹。",
        "新しいデータフォルダーは、現在のデータフォルダーの内側または親フォルダーには設定できません。",
        "新資料夾不可位於目前資料夾內部，也不可包含目前資料夾。");
    public static string DataFolderOverlapsProgram => T(
        "The data folder cannot overlap the Gizlet Launcher program installation folder.",
        "数据文件夹不能与 Gizlet 启动器程序安装目录重叠，以免更新或卸载时影响数据。",
        "データフォルダーは Gizlet ランチャーのインストール先フォルダーと重複できません。",
        "資料夾不可與 Gizlet 啟動器程式安裝目錄重疊，以免更新或解除安裝時影響資料。");
    public static string DataFolderIsLink => T(
        "Symbolic links, junctions, and regular files cannot be used as the data folder.",
        "不能将符号链接、目录联接或普通文件作为数据文件夹。",
        "シンボリックリンク、ジャンクション、または通常のファイルはデータフォルダーに設定できません。",
        "不可將符號連結、目錄聯接或一般檔案作為資料夾。");
    public static string DataFolderNotEmpty => T(
        "Choose an empty folder (or create a new subfolder like D:\\Gizlet), or pick an existing Gizlet data folder.",
        "请选择一个空文件夹（例如新建 D:\\Gizlet），或选择一个已有的 Gizlet 数据文件夹。",
        "空のフォルダー（例：D:\\Gizlet を新規作成）を選ぶか、既存の Gizlet データフォルダーを選択してください。",
        "請選擇空資料夾（例如新建 D:\\Gizlet），或選擇已有的 Gizlet 資料夾。");
    public static string MoveDataFolderTitle => T("Move data folder?", "迁移数据文件夹？", "データフォルダーを移動しますか？", "遷移資料夾？");
    public static string MoveDataFolderBody(string from, string to) => T(
        $"Gizlet Launcher will copy installed apps, OS images, profiles, saves and settings to the new folder, then restart.\n\nFrom: {from}\nTo: {to}",
        $"Gizlet 启动器会将已安装应用、系统镜像、用户档案、存档和设置复制到新文件夹，完成后自动重启。\n\n原位置：{from}\n新位置：{to}",
        $"インストール済みアプリ、OS イメージ、プロファイル、セーブデータ、設定を新しいフォルダーへコピーして再起動します。\n\n移動元：{from}\n移動先：{to}",
        $"Gizlet 啟動器會將已安裝應用程式、系統映像檔、使用者設定檔、存檔與設定複製到新資料夾，完成後自動重新啟動。\n\n原位置：{from}\n新位置：{to}");
    public static string DeleteOldDataCopy => T(
        "Remove the old copy after moving succeeds (frees disk space)",
        "迁移成功后删除原目录中的旧数据（释放磁盘空间）",
        "移動完了後に元のコピーを削除する（空き容量を確保）",
        "遷移成功後刪除原目錄中的舊資料（釋放磁碟空間）");
    public static string MoveAndRestart => T("Move and restart", "迁移并重启", "移動して再起動", "遷移並重新啟動");
    public static string SwitchDataFolderTitle => T("Switch to existing Gizlet data folder?", "切换到已有的 Gizlet 数据文件夹？", "既存の Gizlet データフォルダーに切り替えますか？", "切換到已有的 Gizlet 資料夾？");
    public static string SwitchDataFolderBody(string from, string to) => T(
        $"This folder already contains Gizlet data. Gizlet Launcher will switch to it directly without overwriting anything, leave the current folder untouched, and restart.\n\nCurrent: {from}\nSwitch to: {to}",
        $"所选目录已包含 Gizlet 数据。启动器将直接切换到该目录（不会覆盖其中任何文件，原目录数据也会保留），然后自动重启。\n\n当前位置：{from}\n切换至：{to}",
        $"このフォルダーにはすでに Gizlet のデータがあります。上書きせずにそのまま切り替え、現在のフォルダーも残したまま再起動します。\n\n現在：{from}\n切替先：{to}",
        $"所選目錄已包含 Gizlet 資料。啟動器將直接切換至該目錄（不會覆寫其中任何檔案，原目錄資料亦會保留），然後自動重新啟動。\n\n目前位置：{from}\n切換至：{to}");
    public static string SwitchAndRestart => T("Switch and restart", "切换并重启", "切り替えて再起動", "切換並重新啟動");
    public static string MovingDataFolderTitle => T("Moving data folder…", "正在迁移数据…", "データフォルダーを移動中…", "正在遷移資料…");
    public static string MovingDataFolderStatus(string done, string total) => T(
        $"Copied {done} of {total}",
        $"已复制 {done} / {total}",
        $"{done} / {total} をコピー済み",
        $"已複製 {done} / {total}");
    public static string MovingDataFolderPreparing => T(
        "Preparing files…",
        "正在准备文件…",
        "ファイルを準備しています…",
        "正在準備檔案…");
    public static string MovingDataFolderCleaning => T(
        "Cleaning up the old copy…",
        "正在清理原目录中的旧数据…",
        "元のコピーを整理しています…",
        "正在清理原目錄中的舊資料…");
    public static string DataFolderCancelled => T(
        "Data folder move was cancelled. Your data stays in the current folder.",
        "已取消迁移，数据仍保留在原文件夹中。",
        "移動をキャンセルしました。データは元のフォルダーに残っています。",
        "已取消遷移，資料仍保留在原資料夾中。");
    public static string DataFolderRestartManually(string target) => T(
        $"Data folder changed to {target}. Close and reopen Gizlet Launcher to start using it.",
        $"数据文件夹已更改为 {target}，请手动关闭并重新打开 Gizlet 启动器以生效。",
        $"データフォルダーを {target} に変更しました。反映するには Gizlet ランチャーを再起動してください。",
        $"資料夾已變更為 {target}，請手動關閉並重新開啟 Gizlet 啟動器以生效。");

    // Controllers
    public static string Controllers => T("Controllers", "控制器", "コントローラー", "控制器");
    public static string KeyboardAndControllers => T("Keyboard and controllers", "键盘和手柄", "キーボードとコントローラー", "鍵盤和手把");
    public static string DefaultControls => T("Default keys and buttons", "默认按键", "デフォルトのキーとボタン", "預設按鍵");
    public static string CustomControls => T("Custom keys and buttons", "自定义按键", "カスタムのキーとボタン", "自訂按鍵");
    public static string SetUpControllers => T("Set up and test", "设置和测试", "設定とテスト", "設定和測試");
    public static string ControllersHelp => T("Apps that support Gizlet's controller settings, such as Models Viewer, use these keys and buttons from the next time they open. Other apps keep their own keys. Escape, Tab, the function keys and the modifier keys belong to the system and cannot be bound.",
        "支持 Gizlet 控制器设置的应用（例如 Models Viewer）下次打开时会使用这些按键。其他应用仍使用各自的按键。Esc、Tab、功能键和修饰键属于系统，不能绑定。",
        "Gizletのコントローラー設定に対応したアプリ（Models Viewerなど）は、次に開いたときからこのキーとボタンを使います。ほかのアプリはそれぞれのキーのままです。Esc、Tab、ファンクションキー、修飾キーはシステムが使うため割り当てられません。",
        "支援 Gizlet 控制器設定的應用（例如 Models Viewer）下次開啟時會使用這些按鍵。其他應用仍使用各自的按鍵。Esc、Tab、功能鍵和修飾鍵屬於系統，不能綁定。");
    public static string ControllersUnavailable => T("Controllers cannot be read in this build of the Launcher; the keyboard can still be set up and tested.",
        "这个启动器版本无法读取手柄，键盘仍可设置和测试。", "このランチャーではコントローラーを読み取れません。キーボードは設定とテストができます。", "這個啟動器版本無法讀取手把，鍵盤仍可設定和測試。");
    public static string NoController => T("No controller connected. Connect one by USB or Bluetooth to test it; press keys to test the keyboard.",
        "没有连接手柄。用 USB 或蓝牙连接后即可测试；按键盘上的键可以测试键盘。",
        "コントローラーが接続されていません。USBかBluetoothで接続するとテストできます。キーを押すとキーボードをテストできます。",
        "沒有連接手把。用 USB 或藍牙連接後即可測試；按鍵盤上的鍵可以測試鍵盤。");
    public static string ConnectedControllers(string names) => T($"Connected: {names}", $"已连接：{names}", $"接続中：{names}", $"已連接：{names}");
    public static string TestKeyboard => T("Test keyboard", "测试键盘", "キーボードをテスト", "測試鍵盤");
    public static string TestKeyboardHelp => T("Also tests Tab, the arrows, Space, Enter and Esc, instead of moving around this page.",
        "同时测试 Tab、方向键、空格、Enter 和 Esc，而不是在此页面中移动。",
        "Tab、矢印、スペース、Enter、Escも、このページを移動せずにテストします。",
        "同時測試 Tab、方向鍵、空白鍵、Enter 和 Esc，而不是在此頁面中移動。");
    public static string TestingKeyboard => T("Keys act only as Gizlet controls here. Press Esc to stop.",
        "这里的按键只作为 Gizlet 按键。按 Esc 停止。",
        "ここではキーはGizletの操作としてのみ働きます。Escで終了します。",
        "這裡的按鍵只作為 Gizlet 按鍵。按 Esc 停止。");
    public static string RestoreDefaults => T("Restore defaults", "恢复默认", "デフォルトに戻す", "恢復預設");
    public static string Control => T("Control", "控制", "操作", "控制");
    public static string Keyboard => T("Keyboard", "键盘", "キーボード", "鍵盤");
    public static string Controller => T("Controller", "手柄", "コントローラー", "手把");
    public static string PressAKey => T("Press a key", "按下一个键", "キーを押す", "按下一個鍵");
    public static string PressAButton => T("Press a button", "按下一个按钮", "ボタンを押す", "按下一個按鈕");
    public static string AddBinding => T("Add", "添加", "追加", "新增");
    public static string RemoveBinding(string name) => T($"Remove {name}", $"移除 {name}", $"{name}を削除", $"移除 {name}");
    public static string Stick => T("Stick", "摇杆", "スティック", "搖桿");
    public static string LeftStick => T("Left stick", "左摇杆", "左スティック", "左搖桿");
    public static string RightStick => T("Right stick", "右摇杆", "右スティック", "右搖桿");
    public static string DPad => T("D-pad", "十字键", "十字キー", "十字鍵");
    public static string Reported => T("Reported", "原始值", "入力値", "原始值");
    public static string PastDeadZone => T("Past dead zone", "死区后", "デッドゾーン適用後", "死區後");
    public static string DeadZone => T("Dead zone", "死区", "デッドゾーン", "死區");
    public static string SpaceKey => T("Space", "空格", "スペース", "空白鍵");
    public static string LeftKey(string key) => T($"Left {key}", $"左 {key}", $"左 {key}", $"左 {key}");
    public static string RightKey(string key) => T($"Right {key}", $"右 {key}", $"右 {key}", $"右 {key}");
    public static string FaceBottom => T("Bottom", "下键", "下ボタン", "下鍵");
    public static string FaceRight => T("Right", "右键", "右ボタン", "右鍵");
    public static string FaceLeft => T("Left", "左键", "左ボタン", "左鍵");
    public static string FaceTop => T("Top", "上键", "上ボタン", "上鍵");
    public static string BackButton => T("Back", "返回键", "バック", "返回鍵");
    public static string HomeButton => T("Home", "主页键", "ホーム", "主頁鍵");
    public static string StartButton => T("Start", "开始键", "スタート", "開始鍵");
    public static string LeftStickPress => T("L stick press", "按下左摇杆", "左スティック押し込み", "按下左搖桿");
    public static string RightStickPress => T("R stick press", "按下右摇杆", "右スティック押し込み", "按下右搖桿");
    public static string ControllersSaveFailed => T("The controller settings could not be saved.", "无法保存控制器设置。", "コントローラー設定を保存できません。", "無法保存控制器設定。");

    // Launcher update
    public static string NewLauncher(string version) => T($"Gizlet Launcher {version} is available", $"Gizlet 启动器 {version} 已发布", $"Gizletランチャー {version}が利用できます", $"Gizlet 啟動器 {version} 已發佈");
    public static string InstallUpdate => T("Update and restart", "更新并重启", "更新して再起動", "更新並重啓");
    public static string Later => T("Later", "稍后", "あとで", "稍後");
    public static string UpdateDownloading => T("Downloading the update…", "正在下载更新…", "更新をダウンロード中…", "正在下載更新…");
    public static string UpdateVerifying => T("Checking the update's signature…", "正在验证更新签名…", "更新の署名を検証中…", "正在驗證更新簽名…");
    public static string UpdateWaitsForFlash => T("The update installs when the card is written.", "写卡完成后再安装更新。", "カードへの書き込みが終わると更新をインストールします。", "寫卡完成後再安裝更新。");
    public static string UpdateWaitsForApps => T("Close your running Gizlet apps to install the update.", "关闭正在运行的 Gizlet 应用后即可安装更新。", "更新するには実行中の Gizlet アプリを閉じてください。", "關閉正在執行的 Gizlet 應用程式後即可安裝更新。");
    public static string UpdateFailed(string why) => T($"The update could not be installed: {why}. This version keeps working.", $"更新未能安装：{why}。当前版本仍可正常使用。", $"更新をインストールできませんでした：{why}。現在のバージョンは引き続き使用できます。", $"更新未能安裝：{why}。目前版本仍可正常使用。");
    public static string UpdateUnsigned => T("the installer is not signed by Gizlet", "安装程序没有 Gizlet 的签名", "インストーラーにはGizletの署名がありません", "安裝程式沒有 Gizlet 的簽名");
    public static string UpdateDevBuild => T("this is a development build", "这是开发版本", "開発ビルドです", "這是開發版本");

    // Flash
    public static string FlashIntro => T("Write Gizlet OS to a handheld's TF card, or open a Gizlet OS card to manage its apps and files.",
        "为掌机的 TF 卡写入质子 OS，或打开一张质子 OS 卡，管理上面的应用和文件。",
        "携帯ゲーム機のTFカードにGizlet OSを書き込むか、Gizlet OSのカードを開いてアプリとファイルを管理します。",
        "為掌機的 TF 卡寫入質子 OS，或開啟一張質子 OS 卡，管理上面的應用和檔案。");
    public static string ChooseCard => T("1. Card", "1. 选择 TF 卡", "1. カード", "1. 選擇 TF 卡");
    public static string NoCards => T("Insert the TF card in a removable card reader. This PC's own system and fixed disks never appear here.",
        "请把 TF 卡插入可移动读卡器。电脑自身的系统盘和固定磁盘不会出现在这里。",
        "TFカードをリムーバブルカードリーダーに挿入してください。このPCのシステムディスクや固定ディスクは表示されません。",
        "請把 TF 卡插入可移除讀卡機。電腦自身的系統磁碟與固定磁碟不會出現在這裡。");
    public static string SkippedCardsHeader(int count) => count == 1
        ? T("1 other disk skipped by safety rules (not writable)",
            "有 1 个磁盘未通过安全检查（不可写入）",
            "安全チェックにより 1 台のディスクを除外（書き込み不可）",
            "有 1 個磁碟未通過安全檢查（不可寫入）")
        : T($"{count} other disks skipped by safety rules (not writable)",
            $"有 {count} 个磁盘未通过安全检查（不可写入）",
            $"安全チェックにより {count} 台のディスクを除外（書き込み不可）",
            $"有 {count} 個磁碟未通過安全檢查（不可寫入）");
    public static string NotWritable => T("Not writable", "不可写入", "書き込み不可", "不可寫入");
    public static string BootLogsReadOnlyEllipsis => T("Diagnostic Logs (read-only)…", "诊断日志（只读）…", "診断ログ（読み取り専用）…", "診斷日誌（唯讀）…");
    public static string BootLogsReadOnlyNotice => T(
        "Read-only mode: this card reader did not pass write safety checks, so diagnostic write actions are disabled. Viewing, copying, and exporting diagnostic bundles work normally.",
        "只读模式：当前读卡器未通过写卡安全检查，已禁用清空旧日志与恢复默认频率等写入操作；查看、复制摘要与导出诊断包不受影响。",
        "読み取り専用モード：このカードリーダーは書き込み安全チェックを通過していないため、書き込み操作は無効です。ログの閲覧・要約コピー・診断パッケージの出力は利用できます。",
        "唯讀模式：目前讀卡機未通過寫卡安全檢查，已停用清空舊日誌與恢復預設頻率等寫入操作；檢視、複製摘要與匯出診斷包不受影響。");
    public static string DiskBusName(DiskBus bus) => bus switch
    {
        DiskBus.Virtual => T("Virtual", "虚拟磁盘", "仮想ディスク", "虛擬磁碟"),
        DiskBus.FileBackedVirtual => T("VHD", "虚拟硬盘 (VHD)", "仮想ハードディスク (VHD)", "虛擬硬碟 (VHD)"),
        DiskBus.Spaces => T("Storage Spaces", "存储空间", "記憶域スペース", "儲存空間"),
        DiskBus.Other => T("Other", "其他总线", "その他", "其他匯流排"),
        _ => DiskRules.BusLabel(bus),
    };
    public static string DiskRefusalReasonText(DiskRefusalReason reason, DiskInfo disk) => reason switch
    {
        DiskRefusalReason.UnsupportedBus => T(
            $"Connected over an unsupported storage bus ({DiskBusName(disk.Bus)}).",
            $"使用不受支持的磁盘总线（{DiskBusName(disk.Bus)}）。",
            $"非対応のストレージバス（{DiskBusName(disk.Bus)}）で接続されています。",
            $"使用不支援的磁碟匯流排（{DiskBusName(disk.Bus)}）。"),
        DiskRefusalReason.FixedDisk => T(
            "Reported by Windows as a fixed disk, not a removable card.",
            "Windows 将其上报为固定磁盘，而非可移动 TF 卡。",
            "Windowsではリムーバブルカードではなく固定ディスクとして認識されています。",
            "Windows 將其回報為固定磁碟，而非可移除 TF 卡。"),
        DiskRefusalReason.NoMediaChangeCount => T(
            "This card reader does not report card removal or swaps.",
            "该读卡器未上报插拔/换卡计数，无法防止写卡中途误换卡。",
            "このカードリーダーはカードの抜き差し回数を報告しないため、書き込み中の差し替えを検知できません。",
            "該讀卡機未回報插拔／換卡計數，無法防止寫卡中途誤換卡。"),
        DiskRefusalReason.NoArrivalTime => T(
            "Windows did not report a plug-in arrival time for this reader.",
            "Windows 未上报该读卡器的接入时间戳，无法防止重插重置状态。",
            "Windowsがこのリーダーの接続時刻を報告していないため、再接続を検知できません。",
            "Windows 未回報該讀卡機的接入時間戳，無法防止重插重置狀態。"),
        DiskRefusalReason.UnsupportedSectorSize => T(
            $"Unsupported logical sector size ({disk.BytesPerSector} bytes).",
            $"逻辑扇区大小不受支持（{disk.BytesPerSector} 字节）。",
            $"論理セクターサイズ（{disk.BytesPerSector} バイト）は非対応です。",
            $"邏輯磁區大小不支援（{disk.BytesPerSector} 位元組）。"),
        _ => T(
            "Did not pass card write safety checks.",
            "未通过写卡安全检查。",
            "カード書き込みの安全チェックを通過しませんでした。",
            "未通過寫卡安全檢查。"),
    };
    public static string DiskRefusalDetail(DiskRefusalReason reason, DiskInfo disk, bool canInspectBootLogs)
    {
        var why = DiskRefusalReasonText(reason, disk);
        var guidance = canInspectBootLogs
            ? T("To flash or manage apps, use a standard removable USB card reader. You can still inspect or export diagnostic logs in read-only mode.",
                "如需刷卡或管理应用，请改用普通可移动 USB 读卡器；若只需排查开机问题，可直接点击「诊断日志（只读）…」导出日志包。",
                "書き込みやアプリ管理には一般的なリムーバブルUSBカードリーダーをお使いください。起動ログの確認や出力は「診断ログ（読み取り専用）…」から行えます。",
                "如需刷卡或管理應用，請改用一般可移除 USB 讀卡機；若只需排查開機問題，可直接點擊「診斷日誌（唯讀）…」匯出日誌包。")
            : T("To flash or manage apps, insert the TF card into a standard removable USB card reader.",
                "如需刷卡或管理应用，请将 TF 卡换入普通可移动 USB 读卡器。",
                "書き込みやアプリ管理を行うには、一般的なリムーバブルUSBカードリーダーにTFカードを差し替えてください。",
                "如需刷卡或管理應用，請將 TF 卡換入一般可移除 USB 讀卡機。");
        return $"{why} {guidance}";
    }
    public static string Disk(int number) => T($"Disk {number}", $"磁盘 {number}", $"ディスク {number}", $"磁碟 {number}");
    public static string NoVolumeName => T("no volume name", "无卷标", "ボリューム名なし", "無磁碟區標籤");
    public static string LargeDisk => T("Over 256 GB: probably not a TF card", "超过 256 GB，可能不是 TF 卡", "256 GB超。TFカードではない可能性があります", "超過 256 GB，可能不是 TF 卡");
    public static string StockCard => T("Looks like the stock card: its games will be lost", "像是原厂卡，上面的游戏会全部丢失", "出荷時のカードと思われます。保存されているゲームは失われます", "像是原廠卡，上面的遊戲會全部丟失");
    public static string HasGizlet => T("Has Gizlet OS", "已装有质子 OS", "Gizlet OSあり", "已裝有質子 OS");
    public static string ChooseImage => T("2. Image", "2. 选择镜像", "2. イメージ", "2. 選擇映像檔");
    public static string OfficialImage => T("Downloaded Gizlet OS image", "已下载的质子 OS 镜像", "保存済みGizlet OSイメージ", "已下載的質子 OS 映像檔");
    public static string OfficialImageVersion(string tag) => T($"Latest Gizlet OS ({tag})", $"最新版质子 OS（{tag}）", $"最新のGizlet OS（{tag}）", $"最新版質子 OS（{tag}）");
    public static string LocalImage => T("An image file on this PC", "这台电脑上的镜像文件", "このPC上のイメージファイル", "這台電腦上的映像檔檔案");
    public static string Browse => T("Browse…", "浏览…", "参照…", "瀏覽…");
    public static string NoFileChosen => T("No file chosen", "未选择文件", "ファイル未選択", "未選擇檔案");
    public static string ImageFilter => T("Card image", "TF 卡镜像", "カードイメージ", "TF 卡映像檔");
    public static string WriteCard => T("Erase and write…", "清空并写入…", "消去して書き込む…", "清空並寫入…");
    public static string UpdateCard => T("Update card…", "更新卡片…", "カードを更新…", "更新卡片…");
    public static string UpdateCardBody => T(
        "Replace the boot and system partitions and keep installed Gizlets, profiles, saves, Wi-Fi networks and settings.",
        "替换启动和系统分区，保留已安装的 Gizlets、用户资料、存档、Wi-Fi 网络和设置。",
        "起動・システムパーティションを更新し、インストール済みのGizlet、プロフィール、セーブデータ、Wi-Fiネットワークと設定を保持します。",
        "替換開機和系統分割區，保留已安裝的 Gizlets、使用者資料、存檔、Wi-Fi 網路和設定。");
    public static string UpdateCardBodyWithTarget(string target) => T(
        $"Write {target} to the boot and system partitions and keep installed Gizlets, profiles, saves, Wi-Fi networks and settings.",
        $"将 {target} 写入启动和系统分区，保留已安装的 Gizlets、用户资料、存档、Wi-Fi 网络和设置。",
        $"起動・システムパーティションに {target} を書き込み、インストール済みのGizlet、プロフィール、セーブデータ、Wi-Fiネットワークと設定を保持します。",
        $"將 {target} 寫入開機和系統分割區，保留已安裝的 Gizlets、使用者資料、存檔、Wi-Fi 網路和設定。");
    public static string CardUpdated => T("Gizlet OS was updated and your data was kept. You can now eject the card.",
        "质子 OS 已更新，卡上的数据已保留。现在可以弹出卡片。", "Gizlet OSを更新しました。データは保持されています。カードを取り出せます。",
        "質子 OS 已更新，卡上的資料已保留。現在可以退出卡片。");
    public static string CardUpdateFailed(string reason) => T($"Could not update the card. {reason}", $"无法更新卡片。{reason}",
        $"カードを更新できませんでした。{reason}", $"無法更新卡片。{reason}");
    public static string EraseTitle => T("Erase this card?", "清空这张卡？", "このカードを消去しますか？", "清空這張卡？");
    public static string EraseBody => T("Everything on this card will be erased and cannot be recovered.", "卡上的所有数据都会被清除，无法恢复。", "このカードのデータはすべて消去され、復元できません。", "卡上的所有資料都會被清除，無法恢復。");
    public static string EraseBodyWithTarget(string target) => T(
        $"Write {target} to this card. Everything on this card will be erased and cannot be recovered.",
        $"将把 {target} 写入这张卡。卡上的所有数据都会被清除，无法恢复。",
        $"{target} をこのカードに書き込みます。このカードのデータはすべて消去され、復元できません。",
        $"將把 {target} 寫入這張卡。卡上的所有資料都會被清除，無法恢復。");
    public static string EraseDevBootNote => T(
        "On first boot, the handheld's OTA update channel will automatically be set to Dev so future online updates stay on Dev.",
        "首次开机后，掌机系统更新通道将自动设为开发版，后续在线 OTA 会持续跟随开发版。",
        "初回起動後、携帯機のシステム更新チャンネルは自動的に開発版に設定され、以降のオンライン OTA も開発版を追従します。",
        "首次開機後，掌機系統更新通道將自動設為開發版，後續線上 OTA 會持續跟隨開發版。");
    public static string UpdateChannelSwitchNote(ReleaseChannel from, ReleaseChannel to) => to == ReleaseChannel.Dev
        ? T("Channel switch: This card currently follows Stable. After updating, the handheld's OTA update channel will switch to Dev on next boot (installed apps, saves and settings are preserved).",
            "通道切换提示：这张卡当前跟随稳定版。更新后下次开机时，掌机系统更新通道将切换为开发版（保留所有应用、存档和设置）。",
            "チャンネル切替：このカードは現在安定版を使用しています。更新後の次回起動時に携帯機の OTA 更新チャンネルも開発版へ切り替わります（アプリ・セーブデータ・設定は保持されます）。",
            "通道切換提示：這張卡目前跟隨穩定版。更新後下次開機時，掌機系統更新通道將切換為開發版（保留所有應用、存檔與設定）。")
        : T("Channel switch: This card currently follows Dev. After updating, the handheld's OTA update channel will switch back to Stable on next boot (installed apps, saves and settings are preserved).",
            "通道切换提示：这张卡当前跟随开发版。更新后下次开机时，掌机系统更新通道将切回稳定版（保留所有应用、存档和设置）。",
            "チャンネル切替：このカードは現在開発版を使用しています。更新後の次回起動時に携帯機の OTA 更新チャンネルも安定版へ戻ります（アプリ・セーブデータ・設定は保持されます）。",
            "通道切換提示：這張卡目前跟隨開發版。更新後下次開機時，掌機系統更新通道將切回穩定版（保留所有應用、存檔與設定）。");
    public static string SwitchChannelConfirmTitle(ReleaseChannel to) => to == ReleaseChannel.Dev
        ? T("Switch this card to Dev?", "将这张卡切换到开发版？", "このカードを開発版に切り替えますか？", "將這張卡切換到開發版？")
        : T("Switch this card back to Stable?", "将这张卡切回稳定版？", "このカードを安定版に戻しますか？", "將這張卡切回穩定版？");
    public static string TypeToConfirm(string name) => T($"To confirm, type {name}", $"请输入“{name}”以确认", $"確認のため「{name}」と入力してください", $"請輸入“{name}”以確認");
    public static string Erase => T("Erase and write", "清空并写入", "消去して書き込む", "清空並寫入");
    public static string CardChanged => T("The card changed since it was chosen. Check it and confirm again.", "选择之后卡发生了变化，请检查后重新确认。", "選択後にカードが変わりました。カードを確認してから、もう一度お試しください。", "選擇之後卡發生了變化，請檢查後重新確認。");
    public static string PreparingImage => T("Preparing the image…", "正在准备镜像…", "イメージを準備中…", "正在準備映像檔…");
    public static string AskingPermission => T("Windows asks for permission to write the card…", "Windows 正在请求写卡权限…", "Windowsがカードへの書き込み許可を求めています…", "Windows 正在請求寫卡權限…");
    public static string PermissionDenied => T("Permission was not given. Nothing was written.", "没有获得权限，未写入任何内容。", "承認されなかったため、書き込みは行われませんでした。", "沒有獲得權限，未寫入任何內容。");
    public static string StageChecking => T("Checking the card and image…", "正在检查卡和镜像…", "カードとイメージを確認中…", "正在檢查卡和映像檔…");
    public static string StageWriting => T("Writing…", "正在写入…", "書き込み中…", "正在寫入…");
    public static string StageVerifying => T("Reading back to verify…", "正在读回校验…", "読み戻して検証中…", "正在讀取驗證…");
    public static string FlashDone => T("Done. Eject the card, put it in the handheld's TF1 slot and switch it on.", "完成。弹出卡，插进掌机的 TF1 卡槽后开机。", "完了しました。カードを取り出し、携帯機のTF1スロットに挿入して電源を入れてください。", "完成。彈出卡，插進掌機的 TF1 卡槽後開機。");
    public static string FlashFailed(string why) => T($"The card was not written: {why}", $"写卡失败：{why}", $"カードに書き込めませんでした：{why}", $"寫卡失敗：{why}");
    public static string NothingWritten => T("Nothing was written.", "未写入任何内容。", "書き込みは行われませんでした。", "未寫入任何內容。");
    public static string HelperUntrusted => T("the card writer is not the one this Launcher was installed with", "写卡程序不是随这个启动器安装的那一个", "カード書き込みツールがランチャーに付属のものと一致しません", "寫卡程式不是隨這個啟動器安裝的那一個");
    public static string Logs => T("Logs", "日志", "ログ", "日誌");
    public static string LogsIntro => T("Review the log for private details before pasting it into a GitHub issue.", "将日志粘贴到 GitHub Issue 前，请检查是否包含私人信息。", "GitHubでIssueを作成する前に、ログに個人情報が含まれていないか確認してください。", "將日誌貼上到 GitHub Issue 前，請檢查是否包含私人資訊。");
    public static string NoLogs => T("No launcher logs yet.", "暂无启动器日志。", "ランチャーのログはまだありません。", "暫無啟動器日誌。");
    public static string LogReadFailed => T("Could not read the launcher log.", "无法读取启动器日志。", "ランチャーのログを読み込めません。", "無法讀取啟動器日誌。");
    public static string LogClearFailed => T("Could not clear the launcher log.", "无法清空启动器日志。", "ランチャーのログを消去できません。", "無法清除啟動器日誌。");
    public static string CopyLogs => T("Copy logs", "复制日志", "ログをコピー", "複製日誌");
    public static string ClearLogs => T("Clear logs", "清空日志", "ログを消去", "清除日誌");
    public static string LogsCopied => T("Logs copied.", "已复制日志。", "ログをコピーしました。", "已複製日誌。");
    public static string LogsCleared => T("Logs cleared.", "已清空日志。", "ログを消去しました。", "已清除日誌。");
    public static string OpenGitHubIssue => T("Open GitHub Issue", "打开 GitHub Issue", "GitHubのIssueフォームを開く", "開啟 GitHub Issue");


    // Store: favorites and handheld packages
    public static string Handheld => T("Handheld", "掌机", "携帯ゲーム機", "掌機");
    public static string HandheldTip => T("Runs on Gizlet OS handhelds; there is no PC version yet.", "运行在质子 OS 掌机上，暂无 PC 版。", "Gizlet OS搭載の携帯ゲーム機で動作します。PC版はまだありません。", "運行在質子 OS 掌機上，暫無 PC 版。");
    public static string Starred => T("Favorited", "已收藏", "お気に入り済み", "已收藏");
    public static string HandheldReady(string version, long bytes) => T(
        $"Handheld version {version} downloaded ({Size(bytes)}). Insert the handheld's TF card to put it on the card in TF card.",
        $"掌机版 {version} 已下载（{Size(bytes)}）。插上掌机的 TF 卡，就能在「TF 卡」页把它装进卡里。",
        $"携帯ゲーム機版 {version} をダウンロードしました（{Size(bytes)}）。携帯ゲーム機のTFカードを挿すと、「TFカード」でカードに入れられます。",
        $"掌機版 {version} 已下載（{Size(bytes)}）。插上掌機的 TF 卡，就能在「TF 卡」頁把它裝進卡裡。");
    public static string StarToCard => T("Favorite it to put it on a handheld in TF card.", "收藏后，可以在「TF 卡」页把它装进掌机。", "お気に入りに追加すると、「TFカード」で携帯ゲーム機に入れられます。", "收藏後，可以在「TF 卡」頁把它裝進掌機。");
    public static string HandheldDownloading => T("Downloading the handheld version…", "正在下载掌机版…", "携帯ゲーム機版をダウンロード中…", "正在下載掌機版…");
    public static string HandheldPreparing => T("Preparing handheld download…", "正在获取掌机版信息…", "携帯ゲーム機版の情報を取得中…", "正在取得掌機版資訊…");
    public static string HandheldDownloadingTitle => T("Downloading handheld version", "正在下载掌机版", "携帯ゲーム機版をダウンロード中", "正在下載掌機版");
    public static string HandheldVerifying => T("Verifying handheld package…", "正在校验掌机版安装包…", "携帯ゲーム機版パッケージを検証中…", "正在驗證掌機版安裝包…");
    public static string HandheldPrefetchingRuntime(string? name) => name is { Length: > 0 }
        ? T($"Downloading shared runtime: {name}", $"正在预取共享运行时：{name}", $"共有ランタイムを取得中：{name}", $"正在預取共用執行環境：{name}")
        : T("Downloading shared runtimes…", "正在预取共享运行时…", "共有ランタイムを取得中…", "正在預取共用執行環境…");
    public static string HandheldCancelled => T("Handheld download cancelled.", "已取消下载掌机版。", "携帯ゲーム機版のダウンロードをキャンセルしました。", "已取消下載掌機版。");
    public static string DownloadHandheld => T("Download handheld version", "下载掌机版", "携帯ゲーム機版をダウンロード", "下載掌機版");
    public static string HandheldRuntimePrefetchFailed(string why) => T(
        $"Shared runtime prefetch did not finish ({why}). It will be downloaded automatically when writing to a card, or try again now.",
        $"共享运行时预取未完成（{why}），写卡时会自动补下，或现在重试预取。",
        $"共有ランタイムの事前取得が完了しませんでした（{why}）。カード書き込み時に自動で取得されますが、今すぐ再試行もできます。",
        $"共用執行環境預取未完成（{why}），寫卡時會自動補下，或現在重試預取。");
    public static string RetryRuntimePrefetch => T("Retry runtime prefetch", "重试预取", "ランタイム取得を再試行", "重試預取");
    public static string HandheldStageTitle(StoreDownloadStage stage, string? detailName) => stage switch
    {
        StoreDownloadStage.Preparing => HandheldPreparing,
        StoreDownloadStage.Downloading => HandheldDownloadingTitle,
        StoreDownloadStage.Verifying => HandheldVerifying,
        StoreDownloadStage.PrefetchingRuntimes => HandheldPrefetchingRuntime(detailName),
        StoreDownloadStage.Cancelling => DownloadCancelling,
        _ => HandheldDownloading,
    };
    public static string StoreDownloadStageTitle(StoreDownloadStage stage, bool handheld, string? detailName) => stage switch
    {
        StoreDownloadStage.Preparing => handheld ? HandheldPreparing : T("Preparing download…", "正在获取安装包信息…", "ダウンロードを準備中…", "正在取得安裝包資訊…"),
        StoreDownloadStage.Downloading => Downloading,
        StoreDownloadStage.Verifying => HandheldVerifying,
        StoreDownloadStage.PrefetchingRuntimes => HandheldPrefetchingRuntime(detailName),
        StoreDownloadStage.Installing => Installing,
        StoreDownloadStage.Cancelling => DownloadCancelling,
        _ => Downloading,
    };
    public static string HandheldCompactProgress(StoreDownloadSnapshot? progress)
    {
        if (progress is not { } snap) return HandheldDownloading;
        var label = HandheldStageTitle(snap.Stage, snap.DetailName);
        return snap.Transfer.Percent is { } pct ? $"{label} · {pct}%" : label;
    }
    public static string HandheldWaiting => T("The handheld version downloads when the Store can be reached.", "联网后会下载掌机版。", "ストアに接続できるようになると携帯ゲーム機版をダウンロードします。", "連網後會下載掌機版。");
    public static string HandheldFailed(string why) => T($"The handheld version could not be downloaded: {why}", $"掌机版下载失败：{why}", $"携帯ゲーム機版をダウンロードできませんでした：{why}", $"掌機版下載失敗：{why}");
    public static string NoHandheldVersion => T("No handheld version", "没有掌机版", "携帯ゲーム機版なし", "沒有掌機版");
    public static string HandheldDownload(string name) => T($"{name} (handheld)", $"{name}（掌机版）", $"{name}（携帯ゲーム機版）", $"{name}（掌機版）");

    // TF card
    public static string Cards => T("Cards", "卡片", "カード", "卡片");
    public static string GizletCard => T("Gizlet OS card", "质子 OS 卡", "Gizlet OSカード", "質子 OS 卡");
    public static string OtherCard => T("Other card", "其他卡", "その他のカード", "其他卡");
    public static string ThisCard => T("This card", "这张卡", "このカード", "這張卡");
    public static string ModelLabel => T("Model", "型号", "モデル", "型號");
    public static string HandheldLabel => T("Handheld", "掌机", "携帯ゲーム機", "掌機");
    public static string LastBoot => T("Last started", "上次开机", "前回の起動", "上次開機");
    public static string NotKnown => T("Unknown", "未知", "不明", "未知");
    public static string OpenCardHint => T("Opening shows the card's apps and lets you change them. Windows asks for permission once, and not again until the card is ejected.",
        "打开后可以查看和修改卡上的应用。需要在 Windows 的提示中允许一次，推出这张卡之前不会再问。",
        "開くとカード上のアプリを確認・変更できます。Windowsの確認で一度だけ許可が必要で、カードを取り出すまで再び確認されません。",
        "開啟後可以查看和修改卡上的應用。需要在 Windows 的提示中允許一次，退出這張卡之前不會再問。");
    public static string OpenCard => T("Open this card…", "打开这张卡…", "このカードを開く…", "開啟這張卡…");
    public static string UpdateSystemEllipsis => T("Update system…", "更新系统…", "システムを更新…", "更新系統…");
    public static string UpdateSystem => T("Update system", "更新系统", "システムを更新", "更新系統");
    public static string AppsTab => T("Apps", "应用", "アプリ", "應用");
    public static string FilesTab => T("Files", "文件", "ファイル", "檔案");
    public static string InstalledCount => T("Installed", "已装", "インストール済み", "已裝");
    public static string Count(int n) => T(n.ToString(CultureInfo.CurrentCulture), $"{n} 个", $"{n}個", $"{n} 個");
    public static string SystemLabel => T("System", "系统", "システム", "系統");
    public static string FreeSpace => T("Free space", "剩余空间", "空き容量", "剩餘空間");
    public static string LastChanges(int done, int rejected, int deferred)
    {
        var parts = new List<string>();
        if (done > 0 || (rejected == 0 && deferred == 0)) parts.Add(T($"{done} done", $"装好 {done} 个", $"{done}件完了", $"裝好 {done} 個"));
        if (rejected > 0) parts.Add(T($"{rejected} not installed", $"{rejected} 个没装上", $"{rejected}件は入りませんでした", $"{rejected} 個沒裝上"));
        if (deferred > 0) parts.Add(T($"{deferred} at the next start", $"{deferred} 个下次开机再做", $"{deferred}件は次回の起動時", $"{deferred} 個下次開機再做"));
        return T("Last changes: ", "上次的更改：", "前回の変更：", "上次的更改：") + string.Join(T(", ", "，", "、", "，"), parts);
    }
    public static string ChangesWaiting => T("Last changes: waiting for the handheld to start", "上次的更改：等掌机开机后执行", "前回の変更：携帯ゲーム機の起動待ち", "上次的更改：等掌機開機後執行");
    public static string Reason(string what, string why) => T($"{what}: {why}", $"{what}：{why}", $"{what}：{why}", $"{what}：{why}");
    public static string FailedCount(int n) => T($"{n} failed", $"{n} 个失败", $"{n}件失敗", $"{n} 個失敗");
    public static string RanAt(DateTimeOffset when) => T($"made when it started on {Day(when)}", $"{Day(when)}开机时执行", $"{Day(when)}の起動時に実行", $"{Day(when)}開機時執行");
    public static string ResultCode(string? code) => code switch
    {
        "checksum" => T("the package was damaged", "包已损坏", "パッケージが壊れていました", "包已損壞"),
        "target" => T("not for this handheld", "不是给这台掌机的", "この携帯ゲーム機向けではありません", "不是給這台掌機的"),
        "tier" => T("needs a full-tier device", "需要 full 档的设备", "fullティアの機器が必要です", "需要 full 檔的設備"),
        "id" => T("its ID does not match", "包 ID 不对", "IDが一致しません", "包 ID 不對"),
        "origin" => T("installed from another repository", "卡上已装的同 ID 应用来自别的仓库", "同じIDのアプリが別のリポジトリからインストールされています", "卡上已裝的同 ID 應用來自別的倉庫"),
        "signature" => T("its signature does not verify", "签名校验没有通过", "署名を検証できません", "簽名驗證沒有通過"),
        "space" => T("not enough space", "空间不够", "容量が足りません", "空間不夠"),
        "running" => T("it was running", "当时正在运行", "実行中でした", "當時正在運行"),
        "missing" => T("a file was missing", "缺少文件", "ファイルがありません", "缺少檔案"),
        _ => T("it failed", "没有成功", "失敗しました", "沒有成功"),
    };
    public static string SystemUpgrade(string from, string to, string board = "", ReleaseChannel? channel = null)
    {
        var os = OsDisplay(board, channel);
        return string.Equals(from, to, StringComparison.Ordinal) ? $"{os} {to}" : $"{os} {from} → {to}";
    }
    public static string SystemKeeps => T("Downloaded · keeps apps, saves and settings", "已下载 · 保留应用、存档和设置", "ダウンロード済み・アプリ、セーブデータ、設定は保持", "已下載 · 保留應用、存檔和設定");
    public static string SystemDownloaded => T("Downloaded", "已下载", "ダウンロード済み", "已下載");
    public static string SystemOnCard => T("On the card · keeps apps, saves and settings", "已在卡上 · 保留应用、存档和设置", "カードに保存済み・アプリ、セーブデータ、設定は保持", "已在卡上 · 保留應用、存檔和設定");
    public static string SystemCurrent => T("Up to date", "已是最新", "最新です", "已是最新");
    public static string ChooseBoard => T("Choose the handheld", "选择掌机型号", "携帯ゲーム機を選択", "選擇掌機型號");
    public static string ChooseBoardHint => T("This card has not told which handheld it is in yet. Choose its model to update it; the system is checked against the card again before anything is written.",
        "这张卡还没有记录它装在哪台掌机上。选择掌机型号后才能更新；写入前还会再次核对系统与这张卡是否匹配。",
        "このカードにはまだどの携帯ゲーム機で使われているかの記録がありません。更新するには機種を選んでください。書き込む前に、システムがこのカードに合うかもう一度確認します。",
        "這張卡還沒有記錄它裝在哪台掌機上。選擇掌機型號後才能更新；寫入前還會再次核對系統與這張卡是否相符。");
    public static string SystemImageChanged => T("The downloaded system image is not the release chosen for this card any more. Choose Update system again.",
        "已下载的系统镜像已不是为这张卡选择的版本。请重新选择「更新系统」。",
        "ダウンロード済みのシステムイメージが、このカード用に選んだリリースではなくなりました。もう一度「システムを更新」を選んでください。",
        "已下載的系統映像檔已不是為這張卡選擇的版本。請重新選擇「更新系統」。");
    public static string PlanUnreadable => T("This card has changes waiting that this version of the Launcher cannot read, made by a newer Gizlet app. Start the handheld with the card once so it makes them; then you can change the apps here.",
        "这张卡上有等待执行的更改，由更新版本的 Gizlet 应用写入，这个版本的启动器读不懂。请把卡插回掌机开机一次，让掌机完成这些更改，之后就能在这里修改应用。",
        "このカードには、新しいバージョンのGizletアプリが書き込んだ、このランチャーでは読めない変更が待機しています。カードを携帯ゲーム機に入れて一度起動し、変更を実行させてください。その後ここでアプリを変更できます。",
        "這張卡上有等待執行的更改，由更新版本的 Gizlet 應用寫入，這個版本的啟動器讀不懂。請把卡插回掌機開機一次，讓掌機完成這些更改，之後就能在這裡修改應用。");
    public static string ImageWithoutInbox => T("This image's system cannot install apps put on the card from a PC. Turn off “Also write favorite apps”, or choose a newer image.",
        "这个镜像的系统不支持安装从电脑放到卡上的应用。请关闭「同时写入收藏的应用」，或选择更新的镜像。",
        "このイメージのシステムは、PCからカードに入れたアプリをインストールできません。「お気に入りのアプリも書き込む」をオフにするか、新しいイメージを選んでください。",
        "這個映像檔的系統不支援安裝從電腦放到卡上的應用。請關閉「同時寫入收藏的應用」，或選擇更新的映像檔。");
    public static string CardBusy => T("The card is busy. This page shows it again when it has finished.",
        "这张卡正在使用中。完成后这里会再显示它。",
        "カードを使用中です。終わると、ここにもう一度表示されます。",
        "這張卡正在使用中。完成後這裡會再顯示它。");
    public static string OnCardInstall => T("On the card · installs at next start", "已写入卡 · 下次开机安装", "カードに書き込み済み・次回起動時にインストール", "已寫入卡 · 下次開機安裝");
    public static string OnCardUpdate(string version) => T($"On the card · updates to {version} at next start", $"已写入卡 · 下次开机更新到 {version}", $"カードに書き込み済み・次回起動時に {version} に更新", $"已寫入卡 · 下次開機更新到 {version}");
    public static string OnCardUninstall => T("On the card · uninstalls at next start", "已写入卡 · 下次开机卸载", "カードに書き込み済み・次回起動時にアンインストール", "已寫入卡 · 下次開機解除安裝");
    public static string OnCardSystem => T("On the card · updates the system at next start", "已写入卡 · 下次开机更新系统", "カードに書き込み済み・次回起動時にシステムを更新", "已寫入卡 · 下次開機更新系統");
    public static string UndoOnCardTip => T("Takes this change off the card when you write changes.", "写入更改时，会从卡上撤下这项更改。", "「変更を書き込む」を実行すると、この変更をカードから取り消します。", "寫入更改時，會從卡上撤下這項更改。");
    public static string KeepsData => T("Keeps apps, saves and settings", "保留应用、存档和设置", "アプリ、セーブデータ、設定は保持", "保留應用、存檔和設定");
    public static string OnCardWaiting(int count) => count == 1
        ? T("1 change is on the card. Eject it and start the handheld to apply it.", "卡上有 1 项更改等待执行。推出后插回掌机开机即可完成。",
            "カードに 1 件の変更が書き込まれています。取り出して携帯ゲーム機を起動すると反映されます。", "卡上有 1 項更改等待執行。退出後插回掌機開機即可完成。")
        : T($"{count} changes are on the card. Eject it and start the handheld to apply them.", $"卡上有 {count} 项更改等待执行。推出后插回掌机开机即可完成。",
            $"カードに {count} 件の変更が書き込まれています。取り出して携帯ゲーム機を起動すると反映されます。", $"卡上有 {count} 項更改等待執行。退出後插回掌機開機即可完成。");
    /// <summary>App changes an earlier write left in the card's inbox, which this PC now makes itself.</summary>
    public static string AppsWaiting(int count) => count == 1
        ? T("1 app change from an earlier write is waiting on the card. Install it now, so the card is ready when it goes back in the handheld.",
            "卡上有 1 项之前写入、还没执行的应用更改。现在就装好，卡插回掌机就能直接用。",
            "以前の書き込みで入れたアプリの変更が 1 件、カードで待機しています。今すぐインストールすれば、携帯ゲーム機に戻してすぐに使えます。",
            "卡上有 1 項之前寫入、還沒執行的應用更改。現在就裝好，卡插回掌機就能直接用。")
        : T($"{count} app changes from an earlier write are waiting on the card. Install them now, so the card is ready when it goes back in the handheld.",
            $"卡上有 {count} 项之前写入、还没执行的应用更改。现在就装好，卡插回掌机就能直接用。",
            $"以前の書き込みで入れたアプリの変更が {count} 件、カードで待機しています。今すぐインストールすれば、携帯ゲーム機に戻してすぐに使えます。",
            $"卡上有 {count} 項之前寫入、還沒執行的應用更改。現在就裝好，卡插回掌機就能直接用。");
    public static string InstallNow => T("Install now", "立即安装", "今すぐインストール", "立即安裝");
    /// <summary>The changes bar: what writing does, the changes made here apart from those already on the card.</summary>
    public static string ChangesBar(Core.Card.ChangeSummary summary, bool changed)
    {
        if (!changed) return summary.OnCard > 0 ? OnCardWaiting(summary.OnCard) : NoChanges;
        if (summary.OnlyWaiting) return AppsWaiting(summary.Waiting);
        var parts = new List<string>();
        if (summary.Uninstall > 0) parts.Add(T($"uninstall {summary.Uninstall}", $"卸载 {summary.Uninstall}", $"アンインストール {summary.Uninstall}", $"解除安裝 {summary.Uninstall}"));
        if (summary.Install > 0) parts.Add(T($"install {summary.Install}", $"安装 {summary.Install}", $"インストール {summary.Install}", $"安裝 {summary.Install}"));
        if (summary.Update > 0) parts.Add(T($"update {summary.Update}", $"更新 {summary.Update}", $"更新 {summary.Update}", $"更新 {summary.Update}"));
        if (summary.System) parts.Add(T("update the system", "更新系统", "システムを更新", "更新系統"));
        if (summary.Waiting > 0) parts.Add(T($"finish {summary.Waiting} waiting on the card", $"完成卡上等待的 {summary.Waiting} 项", $"カードで待機中の {summary.Waiting} 件も実行", $"完成卡上等待的 {summary.Waiting} 項"));
        if (summary.TakenOff > 0) parts.Add(T($"take {summary.TakenOff} off the card", $"从卡上撤下 {summary.TakenOff} 项", $"カードから {summary.TakenOff} 件を取り消し", $"從卡上撤下 {summary.TakenOff} 項"));
        if (summary.OnCard > 0) parts.Add(T($"{summary.OnCard} already on the card", $"{summary.OnCard} 项已在卡上", $"{summary.OnCard} 件はカードに書き込み済み", $"{summary.OnCard} 項已在卡上"));
        return T("Changes: ", "更改：", "変更：", "更改：") + string.Join(" · ", parts);
    }
    public static string TakenOutAfterWrite => T("The card was taken out or swapped before it was ejected, so it was not ejected. The changes had been written and checked first.",
        "这张卡在推出之前被拔出或换掉了，所以没有推出。更改在那之前已经写入并检查过。",
        "カードは取り出す前に抜かれたか差し替えられたため、取り出していません。変更はその前に書き込んで確認済みです。",
        "這張卡在退出之前被拔出或換掉了，所以沒有退出。更改在那之前已經寫入並檢查過。");
    public static string EjectAgain => T("Eject again", "再次推出", "もう一度取り出す", "再次退出");
    /// <summary>After a write that was written and checked: the card was not ejected, with why when it was not only busy.</summary>
    public static string WrittenNotEjected(string? reason, bool canRetry)
    {
        var why = reason is null ? "" : T($" ({reason})", $"（{reason}）", $"（{reason}）", $"（{reason}）");
        return canRetry
            ? T($"The changes were written and checked, but Windows did not eject the card{why}. Close any window that shows it and choose Eject again, or eject it in File Explorer before you take it out.",
                $"更改已写入并检查过，但 Windows 没能推出这张卡{why}。请关闭正在显示它的窗口后点「再次推出」，或者先在文件资源管理器中推出再拔卡。",
                $"変更は書き込んで確認しましたが、Windows はカードを取り出せませんでした{why}。カードを表示しているウィンドウを閉じて「もう一度取り出す」を選ぶか、抜く前にエクスプローラーで取り出してください。",
                $"更改已寫入並檢查過，但 Windows 沒能退出這張卡{why}。請關閉正在顯示它的視窗後點「再次退出」，或者先在檔案總管中退出再拔卡。")
            : T($"The changes were written and checked, but Windows did not eject the card{why}. Eject it in File Explorer before you take it out.",
                $"更改已写入并检查过，但 Windows 没能推出这张卡{why}。请先在文件资源管理器中推出再拔卡。",
                $"変更は書き込んで確認しましたが、Windows はカードを取り出せませんでした{why}。抜く前にエクスプローラーで取り出してください。",
                $"更改已寫入並檢查過，但 Windows 沒能退出這張卡{why}。請先在檔案總管中退出再拔卡。");
    }
    public static string SystemNoImage(string? board = null, ReleaseChannel? channel = null)
    {
        var os = OsDisplay(board, channel);
        return T($"No {os} image is on this PC yet.", $"这台电脑上还没有{os}镜像。", $"このPCにはまだ{os}イメージがありません。", $"這台電腦上還沒有{os}映像檔。");
    }
    public static string ImageChecking => T("Checking for the newest Gizlet OS…", "正在查询最新的质子 OS…", "最新のGizlet OSを確認中…", "正在查詢最新的質子 OS…");
    public static string ImageDownloading(string tag, double? fraction, bool unpacking, string? board = null, ReleaseChannel? channel = null)
    {
        var os = OsDisplay(board, channel);
        var percent = fraction is { } f ? string.Create(CultureInfo.CurrentCulture, $" {f:P0}") : "";
        return unpacking
            ? T($"Unpacking {os} {tag}…{percent}", $"正在解压{os} {tag}…{percent}", $"{os} {tag}を展開中…{percent}", $"正在解壓{os} {tag}…{percent}")
            : T($"Downloading {os} {tag}…{percent}", $"正在下载{os} {tag}…{percent}", $"{os} {tag}をダウンロード中…{percent}", $"正在下載{os} {tag}…{percent}");
    }
    public static string ImageLocalWithUpdate(string cached, string newest, string? board = null, ReleaseChannel? channel = null)
    {
        var os = OsDisplay(board, channel);
        return T($"Using {os} {cached} on this PC · {newest} is available",
            $"使用本机已有的{os} {cached} · 可更新到 {newest}",
            $"このPCの{os} {cached}を使用します・{newest}に更新できます",
            $"使用本機已有的{os} {cached} · 可更新到 {newest}");
    }
    public static string ImageNotDownloaded(string newest, string? board = null, ReleaseChannel? channel = null)
    {
        var os = OsDisplay(board, channel);
        return T($"{os} {newest} is not downloaded yet.",
            $"尚未下载{os} {newest}。",
            $"{os} {newest}はまだダウンロードされていません。",
            $"尚未下載{os} {newest}。");
    }
    public static string ImageDownloadingSystem(string tag, double? fraction)
    {
        var percent = fraction is { } f ? string.Create(CultureInfo.CurrentCulture, $" {f:P0}") : "";
        return T($"Downloading the Runtime and Launcher of Gizlet OS {tag}…{percent}", $"正在下载质子 OS {tag} 的 Runtime 和 Launcher…{percent}",
            $"Gizlet OS {tag}のRuntimeとLauncherをダウンロード中…{percent}", $"正在下載質子 OS {tag} 的 Runtime 和 Launcher…{percent}");
    }
    public static string ImageCurrent(string tag, string? board = null, ReleaseChannel? channel = null)
    {
        var os = OsDisplay(board, channel);
        return T($"{os} {tag}, the newest, is on this PC.", $"这台电脑上已有最新的{os} {tag}。", $"最新の{os} {tag}がこのPCにあります。", $"這台電腦上已有最新的{os} {tag}。");
    }
    public static string ImageOffline(string? cached, string? board = null, ReleaseChannel? channel = null)
    {
        var os = OsDisplay(board, channel);
        return cached is null
            ? T($"No {os} image is on this PC, and the Gizlet site cannot be reached to download one. Connect to the internet, then try again.",
                $"这台电脑上没有{os}镜像，也连不上 Gizlet 网站下载。请连上网络后再试。",
                $"このPCに{os}イメージがなく、Gizletサイトに接続できないためダウンロードもできません。インターネットに接続してから、もう一度お試しください。",
                $"這台電腦上沒有{os}映像檔，也連不上 Gizlet 網站下載。請連上網路後再試。")
            : T($"Offline: {os} {cached}, downloaded earlier, is used. A newer one is looked for once the Gizlet site can be reached.",
                $"离线：使用之前下载的{os} {cached}。能连上 Gizlet 网站时会再查询更新的版本。",
                $"オフライン：以前ダウンロードした{os} {cached}を使います。Gizletサイトに接続できるようになると、新しいものを確認します。",
                $"離線：使用之前下載的{os} {cached}。能連上 Gizlet 網站時會再查詢更新的版本。");
    }
    public static string ImageFailed(string? newest, string? cached, string? board = null, ReleaseChannel? channel = null)
    {
        var os = OsDisplay(board, channel);
        var name = newest is null ? T($"The newest {os}", $"最新的{os}", $"最新の{os}", $"最新的{os}") : $"{os} {newest}";
        return cached is null
            ? T($"{name} could not be downloaded.", $"{name} 没能下载。", $"{name}をダウンロードできませんでした。", $"{name} 沒能下載。")
            : T($"{name} could not be downloaded, so {os} {cached}, downloaded earlier, is used.", $"{name} 没能下载，所以使用之前下载的{os} {cached}。",
                $"{name}をダウンロードできなかったため、以前ダウンロードした{os} {cached}を使います。", $"{name} 沒能下載，所以使用之前下載的{os} {cached}。");
    }
    public static string ImageSystemFailed(string tag) => T($"The Runtime and Launcher of Gizlet OS {tag}, which go on a card with a system update, could not be downloaded.",
        $"没能下载质子 OS {tag} 的 Runtime 和 Launcher，更新系统时它们会一起写入卡里。",
        $"システム更新と一緒にカードに入るGizlet OS {tag}のRuntimeとLauncherをダウンロードできませんでした。",
        $"沒能下載質子 OS {tag} 的 Runtime 和 Launcher，更新系統時它們會一起寫入卡裡。");
    public static string TryAgain => T("Try again", "重试", "再試行", "重試");
    public static string UpdateWaits(Core.Flash.CardImageWork work) => work.Kind switch
    {
        Core.Flash.CardImageWorkKind.Checking => T("Checking the Gizlet site for the newest Gizlet OS. Update system can start once that is done; nothing was written.",
            "正在向 Gizlet 网站查询最新的质子 OS，完成后才能更新系统。没有写入任何内容。",
            "Gizletサイトで最新のGizlet OSを確認しています。終わるとシステムを更新できます。何も書き込んでいません。",
            "正在向 Gizlet 網站查詢最新的質子 OS，完成後才能更新系統。沒有寫入任何內容。"),
        Core.Flash.CardImageWorkKind.Image => T($"Gizlet OS {work.Tag}, the newest, is downloading; its progress is shown on this page. Update system can start once it is downloaded; nothing was written.",
            $"最新的质子 OS {work.Tag} 正在下载，进度显示在这个页面上。下载完成后就能更新系统。没有写入任何内容。",
            $"最新のGizlet OS {work.Tag}をダウンロード中です。進み具合はこのページに表示されます。ダウンロードが終わるとシステムを更新できます。何も書き込んでいません。",
            $"最新的質子 OS {work.Tag} 正在下載，進度顯示在這個頁面上。下載完成後就能更新系統。沒有寫入任何內容。"),
        _ => T($"The Runtime and Launcher of Gizlet OS {work.Tag} are downloading; they go on the card with the system. Update system can start once they are downloaded; nothing was written.",
            $"质子 OS {work.Tag} 的 Runtime 和 Launcher 正在下载，它们会和系统一起写入卡里。下载完成后就能更新系统。没有写入任何内容。",
            $"Gizlet OS {work.Tag}のRuntimeとLauncherをダウンロード中です。システムと一緒にカードに入ります。ダウンロードが終わるとシステムを更新できます。何も書き込んでいません。",
            $"質子 OS {work.Tag} 的 Runtime 和 Launcher 正在下載，它們會和系統一起寫入卡裡。下載完成後就能更新系統。沒有寫入任何內容。"),
    };
    public static string EraseWaits(Core.Flash.CardImageWork work) => work.Kind == Core.Flash.CardImageWorkKind.System
        ? T($"The Runtime and Launcher of Gizlet OS {work.Tag}, the newest, are downloading; the image is ready once they are. Erase and write can start then; nothing was written.",
            $"最新的质子 OS {work.Tag} 的 Runtime 和 Launcher 正在下载，下载完成后镜像才算准备好，才能清空并写入。没有写入任何内容。",
            $"最新のGizlet OS {work.Tag}のRuntimeとLauncherをダウンロード中です。終わるとイメージの準備ができ、消去して書き込めます。何も書き込んでいません。",
            $"最新的質子 OS {work.Tag} 的 Runtime 和 Launcher 正在下載，下載完成後映像檔才算準備好，才能清空並寫入。沒有寫入任何內容。")
        : work.Kind == Core.Flash.CardImageWorkKind.Checking
        ? T("Checking the Gizlet site for the newest Gizlet OS. Erase and write can start once that is done; nothing was written.",
            "正在向 Gizlet 网站查询最新的质子 OS，完成后才能清空并写入。没有写入任何内容。",
            "Gizletサイトで最新のGizlet OSを確認しています。終わると消去して書き込めます。何も書き込んでいません。",
            "正在向 Gizlet 網站查詢最新的質子 OS，完成後才能清空並寫入。沒有寫入任何內容。")
        : T($"Gizlet OS {work.Tag}, the newest, is downloading. Erase and write can start once it is downloaded; nothing was written.",
            $"最新的质子 OS {work.Tag} 正在下载，下载完成后才能清空并写入。没有写入任何内容。",
            $"最新のGizlet OS {work.Tag}をダウンロード中です。ダウンロードが終わると消去して書き込めます。何も書き込んでいません。",
            $"最新的質子 OS {work.Tag} 正在下載，下載完成後才能清空並寫入。沒有寫入任何內容。");
    public static string EraseImageChanged(string? tag) => tag is null
        ? T("The Gizlet OS image changed while you were confirming. Nothing was written; choose Erase and write again.",
            "确认期间质子 OS 镜像发生了变化。没有写入任何内容；请重新选择「清空并写入」。",
            "確認しているあいだにGizlet OSイメージが変わりました。何も書き込んでいません。もう一度「消去して書き込む」を選んでください。",
            "確認期間質子 OS 映像檔發生了變化。沒有寫入任何內容；請重新選擇「清空並寫入」。")
        : T($"Gizlet OS {tag}, the newest, is ready now: it finished downloading while you were confirming. Nothing was written; choose Erase and write again to write it.",
            $"最新的质子 OS {tag} 已在确认期间下载完成。没有写入任何内容；请重新选择「清空并写入」来写入它。",
            $"最新のGizlet OS {tag}が、確認しているあいだにダウンロードを終えました。何も書き込んでいません。書き込むにはもう一度「消去して書き込む」を選んでください。",
            $"最新的質子 OS {tag} 已在確認期間下載完成。沒有寫入任何內容；請重新選擇「清空並寫入」來寫入它。");
    public static string UpdateImageChanged(string? tag) => tag is null
        ? T("The Gizlet OS image changed while you were confirming. Nothing was written; choose Update system again.",
            "确认期间质子 OS 镜像发生了变化。没有写入任何内容；请重新选择「更新系统」。",
            "確認しているあいだにGizlet OSイメージが変わりました。何も書き込んでいません。もう一度「システムを更新」を選んでください。",
            "確認期間質子 OS 映像檔發生了變化。沒有寫入任何內容；請重新選擇「更新系統」。")
        : T($"Gizlet OS {tag}, the newest, is ready now: it finished downloading while you were confirming. Nothing was written; choose Update system again to write it.",
            $"最新的质子 OS {tag} 已在确认期间下载完成。没有写入任何内容；请重新选择「更新系统」来写入它。",
            $"最新のGizlet OS {tag}が、確認しているあいだにダウンロードを終えました。何も書き込んでいません。書き込むにはもう一度「システムを更新」を選んでください。",
            $"最新的質子 OS {tag} 已在確認期間下載完成。沒有寫入任何內容；請重新選擇「更新系統」來寫入它。");
    public static string UpdateNoImage(string? reason, string? board = null, ReleaseChannel? channel = null)
    {
        var os = OsDisplay(board, channel);
        return reason is null
            ? T($"No {os} image is on this PC yet. Download it here or in Updates first, then try again.",
                $"这台电脑上还没有{os}镜像。请先在这里或「更新」中下载，之后再试。",
                $"このPCにはまだ{os}イメージがありません。先にここまたは「更新」からダウンロードしてから、もう一度お試しください。",
                $"這台電腦上還沒有{os}映像檔。請先在這裡或「更新」中下載，之後再試。")
            : T($"No {os} image is on this PC, and the newest could not be downloaded: {reason}. Connect to the internet, then try again.",
                $"这台电脑上没有{os}镜像，也没能下载最新的：{reason}。请连上网络后再试。",
                $"このPCに{os}イメージがなく、最新のものもダウンロードできませんでした：{reason}。インターネットに接続してから、もう一度お試しください。",
                $"這台電腦上沒有{os}映像檔，也沒能下載最新的：{reason}。請連上網路後再試。");
    }
    public static string EraseNoImage(string? reason) => reason is null
        ? NoImageYet
        : T($"No Gizlet OS image is on this PC, and the newest could not be downloaded: {reason}. Connect to the internet and try again, or choose an image file on this PC.",
            $"这台电脑上没有质子 OS 镜像，也没能下载最新的：{reason}。请连上网络后再试，或者选择这台电脑上的镜像文件。",
            $"このPCにGizlet OSイメージがなく、最新のものもダウンロードできませんでした：{reason}。インターネットに接続してもう一度お試しいただくか、このPC上のイメージファイルを選んでください。",
            $"這台電腦上沒有質子 OS 映像檔，也沒能下載最新的：{reason}。請連上網路後再試，或者選擇這台電腦上的映像檔檔案。");
    public static string UpdateUpToDate(string tag) => T($"This card already has Gizlet OS {tag} or newer, the newest on this PC. Nothing was written.",
        $"这张卡上已经是质子 OS {tag} 或更新的版本，这是这台电脑上最新的。没有写入任何内容。",
        $"このカードはすでにGizlet OS {tag}以降です。これがこのPCにある最新のものです。何も書き込んでいません。",
        $"這張卡上已經是質子 OS {tag} 或更新的版本，這是這台電腦上最新的。沒有寫入任何內容。");
    public static string ChooseBoardFirst => T("This card has not told which handheld it is in. Choose its model under System, then update.",
        "这张卡还没有记录它装在哪台掌机上。请在「系统」下选择掌机型号，然后更新。",
        "このカードにはどの携帯ゲーム機で使われているかの記録がありません。「システム」で機種を選んでから更新してください。",
        "這張卡還沒有記錄它裝在哪台掌機上。請在「系統」下選擇掌機型號，然後更新。");
    public static string SystemFilesMissing(string tag, string? reason) => T(
        $"The Runtime and Launcher of Gizlet OS {tag}, which go on the card with the system, are not on this PC and could not be downloaded{(reason is null ? "" : $": {reason}")}. Nothing was written; try again when this PC is online.",
        $"这台电脑上没有质子 OS {tag} 的 Runtime 和 Launcher（它们会和系统一起写入卡里），也没能下载{(reason is null ? "" : $"：{reason}")}。没有写入任何内容；请在联网后再试。",
        $"システムと一緒にカードに入るGizlet OS {tag}のRuntimeとLauncherがこのPCになく、ダウンロードもできませんでした{(reason is null ? "" : $"：{reason}")}。何も書き込んでいません。オンラインのときにもう一度お試しください。",
        $"這台電腦上沒有質子 OS {tag} 的 Runtime 和 Launcher（它們會和系統一起寫入卡裡），也沒能下載{(reason is null ? "" : $"：{reason}")}。沒有寫入任何內容；請在連網後再試。");
    public static string CardInUse => T("Something is being written to or read from the card. Try again when it has finished.",
        "正在读写这张卡，完成后再试。", "カードの読み書き中です。終わってからもう一度お試しください。", "正在讀寫這張卡，完成後再試。");
    public static string FilesOldCard => T("Files can't be added to this card yet: its system is older than the one the desktop app needs to change files. Update the system (apps, saves and settings are kept), then add files here.",
        "现在还不能往这张卡里添加文件：卡上的系统版本太旧，桌面版没法修改文件。先更新系统（应用、存档和设置都会保留），之后就能在这里添加文件。",
        "このカードにはまだファイルを追加できません。システムが古く、デスクトップ版からファイルを変更できないためです。システムを更新すると（アプリ、セーブデータ、設定は保持されます）、ここでファイルを追加できます。",
        "現在還不能往這張卡裡新增檔案：卡上的系統版本太舊，桌面版沒法修改檔案。先更新系統（應用、存檔和設定都會保留），之後就能在這裡新增檔案。");
    public static string CardNoAnswer => T("the card did not answer in time", "卡没有及时响应", "カードが時間内に応答しませんでした", "卡沒有及時回應");
    public static string FolderUnreadable(string reason) => T($"This folder could not be read: {reason}", $"读不出这个文件夹：{reason}", $"このフォルダーを読み込めませんでした：{reason}", $"讀不出這個資料夾：{reason}");
    public static string OldCard => T("This card's system cannot have its apps changed from a PC yet. Update the system first (apps, saves and settings are kept); then you can change them here.",
        "这张卡的系统还不支持从电脑修改应用。先更新系统（应用、存档和设置都会保留），之后在这里就能修改。",
        "このカードのシステムはまだPCからのアプリ変更に対応していません。先にシステムを更新すると（アプリ、セーブデータ、設定は保持されます）、ここで変更できるようになります。",
        "這張卡的系統還不支援從電腦修改應用。先更新系統（應用、存檔和設定都會保留），之後在這裡就能修改。");
    public static string Interrupted => T("A write from a computer was cut short on this card. Put it in the handheld and start it once; then it can be changed here.",
        "这张卡上次从电脑写入时被打断了。把卡插回掌机开一次机，之后就能在这里修改。",
        "このカードへのPCからの書き込みが途中で中断されました。携帯ゲーム機に挿して一度起動すると、ここで変更できるようになります。",
        "這張卡上次從電腦寫入時被打斷了。把卡插回掌機開一次機，之後就能在這裡修改。");
    public static string FsErrors => T("The data partition has errors; the desktop app does not change it.", "数据分区有错误，桌面版不修改它。", "データパーティションにエラーがあるため、デスクトップ版は変更しません。", "資料分割區有錯誤，桌面版不修改它。");
    public static string WriteProtected => T("The card cannot be written; check its write-protect switch.", "这张卡不能写入，请检查写保护开关。", "このカードには書き込めません。書き込み禁止スイッチを確認してください。", "這張卡不能寫入，請檢查防寫開關。");
    public static string PendingOnCard => T("This card has changes written to it that the handheld has not made yet; they are marked “On the card” below. Undo one to take it off the card when you next write changes.",
        "卡上有已经写入、但掌机还没执行的更改，已在下面标为「已写入卡」。撤销其中一项，下次写入更改时就会从卡上撤下。",
        "このカードには、書き込み済みで携帯ゲーム機がまだ実行していない変更があります。下に「カードに書き込み済み」と表示しています。取り消すと、次に変更を書き込むときにカードから取り消されます。",
        "卡上有已經寫入、但掌機還沒執行的更改，已在下面標為「已寫入卡」。復原其中一項，下次寫入更改時就會從卡上撤下。");
    public static string CardApps => T("Apps on the card", "卡上的应用", "カード上のアプリ", "卡上的應用");
    public static string NoCardApps => T("No apps on this card yet.", "卡上还没有应用。", "このカードにはまだアプリがありません。", "卡上還沒有應用。");
    public static string FromFile => T("installed from a file", "文件安装", "ファイルからインストール", "檔案安裝");
    public static string Service => T("Service", "服务", "サービス", "服務");
    public static string RuntimeKind => T("Runtime", "运行时", "ランタイム", "執行時期");
    public static string SharedRuntimes => T("Shared runtimes", "共享运行时", "共有ランタイム", "共有執行時期");
    public static string UsedByApps(int count) => T(count == 1 ? "used by 1 app" : $"used by {count} apps", $"被 {count} 个应用使用", $"{count} 個のアプリで使用中", $"被 {count} 個應用使用");
    public static string RuntimeRequired(string name, string why) => T($"“{name}” needs a shared runtime: {why}", $"「{name}」需要共享运行时：{why}", $"「{name}」には共有ランタイムが必要です：{why}", $"「{name}」需要共有執行時期：{why}");
    public static string NewVersion(string version) => T($"new version {version}", $"有新版本 {version}", $"新しいバージョン {version}", $"有新版本 {version}");
    public static string AddFromFavorites => T("Add from favorites", "从收藏添加", "お気に入りから追加", "從收藏新增");
    public static string NoFavoritesForCard => T("Favorite gizlets in the Store to put them on the card from here.", "在商店里收藏作品后，可以从这里装进卡里。", "ストアでお気に入りに追加すると、ここからカードに入れられます。", "在商店裡收藏作品後，可以從這裡裝進卡裡。");
    public static string OfflineNotDownloaded => T("Offline, not downloaded yet", "离线，还没下载", "オフライン・未ダウンロード", "離線，還沒下載");
    public static string DownloadsWhenOnline => T("Downloads when online", "联网后下载", "オンライン時にダウンロード", "連網後下載");
    public static string CannotInstallHere => T("This handheld cannot install it", "这台掌机装不了", "この携帯ゲーム機にはインストールできません", "這台掌機裝不了");
    public static string NeedsFull => T("Needs a full-tier device", "需要 full 档的设备", "fullティアの機器が必要です", "需要 full 檔的設備");
    public static string NotForThisHandheld => T("No package for this handheld", "没有适合这台掌机的包", "この携帯ゲーム機用のパッケージがありません", "沒有適合這台掌機的包");
    public static string OpenGzl => T("Open .gzl file…", "打开 .gzl 文件…", ".gzlファイルを開く…", "開啟 .gzl 檔案…");
    public static string Undo => T("Undo", "撤销", "元に戻す", "復原");
    public static string WillInstall => T("Will install", "将安装", "インストール予定", "將安裝");
    public static string WillUninstall => T("Will uninstall", "将卸载", "アンインストール予定", "將解除安裝");
    public static string WillUpdate(string version) => T($"Will update to {version}", $"将更新到 {version}", $"{version} に更新予定", $"將更新到 {version}");
    public static string WillUpdateSystem => T("Will update the system", "将更新系统", "システム更新予定", "將更新系統");
    public static string NoChanges => T("No changes yet", "还没有更改", "変更はまだありません", "還沒有更改");
    public static string SpaceNeeded(long needed, long free) => T($"Needs {Size(needed)} · {Size(free)} free", $"需要 {Size(needed)} · 剩余 {Size(free)}", $"必要 {Size(needed)}・空き {Size(free)}", $"需要 {Size(needed)} · 剩餘 {Size(free)}");
    public static string SpaceFree(long free) => T($"{Size(free)} free", $"剩余 {Size(free)}", $"空き {Size(free)}", $"剩餘 {Size(free)}");
    public static string SpaceShort(long missing) => T($"Not enough space: {Size(missing)} more is needed", $"空间不够，还差 {Size(missing)}", $"容量が {Size(missing)} 足りません", $"空間不夠，還差 {Size(missing)}");
    public static string WriteChanges => T("Write changes", "写入更改", "変更を書き込む", "寫入更改");
    public static string Eject => T("Eject", "推出", "取り出す", "退出");
    public static string ServiceTitle(string name) => T($"Install the service “{name}”?", $"安装服务「{name}」？", $"サービス「{name}」をインストールしますか？", $"安裝服務「{name}」？");
    /// <summary>
    /// What a service's confirmation says: on a system that runs services as root (or a package whose
    /// capabilities are not known), that it does; on one that does not (<c>unprivileged</c> in
    /// <c>device/info.json</c>), what the service declares it needs.
    /// </summary>
    public static string ServiceBody(bool unprivileged, IReadOnlyList<string>? capabilities)
    {
        if (!unprivileged || capabilities is null)
            return T("A service runs in the background on the handheld as root and may start when the handheld starts. As in the Store, it needs your confirmation.",
                "服务会在掌机后台以 root 身份运行，可能开机自启。和在商店里安装服务一样，需要你确认。",
                "サービスは携帯ゲーム機のバックグラウンドで root として動作し、起動時に自動で開始することがあります。ストアと同じく確認が必要です。",
                "服務會在掌機後台以 root 身分運行，可能開機自啟。和在商店裡安裝服務一樣，需要你確認。");
        if (capabilities.Count == 0)
            return T("A service runs in the background on the handheld as its own user, not as root, and may start at boot. It needs no special permissions. As when installing a service from the Store, it needs your confirmation.",
                "服务会在掌机后台以自己的用户身份运行（不是 root），可能开机自启。它不需要特殊权限。和在商店里安装服务一样，需要你确认。",
                "サービスは携帯機のバックグラウンドで root ではなく専用のユーザーとして動作し、起動時に自動で始まることがあります。特別な権限は必要ありません。ストアでサービスをインストールするときと同じく、確認が必要です。",
                "服務會在掌機背景以自己的使用者身分運行（不是 root），可能開機自啟。它不需要特殊權限。和在商店裡安裝服務一樣，需要你確認。");
        var head = T("A service runs in the background on the handheld as its own user, not as root, and may start at boot. It asks for these permissions:",
            "服务会在掌机后台以自己的用户身份运行（不是 root），可能开机自启。它需要以下权限：",
            "サービスは携帯機のバックグラウンドで root ではなく専用のユーザーとして動作し、起動時に自動で始まることがあります。次の権限を求めています：",
            "服務會在掌機背景以自己的使用者身分運行（不是 root），可能開機自啟。它需要以下權限：");
        var tail = T("As when installing a service from the Store, it needs your confirmation.",
            "和在商店里安装服务一样，需要你确认。",
            "ストアでサービスをインストールするときと同じく、確認が必要です。",
            "和在商店裡安裝服務一樣，需要你確認。");
        return head + "\n" + string.Join("\n", capabilities.Select(c => "• " + Capability(c))) + "\n\n" + tail;
    }

    /// <summary>A kernel capability as the user reads it, with its name; an unknown one as it is.</summary>
    public static string Capability(string capability)
    {
        var what = capability switch
        {
            "CAP_NET_ADMIN" => T("Change network settings: interfaces, routes and firewall", "修改网络设置：网卡、路由和防火墙",
                "ネットワーク設定の変更：インターフェース、ルート、ファイアウォール", "修改網路設定：網卡、路由和防火牆"),
            "CAP_NET_BIND_SERVICE" => T("Listen on network ports below 1024", "监听 1024 以下的网络端口",
                "1024 未満のネットワークポートで待ち受け", "監聽 1024 以下的網路埠"),
            "CAP_NET_RAW" => T("Use raw network sockets, as ping does", "使用原始网络套接字（如 ping）",
                "raw ネットワークソケットの使用（ping など）", "使用原始網路通訊端（如 ping）"),
            _ => null,
        };
        return what is null ? capability : what + T($" ({capability})", $"（{capability}）", $"（{capability}）", $"（{capability}）");
    }
    public static string ServiceNote => T("Once confirmed, the handheld does not ask again when it installs it.", "确认后，掌机安装它时不会再问。", "確認すると、携帯ゲーム機がインストールするときに再び確認されません。", "確認後，掌機安裝它時不會再問。");
    public static string AddToChanges => T("Add to changes", "加入更改", "変更に追加", "加入更改");
    public static string WritingCard(string name) => T($"Writing “{name}”", $"正在写入「{name}」", $"「{name}」に書き込み中", $"正在寫入「{name}」");
    public static string StepImage => T("Write the image and read it back", "写入镜像并读回比对", "イメージを書き込んで読み戻す", "寫入映像檔並讀回比對");
    public static string StepSystem => T("Update the boot and system areas", "更新启动和系统区域", "起動・システム領域を更新", "更新開機和系統區域");
    public static string StepCheck => T("Check the data partition", "检查数据分区", "データパーティションを確認", "檢查資料分割區");
    public static string StepPackages(int n) => n == 0 ? T("No packages to put in", "没有要放入的包", "入れるパッケージはありません", "沒有要放入的包")
        : T(n == 1 ? "Put in 1 package" : $"Put in {n} packages", $"放入 {n} 个包", $"{n}個のパッケージを入れる", $"放入 {n} 個包");
    public static string StepPlan => T("Write the list of changes", "写入更改清单", "変更リストを書き込む", "寫入更改清單");
    public static string StepInbox => T("Put in what the handheld does at its next start", "放入掌机下次开机要做的更改", "携帯ゲーム機が次回起動時に行う変更を入れる", "放入掌機下次開機要做的更改");
    public static string StepInstallApp(string name, string version) => T($"Install {name} {version}", $"安装 {name} {version}", $"{name} {version} をインストール", $"安裝 {name} {version}");
    public static string StepUpdateApp(string name, string version) => T($"Update {name} to {version}", $"把 {name} 更新到 {version}", $"{name} を {version} に更新", $"把 {name} 更新到 {version}");
    public static string StepUninstallApp(string name) => T($"Uninstall {name}", $"卸载 {name}", $"{name} をアンインストール", $"解除安裝 {name}");
    public static string AppInstalled(string name, string version) => T($"Installed {name} {version}", $"已安装 {name} {version}", $"{name} {version} をインストールしました", $"已安裝 {name} {version}");
    public static string AppUpdated(string name, string version) => T($"Updated {name} to {version}", $"已将 {name} 更新到 {version}", $"{name} を {version} に更新しました", $"已將 {name} 更新到 {version}");
    public static string AppUninstalled(string name) => T($"Uninstalled {name}", $"已卸载 {name}", $"{name} をアンインストールしました", $"已解除安裝 {name}");
    public static string CardReady => T("The apps are on the card: put it back in the handheld and switch it on.", "应用已经装到卡上，插回掌机开机就能用。",
        "アプリはカードに入りました。携帯ゲーム機に戻して電源を入れれば使えます。", "應用已經裝到卡上，插回掌機開機就能用。");
    /// <summary>Writing stopped at an app: why, what was made before it, and that the rest is still to write.</summary>
    /// <param name="listed">The card is still open, with what was not made pending on it again.</param>
    public static string AppsStopped(string what, string why, IReadOnlyList<string> done, bool listed)
    {
        var made = done.Count == 0 ? ""
            : T($" Made before it, and kept on the card: {string.Join(", ", done)}.", $"在它之前完成的已保留在卡上：{string.Join("，", done)}。",
                $"それまでに完了したものはカードに残っています：{string.Join("、", done)}。", $"在它之前完成的已保留在卡上：{string.Join("，", done)}。");
        var rest = listed
            ? T(" What was not made is still listed; write changes to try again.", "没完成的更改仍列在下面，可以再次写入。", "完了していない変更は一覧に残っているので、もう一度書き込めます。", "沒完成的更改仍列在下面，可以再次寫入。")
            : T(" Open the card to add the rest.", "打开这张卡，再添加其余的应用。", "残りはカードを開いて追加してください。", "開啟這張卡，再新增其餘的應用。");
        return T($"Writing stopped at “{what}”: {why}.", $"写到「{what}」时停止了：{why}。", $"「{what}」で書き込みが止まりました：{why}。", $"寫到「{what}」時停止了：{why}。") + made + rest;
    }
    public static string StepCheckAgain => T("Check again", "再检查一遍", "もう一度確認", "再檢查一遍");
    public static string StepEject => T("Eject", "推出", "取り出す", "退出");
    public static string Stop => T("Stop", "停止", "停止", "停止");
    public static string WritingHint => T("Nothing is written if the check fails. If writing stops or the card is pulled out, the apps already done stay installed, and the handheld puts right the one cut short when it starts.",
        "检查不通过时不写。写到一半停止或拔卡，已装好的应用会保留，被打断的那个由掌机开机时恢复。",
        "確認に失敗した場合は書き込みません。途中で停止したりカードを抜いたりしても、完了したアプリはそのまま残り、中断したものは携帯ゲーム機が起動時に元に戻します。",
        "檢查不通過時不寫。寫到一半停止或拔卡，已裝好的應用會保留，被打斷的那個由掌機開機時恢復。");
    public static string ChangesWritten(string name) => T($"Changes written to “{name}” and checked", $"更改已写入「{name}」，并检查过", $"変更を「{name}」に書き込み、確認しました", $"更改已寫入「{name}」，並檢查過");
    public static string ChangesDone => T("Put it back in the handheld and switch it on: the changes are made automatically, offline.", "插回掌机开机，更改会自动完成，不用联网。", "携帯ゲーム機に戻して電源を入れると、変更が自動で行われます。ネット接続は不要です。", "插回掌機開機，更改會自動完成，不用連網。");
    public static string ChangesWill(int uninstall, int install, bool system)
    {
        var parts = new List<string>();
        if (uninstall > 0) parts.Add(T($"uninstalls {uninstall}", $"先卸载 {uninstall} 个", $"{uninstall}個をアンインストール", $"先解除安裝 {uninstall} 個"));
        if (install > 0) parts.Add(T($"installs or updates {install}", parts.Count > 0 ? $"再安装和更新 {install} 个" : $"安装和更新 {install} 个", $"{install}個をインストール・更新", parts.Count > 0 ? $"再安裝和更新 {install} 個" : $"安裝和更新 {install} 個"));
        if (system) parts.Add(T("updates the system", parts.Count > 0 ? "最后更新系统" : "更新系统", "システムを更新", parts.Count > 0 ? "最後更新系統" : "更新系統"));
        if (parts.Count == 0) return ChangesDone;
        return T($"Put it back in the handheld and switch it on: it {string.Join(", then ", parts)}, offline.",
            $"插回掌机开机，掌机会{string.Join("，", parts)}。不用联网。",
            $"携帯ゲーム機に戻して電源を入れると、{string.Join("、", parts)}します。ネット接続は不要です。",
            $"插回掌機開機，掌機會{string.Join("，", parts)}。不用連網。");
    }
    public static string Finish => T("Done", "完成", "完了", "完成");
    public static string ImageSection => T("Image", "镜像", "イメージ", "映像檔");
    public static string ImageSource => T("Source", "来源", "ソース", "來源");
    public static string ShipApps => T("Apps written with the card", "随卡写入的应用", "カードと一緒に書き込むアプリ", "隨卡寫入的應用");
    public static string WriteFavorites => T("Also write favorite apps", "同时写入收藏的应用", "お気に入りのアプリも書き込む", "同時寫入收藏的應用");
    public static string WriteFavoritesHint => T("Installed on the card as it is written and starred on the handheld's Home; services are installed at its first start",
        "写卡时直接装好，并在掌机首页标 ★；服务在掌机第一次开机时安装",
        "書き込むときにカードへインストールし、携帯ゲーム機のホームで ★ を付けます。サービスは初回起動時にインストールされます",
        "寫卡時直接裝好，並在掌機首頁標 ★；服務在掌機第一次開機時安裝");
    public static string ConfirmWhenChecked => T("confirmed when checked", "勾选时确认", "チェック時に確認", "勾選時確認");
    public static string SelectedApps(int n, long bytes) => T($"{n} selected · {Size(bytes)}", $"已选 {n} 个 · {Size(bytes)}", $"{n}個選択・{Size(bytes)}", $"已選 {n} 個 · {Size(bytes)}");
    public static string NoAppsWritten => T("No apps written", "不写入应用", "アプリは書き込みません", "不寫入應用");
    public static string MoreInStore => T("Favorite more in the Store", "在商店收藏更多", "ストアでお気に入りを増やす", "在商店收藏更多");
    public static string NewCardHint => T("Checks the image, writes the card and reads it back, then puts in the apps.", "先校验镜像，写入卡片并读回比对，再放入应用。", "イメージを確認してカードに書き込み、読み戻して比較してからアプリを入れます。", "先校驗映像檔，寫入卡片並讀回比對，再放入應用。");
    public static string OpeningCard => T("Opening the card…", "正在打开这张卡…", "カードを開いています…", "正在開啟這張卡…");
    public static string AskingCardPermission => T("Windows asks for permission to open the card…", "Windows 正在请求打开这张卡的权限…", "Windowsがカードを開く許可を求めています…", "Windows 正在請求開啟這張卡的權限…");
    public static string CardEjected => T("You can take the card out now.", "现在可以拔出这张卡了。", "カードを取り出せます。", "現在可以拔出這張卡了。");
    public static string CardEjectedNotChecked(string problems) => T($"The card was ejected, but its data partition did not check clean: {problems}", $"已推出，但数据分区检查没有通过：{problems}", $"取り出しましたが、データパーティションの確認で問題が見つかりました：{problems}", $"已退出，但資料分割區檢查沒有通過：{problems}");
    public static string CardOpenFailed(string why) => T($"The card could not be opened: {why}", $"无法打开这张卡：{why}", $"カードを開けませんでした：{why}", $"無法開啟這張卡：{why}");
    public static string ChangesNotWritten(string why) => T($"The changes were not written: {why}", $"更改没有写入：{why}", $"変更は書き込まれませんでした：{why}", $"更改沒有寫入：{why}");
    public static string PackageChecked(string name) => T($"{name} can be installed on this handheld.", $"{name} 可以装到这台掌机上。", $"{name} はこの携帯ゲーム機にインストールできます。", $"{name} 可以裝到這台掌機上。");
    public static string PackageRefused(string why) => T($"This package cannot go on the card: {why}", $"这个包不能写进卡里：{why}", $"このパッケージはカードに入れられません：{why}", $"這個包不能寫進卡裡：{why}");

    // File browser
    public static string Profiles_ => T("Profiles", "用户", "ユーザー", "使用者");
    public static string AddFiles => T("Add files…", "添加文件…", "ファイルを追加…", "新增檔案…");
    public static string AddFilesMenu => T("Files…", "文件…", "ファイル…", "檔案…");
    public static string AddFolderMenu => T("A folder…", "文件夹…", "フォルダー…", "資料夾…");
    public static string ExportTo => T("Export to…", "导出到…", "書き出す…", "匯出到…");
    public static string NameColumn => T("Name", "名称", "名前", "名稱");
    public static string SizeColumn => T("Size", "大小", "サイズ", "大小");
    public static string ModifiedColumn => T("Modified", "修改时间", "更新日時", "修改時間");
    public static string Up => T("Up", "上一级", "上へ", "上一層");
    public static string DoubleClickHint => T("Double-click a folder to open it", "双击文件夹进入", "フォルダーをダブルクリックして開く", "按兩下資料夾進入");
    public static string PartitionFree(long free) => T($"{Size(free)} free on the data partition", $"数据分区剩余 {Size(free)}", $"データパーティションの空き {Size(free)}", $"資料分割區剩餘 {Size(free)}");
    public static string EjectHint => T("Ejecting checks the data partition again.", "推出时再检查一遍数据分区。", "取り出すときにデータパーティションをもう一度確認します。", "退出時再檢查一遍資料分割區。");
    public static string EmptyFolder => T("This folder is empty.", "这个文件夹是空的。", "このフォルダーは空です。", "這個資料夾是空的。");
    public static string NoCardProfiles => T("This card has no profiles yet: start it in the handheld once.", "这张卡上还没有用户，先在掌机上开一次机。", "このカードにはまだユーザーがいません。携帯ゲーム機で一度起動してください。", "這張卡上還沒有使用者，先在掌機上開一次機。");
    public static string Copying(string name) => T($"Copying {name}…", $"正在拷贝 {name}…", $"{name} をコピー中…", $"正在拷貝 {name}…");
    public static string CopiedFiles(long n) => T(n == 1 ? "1 file copied." : $"{n} files copied.", $"已拷贝 {n} 个文件。", $"{n}個のファイルをコピーしました。", $"已拷貝 {n} 個檔案。");
    public static string SkippedFiles(int links, int other) => (links, other) switch
    {
        (0, 0) => "",
        (_, 0) => T($"{links} links or special files were skipped.", $"跳过了 {links} 个符号链接或特殊文件。", $"{links}個のリンクまたは特殊ファイルをスキップしました。", $"跳過了 {links} 個符號連結或特殊檔案。"),
        _ => T($"{links + other} were skipped: links, special files, system files or names over 255 bytes.", $"跳过了 {links + other} 个：符号链接、特殊文件、系统文件或超过 255 字节的名字。",
            $"{links + other}個をスキップしました：リンク、特殊ファイル、システムファイル、255バイトを超える名前。", $"跳過了 {links + other} 個：符號連結、特殊檔案、系統檔案或超過 255 位元組的名字。"),
    };
    public static string DeleteFromCard(string name) => T($"Delete “{name}” from the card?", $"从卡上删除「{name}」？", $"「{name}」をカードから削除しますか？", $"從卡上刪除「{name}」？");
    public static string DeleteItems(int n) => T($"Delete {n} items from the card?", $"从卡上删除 {n} 项？", $"{n}項目をカードから削除しますか？", $"從卡上刪除 {n} 項？");
    public static string DeleteCannotUndo => T("This cannot be undone.", "删除后无法恢复。", "この操作は取り消せません。", "刪除後無法恢復。");
    public static string FilesReadOnly => T("Files can be viewed but not changed on this card.", "这张卡上的文件只能查看，不能修改。", "このカードのファイルは表示のみで、変更できません。", "這張卡上的檔案只能查看，不能修改。");

    // Diagnostic logs
    public static string BootLogsEllipsis => T("Diagnostic Logs…", "诊断日志…", "診断ログ…", "診斷日誌…");
    public static string BootLogsTitle => T("Diagnostic Logs", "诊断日志", "診断ログ", "診斷日誌");
    public static string ShowInExplorer => T("Show in Explorer", "打开文件目录", "フォルダーを開く", "開啟檔案目錄");
    public static string LocateFile => T("Locate", "定位", "場所を表示", "定位");
    public static string CopySummary => T("Copy Summary", "复制摘要", "要約をコピー", "複製摘要");
    public static string CopiedToClipboard => T("Copied to clipboard", "已复制到剪贴板", "クリップボードにコピーしました", "已複製到剪貼簿");
    public static string ExportBundleEllipsis => T("Export Diagnostic Bundle (.zip)…", "导出诊断日志 (.zip)…", "診断ログを書き出す (.zip)…", "匯出診斷日誌 (.zip)…");
    public static string ExportBundleDone(string fileName) => T($"Exported {fileName}.", $"已导出 {fileName}。", $"{fileName} を書き出しました。", $"已匯出 {fileName}。");
    public static string ExportBundleFailed(string why) => T($"Could not export the log bundle: {why}", $"导出日志包失败：{why}", $"ログを書き出せませんでした：{why}", $"無法匯出日誌包：{why}");
    public static string ZipArchiveFilter => T("ZIP archive", "ZIP 压缩包", "ZIP アーカイブ", "ZIP 壓縮檔");
    public static string BootLogsFilesHeader => T("Log and hardware files on card", "卡上的日志与硬件文件", "カード上のログとハードウェアファイル", "卡上的日誌與硬體檔案");
    public static string BootLogsFilesHeaderWithCount(int count, string totalSize) => T(
        string.Create(CultureInfo.CurrentCulture, $"Log and hardware files on card ({count} · {totalSize})"),
        string.Create(CultureInfo.CurrentCulture, $"卡上的日志与硬件文件（{count} 项 · {totalSize}）"),
        string.Create(CultureInfo.CurrentCulture, $"カード上のログとハードウェアファイル（{count} 件 · {totalSize}）"),
        string.Create(CultureInfo.CurrentCulture, $"卡上的日誌與硬體檔案（{count} 項 · {totalSize}）"));
    public static string BootLogsNoFiles => T("No diagnostic logs found on this card yet. You can still open the volume folder to inspect it.",
        "未找到日志文件（仍可点击右上角打开卷根目录检查）。",
        "診断ログはまだ見つかりません（右上のボタンからフォルダーを開いて直接確認できます）。",
        "未找到日誌檔案（仍可點擊右上角開啟磁碟區根目錄檢查）。");
    public static string BootLogsSummaryHeader => T("Summary preview (redacted, ready to paste)", "日志摘要预览（已脱敏，可直接复制发送）", "要約プレビュー（個人情報除去済み・そのまま貼り付け可能）", "日誌摘要預覽（已去敏，可直接複製傳送）");
    public static string BootLogsCharCount(int count, int max) => T(
        string.Create(CultureInfo.CurrentCulture, $"{count} / {max} chars"),
        string.Create(CultureInfo.CurrentCulture, $"{count} / {max} 字符"),
        string.Create(CultureInfo.CurrentCulture, $"{count} / {max} 文字"),
        string.Create(CultureInfo.CurrentCulture, $"{count} / {max} 字元"));
    public static string BootLogsDiagnosticOptions => T("Diagnostic boot options (writes to GIZLETBOOT, no admin needed)",
        "诊断启动选项（直接写 GIZLETBOOT，无需管理员密码）",
        "診断起動オプション（GIZLETBOOT に直接書き込み・管理者権限不要）",
        "診斷開機選項（直接寫入 GIZLETBOOT，無需管理員密碼）");
    public static string BootLogsFreqStatusDefault => T(
        "Default safe clocks active (fixed CPU/GPU baseline; no freq.txt override).",
        "当前已是默认最稳固定频率（无自定义 freq.txt 覆盖）。",
        "デフォルトの安定固定クロック状態です（freq.txt の上書きなし）。",
        "目前已是預設最穩固定頻率（無自訂 freq.txt 覆寫）。");
    public static string BootLogsFreqStatusCustom(string summary) => T(
        $"Custom clocks active (freq.txt: {summary}). Restore defaults if the handheld freezes or fails to boot.",
        $"已启用自定义频率（freq.txt：{summary}）。如掌机卡死或无法启动，可一键恢复默认最稳频率。",
        $"カスタムクロックが有効です（freq.txt: {summary}）。フリーズや起動不能時はデフォルトへ戻せます。",
        $"已啟用自訂頻率（freq.txt：{summary}）。如掌機當機或無法開機，可一鍵恢復預設最穩頻率。");
    public static string BootLogsFreqStatusLegacy => T(
        "Custom frequency or legacy boot flags found on GIZLETBOOT. Restore defaults for the safest fixed clocks.",
        "检测到自定义频率或旧版启动标记。可一键清除并恢复默认最稳固定频率。",
        "カスタム周波数または旧起動フラグがあります。デフォルトの安定固定クロックへ戻せます。",
        "偵測到自訂頻率或舊版開機旗標。可一鍵清除並恢復預設最穩固定頻率。");
    public static string BootLogsResetFreq => T("Restore default clocks", "恢复默认频率", "デフォルト周波数に戻す", "恢復預設頻率");
    public static string BootLogsResetFreqHelp => T(
        "Removes GIZLETBOOT/freq.txt and any legacy frequency or diag-safe flags so the handheld boots at default safest fixed clocks.",
        "删除 GIZLETBOOT/freq.txt 及旧版超频 / diag-safe 标记，让掌机开机恢复默认最稳固定频率。",
        "GIZLETBOOT/freq.txt と旧周波数/diag-safe フラグを削除し、デフォルトの最も安定した固定クロックへ戻します。",
        "刪除 GIZLETBOOT/freq.txt 及舊版超頻 / diag-safe 旗標，讓掌機開機恢復預設最穩固定頻率。");
    public static string BootLogsFreqResetDone => T(
        "Restored default safe clocks on GIZLETBOOT. Put the card back in the handheld and power it on.",
        "已清除自定义频率并恢复默认最稳状态。请将卡插回掌机重新开机。",
        "GIZLETBOOT の周波数設定をデフォルトへ戻しました。カードを携帯機に戻して起動してください。",
        "已清除自訂頻率並恢復預設最穩狀態。請將卡插回掌機重新開機。");
    public static string BootLogsFreqAlreadyDefault => T(
        "Clocks are already at default safe settings.",
        "当前已是默认最稳频率，无需重置。",
        "すでにデフォルトの安定設定です。",
        "目前已是預設最穩頻率，無需重設。");
    public static string OsImageLabel => T("OS image", "系统镜像", "OSイメージ", "系統映像檔");
    public static string StartBoardLabel => T("Start board", "启动主板", "起動ボード", "啟動主機板");
    public static string StartBoardAuto => T("Auto-detect (recommended)", "自动识别（推荐）", "自動判定（推奨）", "自動偵測（推薦）");
    public static string StartBoardAutoShort => T("Auto-detect", "自动识别", "自動判定", "自動偵測");
    public static string StartBoardKeepCard(string defaultName) => T(
        $"Keep card setting (default: {defaultName})",
        $"保留卡片当前设置（默认：{defaultName}）",
        $"カードの現在の設定を保持（既定：{defaultName}）",
        $"保留卡片目前設定（預設：{defaultName}）");
    public static string StartBoardKeepCardCurrent(string boardName) => T(
        $"Keep card setting ({boardName})",
        $"保留卡片当前设置（{boardName}）",
        $"カードの現在の設定を保持（{boardName}）",
        $"保留卡片目前設定（{boardName}）");
    public static string MemoryVariantMismatchWarning(string cardBoard, string targetBoard) => T(
        $"Warning: This card currently uses {cardBoard}, while the selected image is {targetBoard}. Writing the wrong memory variant will prevent the handheld from booting.",
        $"注意：这张卡当前为 {cardBoard}，所选镜像为 {targetBoard}。写入错误的内存版本会导致掌机无法开机。",
        $"注意：このカードは現在 {cardBoard} ですが、選択されたイメージは {targetBoard} です。メモリ仕様が異なるイメージを書き込むと携帯機が起動しません。",
        $"注意：這張卡目前為 {cardBoard}，所選映像檔為 {targetBoard}。寫入錯誤的記憶體版本會導致掌機無法開機。");
    public static string StartBoardUpdateKeepHint => T(
        "Keeps this card's current Start board when updating the same SoC; uses the image's default when switching SoCs.",
        "同芯片更新时保留这张卡当前的启动主板设置；跨芯片更新时使用目标镜像默认设置。",
        "同じ SoC の更新ではカードの現在の起動ボード設定を保持し、異なる SoC への切り替え時はイメージの既定値を使います。",
        "同晶片更新時保留這張卡目前的啟動主機板設定；跨晶片更新時使用目標映像檔預設設定。");
    public static string StartBoardUpdateAutoHint => T(
        "Sets GIZLETBOOT/dtbs/selection.txt to auto-detect when writing.",
        "写入镜像时会把 GIZLETBOOT/dtbs/selection.txt 设为自动识别。",
        "書き込み時に GIZLETBOOT/dtbs/selection.txt を自動判定に設定します。",
        "寫入映像檔時會把 GIZLETBOOT/dtbs/selection.txt 設為自動偵測。");
    public static string StartBoardCustom(string dtb) => T($"{dtb} (custom DTB)", $"{dtb}（自定义 DTB）", $"{dtb}（カスタム DTB）", $"{dtb}（自訂 DTB）");
    public static string StartBoardMissing(string dtb) => T($"{dtb} (not found in dtbs/)", $"{dtb}（dtbs/ 中未找到）", $"{dtb}（dtbs/ に見つかりません）", $"{dtb}（dtbs/ 中找不到）");
    public static string StartBoardEraseAutoHint => T(
        "U-Boot detects the board automatically at startup. You can change this anytime without re-flashing.",
        "开机时由 U-Boot 自动探测主板型号。刷完后也可在插卡界面随时切换，无需重刷。",
        "起動時に U-Boot がボードを自動判定します。書き込み後も再書き込みなしで変更できます。",
        "開機時由 U-Boot 自動偵測主機板型號。刷完後也可在插卡介面隨時切換，無需重刷。");
    public static string StartBoardEraseManualHint(string dtb) => T(
        $"Writes \"{dtb}\" to GIZLETBOOT/dtbs/selection.txt during flashing.",
        $"写入镜像时会把 \"{dtb}\" 写入 GIZLETBOOT/dtbs/selection.txt。",
        $"書き込み時に GIZLETBOOT/dtbs/selection.txt へ「{dtb}」を設定します。",
        $"寫入映像檔時會把「{dtb}」寫入 GIZLETBOOT/dtbs/selection.txt。");
    public static string StartBoardCardHint => T(
        "Writes GIZLETBOOT/dtbs/selection.txt immediately without re-flashing or administrator approval.",
        "立即修改 GIZLETBOOT/dtbs/selection.txt，无需重刷卡，也无需管理员权限。",
        "再書き込みや管理者権限なしで GIZLETBOOT/dtbs/selection.txt をすぐ更新します。",
        "立即修改 GIZLETBOOT/dtbs/selection.txt，無需重刷卡，也無需管理員權限。");
    public static string StartBoardInvalidHint(string token) => T(
        $"dtbs/selection.txt had an unrecognized value (\"{token}\"); U-Boot falls back to auto-detect. Pick an option to repair it.",
        $"dtbs/selection.txt 中的内容无法识别（\"{token}\"），开机时会回退到自动识别。重新选择即可修复。",
        $"dtbs/selection.txt の内容（「{token}」）が認識できないため自動判定にフォールバックします。選び直すと修復されます。",
        $"dtbs/selection.txt 中的內容無法辨識（「{token}」），開機時會回退到自動偵測。重新選擇即可修復。");
    public static string StartBoardInvalidFallbackHint(string token, string fallback) => T(
        $"dtbs/selection.txt had an unrecognized value (\"{token}\"); U-Boot falls back to {fallback}. Pick an option to repair it.",
        $"dtbs/selection.txt 中的内容无法识别（\"{token}\"），开机时会回退到默认主板 {fallback}。重新选择即可修复。",
        $"dtbs/selection.txt の内容（「{token}」）が認識できないため既定の {fallback} にフォールバックします。選び直すと修復されます。",
        $"dtbs/selection.txt 中的內容無法辨識（「{token}」），開機時會回退到預設主機板 {fallback}。重新選擇即可修復。");
    public static string StartBoardWriteFailed(string why) => T(
        $"Could not update dtbs/selection.txt: {why}",
        $"无法更新 dtbs/selection.txt：{why}",
        $"dtbs/selection.txt を更新できませんでした：{why}",
        $"無法更新 dtbs/selection.txt：{why}");
    public static string BootLogsClearOldLogs => T("Clear old logs", "清空旧日志", "古いログを消去", "清空舊日誌");
    public static string BootLogsCleared => T("Cleared old logs and diagnostics/ snapshots from GIZLETBOOT. Put the card in the handheld for 15 seconds, then reopen Diagnostic Logs.",
        "已清空 GIZLETBOOT 旧日志与 diagnostics/ 诊断快照。请将卡插回掌机通电 15 秒后再插回电脑重新打开「诊断日志…」。",
        "GIZLETBOOT の古いログと diagnostics/ スナップショットを消去しました。カードを携帯機に入れて 15 秒ほど電源を入れた後、再度「診断ログ…」を開いてください。",
        "已清空 GIZLETBOOT 舊日誌與 diagnostics/ 診斷快照。請將卡插回掌機通電 15 秒後再插回電腦重新開啟「診斷日誌…」。");
    public static string BootLogsMirroredNotice => T("This volume has no drive letter, so read-only copies were placed in a temporary folder for File Explorer.",
        "该卷未分配盘符，已自动将只读副本镜像到临时文件夹并用资源管理器打开。",
        "このボリュームにはドライブ文字がないため、一時フォルダーに読み取り専用コピーを作成して開きました。",
        "該磁碟區未分配磁碟機代號，已自動將唯讀副本鏡像到暫存資料夾並以檔案總管開啟。");
    public static string BootLogsOpenFailed(string why) => T($"Could not open the file: {why}", $"无法打开文件：{why}", $"ファイルを開けませんでした：{why}", $"無法開啟檔案：{why}");
    public static string BootLogsWriteFailed(string why) => T($"Could not update GIZLETBOOT: {why}", $"无法更新 GIZLETBOOT：{why}", $"GIZLETBOOT を更新できませんでした：{why}", $"無法更新 GIZLETBOOT：{why}");
    public static string BootLogsInspectFailed(string why) => T($"Could not read diagnostic logs from this card: {why}", $"无法读取这张卡的诊断日志：{why}", $"このカードの診断ログを読み取れませんでした：{why}", $"無法讀取這張卡的診斷日誌：{why}");
    public static string BootLogStageHint(Core.Card.BootLogStage stage) => stage switch
    {
        Core.Card.BootLogStage.NoBootLog => T(
            "No uboot.log or gizlet.log was found on GIZLETBOOT yet. The card may not have been booted, battery may be below 3.3V, or boot stopped before U-Boot.",
            "GIZLETBOOT 中尚未发现启动日志：可能未上机通电、电量低于 3.3 V，或卡死在 BootROM / DDR 初始化阶段。",
            "GIZLETBOOT に起動ログがまだ見つかりません。未起動、バッテリー電圧が 3.3V 未満、または U-Boot より前の段階で停止した可能性があります。",
            "GIZLETBOOT 中尚未發現啟動日誌：可能未上機通電、電量低於 3.3 V，或卡死在 BootROM / DDR 初始化階段。"),
        Core.Card.BootLogStage.UBootHalt => T(
            "U-Boot halted before starting Linux (for example low battery or failed load) and saved hardware diagnostics to uboot.log.",
            "U-Boot 在进入 Linux 前提前停机（如低电量或加载失败），停机前已写出完整 uboot.log 硬件指纹。",
            "U-Boot が Linux 起動前に停止しました（バッテリー低下や読み込み失敗など）。停止前にハードウェア診断を uboot.log に記録しています。",
            "U-Boot 在進入 Linux 前提前停機（如低電量或載入失敗），停機前已寫出完整 uboot.log 硬體指紋。"),
        Core.Card.BootLogStage.UBootOnly => T(
            "U-Boot wrote hardware diagnostics to uboot.log, but gizlet.log is missing (Linux stopped early). Share the folder or summary, or restore default clocks if customized.",
            "U-Boot 已写入完整硬件指纹，但尚未生成 gizlet.log（停在 Linux 早期）。可直接打开目录发文件、复制摘要；如调过频率可一键恢复默认。",
            "U-Boot は uboot.log を書き込みましたが、gizlet.log がありません（Linux 起動初期で停止）。フォルダーや要約を共有するか、周波数を変更した場合はデフォルトへ戻してください。",
            "U-Boot 已寫入完整硬體指紋，但尚未產生 gizlet.log（停在 Linux 早期）。可直接開啟目錄傳檔案、複製摘要；如調整過頻率可一鍵恢復預設。"),
        Core.Card.BootLogStage.LinuxBooted => T(
            "Boot and diagnostic logs were found. Open files locally, show the folder in Explorer, copy the redacted summary, or export a .zip bundle.",
            "已读到这张卡的启动与运行诊断日志。可本地打开查看、打开目录拖文件、一键复制摘要或导出自动脱敏的 .zip 日志包。",
            "起動ログと診断ログが揃っています。ファイルを直接開く、フォルダーを表示、要約をコピー、または .zip で書き出せます。",
            "已讀到這張卡的啟動與運行診斷日誌。可本機開啟檢視、開啟目錄拖曳檔案、一鍵複製摘要或匯出自動去敏的 .zip 日誌包。"),
        _ => T(
            "Stock system card (strictly read-only — nothing is written to the card). Open the folder to inspect DTBs or copy the parsed summary below.",
            "原厂系统卡（绝对只读，不写入任何字节）。可直接打开目录查看原厂 DTB，或直接复制下方解析摘要。",
            "純正システムカード（完全読み取り専用・カードへは一切書き込みません）。フォルダーを開いて DTB を確認するか、下の解析要約をコピーしてください。",
            "原廠系統卡（絕對唯讀，不寫入任何位元組）。可直接開啟目錄檢視原廠 DTB，或直接複製下方解析摘要。"),
    };
    public static string BootLogFileKindLabel(Core.Card.BootLogFileKind kind) => kind switch
    {
        Core.Card.BootLogFileKind.UBootLog => T("U-Boot hardware fingerprint", "U-Boot 硬件指纹", "U-Boot ハードウェア情報", "U-Boot 硬體指紋"),
        Core.Card.BootLogFileKind.LinuxLog => T("Linux boot log", "Linux 启动日志", "Linux 起動ログ", "Linux 啟動日誌"),
        Core.Card.BootLogFileKind.LinuxLateLog => T("15s post-boot log", "开机 15s 外设/服务日志", "起動 15 秒後のデバイス・サービスログ", "開機 15s 周邊／服務日誌"),
        Core.Card.BootLogFileKind.LinuxShutdownLog => T("Shutdown runtime & network log", "关机运行与网络日志", "シャットダウン時の動作・ネットワークログ", "關機運行與網路日誌"),
        Core.Card.BootLogFileKind.EmmcDtb => T("Onboard eMMC stock DTB", "板载 eMMC 原厂 DTB", "内蔵 eMMC 純正 DTB", "板載 eMMC 原廠 DTB"),
        Core.Card.BootLogFileKind.EmmcBootConfig => T("Onboard eMMC boot config", "板载 eMMC 引导配置", "内蔵 eMMC 起動設定", "板載 eMMC 開機設定"),
        Core.Card.BootLogFileKind.OtherLog => T("Additional diagnostic log", "扩展诊断日志", "追加の診断ログ", "擴充診斷日誌"),
        Core.Card.BootLogFileKind.DiagnosticSnapshot => T("Diagnostic snapshot", "硬件诊断快照", "ハードウェア診断スナップショット", "硬體診斷快照"),
        Core.Card.BootLogFileKind.StockDtb => T("Stock device tree (read-only)", "原厂设备树（只读）", "純正デバイスツリー（読み取り専用）", "原廠裝置樹（唯讀）"),
        _ => T("Stock boot config (read-only)", "原厂引导配置（只读）", "純正起動設定（読み取り専用）", "原廠開機設定（唯讀）"),
    };

    // Developer → My Gizlets and the gizlet.io account.
    public static string Publish => T("My Gizlets", "我的 Gizlets", "マイ Gizlets", "我的 Gizlets");
    public static string SearchProjects => T("Search by project or repository", "搜索项目名称或仓库", "プロジェクト名やリポジトリで検索", "搜尋專案名稱或儲存庫");
    public static string ClearSearch => T("Clear search", "清空搜索", "検索をクリア", "清除搜尋");
    public static string RecentBuild => T("Latest build", "最近构建", "最新ビルド", "最近建置");
    public static string Updated => T("Updated", "更新时间", "更新日", "更新時間");
    public static string UploadBuild => T("Upload new build", "上传新构建", "新しいビルドをアップロード", "上傳新建置");
    public static string UploadCompact => T("Upload", "上传", "アップロード", "上傳");
    public static string UploadDev => T("Upload dev build", "上传开发版", "開発版をアップロード", "上傳開發版");
    public static string ViewProgress => T("View progress", "查看进度", "進行状況を表示", "檢視進度");
    public static string EstimatedTag => T("Estimated dev tag", "预计开发版标签", "開発版のタグ（予定）", "預計開發版標籤");
    public static string AssignedOnUpload => T("Assigned on upload", "上传时分配", "アップロード時に決定", "上傳時分配");
    public static string StableUnchanged => T("The server assigns the final number. Uploading leaves the stable release unchanged.",
        "最终编号由服务器分配。上传不会更改稳定版。", "番号はサーバーが決定します。アップロードしても安定版は変わりません。", "最終編號由伺服器分配。上傳不會更改穩定版。");
    public static string TargetsAndFiles => T("Build targets and files", "编译目标和文件", "ビルド対象とファイル", "編譯目標與檔案");
    public static string PlatformProgress => T("Progress by platform", "各平台进度", "プラットフォーム別の進行状況", "各平台進度");
    public static string ReuseFile => T("Reuse from Store", "复用商店文件", "ストアのファイルを再利用", "重用商店檔案");
    public static string SharedAssetsLabel => T("Shared asset packs (.gzla)", "共享资源包（.gzla）", "共有アセットパック（.gzla）", "共享資源包（.gzla）");
    public static string ReuseAsset => T("Reuse previous (0 B)", "复用上一版（0 B）", "前回を再利用（0 B）", "重用上一版（0 B）");
    public static string ReuseAssetCheck => T("Reuse previous release's asset pack (skip uploading .gzla)",
        "复用上一版本的资源包（跳过上传 .gzla）",
        "前回リリースのアセットパックを再利用（.gzla のアップロードを省略）",
        "重用上一版本的資源包（略過上傳 .gzla）");
    public static string AssetMountRoot => T("app root", "应用根目录", "アプリのルート", "應用程式根目錄");
    public static string AssetLocalNotUploaded => T("Not uploaded (local lookup)", "不上传（本地查找）", "アップロード対象外（ローカル検出）", "不上傳（本機尋找）");

    // Schema 5 local assets, manual scanner, and optional hosted DLCs.
    public static string LocalAssetsTitle => T("Local assets & storage", "本地游戏资源与存储", "ローカルアセットとストレージ", "本機遊戲資源與儲存空間");
    public static string LocalAssetsHelp => T(
        "Scan Steam libraries, removable TF cards, and custom folders on demand to match local game data and ROMs. Scanning only runs when you click the button — never automatically.",
        "按需手动扫描 Steam 库、读卡器中的原厂 TF 卡与自定义目录以匹配本地游戏数据与 ROM。仅在你点击按钮时扫描，绝不自动扫盘。",
        "Steam ライブラリ、リムーバブル TF カード、カスタムフォルダーを手動でスキャンしてローカルのゲームデータや ROM を検出します。ボタンを押したときだけ実行され、自動スキャンは行いません。",
        "按需手動掃描 Steam 庫、讀卡機中的原廠 TF 卡與自訂資料夾以匹配本機遊戲資料與 ROM。僅在你點擊按鈕時掃描，絕不自動掃碟。");
    public static string ScanLocalAssets => T("Scan Disk / Steam / TF Card", "扫描硬盘 / Steam / TF 卡", "ディスク / Steam / TF カードをスキャン", "掃描磁碟 / Steam / TF 卡");
    public static string ScanningLocalAssets => T("Scanning folders…", "正在扫描目录…", "フォルダーをスキャン中…", "正在掃描資料夾…");
    public static string ScanLocalAssetsProgress(int files, int matches) => T(
        $"Scanning… {files} files checked, {matches} matches found",
        $"正在扫描… 已检查 {files} 个文件，命中 {matches} 项",
        $"スキャン中… {files} 件確認、{matches} 件一致",
        $"正在掃描… 已檢查 {files} 個檔案，命中 {matches} 項");
    public static string ScanLocalAssetsSummary(int volumes, int files, int matches) => T(
        $"Last scan: {volumes} volume(s), {files} files checked, {matches} match(es) cached.",
        $"上次扫描：{volumes} 个卷，检查 {files} 个文件，缓存 {matches} 项匹配。",
        $"前回のスキャン：{volumes} ボリューム、{files} ファイル確認、{matches} 件をキャッシュ済み。",
        $"上次掃描：{volumes} 個磁碟區，檢查 {files} 個檔案，快取 {matches} 項匹配。");
    public static string ScanRootsLabel => T("Custom scan folders", "自定义扫描目录", "カスタムスキャンフォルダー", "自訂掃描資料夾");
    public static string ScanRootsDefaultHint => T(
        "Steam libraries and ready removable drives (TF cards) are included automatically when you scan.",
        "点击扫描时会自动包含 Steam 游戏库与已挂载的可移动磁盘（原厂 TF 卡）。",
        "スキャン時には Steam ライブラリと接続済みのリムーバブルドライブ（TF カード）も自動的に対象になります。",
        "點擊掃描時會自動包含 Steam 遊戲庫與已掛載的可移除磁碟（原廠 TF 卡）。");
    public static string AddScanFolder => T("Add folder…", "添加目录…", "フォルダーを追加…", "新增資料夾…");
    public static string NoCustomScanFolders => T("No custom folders added yet.", "尚未添加自定义目录。", "カスタムフォルダーはまだありません。", "尚未新增自訂資料夾。");
    public static string MatchedUninstalledAssetsLabel => T(
        "Matched games available in the Store",
        "已匹配到本地资源（可前往商店安装）",
        "ストアからインストール可能な一致済みゲーム",
        "已匹配到本機資源（可前往商店安裝）");
    public static string InstallFromStore => T("Install from Store", "前往商店安装", "ストアからインストール", "前往商店安裝");

    public static string AssetsAndExpansions => T("Assets & Expansions", "资源与扩展包", "アセットと拡張パック", "資源與擴充包");
    public static string ManageAssets => T("Assets & Expansions…", "资源与扩展包…", "アセットと拡張パック…", "資源與擴充包…");
    public static string AssetStatusHosted => T("Hosted", "已安装", "インストール済み", "已安裝");
    public static string AssetStatusAuto => T("Auto", "自动匹配", "自動検出", "自動匹配");
    public static string AssetStatusManual => T("Manual", "手动绑定", "手動指定", "手動綁定");
    public static string AssetStatusUnpacked => T("Unpacked", "已导入", "インポート済み", "已匯入");
    public static string AssetStatusOffline => T("Offline", "离线", "オフライン", "離線");
    public static string AssetStatusMissing => T("Missing", "缺失", "未設定", "缺少");
    public static string AssetRequiredBadge => T("Required", "必需", "必須", "必需");
    public static string AssetOptionalBadge => T("Optional", "可选", "任意", "可選");
    public static string DownloadDlc => T("Download DLC", "下载扩展包", "DLC をダウンロード", "下載擴充包");
    public static string UninstallDlc => T("Uninstall DLC", "卸载扩展包", "DLC を削除", "解除安裝擴充包");
    public static string PickFolder => T("Pick folder…", "选择目录…", "フォルダーを選択…", "選擇資料夾…");
    public static string PickFile => T("Pick file…", "选择文件…", "ファイルを選択…", "選擇檔案…");
    public static string ImportArchive => T("Import .zip / .gzla…", "导入 .zip / .gzla…", ".zip / .gzla をインポート…", "匯入 .zip / .gzla…");
    public static string UnbindAsset => T("Unbind", "解绑", "解除", "解除綁定");
    public static string AssetNeedsAttention => T("Assets needed", "缺少资源", "アセット必要", "缺少資源");
    public static string RequiresLocalAssetsNotice => T(
        "This app requires local game assets (from your disk, Steam library, or TF card). No copyrighted game files are downloaded from the Store.",
        "此应用需要本地游戏资源（来自硬盘、Steam 库或原厂 TF 卡），商店不会分发原版游戏数据。",
        "このアプリにはローカルのゲームアセット（ディスク、Steam ライブラリ、TF カードなど）が必要です。ストアからは配信されません。",
        "此應用需要本機遊戲資源（來自磁碟、Steam 庫或原廠 TF 卡），商店不會分發原版遊戲資料。");
    public static string ConfirmRemoveDlcTitle(string title) => T(
        $"Uninstall “{title}”?", $"卸载「{title}」？", $"「{title}」を削除しますか？", $"解除安裝「{title}」？");
    public static string ConfirmRemoveDlcBody => T(
        "Only this optional expansion pack's files are removed. The base app and all saves are kept.",
        "仅删除此可选扩展包的文件，应用本体和所有存档都会保留。",
        "この任意拡張パックのファイルのみが削除されます。本体とセーブデータは保持されます。",
        "僅刪除此可選擴充包的檔案，應用本體與所有存檔都會保留。");
    public static string SelectOptionalDlcsTitle(string appName) => T(
        $"Optional expansions for {appName}", $"{appName} 的可选扩展包", $"{appName} の任意拡張パック", $"{appName} 的可選擴充包");
    public static string SelectOptionalDlcsBody => T(
        "Choose which hosted optional expansions to include in this transfer.",
        "选择要一并传输的托管可选扩展包。",
        "この転送に含めるホスト型任意拡張パックを選択してください。",
        "選擇要一併傳輸的託管可選擴充包。");
    public static string LocalAssetsNotCopiedNote => T(
        "Local disk asset folders are never copied across devices; bind them directly on the handheld.",
        "本地硬盘资源目录绝不会跨设备拷贝；请在掌机端插卡或本地绑定。",
        "ローカルディスクのアセットフォルダーはデバイス間でコピーされません。携帯機側で直接指定してください。",
        "本機磁碟資源資料夾絕不會跨裝置複製；請在掌機端插卡或本機綁定。");
    public static string OptionalDlcsLabel => T("Optional expansions", "可选扩展包", "任意拡張パック", "可選擴充包");
    public static string InstalledDlcsCount(int count) => T(
        $"{count} DLC(s)", $"{count} 个扩展包", $"DLC {count} 件", $"{count} 個擴充包");
    public static string Continue => T("Continue", "继续", "続行", "繼續");
    public static string UploadAssetsSummary(int local, int reused) => (local, reused) switch
    {
        (> 0, > 0) => T($"Shared assets: {local} to upload, {reused} reused (0 B)",
            $"共享资源包：{local} 个需上传，{reused} 个复用（0 B）",
            $"共有アセット：{local} 個をアップロード、{reused} 個を再利用（0 B）",
            $"共享資源包：{local} 個需上傳，{reused} 個重用（0 B）"),
        (> 0, 0) => T($"Shared assets: {local} to upload",
            $"共享资源包：{local} 个需上传",
            $"共有アセット：{local} 個をアップロード",
            $"共享資源包：{local} 個需上傳"),
        _ => T($"Shared assets: {reused} reused from previous release (0 B)",
            $"共享资源包：{reused} 个全部复用上一版本（0 B）",
            $"共有アセット：{reused} 個すべて前回リリースから再利用（0 B）",
            $"共享資源包：{reused} 個全部重用上一版本（0 B）"),
    };
    public static string MissingAssetPack(string assets) => T($"Missing shared asset packs: {assets}. Build the .gzla files in dist, then choose Scan again.",
        $"缺少共享资源包：{assets}。请先打包生成 .gzla 文件并放入 dist 目录，再点「重新扫描」。",
        $"共有アセットパックが見つかりません：{assets}。.gzla ファイルを作成して dist に入れ、「再スキャン」を選んでください。",
        $"缺少共享資源包：{assets}。請先打包產生 .gzla 檔案並放入 dist 目錄，再點「重新掃描」。");
    public static string SetStableAssetGc => T("Shared asset packs only referenced by superseded releases will be garbage-collected automatically.",
        "不再被当前稳定版或最新开发版引用的旧共享资源包会自动回收。",
        "置き換えられたリリースからのみ参照される共有アセットパックは自動的に回収されます。",
        "不再被目前穩定版或最新開發版參照的舊共享資源包會自動回收。");
    public static string CardInboxUpgradeRequired => T("This change uses shared asset packages (.gzla) that require a newer Gizlet OS on this card. Update the card's system first.",
        "本次变更包含共享资源包（.gzla），需要这张卡上的质子 OS 更新到支持 Inbox v2 的版本。请先更新卡片系统。",
        "この変更には共有アセットパック（.gzla）が含まれており、カード上の Gizlet OS の更新が必要です。先にカードのシステムを更新してください。",
        "本次變更包含共享資源包（.gzla），需要這張卡上的質子 OS 更新至支援 Inbox v2 的版本。請先更新卡片系統。");
    public static string WrongProject => T("Can't manage this project. Refresh the list and check the account.", "无法管理此项目。请刷新列表并核对账号。",
        "このプロジェクトを管理できません。一覧を更新してアカウントを確認してください。", "無法管理這個專案。請重新整理清單並確認帳號。");
    public static string RepoMismatch(string source, string target) => T($"This folder belongs to {source}. Choose the project folder for {target}.",
        $"此文件夹属于 {source}。请选择 {target} 的项目文件夹。", $"このフォルダーは {source} 用です。{target} のプロジェクトフォルダーを選んでください。", $"此資料夾屬於 {source}。請選擇 {target} 的專案資料夾。");
    public static string NoDeclaredPackages => T("Add a [[packages]] entry to gizlet.toml, build the .gzl package and scan again.",
        "在 gizlet.toml 中添加 [[packages]]，打包生成 .gzl 后重新扫描。", "gizlet.toml に [[packages]] を追加し、.gzl を作成して再スキャンしてください。", "在 gizlet.toml 中加入 [[packages]]，打包產生 .gzl 後重新掃描。");
    public static string GizletAccount => T("gizlet.io account", "gizlet.io 账号", "gizlet.io アカウント", "gizlet.io 帳號");
    public static string SignInGizlet => T("Sign in to gizlet.io", "登录 gizlet.io", "gizlet.io にサインイン", "登入 gizlet.io");
    public static string SignOut => T("Sign out", "退出", "サインアウト", "登出");
    public static string NotSignedIn => T("Not signed in", "未登录", "未サインイン", "未登入");
    public static string SignedInAs(string name) => T($"Signed in as {name}", $"已登录 {name}", $"{name} としてサインイン中", $"已登入 {name}");
    public static string AccountHelp => T("Sign in to manage your hosted and GitHub gizlets from My Gizlets. You sign in in the browser; the Launcher never sees your password.",
        "登录后可以在「我的 Gizlets」页管理你的托管与 GitHub 作品。登录在浏览器里完成，启动器不会看到你的密码。",
        "サインインすると、「マイ Gizlets」ページからホスト型・GitHub 連携の gizlet を管理できます。サインインはブラウザーで行い、ランチャーがパスワードを見ることはありません。",
        "登入後可以在「我的 Gizlets」頁管理你的託管與 GitHub 作品。登入在瀏覽器裡完成，啟動器不會看到你的密碼。");
    public static string SignInTitle => T("Sign in to gizlet.io to manage your gizlets", "登录 gizlet.io 管理我的作品", "マイ作品を管理するには gizlet.io にサインインしてください", "登入 gizlet.io 管理我的作品");
    public static string SignInBody => T("Manage hosted and GitHub gizlets, upload builds, switch stable releases, and edit Gizlet IDs. You sign in in the browser; the Launcher never sees your password.",
        "统一管理托管与 GitHub 作品，上传 build、切换稳定版并编辑 Gizlet ID。登录在浏览器里完成，启动器不会看到你的密码。",
        "ホスト型と GitHub 連携の gizlet をまとめて管理し、ビルドのアップロード、安定版の切り替え、Gizlet ID の編集ができます。サインインはブラウザーで行い、ランチャーがパスワードを見ることはありません。",
        "統一管理託管與 GitHub 作品，上傳 build、切換穩定版並編輯 Gizlet ID。登入在瀏覽器裡完成，啟動器不會看到你的密碼。");
    public static string ConfirmCodeTitle => T("Confirm this code in the browser", "在浏览器里确认这个代码", "ブラウザーでこのコードを確認してください", "在瀏覽器裡確認這個代碼");
    public static string ConfirmCodeBody(string page) => T($"The browser opened {page}. If the code matches, choose Allow.", $"浏览器已经打开 {page}。代码一致就点「允许」。",
        $"ブラウザーで {page} を開きました。コードが一致したら「許可」を選んでください。", $"瀏覽器已經開啟 {page}。代碼一致就點「允許」。");
    public static string WaitingForConfirm => T("Waiting for confirmation…", "等待确认…", "確認を待っています…", "等待確認…");
    public static string OpenBrowserAgain => T("Open the browser again", "重新打开浏览器", "ブラウザーをもう一度開く", "重新開啟瀏覽器");
    public static string SignedIn(string name) => T($"Signed in as {name}.", $"已登录 {name}。", $"{name} としてサインインしました。", $"已登入 {name}。");
    public static string SignInDenied => T("The sign-in was refused in the browser.", "登录在浏览器里被拒绝了。", "ブラウザーでサインインが拒否されました。", "登入在瀏覽器裡被拒絕了。");
    public static string SignInCodeExpired => T("The code expired before it was confirmed. Sign in again.", "代码在确认前过期了，请重新登录。", "確認される前にコードの有効期限が切れました。もう一度サインインしてください。", "代碼在確認前過期了，請重新登入。");
    public static string SessionExpired => T("Your gizlet.io sign-in is no longer valid. Sign in again.", "gizlet.io 的登录已失效，请重新登录。", "gizlet.io のサインインが無効になりました。もう一度サインインしてください。", "gizlet.io 的登入已失效，請重新登入。");
    public static string TokenNotSaved(string why) => T($"The sign-in could not be kept on this PC: {why}", $"无法在这台电脑上保存登录：{why}", $"この PC にサインインを保存できませんでした：{why}", $"無法在這台電腦上保存登入：{why}");

    public static string NoHostedTitle => T("No gizlets yet", "还没有作品", "gizlet はまだありません", "還沒有作品");
    public static string NoHostedBody => T("Create a hosted gizlet right from a local project folder, or link your GitHub account on gizlet.io to manage GitHub-published gizlets here.",
        "可以直接从本地项目文件夹新建托管作品，或在 gizlet.io 绑定 GitHub 账号后在这里统一管理 GitHub 作品。",
        "ローカルのプロジェクトフォルダーからホスト型 gizlet を作成するか、gizlet.io で GitHub を連携して GitHub 公開作品もここで管理できます。",
        "可以直接從本機專案資料夾新增託管作品，或在 gizlet.io 綁定 GitHub 帳號後在這裡統一管理 GitHub 作品。");
    public static string GizletSourceBadge(bool isHosted, bool hasBoundGithub) => isHosted
        ? (hasBoundGithub ? T("Hosted · GitHub", "托管 · GitHub", "ホスト · GitHub", "託管 · GitHub") : T("Hosted", "托管", "ホスト", "託管"))
        : "GitHub";
    public static string GizletTypeBadge(string? gizletKind, string? category, string? effectivePlatform, IReadOnlyList<string>? subcategories = null)
    {
        if (string.Equals(gizletKind, "runtime", StringComparison.OrdinalIgnoreCase)) return RuntimeKind;
        if (string.Equals(gizletKind, "service", StringComparison.OrdinalIgnoreCase)) return Service;
        if (subcategories?.Contains(StoreSubcategories.Installer, StringComparer.OrdinalIgnoreCase) == true)
            return Subcategory(StoreSubcategories.Installer);
        if (effectivePlatform is { Length: > 0 })
        {
            return string.Equals(effectivePlatform, StoreGamePlatforms.Native, StringComparison.OrdinalIgnoreCase)
                ? (string.Equals(category, "game", StringComparison.OrdinalIgnoreCase) ? Game : App)
                : GamePlatform(effectivePlatform);
        }
        if (string.Equals(category, "game", StringComparison.OrdinalIgnoreCase)) return Game;
        if (string.Equals(gizletKind, "app", StringComparison.OrdinalIgnoreCase) || string.Equals(category, "app", StringComparison.OrdinalIgnoreCase)) return App;
        return "";
    }
    public static string TypeConfigTitle(bool isRuntime, bool isService) => isRuntime
        ? T("Runtime configuration", "运行时配置", "ランタイム構成", "執行時期設定")
        : isService
            ? T("Service configuration", "服务配置", "サービス構成", "服務設定")
            : T("Platform & runtime configuration", "平台与运行时配置", "プラットフォームとランタイム構成", "平台與執行時期設定");
    public static string MountNamesLabel => T("Mount names", "挂载名", "マウント名", "掛載名稱");
    public static string RootfsLabel => T("Rootfs", "根文件系统", "ルート FS", "根檔案系統");
    public static string RunnerLabel => T("Runner", "运行器", "ランナー", "執行器");
    public static string RuntimesLabel => T("Runtimes", "运行时", "ランタイム", "執行時期");
    public static string PayloadLabel => T("Payload", "载荷", "ペイロード", "載荷");
    public static string ArgsLabel => T("Launch args", "启动参数", "起動引数", "啟動參數");
    public static string RuntimeCatalogHiddenNote => T(
        "Shared runtimes stay hidden from public Store browsing and are installed automatically when a game depends on them.",
        "共享运行时不会出现在公开商店列表中，当游戏依赖它时会自动随游戏一起安装。",
        "共有ランタイムは公開ストアの一覧には表示されず、依存するゲームをインストールするときに自動で入ります。",
        "共享執行時期不會出現在公開商店清單中，當遊戲依賴它時會自動隨遊戲一起安裝。");
    public static string NewGizlet => T("New Gizlet", "新建 Gizlet", "新しい Gizlet", "新增 Gizlet");
    public static string VisibilityNoBuild => T("No installable build yet", "还没有可安装的 build", "インストールできるビルドはまだありません", "還沒有可安裝的 build");
    public static string VisibilityAwaiting => T("Published, awaiting editorial listing", "已发布，等待编辑上架", "公開済み・編集部の掲載待ち", "已發佈，等待編輯上架");
    public static string VisibilityPublished => T("Published", "已发布", "公開済み", "已發佈");
    public static string VisibilityListed => T("Listed in the Store", "已上架", "ストアに掲載中", "已上架");
    public static string OpenPage => T("Open page", "打开页面", "ページを開く", "開啟頁面");
    public static string CopyShortLink => T("Copy short link", "复制短链", "短縮リンクをコピー", "複製短鏈");
    public static string CopyInstallLink => T("Copy install link", "复制安装链接", "インストールリンクをコピー", "複製安裝連結");
    public static string Copied => T("Copied.", "已复制。", "コピーしました。", "已複製。");
    public static string Copy => T("Copy", "复制", "コピー", "複製");
    public static string TabBuilds => T("Builds", "构建记录", "ビルド", "建置記錄");
    public static string TabGithub => T("GitHub repository", "GitHub 仓库", "GitHub リポジトリ", "GitHub 倉庫");

    // Upload dialog and build history.
    public static string ProjectFolderLabel => T("Project folder", "项目文件夹", "プロジェクトフォルダー", "專案資料夾");
    public static string Rescan => T("Scan again", "重新扫描", "再スキャン", "重新掃描");
    public static string ChangeFolder => T("Change folder…", "换文件夹…", "フォルダーを変更…", "換資料夾…");
    public static string ChooseProjectFolder => T("Choose project folder…", "选择项目文件夹…", "プロジェクトフォルダーを選択…", "選擇專案資料夾…");
    public static string ChooseFolderHelp => T("Choose the folder containing gizlet.toml. This PC will remember it for this project and scan it when you open Upload.",
        "选择包含 gizlet.toml 的文件夹。这台电脑会为该项目记住它，下次打开上传窗口时再扫描。",
        "gizlet.toml があるフォルダーを選んでください。この PC でプロジェクトごとに記憶し、アップロードを開いたときにスキャンします。",
        "選擇包含 gizlet.toml 的資料夾。這台電腦會為這個專案記住它，下次開啟上傳視窗時再掃描。");
    public static string Scanning => T("Scanning…", "正在扫描…", "スキャン中…", "正在掃描…");
    public static string Platform(string platform) => platform switch
    {
        "gizlet-os" => T("Gizlet OS", "质子 OS", "Gizlet OS", "質子 OS"),
        "windows" => "Windows",
        "macos" => "macOS",
        "web" => T("Web", "网页", "Web", "網頁"),
        _ => platform,
    };
    public static string PackageNotFound => T("Not found", "没找到", "見つかりません", "沒找到");
    public static string UploadWhat(int packages, int files, int reused, string size) => reused > 0
        ? T($"{packages} {(packages == 1 ? "package" : "packages")}, {files} local and {reused} reused store {(files + reused == 1 ? "file" : "files")}, {size}; only what gizlet.io does not have yet is sent",
            $"{packages} 个包、{files} 个本地商店文件（复用 {reused} 个），共 {size}；只传服务器上还没有的",
            $"パッケージ {packages} 個、ローカルのストア用ファイル {files} 個（再利用 {reused} 個）、合計 {size}。サーバーにまだないものだけを送信します",
            $"{packages} 個包、{files} 個本機商店檔案（重用 {reused} 個），共 {size}；只傳伺服器上還沒有的")
        : T($"{packages} {(packages == 1 ? "package" : "packages")} and {files} store {(files == 1 ? "file" : "files")}, {size}; only what gizlet.io does not have yet is sent",
            $"{packages} 个包和 {files} 个商店文件，共 {size}；只传服务器上还没有的",
            $"パッケージ {packages} 個とストア用ファイル {files} 個、合計 {size}。サーバーにまだないものだけを送信します",
            $"{packages} 個包和 {files} 個商店檔案，共 {size}；只傳伺服器上還沒有的");
    public static string PatchingBuild(int build) => T($"Preparing build #{build}…", $"正在准备 build #{build}…", $"ビルド #{build} を準備中…", $"正在準備 build #{build}…");
    public static string UploadingBuild(int? build, string sent, string total) => build is { } n
        ? T($"Uploading build #{n}: {sent} / {total}", $"上传 build #{n}：{sent} / {total}", $"ビルド #{n} をアップロード中：{sent} / {total}", $"上傳 build #{n}：{sent} / {total}")
        : T("Opening a build…", "正在开始一个 build…", "ビルドを準備中…", "正在開始一個 build…");
    public static string SubmittingBuild(int build) => T($"Submitting build #{build}…", $"正在提交 build #{build}…", $"ビルド #{build} を送信中…", $"正在提交 build #{build}…");
    public static string KeepsUploading => T("Closing the window does not stop the upload.", "关掉窗口也会继续上传。", "ウィンドウを閉じてもアップロードは続きます。", "關掉視窗也會繼續上傳。");
    public static string UploadInterrupted => T("The upload was interrupted; what was sent is kept for 24 hours. It goes on by itself when the network is back.",
        "上传中断了，已传的部分保留 24 小时。网络恢复后自动继续。",
        "アップロードが中断されました。送信済みの部分は 24 時間保持されます。ネットワークが戻ると自動的に再開します。",
        "上傳中斷了，已傳的部分保留 24 小時。網路恢復後自動繼續。");
    public static string ContinueUpload => T("Continue upload", "继续上传", "アップロードを再開", "繼續上傳");
    public static string StopUpload => T("Stop upload", "停止上传", "アップロードを中止", "停止上傳");
    public static string SameAsBuild(int build) => T($"Same as build #{build}. Package again, then choose Scan again: only what changed is uploaded.",
        $"和 build #{build} 相同。重新打包后点「重新扫描」，只上传有变化的文件。",
        $"ビルド #{build} と同じです。パッケージを作り直してから「再スキャン」を選ぶと、変わったファイルだけがアップロードされます。",
        $"和 build #{build} 相同。重新打包後點「重新掃描」，只上傳有變化的檔案。");
    public static string SameAsFailedBuild(int build) => T($"Build #{build} did not pass its checks. Fix it, package again, then choose Scan again.",
        $"build #{build} 没通过检查。修好后重新打包，再点「重新扫描」。",
        $"ビルド #{build} はチェックに通りませんでした。直してパッケージを作り直し、「再スキャン」を選んでください。",
        $"build #{build} 沒通過檢查。修好後重新打包，再點「重新掃描」。");
    public static string MissingPackage(string platform) => T($"Missing packages for {platform}. Build the .gzl files in dist, then choose Scan again.",
        $"缺少 {platform} 安装包。请先打包生成 .gzl 文件并放入 dist 目录，再点「重新扫描」。",
        $"{platform} 用パッケージがありません。.gzl ファイルを作成して dist に入れ、「再スキャン」を選んでください。",
        $"缺少 {platform} 安裝包。請先打包產生 .gzl 檔案並放入 dist 目錄，再點「重新掃描」。");
    public static string MissingStoreFile(string path) => T($"Restore {path} or update gizlet.toml, then scan again.", $"缺少 {path}。请补齐文件或修改 gizlet.toml 后重新扫描。",
        $"{path} を復元するか gizlet.toml を更新して再スキャンしてください。", $"缺少 {path}。請補齊檔案或修改 gizlet.toml 後重新掃描。");
    public static string IdMismatch(string tomlId, string name, string id) => T($"This folder declares {tomlId}. Choose the folder for {name} ({id}).", $"此文件夹中的项目 ID 是 {tomlId}。请选择 {name}（{id}）的文件夹。",
        $"このフォルダーの ID は {tomlId} です。{name}（{id}）のフォルダーを選んでください。", $"此資料夾中的專案 ID 是 {tomlId}。請選擇 {name}（{id}）的資料夾。");
    public static string NoToml(string folder) => T(
        $"{folder} has no gizlet.toml. Choose the project root folder containing gizlet.toml.",
        $"{folder} 里没有 gizlet.toml。请选择包含 gizlet.toml 的项目根目录。",
        $"{folder} に gizlet.toml がありません。gizlet.toml を含むプロジェクトのルートフォルダーを選んでください。",
        $"{folder} 裡沒有 gizlet.toml。請選擇包含 gizlet.toml 的專案根目錄。");
    public static string BadToml(string? message) => T($"gizlet.toml is not valid: {message}", $"gizlet.toml 无效：{message}", $"gizlet.toml が無効です：{message}", $"gizlet.toml 無效：{message}");

    public static string AllBuilds => T("Builds & releases", "构建与版本", "ビルドとリリース", "建置與版本");
    public static string AllBuildsHelp => T("Any ready release can be set as stable instantly, or rolled back to the previous stable.",
        "任何已就绪的版本都可以即时设为稳定版，也可以随时回滚到上一个稳定版。",
        "準備完了のリリースは即座に安定版へ切り替えたり、前の安定版へロールバックしたりできます。",
        "任何已就緒的版本都可以即時設為穩定版，也可以隨時回滾到上一個穩定版。");
    public static string NoBuildsYet => T("Your first build shows up here once it is uploaded.", "上传第一个 build 后显示在这里。", "最初のビルドをアップロードするとここに表示されます。", "上傳第一個 build 後顯示在這裡。");
    public static string Role(string role) => role switch
    {
        "latest" => T("Newest dev build", "最新开发版", "最新の開発版", "最新開發版"),
        "spare" => T("Previous dev build", "上一开发版", "前の開発版", "上一開發版"),
        "stable" => T("Current stable", "当前稳定版", "現在の安定版", "目前穩定版"),
        "previous_stable" => T("Previous stable", "上一个稳定版", "以前の安定版", "上一個穩定版"),
        "failed" => T("Failed its checks", "没通过检查", "チェック不合格", "沒通過檢查"),
        "history" => T("Past release", "历史版本", "過去のリリース", "歷史版本"),
        "uploading" => T("Uploading", "上传中", "アップロード中", "上傳中"),
        _ => T("Checking", "检查中", "チェック中", "檢查中"),
    };
    public static string SetAsStable => T("Set as stable", "设为稳定版", "安定版に設定", "設為穩定版");
    public static string RollBackToStable => T("Roll back to stable", "回滚为稳定版", "安定版にロールバック", "回滾為穩定版");
    public static string SetStableTitle(string tag) => T($"Set {tag} as stable?", $"将 {tag} 设为稳定版？", $"{tag} を安定版に設定しますか？", $"將 {tag} 設為穩定版？");
    public static string SetStableBody(string tag, string? current) => current is { Length: > 0 }
        ? T($"The stable channel switches immediately from {current} to {tag}. No packages are rebuilt; {current} stays as the previous stable so you can roll back anytime.",
            $"stable 通道会立即从 {current} 切换到 {tag}，无需重新打包。{current} 会保留为上一个稳定版，随时可回滚。",
            $"安定版チャンネルが {current} から {tag} へ即座に切り替わります。再パッケージは不要で、{current} は前の安定版として残り、いつでもロールバックできます。",
            $"stable 通道會立即從 {current} 切換到 {tag}，無需重新打包。{current} 會保留為上一個穩定版，隨時可回滾。")
        : T($"The stable channel points immediately to {tag}. Handhelds, Macs, and PCs on the stable channel receive this release.",
            $"stable 通道会立即指向 {tag}，stable 通道上的掌机、Mac 和 Windows 会收到此版本。",
            $"安定版チャンネルが即座に {tag} を指すようになり、安定版チャンネルの携帯ゲーム機・Mac・Windows に届きます。",
            $"stable 通道會立即指向 {tag}，stable 通道上的掌機、Mac 和 Windows 會收到此版本。");
    public static string RollBackTitle(string tag) => T($"Roll back stable to {tag}?", $"将稳定版回滚至 {tag}？", $"安定版を {tag} にロールバックしますか？", $"將穩定版回滾至 {tag}？");
    public static string RollBackBody(string tag, string? current) => current is { Length: > 0 }
        ? T($"The stable channel switches immediately back from {current} to {tag}.",
            $"stable 通道会立即从 {current} 切回 {tag}。",
            $"安定版チャンネルが {current} から {tag} へ即座に戻ります。",
            $"stable 通道會立即從 {current} 切回 {tag}。")
        : T($"The stable channel switches immediately back to {tag}.",
            $"stable 通道会立即切回 {tag}。",
            $"安定版チャンネルが即座に {tag} に戻ります。",
            $"stable 通道會立即切回 {tag}。");
    public static string StableSwitched(string tag) => T($"Stable channel now points to {tag}.", $"稳定版已切换至 {tag}。", $"安定版チャンネルを {tag} に切り替えました。", $"穩定版已切換至 {tag}。");
    public static string StableRolledBack(string tag) => T($"Rolled stable back to {tag}.", $"已将稳定版回滚至 {tag}。", $"安定版を {tag} にロールバックしました。", $"已將穩定版回滾至 {tag}。");
    public static string InstallHere => T("Install on this PC", "在这台电脑上安装", "この PC にインストール", "在這台電腦上安裝");
    public static string InstalledBuild(string tag, ReleaseChannel channel) => T($"Installed {tag} on this PC. Updates follow the {Channel(channel)} channel.",
        $"已在这台电脑上安装 {tag}，后续跟随{Channel(channel)}更新。", $"この PC に {tag} をインストールしました。{Channel(channel)}チャンネルで更新します。", $"已在這台電腦上安裝 {tag}，後續跟隨{Channel(channel)}更新。");
    public static string GotIt => T("Got it", "知道了", "OK", "知道了");
    public static string BuildFailed(int? build, string tag, string? error)
    {
        var label = build is { } n ? $"#{n}" : tag;
        return T($"Build {label} did not pass its checks: {error ?? "see its page"}. Fix it, package again and upload; build number {label} is not used again.",
            $"build {label} 没通过检查：{error ?? "详见页面"}。修好后重新打包再上传；build 号 {label} 不会再用。",
            $"ビルド {label} はチェックに通りませんでした：{error ?? "ページを参照"}。直してパッケージを作り直し、もう一度アップロードしてください。ビルド番号 {label} は再利用されません。",
            $"build {label} 沒通過檢查：{error ?? "詳見頁面"}。修好後重新打包再上傳；build 號 {label} 不會再用。");
    }
    public static string BuildSource(string kind) => kind switch
    {
        "web" => T("Web", "网页", "Web", "網頁"),
        "macos" => T("macOS Launcher", "macOS 启动器", "macOS ランチャー", "macOS 啟動器"),
        "windows" => T("Windows Launcher", "Windows 启动器", "Windows ランチャー", "Windows 啟動器"),
        "script" => T("Script", "脚本", "スクリプト", "腳本"),
        "api-key" => T("API key", "API key", "API キー", "API key"),
        "github-actions" => "GitHub Actions",
        "github" => "GitHub Release",
        _ => kind,
    };

    public static string VersionFormat => T("Enter X.Y.Z, such as 0.4.0.", "填 X.Y.Z，比如 0.4.0。", "X.Y.Z の形で入力してください（例：0.4.0）。", "填 X.Y.Z，比如 0.4.0。");
    public static string VersionMustBeHigher(string version) => T($"It must be higher than {version}.", $"要比现在的 {version} 高。", $"現在の {version} より大きくしてください。", $"要比現在的 {version} 高。");

    public static string BuildReady(int? build, string tag)
    {
        var label = build is { } n ? $"#{n}" : tag;
        return T($"Build {label} is ready: {tag}.", $"build {label} 已就绪：{tag}。", $"ビルド {label} の準備ができました：{tag}。", $"build {label} 已就緒：{tag}。");
    }
    public static string BuildFailedShort(int? build, string tag)
    {
        var label = build is { } n ? $"#{n}" : tag;
        return T($"Build {label} did not pass its checks.", $"build {label} 没通过检查。", $"ビルド {label} はチェックに通りませんでした。", $"build {label} 沒通過檢查。");
    }
    public static string StillChecking => T("The checks have not finished after 30 minutes. Choose Refresh (F5) later to see how they ended.",
        "检查了 30 分钟还没完成。稍后按 F5 刷新，看看结果。",
        "30 分経ってもチェックが終わっていません。あとで F5 で更新して結果を確認してください。",
        "檢查了 30 分鐘還沒完成。稍後按 F5 重新整理，看看結果。");
    public static string TrayUploading(string name, int? build, double fraction) => build is { } n
        ? T($"Uploading {name} build #{n}: {fraction:P0}", $"正在上传 {name} build #{n}：{fraction:P0}", $"{name} のビルド #{n} をアップロード中：{fraction:P0}", $"正在上傳 {name} build #{n}：{fraction:P0}")
        : T($"Uploading {name}", $"正在上传 {name}", $"{name} をアップロード中", $"正在上傳 {name}");
    public static string TrayChecking(string name, string tag) => T($"Checking {name} {tag}", $"正在检查 {name} {tag}", $"{name} {tag} をチェック中", $"正在檢查 {name} {tag}");
    public static string TrayInterrupted(string name) => T($"Upload of {name} interrupted; it goes on when the network is back", $"{name} 上传中断，网络恢复后继续",
        $"{name} のアップロードが中断されました。ネットワークが戻ると再開します", $"{name} 上傳中斷，網路恢復後繼續");

    // Publish: a new hosted gizlet.
    public static string NewHostedTitle => T("New hosted gizlet", "新建托管 gizlet", "新しいホスト型 gizlet", "新增託管 gizlet");
    public static string NewHostedPick => T("Choose the project folder; the publish console reads the id, name and version from its gizlet.toml.",
        "选择项目文件夹，发布台从里面的 gizlet.toml 读出 id、名称和版本。",
        "プロジェクトフォルダーを選んでください。公開コンソールがその gizlet.toml から id、名前、バージョンを読み取ります。",
        "選擇專案資料夾，發佈台從裡面的 gizlet.toml 讀出 id、名稱和版本。");
    public static string ChangeEllipsis => T("Change…", "更换…", "変更…", "更換…");
    public static string TomlRead(string name, string id, string? version, int platforms) => T(
        $"gizlet.toml: {name} · {id} · version {version ?? "0.1.0"} · {platforms} {(platforms == 1 ? "platform" : "platforms")}",
        $"gizlet.toml：{name} · {id} · version {version ?? "0.1.0"} · {platforms} 个平台",
        $"gizlet.toml：{name} · {id} · version {version ?? "0.1.0"} · {platforms} プラットフォーム",
        $"gizlet.toml：{name} · {id} · version {version ?? "0.1.0"} · {platforms} 個平台");
    public static string Address => T("Address", "地址", "アドレス", "位址");
    public static string AddressFixed => T("The address and the id cannot be changed once it is created.", "地址和 id 建立后都不能改。", "アドレスと id は作成後に変更できません。", "位址和 id 建立後都不能改。");
    public static string SlugRule => T("Use only letters, digits and . _ -, and do not leave it empty.", "只能用字母、数字和 . _ -，不能空着。", "英数字と . _ - だけを使い、空にしないでください。", "只能用字母、數字和 . _ -，不能空著。");
    public static string WriteHosted(string key) => T($"Write hosted = \"{key}\" into gizlet.toml", $"把 hosted = \"{key}\" 写进 gizlet.toml", $"hosted = \"{key}\" を gizlet.toml に書き込む", $"把 hosted = \"{key}\" 寫進 gizlet.toml");
    public static string Create => T("Create", "建立", "作成", "建立");
    public static string Created(string key, bool wroteHosted) => wroteHosted
        ? T($"Created {key}, and wrote hosted into gizlet.toml.", $"已建立 {key}，并把 hosted 写进了 gizlet.toml。", $"{key} を作成し、gizlet.toml に hosted を書き込みました。", $"已建立 {key}，並把 hosted 寫進了 gizlet.toml。")
        : T($"Created {key}.", $"已建立 {key}。", $"{key} を作成しました。", $"已建立 {key}。");
    public static string HostedNotWritten(string key, string why) => T($"Created {key}, but gizlet.toml could not be changed ({why}). Add hosted = \"{key}\" to it yourself.",
        $"已建立 {key}，但改不了 gizlet.toml（{why}）。请自己把 hosted = \"{key}\" 加进去。",
        $"{key} を作成しましたが、gizlet.toml を変更できませんでした（{why}）。hosted = \"{key}\" を自分で追加してください。",
        $"已建立 {key}，但改不了 gizlet.toml（{why}）。請自己把 hosted = \"{key}\" 加進去。");

    // Publish: the GitHub repository tab.
    public static string GithubLead(string name) => T($"With a GitHub repository bound, {name}'s page shows its source, and GitHub Actions on the repository's default branch can upload builds too. Stable releases and versions are still made only here.",
        $"绑定一个 GitHub 仓库后，{name} 的页面显示源码地址；仓库默认分支上的 GitHub Actions 也能上传 build。发布正式版和改版本仍然只在这里做。",
        $"GitHub リポジトリを紐付けると、{name} のページにソースの場所が表示され、リポジトリのデフォルトブランチの GitHub Actions からもビルドをアップロードできます。安定版の公開とバージョンの変更は引き続きここでだけ行います。",
        $"綁定一個 GitHub 倉庫後，{name} 的頁面顯示原始碼位址；倉庫預設分支上的 GitHub Actions 也能上傳 build。發佈正式版和改版本仍然只在這裡做。");
    public static string ConnectGithub => T("Connect GitHub", "连接 GitHub", "GitHub を接続", "連接 GitHub");
    public static string SearchRepos => T("Search repositories, or type owner/repo", "搜索仓库，或者输入 owner/repo", "リポジトリを検索、または owner/repo を入力", "搜尋倉庫，或者輸入 owner/repo");
    public static string Bind => T("Bind", "绑定", "紐付け", "綁定");
    public static string InstallApp => T("Install App", "安装 App", "App をインストール", "安裝 App");
    public static string RepoVisibility(bool isPrivate) => isPrivate ? T("Private", "私有", "非公開", "私有") : T("Public", "公开", "公開", "公開");
    public static string ReposFootnote(string? login) => T($"Lists the repositories of your GitHub account {login} and its organizations. A repository can be bound to one gizlet; one already published to the Store with GitHub Actions cannot be bound.",
        $"列出你的 GitHub 账号 {login} 和所在组织的仓库。一个仓库只能绑定一个 gizlet；已经用 GitHub Actions 发布到 Store 的仓库不能绑定。",
        $"GitHub アカウント {login} とその所属組織のリポジトリを表示します。1 つのリポジトリは 1 つの gizlet にだけ紐付けられます。GitHub Actions ですでにストアに公開しているリポジトリは紐付けできません。",
        $"列出你的 GitHub 帳號 {login} 和所在組織的倉庫。一個倉庫只能綁定一個 gizlet；已經用 GitHub Actions 發佈到 Store 的倉庫不能綁定。");
    public static string NoRepos => T("No repositories found.", "没有找到仓库。", "リポジトリが見つかりません。", "沒有找到倉庫。");
    public static string RepoReason(string? reason, string? boundTo) => reason switch
    {
        "app_not_installed" => T("Install the Gizlet GitHub App on a private repository first.", "私有仓库要先安装 gizlet GitHub App。", "非公開リポジトリには先に Gizlet GitHub App をインストールしてください。", "私有倉庫要先安裝 gizlet GitHub App。"),
        "taken" => T($"Already bound to {boundTo}.", $"已经绑给了 {boundTo}。", $"すでに {boundTo} に紐付けられています。", $"已經綁給了 {boundTo}。"),
        "store_gizlet" => T("Already published to the Store with GitHub Actions; it cannot be bound.", "已经用 GitHub Actions 发布到 Store，不能绑定。", "すでに GitHub Actions でストアに公開しているため、紐付けできません。", "已經用 GitHub Actions 發佈到 Store，不能綁定。"),
        _ => T("Needs admin or maintain permission.", "需要 admin 或 maintain 权限。", "admin または maintain 権限が必要です。", "需要 admin 或 maintain 權限。"),
    };
    public static string BindTitle(string repo) => T($"Bind {repo}?", $"绑定 {repo}？", $"{repo} を紐付けますか？", $"綁定 {repo}？");
    public static string BindBody(string name, string repo) => T(
        $"• {name}'s page shows its source, github.com/{repo}.\n• GitHub Actions run by a push to the repository's default branch can upload builds, as dev builds only.\n• Anyone with write access to the repository can change its workflows, and so upload builds. Stable releases and versions are still yours alone.",
        $"• {name} 的页面显示源码地址 github.com/{repo}。\n• 这个仓库默认分支上 push 触发的 GitHub Actions 可以上传 build，只出开发版。\n• 仓库里有写权限的人都能改工作流，也就都能上传 build。发布正式版和改版本仍然只有你能做。",
        $"• {name} のページにソースの場所 github.com/{repo} が表示されます。\n• リポジトリのデフォルトブランチへの push で動く GitHub Actions がビルドをアップロードできます（開発版のみ）。\n• リポジトリに書き込み権限がある人は誰でもワークフローを変更でき、ビルドをアップロードできます。安定版の公開とバージョンの変更は引き続きあなただけが行えます。",
        $"• {name} 的頁面顯示原始碼位址 github.com/{repo}。\n• 這個倉庫預設分支上 push 觸發的 GitHub Actions 可以上傳 build，只出開發版。\n• 倉庫裡有寫入權限的人都能改工作流程，也就都能上傳 build。發佈正式版和改版本仍然只有你能做。");
    public static string BindButton(string repo) => T($"Bind {repo}", $"绑定 {repo}", $"{repo} を紐付け", $"綁定 {repo}");
    public static string Bound(string repo) => T($"Bound {repo}.", $"已绑定 {repo}。", $"{repo} を紐付けました。", $"已綁定 {repo}。");
    public static string BoundBy(string? by, string when) => T($"{by} bound it on {when} · the page shows a Source link", $"{by} 在 {when} 绑定 · 页面显示「源码」链接",
        $"{by} が {when} に紐付け · ページに「ソース」リンクを表示", $"{by} 在 {when} 綁定 · 頁面顯示「原始碼」連結");
    public static string Unbind => T("Unbind", "解除绑定", "紐付けを解除", "解除綁定");
    public static string UnbindTitle(string repo) => T($"Unbind {repo}?", $"解除和 {repo} 的绑定？", $"{repo} との紐付けを解除しますか？", $"解除和 {repo} 的綁定？");
    public static string UnbindBody => T("The page no longer shows the source, and the repository's Actions are refused when they upload. Builds already made stay, and you can bind it again later.",
        "页面上不再显示源码地址，这个仓库的 Actions 再上传会被拒绝。已有的 build 不受影响，以后可以重新绑定。",
        "ページにソースの場所が表示されなくなり、リポジトリの Actions からのアップロードは拒否されます。既存のビルドはそのままで、あとから紐付け直せます。",
        "頁面上不再顯示原始碼位址，這個倉庫的 Actions 再上傳會被拒絕。已有的 build 不受影響，以後可以重新綁定。");
    public static string Unbound(string repo) => T($"Unbound {repo}.", $"已解除和 {repo} 的绑定。", $"{repo} との紐付けを解除しました。", $"已解除和 {repo} 的綁定。");
    public static string WorkflowHelp => T("To upload a build on every push, add this job to the repository's workflow. The skill's assets/hosted-ci.yml is the whole template, packaging for all four platforms included.",
        "让推送也上传 build：在仓库的工作流里加上这个 job。skill 的 assets/hosted-ci.yml 是完整模板，包括四个平台的打包。",
        "push のたびにビルドをアップロードするには、リポジトリのワークフローにこの job を追加します。skill の assets/hosted-ci.yml が 4 プラットフォームのパッケージ作成を含む完全なテンプレートです。",
        "讓推送也上傳 build：在倉庫的工作流程裡加上這個 job。skill 的 assets/hosted-ci.yml 是完整範本，包括四個平台的打包。");
    public static string WorkflowNeedsComment => T("the job that makes the gizlet-packages artifact", "产出 gizlet-packages artifact 的 job", "gizlet-packages artifact を作る job", "產出 gizlet-packages artifact 的 job");
    public static string LastCiBuild(int? build, string tag)
    {
        var label = build is { } n ? $"build #{n}" : tag;
        return T($"Latest: {label}, from GitHub Actions.", $"最近一次：{label}，来自 GitHub Actions。", $"最新：{label}（GitHub Actions から）。", $"最近一次：{label}，來自 GitHub Actions。");
    }
    public static string NoCiBuild => T("No build from GitHub yet.", "还没有来自 GitHub 的 build。", "GitHub からのビルドはまだありません。", "還沒有來自 GitHub 的 build。");

    // Publish: the settings tab.
    public static string FixedOnceCreated => T("Cannot be changed once created", "建立后不能改", "作成後は変更できません", "建立後不能改");
    public static string IdFixed => T("Cannot be changed once created; an uploaded gizlet.toml's id must be the same", "建立后不能改；上传的 gizlet.toml 的 id 必须和它一样",
        "作成後は変更できません。アップロードする gizlet.toml の id はこれと同じでなければなりません", "建立後不能改；上傳的 gizlet.toml 的 id 必須和它一樣");
    public static string ShortLink => T("Short link", "短链", "短縮リンク", "短鏈");
    public static string ShortLinkLater => T("Given once the first build is ready", "第一个 build 就绪后分配", "最初のビルドの準備ができると割り当てられます", "第一個 build 就緒後分配");
    public static string GizletIdLabel => T("Gizlet ID", "Gizlet ID", "Gizlet ID", "Gizlet ID");
    public static string GizletIdPlaceholder => T("e.g. my-game", "例如 my-game", "例: my-game", "例如 my-game");
    public static string GizletIdHint(int minLength) => T(
        $"Lowercase letters, digits, and hyphens; at least {minLength} characters.",
        $"小写字母、数字和连字符，至少 {minLength} 个字符。",
        $"小文字英数字とハイフン（{minLength} 文字以上）。",
        $"小寫字母、數字和連字號，至少 {minLength} 個字元。");
    public static string GizletIdChecking => T("Checking availability…", "正在检查可用性…", "利用可能か確認中…", "正在檢查可用性…");
    public static string GizletIdAvailable(string host, string id) => T($"Available: {host}/{id}", $"可用：{host}/{id}", $"利用可能：{host}/{id}", $"可用：{host}/{id}");
    public static string GizletIdCurrent => T("Current Gizlet ID for this gizlet.", "当前已绑定到这个作品。", "この gizlet の現在の Gizlet ID です。", "目前已綁定到此作品。");
    public static string GizletIdTaken => T("That Gizlet ID is already taken.", "这个 Gizlet ID 已被占用。", "この Gizlet ID はすでに使われています。", "這個 Gizlet ID 已被佔用。");
    public static string GizletIdReserved => T("That Gizlet ID is reserved.", "这个 Gizlet ID 为系统保留词。", "この Gizlet ID は予約されています。", "這個 Gizlet ID 為系統保留詞。");
    public static string GizletIdTooShort(int minLength) => T($"Must be at least {minLength} characters.", $"至少需要 {minLength} 个字符。", $"{minLength} 文字以上にしてください。", $"至少需要 {minLength} 個字元。");
    public static string GizletIdInvalid => T("Start with a lowercase letter; use only a-z, 0-9, and single hyphens.", "需以小写字母开头，仅限 a-z、0-9 和单个连字符。",
        "小文字英字で始め、a-z、0-9、単独のハイフンのみ使えます。", "需以小寫字母開頭，僅限 a-z、0-9 和單個連字號。");
    public static string GizletIdTooLong => T($"At most {Core.Publish.GizletLinkValidation.MaxLength} characters.", $"最多 {Core.Publish.GizletLinkValidation.MaxLength} 个字符。",
        $"最大 {Core.Publish.GizletLinkValidation.MaxLength} 文字までです。", $"最多 {Core.Publish.GizletLinkValidation.MaxLength} 個字元。");
    public static string GizletIdProblem(string code, int minLength) => code switch
    {
        "too_short" => GizletIdTooShort(minLength),
        "too_long" => GizletIdTooLong,
        "reserved" => GizletIdReserved,
        "taken" => GizletIdTaken,
        _ => GizletIdInvalid,
    };
    public static string GizletIdSaved(string host, string id) => T($"Saved Gizlet ID: {host}/{id}", $"已保存 Gizlet ID：{host}/{id}", $"Gizlet ID を保存しました：{host}/{id}", $"已儲存 Gizlet ID：{host}/{id}");
    public static string GizletIdRemoved => T("Removed Gizlet ID.", "已移除 Gizlet ID。", "Gizlet ID を削除しました。", "已移除 Gizlet ID。");
    public static string DeleteGizletTitle => T("Delete this gizlet", "删除这个 gizlet", "この gizlet を削除", "刪除這個 gizlet");
    public static string DeleteGizletBody(string key) => T($"Its page, installs and updates stop. The address {key} is never given to anyone again. Type the slug to confirm.",
        $"页面、安装和更新都会停止。地址 {key} 以后不会再给任何人用。删除前要输入 slug 确认。",
        $"ページ、インストール、アップデートがすべて止まります。アドレス {key} は二度と誰にも割り当てられません。削除するには slug を入力して確認します。",
        $"頁面、安裝和更新都會停止。位址 {key} 以後不會再給任何人用。刪除前要輸入 slug 確認。");
    public static string DeleteEllipsis => T("Delete…", "删除…", "削除…", "刪除…");
    public static string DeleteGizletConfirm(string name) => T($"Delete {name}?", $"删除 {name}？", $"{name} を削除しますか？", $"刪除 {name}？");
    public static string TypeSlug(string slug) => T($"Type {slug} to confirm", $"输入 {slug} 确认", $"確認のため {slug} と入力", $"輸入 {slug} 確認");
    public static string Deleted(string key) => T($"Deleted {key}.", $"已删除 {key}。", $"{key} を削除しました。", $"已刪除 {key}。");

    /// <summary>A size as the publish console shows it: one decimal from 1 MB.</summary>
    public static string PublishSize(long bytes) => bytes < 1_000_000 ? FileSize(bytes)
        : bytes < 1_000_000_000 ? string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e6:0.0} MB") : string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e9:0.00} GB");

    /// <summary>
    /// What a hosted publishing error means and what to do, as section 08's table words it. The
    /// context fills in names: <paramref name="slug"/> for a new gizlet's address, <paramref name="id"/>
    /// for gizlet.toml's id, <paramref name="version"/> for the next stable version.
    /// </summary>
    public static string PublishError(Core.Publish.PublishException e, string? slug = null, string? id = null, string? version = null, string? host = null) => e.Code switch
    {
        "access_denied" => SignInDenied,
        "expired_token" => SignInCodeExpired,
        "unauthorized" => SessionExpired,
        "bad_toml" => BadToml(e.Detail),
        "bad_slug" => SlugRule,
        "bad_id" => T("The id in gizlet.toml is not valid.", "gizlet.toml 里的 id 无效。", "gizlet.toml の id が無効です。", "gizlet.toml 裡的 id 無效。"),
        "bad_version" => version is null
            ? T("The version in gizlet.toml is not X.Y.Z.", "gizlet.toml 里的 version 不是 X.Y.Z。", "gizlet.toml の version が X.Y.Z の形ではありません。", "gizlet.toml 裡的 version 不是 X.Y.Z。")
            : VersionFormat,
        "unverified" => T("To create a hosted gizlet, verify your email on gizlet.io or link a GitHub, X or Discord sign-in first.",
            "建立托管 gizlet 之前，先在 gizlet.io 验证邮箱，或者绑定 GitHub、X 或 Discord 登录。",
            "ホスト型 gizlet を作成する前に、gizlet.io でメールアドレスを確認するか、GitHub、X、Discord のサインインを連携してください。",
            "建立託管 gizlet 之前，先在 gizlet.io 驗證信箱，或者綁定 GitHub、X 或 Discord 登入。"),
        "exists" => T($"You already have a gizlet called {slug}.", $"你已经有一个叫 {slug} 的 gizlet。", $"{slug} という gizlet はすでにあります。", $"你已經有一個叫 {slug} 的 gizlet。"),
        "id_taken" => T($"{id} is already another gizlet's id. Change the id in gizlet.toml and try again.", $"{id} 已经是另一个 gizlet 的 id。改掉 gizlet.toml 里的 id 再来。",
            $"{id} はすでに別の gizlet の id です。gizlet.toml の id を変えてからもう一度お試しください。", $"{id} 已經是另一個 gizlet 的 id。改掉 gizlet.toml 裡的 id 再來。"),
        "too_many_gizlets" => T("An account has at most 20 hosted gizlets.", "每个账号最多 20 个托管 gizlet。", "1 つのアカウントで作れるホスト型 gizlet は 20 個までです。", "每個帳號最多 20 個託管 gizlet。"),
        "id_mismatch" => T("This folder's gizlet.toml has another gizlet's id. Choose this gizlet's folder.", "这个文件夹的 gizlet.toml 是另一个 gizlet 的 id。换成这个 gizlet 的文件夹。",
            "このフォルダーの gizlet.toml は別の gizlet の id です。この gizlet のフォルダーを選んでください。", "這個資料夾的 gizlet.toml 是另一個 gizlet 的 id。換成這個 gizlet 的資料夾。"),
        "hosted_mismatch" => T("This folder's gizlet.toml names another hosted gizlet in hosted. Fix that line or choose this gizlet's folder.",
            "这个文件夹的 gizlet.toml 里 hosted 写的是另一个托管 gizlet。改掉这一行，或者换成这个 gizlet 的文件夹。",
            "このフォルダーの gizlet.toml の hosted は別のホスト型 gizlet を指しています。その行を直すか、この gizlet のフォルダーを選んでください。",
            "這個資料夾的 gizlet.toml 裡 hosted 寫的是另一個託管 gizlet。改掉這一行，或者換成這個 gizlet 的資料夾。"),
        "missing_package" or "extra_package" or "missing_asset" or "extra_asset" or "missing_file" or "extra_file" or "bad_file" or "source_changed" =>
            T("The files no longer match what gizlet.toml asks for. Choose Scan again, then upload.", "文件和 gizlet.toml 要的对不上了。点「重新扫描」后再上传。",
                "ファイルが gizlet.toml の内容と合わなくなりました。「再スキャン」を選んでからアップロードしてください。", "檔案和 gizlet.toml 要的對不上了。點「重新掃描」後再上傳。"),
        "too_many_builds" => T("This gizlet has had 50 builds today. Upload again tomorrow.", "这个 gizlet 今天已经上传了 50 个 build，明天再来。",
            "この gizlet は今日すでに 50 個のビルドをアップロードしました。明日またお試しください。", "這個 gizlet 今天已經上傳了 50 個 build，明天再來。"),
        "scope" or "browser_required" => T("This sign-in may not do that. Sign out and sign in again on this page.", "这个登录不能做这件事。退出后在这里重新登录。",
            "このサインインではその操作はできません。サインアウトして、ここでもう一度サインインしてください。", "這個登入不能做這件事。登出後在這裡重新登入。"),
        "not_owner" => T("Only the gizlet's owner can do that.", "只有这个 gizlet 的 owner 能做这件事。", "この操作は gizlet の所有者だけができます。", "只有這個 gizlet 的 owner 能做這件事。"),
        "not_bound" => T("That repository is not bound to this gizlet.", "这个仓库没有绑定这个 gizlet。", "そのリポジトリはこの gizlet に紐付けられていません。", "這個倉庫沒有綁定這個 gizlet。"),
        "bad_part" or "unknown_blob" or "incomplete" or "packages_not_registered" or "packages_already_registered" => T("The upload no longer matches the open build. Upload again.", "上传和打开的 build 对不上了，请重新上传。",
            "アップロードが開いたビルドと合わなくなりました。もう一度アップロードしてください。", "上傳和開啟的 build 對不上了，請重新上傳。"),
        "build_expired" => T("The build was not submitted within 24 hours and was dropped. Upload again.", "这个 build 超过 24 小时没有提交，已经作废。请重新上传。",
            "24 時間以内に送信されなかったため、このビルドは破棄されました。もう一度アップロードしてください。", "這個 build 超過 24 小時沒有提交，已經作廢。請重新上傳。"),
        "not_promotable" or "not_ready" => T("This release cannot be set as stable yet: choose a ready build. Refresh and try again.",
            "这个版本还不能设为正式版：请选择已就绪的版本。刷新后再试。",
            "このリリースは安定版に設定できません。準備完了のビルドを選んでからもう一度お試しください。",
            "這個版本還不能設為正式版：請選擇已就緒的版本。重新整理後再試。"),
        "source_not_mirrored" => T("This release's packages are no longer in storage; upload a fresh build first.",
            "这个版本的包已不在存储中，请先上传一个新的 build。",
            "このリリースのパッケージはストレージに残っていません。新しいビルドをアップロードしてください。",
            "這個版本的套件已不在儲存空間中，請先上傳一個新的 build。"),
        "infected" => T("This build was quarantined by malware checks and cannot be set as stable.",
            "这个版本未通过安全检查，不能设为正式版。",
            "このビルドはセキュリティ検査で隔離されたため、安定版に設定できません。",
            "這個版本未通過安全檢查，不能設為正式版。"),
        "repeat_infringer" => T("This account is suspended from publishing.",
            "该账号已被暂停发布权限。",
            "このアカウントは公開が停止されています。",
            "該帳號已被暫停發佈權限。"),
        "bad_request" => T($"The request was rejected ({e.Detail ?? e.Code}). Refresh and try again.",
            $"请求被拒绝（{e.Detail ?? e.Code}），刷新后再试。",
            $"リクエストが拒否されました（{e.Detail ?? e.Code}）。更新してからもう一度お試しください。",
            $"請求被拒絕（{e.Detail ?? e.Code}），重新整理後再試。"),
        "stable_in_progress" => T("A stable release is being checked; wait for it to finish.", "有一个正式版正在检查，等它完成。", "安定版をチェック中です。終わるまでお待ちください。", "有一個正式版正在檢查，等它完成。"),
        "version_not_higher" => VersionMustBeHigher(version ?? ""),
        "github_not_linked" => T("Your Gizlet account is not connected to GitHub yet. Connect it so your permission on the repository can be checked.",
            "你的 Gizlet 账号还没有连接 GitHub。连接后才能确认你对仓库的权限。",
            "Gizlet アカウントがまだ GitHub に接続されていません。接続すると、リポジトリへの権限を確認できます。",
            "你的 Gizlet 帳號還沒有連接 GitHub。連接後才能確認你對倉庫的權限。"),
        "github_relink" => T("Reconnect your GitHub account on gizlet.io so your permission can be checked again.",
            "请在 gizlet.io 重新连接 GitHub 账号以刷新仓库权限。",
            "権限を再確認するため、gizlet.io で GitHub アカウントを再接続してください。",
            "請在 gizlet.io 重新連接 GitHub 帳號以重新整理倉庫權限。"),
        "taken" => GizletIdTaken,
        "reserved" => GizletIdReserved,
        "too_short" => GizletIdTooShort(Core.Publish.GizletLinkValidation.DefaultMinLength),
        "bad_link" => GizletIdInvalid,
        "forbidden" => RepoReason("permission", null),
        "app_not_installed" => RepoReason("app_not_installed", null),
        "repo_taken" => T("That repository is bound to another gizlet, or already published to the Store with GitHub Actions.", "这个仓库已经绑给了别的 gizlet，或者已经用 GitHub Actions 发布到 Store。",
            "そのリポジトリは別の gizlet に紐付けられているか、GitHub Actions ですでにストアに公開されています。", "這個倉庫已經綁給了別的 gizlet，或者已經用 GitHub Actions 發佈到 Store。"),
        "not_found" => T("gizlet.io has no such gizlet or repository.", "gizlet.io 上没有这个 gizlet 或仓库。", "gizlet.io にその gizlet またはリポジトリはありません。", "gizlet.io 上沒有這個 gizlet 或倉庫。"),
        "check_timeout" => StillChecking,
        "network" => T($"{host ?? "gizlet.io"} cannot be reached. Check the internet connection and try again.", $"连不上 {host ?? "gizlet.io"}。检查网络后再试。",
            $"{host ?? "gizlet.io"} に接続できません。インターネット接続を確認してもう一度お試しください。", $"連不上 {host ?? "gizlet.io"}。檢查網路後再試。"),
        "server" => T($"gizlet.io had a problem ({e.Status}). Try again later.", $"gizlet.io 出错了（{e.Status}）。稍后再试。", $"gizlet.io で問題が起きました（{e.Status}）。しばらくしてからもう一度お試しください。", $"gizlet.io 出錯了（{e.Status}）。稍後再試。"),
        _ => T($"gizlet.io answered: {e.Detail ?? e.Code}", $"gizlet.io 返回：{e.Detail ?? e.Code}", $"gizlet.io の応答：{e.Detail ?? e.Code}", $"gizlet.io 回應：{e.Detail ?? e.Code}"),
    };

    public static string Day(DateTimeOffset when)
    {
        var local = when.ToLocalTime();
        return T(local.ToString("MMM d", CultureInfo.GetCultureInfo("en-US")), $"{local.Month} 月 {local.Day} 日", $"{local.Month}月{local.Day}日", $"{local.Month} 月 {local.Day} 日");
    }
    public static string DayTime(DateTimeOffset when) => string.Create(CultureInfo.InvariantCulture, $"{Day(when)} {when.ToLocalTime():HH:mm}");
    public static string FileSize(long bytes) => bytes < 1000 ? string.Create(CultureInfo.CurrentCulture, $"{bytes} B") : bytes < 1_000_000 ? string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e3:0} KB") : Size(bytes);

    public static string CardVerifyFailed(long? offset) => offset is { } off
        ? T($"the card did not keep what was written at {FileSize(off)}; it may be failing or have fake capacity — try another card",
            $"卡片在 {FileSize(off)} 处写入后读回不一致，可能是扩容卡或已损坏，请换一张卡",
            $"カードの {FileSize(off)} 付近で書き込んだ内容が正しく読み戻せませんでした。容量偽装カードか故障の可能性があります。別のカードをお試しください",
            $"卡片在 {FileSize(off)} 處寫入後讀回不一致，可能是擴容卡或已損壞，請換一張卡")
        : T("the card did not keep what was written; it may be failing or have fake capacity — try another card",
            "卡片写入后读回不一致，可能是扩容卡或已损坏，请换一张卡",
            "書き込んだ内容が正しく読み戻せませんでした。容量偽装カードか故障の可能性があります。別のカードをお試しください",
            "卡片寫入後讀回不一致，可能是擴容卡或已損壞，請換一張卡");

    public static string CardError(Exception e) => e switch
    {
        Core.Card.CardToolException { Code: Core.Card.CardToolException.NoSpace, Needed: { } needed, Free: { } free } => SpaceShort(Math.Max(0, needed - free)),
        Core.Card.CardToolException { Code: Core.Card.CardToolException.Verify, Offset: var verifyOffset } => CardVerifyFailed(verifyOffset),
        Core.Card.CardToolException { Code: Core.Card.CardToolException.Write, Gizlet: GizletError.DiskVerifyFailed, Offset: var writeOffset } => CardVerifyFailed(writeOffset),
        Core.Card.CardToolException { Code: Core.Card.CardToolException.Write, Gizlet: GizletError.DiskWriteFailed, Message: var writeDetail } => DiskWriteFailed(writeDetail),
        Core.Card.CardToolException { Code: Core.Card.CardToolException.Write, Gizlet: GizletError.ImageBadLayout, Message: var layoutDetail } => ImageBadLayout(layoutDetail),
        Core.Card.CardToolException { Code: Core.Card.CardToolException.Write, Gizlet: GizletError.CardUpdateBootFilesRestoreFailed, Message: var restoreDetail } => CardBootFilesRestoreFailed(restoreDetail),
        Core.Card.CardToolException { Code: Core.Card.CardToolException.Write, Gizlet: { } error } => Error(error),
        Core.Card.CardToolException c => c.Code switch
        {
            Core.Card.CardToolException.NoSpace => T("there is not enough space", "空间不够", "容量が足りません", "空間不夠"),
            Core.Card.CardToolException.FsErrors => FsErrors,
            Core.Card.CardToolException.Interrupted => T("it was stopped", "已停止", "停止しました", "已停止"),
            Core.Card.CardToolException.Exists => T("something with that name is there already", "已有同名的文件", "同じ名前のものがすでにあります", "已有同名的檔案"),
            Core.Card.CardToolException.NotFound => T("it is not on the card any more", "卡上已经没有它了", "カードにはもうありません", "卡上已經沒有它了"),
            Core.Card.CardToolException.Forbidden => T("that place on the card is not open to the desktop app", "桌面版不能改动卡上的这个位置", "カードのその場所はデスクトップ版から変更できません", "桌面版不能改動卡上的這個位置"),
            Core.Card.CardToolException.Checksum => T("a file changed while it was copied", "拷贝时文件发生了变化", "コピー中にファイルが変更されました", "拷貝時檔案發生了變化"),
            Core.Card.CardToolException.ReuseInvalid => T("the installed asset pack on the card could not be verified for reuse; download the full package and try again",
                "卡上已安装的资源包未通过复用校验，请下载完整资源包后重试",
                "カード上のインストール済みアセットパックを再利用検証できませんでした。完全なパックをダウンロードしてやり直してください",
                "卡上已安裝的資源包未通過重用驗證，請下載完整資源包後重試"),
            Core.Card.CardToolException.Target or Core.Card.CardToolException.Tier or Core.Card.CardToolException.Origin => ResultCode(c.Code),
            Core.Card.CardToolException.Invalid when c.Message.Length > 0 => T($"the card tool refused it ({c.Message})", $"读写工具拒绝了它（{c.Message}）", $"ツールが受け付けませんでした（{c.Message}）", $"讀寫工具拒絕了它（{c.Message}）"),
            Core.Card.CardToolException.NotEjected => T("Windows could not eject the card; close any window that shows it and choose Eject again",
                "Windows 无法推出这张卡，请关闭正在显示它的窗口后再点「推出」",
                "Windowsがカードを取り出せませんでした。カードを表示しているウィンドウを閉じて、もう一度「取り出す」を選んでください",
                "Windows 無法退出這張卡，請關閉正在顯示它的視窗後再點「退出」"),
            Core.Card.CardToolException.DiskChanged => T("the card was taken out or changed; open it again", "卡被拔出或更换了，请重新打开", "カードが取り外されたか交換されました。もう一度開いてください", "卡被拔出或更換了，請重新開啟"),
            Core.Card.CardToolException.Closed => T("the connection to the card ended; open it again", "与卡的连接断开了，请重新打开", "カードとの接続が切れました。もう一度開いてください", "與卡的連線斷開了，請重新開啟"),
            Core.Card.CardToolException.Unsupported => T("this card's data partition uses features the card tool does not support", "这张卡的数据分区用了读写工具不支持的功能", "このカードのデータパーティションはツールが対応していない機能を使っています", "這張卡的資料分割區用了讀寫工具不支援的功能"),
            _ => c.Message,
        },
        OperationCanceledException { Message: { Length: > 0 } message } when message != new OperationCanceledException().Message => message,
        OperationCanceledException and not TaskCanceledException => T("it was stopped", "已停止", "停止しました", "已停止"),
        _ => Error(e),
    };

    // Handhelds over Wi-Fi
    public static string Handhelds => T("Handhelds", "掌机", "携帯ゲーム機", "掌機");
    public static string AllHandhelds => T("All handhelds", "所有掌机", "すべての携帯ゲーム機", "所有掌機");
    public static string FindHandhelds => T("Find handhelds", "查找掌机", "携帯ゲーム機を探す", "尋找掌機");
    public static string FindHandheldsTitle => T("Sign in to Gizlet to find your handhelds", "登录 Gizlet，查找你的掌机", "Gizlet にサインインして携帯ゲーム機を探す", "登入 Gizlet，尋找你的掌機");
    public static string FindHandheldsBody => T("Once you sign in, this page lists the handhelds on your account and finds them on this network.",
        "登录后，这里会列出你账号下的掌机，并在这个网络上找到它们。",
        "サインインすると、アカウントの携帯ゲーム機がここに表示され、このネットワーク上で見つかります。",
        "登入後，這裡會列出你帳號下的掌機，並在這個網路上找到它們。");
    public static string HandheldsOnAccount(int n) => T(n == 1 ? "Your account has 1 handheld" : $"Your account has {n} handhelds", $"你的账号下有 {n} 台掌机",
        $"アカウントに携帯ゲーム機が {n} 台あります", $"你的帳號下有 {n} 台掌機");
    public static string SearchingNetwork => T("Searching this network", "正在这个网络上查找", "このネットワークを検索中", "正在這個網路上尋找");
    public static string Searching => T("Searching…", "正在查找…", "検索中…", "正在尋找…");
    public static string SearchAgain => T("Search again", "重新查找", "再検索", "重新尋找");
    public static string OnThisNetwork => T("On this network", "在这个网络上", "このネットワーク上", "在這個網路上");
    public static string NotOnThisNetwork => T("Not on this network", "不在这个网络上", "このネットワークにはありません", "不在這個網路上");
    public static string NotOnThisNetworkBody => T("It was not found on this network. Turn it on and connect it to the same Wi-Fi as this PC, then choose Try again.",
        "在这个网络上没有找到它。打开掌机，连上和这台电脑相同的 Wi-Fi，再点「重试」。",
        "このネットワークでは見つかりませんでした。携帯ゲーム機の電源を入れ、この PC と同じ Wi-Fi に接続してから「再試行」を選んでください。",
        "在這個網路上沒有找到它。開啟掌機，連上和這台電腦相同的 Wi-Fi，再點「重試」。");
    public static string WifiAccessOff => T("Wi-Fi access is off", "Wi-Fi 访问已关闭", "Wi-Fi アクセスはオフです", "Wi-Fi 存取已關閉");
    public static string TurnOnWifiAccess => T("Turn on Wi-Fi access on the handheld in Settings → Remote Connection.", "在掌机的 设置 → 远程连接 里打开 Wi-Fi 访问。",
        "携帯ゲーム機の 設定 → リモート接続 で Wi-Fi アクセスをオンにしてください。", "在掌機的 設定 → 遠端連線 裡開啟 Wi-Fi 存取。");
    public static string UpdateGizletOs => T("Update Gizlet OS", "需要更新质子 OS", "Gizlet OS の更新が必要です", "需要更新質子 OS");
    public static string UpdateGizletOsHint => T("Connecting needs a Gizlet OS with Wi-Fi access. You can update it offline on the TF card page first.",
        "更新到支持 Wi-Fi 访问的质子 OS 后才能连接；可以先在「TF 卡」页离线更新。",
        "接続するには Wi-Fi アクセスに対応した Gizlet OS が必要です。先に「TFカード」ページでオフライン更新できます。",
        "更新到支援 Wi-Fi 存取的質子 OS 後才能連線；可以先在「TF 卡」頁離線更新。");
    public static string CannotConfirmShort => T("Can't confirm it", "无法确认身份", "本人確認できません", "無法確認身分");
    public static string CannotConfirmTitle => T("Can't confirm this is your handheld", "无法确认这是你的掌机", "あなたの携帯ゲーム機であることを確認できません", "無法確認這是你的掌機");
    public static string CannotConfirmBody(string address, string name) => address.Length == 0
        ? T($"Something on this network says it is {name}, but the certificate it shows is not the one gizlet.io recorded. Gizlet stopped connecting and sent it nothing about you.",
            $"这个网络上有设备自称 {name}，但它出示的证书和 gizlet.io 记录的不一致。Gizlet 已停止连接，没有向它发送任何身份信息。",
            $"このネットワーク上に {name} を名乗る機器がありますが、提示された証明書は gizlet.io の記録と一致しません。Gizlet は接続を中止し、あなたの情報を何も送っていません。",
            $"這個網路上有裝置自稱 {name}，但它出示的憑證和 gizlet.io 記錄的不一致。Gizlet 已停止連線，沒有向它傳送任何身分資訊。")
        : T($"{address} says it is {name}, but the certificate it shows is not the one gizlet.io recorded. Gizlet stopped connecting and sent it nothing about you.",
            $"{address} 自称 {name}，但它出示的证书和 gizlet.io 记录的不一致。Gizlet 已停止连接，没有向它发送任何身份信息。",
            $"{address} は {name} を名乗っていますが、提示された証明書は gizlet.io の記録と一致しません。Gizlet は接続を中止し、あなたの情報を何も送っていません。",
            $"{address} 自稱 {name}，但它出示的憑證和 gizlet.io 記錄的不一致。Gizlet 已停止連線，沒有向它傳送任何身分資訊。");
    public static string CannotConfirmHint => T("Something on the network may be pretending to be this handheld. If the handheld signed in again just now, wait for it to tell gizlet.io, then try again.",
        "可能是网络里有设备在冒充这台掌机。如果掌机刚刚重新登录过，稍等它向 gizlet.io 上报后再试。",
        "ネットワーク上の機器がこの携帯ゲーム機になりすましている可能性があります。携帯ゲーム機がサインインし直したばかりなら、gizlet.io に報告されるまで待ってから再試行してください。",
        "可能是網路裡有裝置在冒充這台掌機。如果掌機剛剛重新登入過，稍等它向 gizlet.io 回報後再試。");
    public static string RecordedKey => T("gizlet.io recorded", "gizlet.io 记录", "gizlet.io の記録", "gizlet.io 記錄");
    public static string PresentedKey => T("It showed", "对方出示", "相手の提示", "對方出示");

    /// <summary>A handheld's state, as its row in the list says it.</summary>
    public static string HandheldState(Core.Lan.HandheldState state) => state switch
    {
        Core.Lan.HandheldState.OnNetwork => OnThisNetwork,
        Core.Lan.HandheldState.NotOnNetwork => NotOnThisNetwork,
        Core.Lan.HandheldState.AccessOff => WifiAccessOff,
        Core.Lan.HandheldState.NeedsUpdate => UpdateGizletOs,
        Core.Lan.HandheldState.Mismatch => CannotConfirmShort,
        _ => Searching,
    };

    /// <summary>When a handheld was last heard from, said as how long ago.</summary>
    public static string LastOnline(DateTimeOffset seen)
    {
        var ago = DateTimeOffset.Now - seen;
        if (ago < TimeSpan.FromMinutes(2)) return T("online just now", "刚刚在线", "たった今オンライン", "剛剛在線");
        if (ago < TimeSpan.FromHours(1))
        {
            var m = (int)ago.TotalMinutes;
            return T($"online {m} minutes ago", $"{m} 分钟前在线", $"{m} 分前にオンライン", $"{m} 分鐘前在線");
        }
        if (ago < TimeSpan.FromDays(1))
        {
            var h = (int)ago.TotalHours;
            return T(h == 1 ? "online 1 hour ago" : $"online {h} hours ago", $"{h} 小时前在线", $"{h} 時間前にオンライン", $"{h} 小時前在線");
        }
        var d = (int)ago.TotalDays;
        return T(d == 1 ? "online 1 day ago" : $"online {d} days ago", $"{d} 天前在线", $"{d} 日前にオンライン", $"{d} 天前在線");
    }

    public static string OtherHandhelds(int n) => T(
        n == 1 ? "1 more handheld on this network isn't signed in to your account and isn't shown." : $"{n} more handhelds on this network aren't signed in to your account and aren't shown.",
        $"这个网络上还有 {n} 台掌机没有登录你的账号，不会显示。",
        $"このネットワークには、あなたのアカウントにサインインしていない携帯ゲーム機があと {n} 台あります（表示されません）。",
        $"這個網路上還有 {n} 台掌機沒有登入你的帳號，不會顯示。");
    public static string EnterAddress => T("Enter address…", "手动输入地址…", "アドレスを入力…", "手動輸入位址…");
    public static string EnterAddressTitle => T("Find a handheld by its address", "按地址查找掌机", "アドレスで携帯ゲーム機を探す", "依位址尋找掌機");
    public static string AddressLabel => T("IP address, as the handheld shows it in Settings → Remote Connection", "IP 地址，掌机在 设置 → 远程连接 里显示",
        "IP アドレス（携帯ゲーム機の 設定 → リモート接続 に表示されます）", "IP 位址，掌機在 設定 → 遠端連線 裡顯示");
    public static string Find => T("Find", "查找", "検索", "尋找");
    public static string NotAnAddress(string text) => T($"“{text}” is not an IP address.", $"“{text}”不是 IP 地址。", $"「{text}」は IP アドレスではありません。", $"「{text}」不是 IP 位址。");
    public static string NoHandheldsTitle => T("No handhelds on your account yet", "你的账号下还没有掌机", "アカウントに携帯ゲーム機はまだありません", "你的帳號下還沒有掌機");
    public static string NoHandheldsBody => T("A handheld signed in to the same Gizlet account shows up here by itself.", "掌机登录同一个 Gizlet 账号后会自动出现在这里。",
        "同じ Gizlet アカウントにサインインした携帯ゲーム機は、ここに自動で表示されます。", "掌機登入同一個 Gizlet 帳號後會自動出現在這裡。");
    public static string[] NoHandheldsSteps =>
    [
        T("On the handheld, open Settings → Remote Connection", "在掌机上打开 设置 → 远程连接", "携帯ゲーム機で 設定 → リモート接続 を開きます", "在掌機上開啟 設定 → 遠端連線"),
        T("Choose Sign in to gizlet.io, open gizlet.io/device on a phone or this PC, and enter the code the handheld shows",
            "选「登录 gizlet.io」，用手机或这台电脑打开 gizlet.io/device，输入掌机上的登录码",
            "「gizlet.io にサインイン」を選び、スマートフォンかこの PC で gizlet.io/device を開いて、携帯ゲーム機に表示されたコードを入力します",
            "選「登入 gizlet.io」，用手機或這台電腦開啟 gizlet.io/device，輸入掌機上的登入碼"),
        T("Come back here: the handheld is listed", "回到这里，掌机会出现在列表里", "ここに戻ると、携帯ゲーム機が一覧に表示されます", "回到這裡，掌機會出現在清單裡"),
    ];
    public static string NoHandheldsShort => T("No handhelds", "没有掌机", "携帯ゲーム機はありません", "沒有掌機");
    public static string ManageHandhelds => T("Manage handhelds…", "管理掌机…", "携帯ゲーム機を管理…", "管理掌機…");
    public static string InstallOnHandheld => T("Install on handheld", "装到掌机", "携帯ゲーム機にインストール", "裝到掌機");
    public static string InstallingOnHandheld(string tag, string device, double progress) => T(
        string.Create(CultureInfo.CurrentCulture, $"Installing {tag} on {device}… {progress:P0}"),
        string.Create(CultureInfo.CurrentCulture, $"正在把 {tag} 装到 {device}… {progress:P0}"),
        string.Create(CultureInfo.CurrentCulture, $"{tag} を {device} にインストール中… {progress:P0}"),
        string.Create(CultureInfo.CurrentCulture, $"正在把 {tag} 裝到 {device}… {progress:P0}"));
    public static string InstallingOnNamedHandheldStage(string tag, string device) => T(
        $"Installing {tag} on {device}…",
        $"正在 {device} 上安装 {tag}…",
        $"{device} で {tag} をインストール中…",
        $"正在 {device} 上安裝 {tag}…");
    public static string InstalledOnNamedHandheld(string name, string version, string device) => T($"{name} {version} is installed on {device}.",
        $"已在 {device} 上安装 {name} {version}。", $"{device} に {name} {version} をインストールしました。", $"已在 {device} 上安裝 {name} {version}。");
    public static string InstallingOn(string name, double progress) => T(
        string.Create(CultureInfo.CurrentCulture, $"Installing {name} on the handheld… {progress:P0}"),
        string.Create(CultureInfo.CurrentCulture, $"正在把 {name} 安装到掌机… {progress:P0}"),
        string.Create(CultureInfo.CurrentCulture, $"{name} を携帯ゲーム機にインストール中… {progress:P0}"),
        string.Create(CultureInfo.CurrentCulture, $"正在把 {name} 安裝到掌機… {progress:P0}"));
    public static string InstallingOnHandheldStage(string name) => T(
        $"Installing {name} on the handheld…",
        $"正在掌机上安装 {name}…",
        $"携帯ゲーム機で {name} をインストール中…",
        $"正在掌機上安裝 {name}…");
    public static string ApplyingOnHandheld(string name) => T(
        $"Applying {name} on the handheld…",
        $"正在掌机上应用 {name}…",
        $"携帯ゲーム機で {name} を適用中…",
        $"正在掌機上套用 {name}…");
    public static string InstalledOnHandheld(string name, string version) => T($"{name} {version} is installed on the handheld.",
        $"已在掌机上安装 {name} {version}。", $"携帯ゲーム機に {name} {version} をインストールしました。", $"已在掌機上安裝 {name} {version}。");
    public static string UninstalledFromHandheld(string name) => T($"{name} was uninstalled from the handheld.", $"已从掌机卸载 {name}。",
        $"携帯ゲーム機から {name} をアンインストールしました。", $"已從掌機解除安裝 {name}。");
    public static string UninstallFromHandheldBody => T("It is removed for every profile on the handheld. Each profile keeps its saves.",
        "会从掌机的所有档案中移除。每个档案的存档都会保留。", "携帯ゲーム機のすべてのプロフィールから削除されます。セーブデータはプロフィールごとに残ります。",
        "會從掌機的所有設定檔中移除。每個設定檔的存檔都會保留。");
    public static string InstallFromFavorites => T("Install from favorites", "从收藏安装", "お気に入りからインストール", "從收藏安裝");
    public static string InstallGzl => T("Install .gzl…", "安装 .gzl…", ".gzl をインストール…", "安裝 .gzl…");
    public static string NoFavoritePackages => T("No favorite has a downloaded handheld version yet", "还没有已下载掌机版的收藏",
        "携帯ゲーム機版をダウンロード済みのお気に入りはまだありません", "還沒有已下載掌機版的收藏");
    public static string NoProgramsOnHandheld => T("Nothing is installed on this handheld yet.", "这台掌机上还没有安装任何应用。",
        "この携帯ゲーム機にはまだ何もインストールされていません。", "這台掌機上還沒有安裝任何應用。");
    public static string ConnectedEncrypted => T("Connected · encrypted", "已连接 · 加密", "接続済み · 暗号化", "已連線 · 加密");
    public static string DataStorage => T("Data", "数据", "データ", "資料");
    public static string SystemStorage => T("System", "系统", "システム", "系統");
    public static string StorageLabel(Core.Lan.HandheldStorage storage, bool hasTf1) =>
        storage.IsTf1 ? "TF1"
        : storage.IsTf2 ? "TF2"
        : storage.IsSystemPartition(hasTf1) ? SystemStorage
        : DataStorage;
    public static string FreeOn(string where, string size) => T($"{where} {size} free", $"{where} 剩余 {size}", $"{where} 空き {size}", $"{where} 剩餘 {size}");
    public static string Battery(int percent, bool charging) => charging
        ? T($"Battery {percent}%, charging", $"电量 {percent}%，充电中", $"バッテリー {percent}%・充電中", $"電量 {percent}%，充電中")
        : T($"Battery {percent}%", $"电量 {percent}%", $"バッテリー {percent}%", $"電量 {percent}%");
    public static string Disconnect => T("Disconnect", "断开", "切断", "中斷連線");
    public static string Disconnected => T("Disconnected", "已断开", "切断しました", "已中斷連線");
    public static string DisconnectedBody => T("This PC's session on the handheld has ended. Connect again to manage it.", "这台电脑在掌机上的连接已结束。重新连接即可继续管理。",
        "この PC と携帯ゲーム機の接続は終了しました。管理するにはもう一度接続してください。", "這台電腦在掌機上的連線已結束。重新連線即可繼續管理。");
    public static string Connect => T("Connect", "连接", "接続", "連線");
    public static string CannotOpen => T("Can't open this handheld", "无法打开这台掌机", "この携帯ゲーム機を開けません", "無法開啟這台掌機");
    public static string HandheldGone => T("This handheld is no longer on your account.", "这台掌机已不在你的账号下。", "この携帯ゲーム機はもうアカウントにありません。", "這台掌機已不在你的帳號下。");
    public static string RemoveHandheldFromAccount => T("Remove from account", "从账号移除这台掌机", "アカウントからこの携帯ゲーム機を削除", "從帳號移除這台掌機");
    public static string RemoveHandheldTitle(string name) => T($"Remove “{name}” from your account?", $"从账号移除「{name}」？", $"「{name}」をアカウントから削除しますか？", $"從帳號移除「{name}」？");
    public static string RemoveHandheldBody => T("This signs the handheld out of gizlet.io immediately and removes it from your list. To use it again, sign in on the handheld again.",
        "这会立即退出这台掌机的登录，并将它从你的列表中移除。如果以后还要使用，请在掌机上重新登录。",
        "この携帯ゲーム機はすぐに gizlet.io からログアウトされ、一覧から削除されます。再び使うには、携帯ゲーム機でサインインし直してください。",
        "這會立即登出這台掌機，並將它從你的清單中移除。如果以後還要使用，請在掌機上重新登入。");
    public static string HandheldRemoved(string name) => T($"Removed “{name}” from your account.", $"已从账号移除「{name}」。", $"「{name}」をアカウントから削除しました。", $"已從帳號移除「{name}」。");
    public static string HandheldUnavailable => T("gizlet.io no longer opens this handheld: it signed out, was removed from your account, or turned Wi-Fi access off.",
        "gizlet.io 不再为这台掌机放行：它已退出登录、已从账号移除，或关闭了 Wi-Fi 访问。",
        "gizlet.io はこの携帯ゲーム機への接続を許可していません。サインアウトしたか、アカウントから削除されたか、Wi-Fi アクセスがオフになっています。",
        "gizlet.io 不再為這台掌機放行：它已登出、已從帳號移除，或關閉了 Wi-Fi 存取。");
    public static string HandheldNotFound => T("The handheld was not found on this network.", "在这个网络上没有找到这台掌机。",
        "このネットワークで携帯ゲーム機が見つかりませんでした。", "在這個網路上沒有找到這台掌機。");
    public static string HandheldNoAnswer => T("The handheld did not answer. Check that it is on and on the same Wi-Fi as this PC.", "掌机没有响应。请确认它已开机，并和这台电脑连着同一个 Wi-Fi。",
        "携帯ゲーム機から応答がありません。電源が入っていて、この PC と同じ Wi-Fi に接続されているか確認してください。", "掌機沒有回應。請確認它已開機，並和這台電腦連著同一個 Wi-Fi。");
    public static string HandheldRefused => T("The handheld ended this PC's session. Connect again.", "掌机结束了这台电脑的连接，请重新连接。",
        "携帯ゲーム機がこの PC との接続を終了しました。もう一度接続してください。", "掌機結束了這台電腦的連線，請重新連線。");

    /// <summary>Why something asked of a handheld failed.</summary>
    public static string HandheldError(Exception e) => e switch
    {
        Core.Lan.HandheldIdentityException => CannotConfirmTitle,
        Core.Lan.HandheldException { Code: Core.Lan.HandheldException.Network } => HandheldNoAnswer,
        Core.Lan.HandheldException { Code: Core.Lan.HandheldException.Closed } => DisconnectedBody,
        Core.Lan.HandheldException { IsUnauthorized: true } => HandheldRefused,
        Core.Lan.HandheldException handheld => handheld.Message,
        Core.Publish.PublishException publish => PublishError(publish),
        _ => Error(e),
    };

    public static string StepFinding(string name) => T($"Looking for {name} on this network…", $"正在这个网络上查找 {name}…", $"このネットワークで {name} を探しています…", $"正在這個網路上尋找 {name}…");
    public static string StepFound(string name) => T($"Found {name} on this network", $"在这个网络上找到 {name}", $"このネットワークで {name} が見つかりました", $"在這個網路上找到 {name}");
    public static string StepConfirming => T("Confirming with gizlet.io…", "向 gizlet.io 确认身份…", "gizlet.io で確認中…", "向 gizlet.io 確認身分…");
    public static string StepSecuring => T("Making an encrypted connection", "建立加密连接", "暗号化された接続を確立", "建立加密連線");
    public static string SystemTab => T("System", "系统", "システム", "系統");

    /// <summary>A place the handheld keeps files: <c>home</c>, <c>tf1</c>, <c>tf2</c>, <c>profile</c>, <c>device</c> or <c>root</c>.</summary>
    public static string Place(string id) => id switch
    {
        "home" => T("Home", "主目录", "ホーム", "主目錄"),
        "tf1" => T("TF1 card", "TF1 卡", "TF1 カード", "TF1 卡"),
        "tf2" => T("TF2 card", "TF2 卡", "TF2 カード", "TF2 卡"),
        "profile" => T("Profile", "档案", "プロフィール", "設定檔"),
        "device" => T("Device", "设备", "デバイス", "裝置"),
        "root" => "/",
        _ => id,
    };
    public static string Items(int n) => T(n == 1 ? "1 item" : $"{n} items", $"{n} 项", $"{n} 項目", $"{n} 項");
    public static string FreeOf(string size, string fs) => fs.Length == 0
        ? T($"{size} free", $"剩余 {size}", $"空き {size}", $"剩餘 {size}")
        : T($"{size} free · {fs}", $"剩余 {size} · {fs}", $"空き {size} · {fs}", $"剩餘 {size} · {fs}");
    public static string NewFolder => T("New folder…", "新建文件夹…", "新しいフォルダー…", "新增資料夾…");
    public static string FolderName => T("Name", "名称", "名前", "名稱");
    public static string BadFolderName => T("A folder name can't be empty, “.” or “..”, or contain “/”.", "文件夹名称不能为空，不能是“.”或“..”，也不能包含“/”。",
        "フォルダー名は空にできず、「.」「..」にもできず、「/」も使えません。", "資料夾名稱不能為空，不能是「.」或「..」，也不能包含「/」。");
    public static string DownloadTo => T("Download…", "下载到…", "ダウンロード…", "下載到…");
    public static string ChooseFilesFirst => T("Choose files or folders first.", "先选择文件或文件夹。", "先にファイルかフォルダーを選んでください。", "先選擇檔案或資料夾。");
    public static string DeleteTitle(int n) => T(n == 1 ? "Delete 1 item?" : $"Delete {n} items?", $"删除 {n} 项？", $"{n} 項目を削除しますか？", $"刪除 {n} 項？");
    public static string DeleteOnHandheldBody => T("They are deleted from the handheld for good.", "它们会从掌机上永久删除。", "携帯ゲーム機から完全に削除されます。", "它們會從掌機上永久刪除。");
    public static string DeletedItems(int n) => T(n == 1 ? "1 item deleted." : $"{n} items deleted.", $"已删除 {n} 项。", $"{n} 項目を削除しました。", $"已刪除 {n} 項。");
    public static string FolderReadOnly => T("This folder is on a read-only filesystem.", "这个文件夹在只读文件系统上。", "このフォルダーは読み取り専用のファイルシステムにあります。", "這個資料夾在唯讀檔案系統上。");
    public static string NothingCopied => T("Nothing was copied.", "没有拷贝任何文件。", "何もコピーしませんでした。", "沒有拷貝任何檔案。");
    public static string TransferCancelled => T("Cancelled. What was copied before stays.", "已取消。已经拷贝的部分会保留。", "キャンセルしました。コピー済みの分はそのまま残ります。", "已取消。已經拷貝的部分會保留。");
    public static string OpenFolderHint => T("Double-click a folder, or select it and press Enter, to open it.", "双击文件夹，或选中后按 Enter，即可打开。",
        "フォルダーはダブルクリックするか、選んで Enter キーを押すと開きます。", "按兩下資料夾，或選取後按 Enter，即可開啟。");
    public static string OpenFolderOrDropHint => T(
        "Double-click a folder, or select it and press Enter, to open it. Drag files or folders here to upload.",
        "双击文件夹，或选中后按 Enter 打开；也可以直接拖入文件或文件夹上传。",
        "フォルダーはダブルクリックまたは Enter で開きます。ファイルやフォルダーをここにドラッグしてアップロードできます。",
        "按兩下資料夾，或選取後按 Enter 開啟；也可以直接拖入檔案或資料夾上傳。");
    public static string NotCurrentRelease(string tag) => T($"The Store no longer keeps {tag}. The builds were read again; choose again.",
        $"商店已不再保留 {tag}。已重新读取构建列表，请重新选择。",
        $"ストアにはもう {tag} がありません。ビルド一覧を読み直したので、もう一度選んでください。",
        $"商店已不再保留 {tag}。已重新讀取建置清單，請重新選擇。");
    public static string FolderEmpty => T("This folder is empty.", "这个文件夹是空的。", "このフォルダーは空です。", "這個資料夾是空的。");
    public static string FolderEmptyDropHint => T(
        "This folder is empty. Drag files or folders here to upload.",
        "这个文件夹是空的。直接拖入文件或文件夹即可上传。",
        "このフォルダーは空です。ファイルやフォルダーをここにドラッグしてアップロードできます。",
        "這個資料夾是空的。直接拖入檔案或資料夾即可上傳。");
    public static string CardDoubleClickOrDropHint => T(
        "Double-click a folder to open it. Drag files or folders here to copy.",
        "双击文件夹进入，或直接拖入文件、文件夹拷贝到卡上。",
        "フォルダーをダブルクリックして開くか、ファイルやフォルダーをここにドラッグしてコピーします。",
        "按兩下資料夾進入，或直接拖入檔案、資料夾拷貝到卡上。");
    public static string Replace => T("Replace", "替换", "置き換える", "取代");
    public static string Skip => T("Skip", "跳过", "スキップ", "略過");
    public static string ApplyToRemainingConflicts => T(
        "Apply to all remaining conflicts",
        "对后续所有同名冲突应用此操作",
        "残りの競合すべてに適用",
        "對後續所有同名衝突套用此操作");
    public static string ReplaceTitle(string name) => T($"“{name}” already exists", $"已经有「{name}」", $"「{name}」はすでにあります", $"已經有「{name}」");
    public static string ReplaceBody(string folder) => T($"{folder} already has a file with this name. Replacing overwrites the file on the handheld.",
        $"「{folder}」里已经有同名文件。替换会覆盖掌机上的那个文件。", $"{folder} には同じ名前のファイルがあります。置き換えると携帯ゲーム機上のファイルが上書きされます。",
        $"「{folder}」裡已經有同名檔案。取代會覆蓋掌機上的那個檔案。");
    public static string ReplaceConflictBody(string path) => T(
        $"{path} already exists on the handheld. Replace it with the file from this PC?",
        $"掌机上已存在「{path}」。要用这台电脑上的文件替换它吗？",
        $"携帯ゲーム機上に「{path}」がすでにあります。この PC のファイルで置き換えますか？",
        $"掌機上已存在「{path}」。要用這台電腦上的檔案取代它嗎？");
    public static string DropToUpload(string folder) => T(
        $"Drop files or folders to upload to {folder}",
        $"松开鼠标，将文件或文件夹上传到 {folder}",
        $"ドロップして {folder} にアップロード",
        $"放開滑鼠，將檔案或資料夾上傳到 {folder}");
    public static string DropToCopyToCard(string folder) => T(
        $"Drop files or folders to copy to {folder}",
        $"松开鼠标，将文件或文件夹拷贝到 {folder}",
        $"ドロップして {folder} にコピー",
        $"放開滑鼠，將檔案或資料夾拷貝到 {folder}");
    public static string ScanningFiles => T("Scanning files…", "正在扫描文件…", "ファイルをスキャン中…", "正在掃描檔案…");
    public static string UploadingFileTitle(string name) => T($"Uploading {name}", $"正在上传 {name}", $"{name} をアップロード中", $"正在上傳 {name}");
    public static string DownloadingFileTitle(string name) => T($"Downloading {name}", $"正在下载 {name}", $"{name} をダウンロード中", $"正在下載 {name}");
    public static string CopyingToCard(string name) => T($"Copying {name} to card", $"正在写入 {name}", $"{name} をカードにコピー中", $"正在寫入 {name}");
    public static string ExportingFromCard(string name) => T($"Exporting {name}", $"正在导出 {name}", $"{name} を書き出し中", $"正在匯出 {name}");
    public static string CreatedFolders(int count) => T(
        count == 1 ? "1 empty folder created." : $"{count} empty folders created.",
        $"已创建 {count} 个空文件夹。",
        $"{count} 個の空フォルダーを作成しました。",
        $"已建立 {count} 個空資料夾。");
    public static string CopiedFilesAndFolders(long files, int folders) => T(
        $"{CopiedFiles(files)} {CreatedFolders(folders)}",
        $"已拷贝 {files} 个文件、创建 {folders} 个空文件夹。",
        $"{files} 個のファイルをコピーし、{folders} 個の空フォルダーを作成しました。",
        $"已拷貝 {files} 個檔案、建立 {folders} 個空資料夾。");
    public static string SkippedConflictFiles(int count) => T(
        count == 1 ? "1 conflicting file skipped." : $"{count} conflicting files skipped.",
        $"已跳过 {count} 个同名文件。",
        $"{count} 個の同名ファイルをスキップしました。",
        $"已略過 {count} 個同名檔案。");
    public static string TransferSize(long bytes) => bytes switch
    {
        < 1_000 => string.Create(CultureInfo.CurrentCulture, $"{bytes} B"),
        < 1_000_000 => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e3:0.#} KB"),
        < 1_000_000_000 => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e6:0.#} MB"),
        _ => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e9:0.##} GB"),
    };
    public static string TransferSpeed(double bytesPerSecond) => bytesPerSecond switch
    {
        < 1_000 => string.Create(CultureInfo.CurrentCulture, $"{bytesPerSecond:0} B/s"),
        < 1_000_000 => string.Create(CultureInfo.CurrentCulture, $"{bytesPerSecond / 1e3:0.#} KB/s"),
        < 1_000_000_000 => string.Create(CultureInfo.CurrentCulture, $"{bytesPerSecond / 1e6:0.#} MB/s"),
        _ => string.Create(CultureInfo.CurrentCulture, $"{bytesPerSecond / 1e9:0.##} GB/s"),
    };
    public static string TransferEta(TimeSpan remaining)
    {
        if (remaining.TotalSeconds < 1)
            return T("< 1s left", "剩余不到 1 秒", "残り 1 秒未満", "剩餘不到 1 秒");
        var total = (long)Math.Ceiling(remaining.TotalSeconds);
        if (total < 60)
            return T($"{total}s left", $"剩余 {total} 秒", $"残り {total} 秒", $"剩餘 {total} 秒");
        if (total < 3600)
        {
            var m = total / 60;
            var s = total % 60;
            return s == 0
                ? T($"{m}m left", $"剩余 {m} 分", $"残り {m} 分", $"剩餘 {m} 分")
                : T($"{m}m {s}s left", $"剩余 {m} 分 {s} 秒", $"残り {m} 分 {s} 秒", $"剩餘 {m} 分 {s} 秒");
        }
        var h = total / 3600;
        var remM = (total % 3600) / 60;
        return remM == 0
            ? T($"{h}h left", $"剩余 {h} 小时", $"残り {h} 時間", $"剩餘 {h} 小時")
            : T($"{h}h {remM}m left", $"剩余 {h} 小时 {remM} 分", $"残り {h} 時間 {remM} 分", $"剩餘 {h} 小時 {remM} 分");
    }
    public static string Uploading(string name, double progress) => T(
        string.Create(CultureInfo.CurrentCulture, $"Copying {name} to the handheld… {progress:P0}"),
        string.Create(CultureInfo.CurrentCulture, $"正在把 {name} 拷到掌机… {progress:P0}"),
        string.Create(CultureInfo.CurrentCulture, $"{name} を携帯ゲーム機にコピー中… {progress:P0}"),
        string.Create(CultureInfo.CurrentCulture, $"正在把 {name} 拷到掌機… {progress:P0}"));
    public static string DownloadingFile(string name, long bytes) => T($"Copying {name} to this PC… {Size(bytes)}", $"正在把 {name} 拷到这台电脑… {Size(bytes)}",
        $"{name} をこの PC にコピー中… {Size(bytes)}", $"正在把 {name} 拷到這台電腦… {Size(bytes)}");
    public static string Model => T("Model", "型号", "モデル", "型號");
    public static string GizletOsLauncher => T("Gizlet OS", "质子 OS", "Gizlet OS", "質子 OS");
    public static string GizletOsVersion(string version) => T($"Gizlet OS {version}", $"质子 OS {version}", $"Gizlet OS {version}", $"質子 OS {version}");
    public static string Runtime => T("Runtime", "Runtime", "ランタイム", "Runtime");
    public static string BaseSystem => T("Base system", "基础系统", "ベースシステム", "基礎系統");
    public static string Kernel => T("Kernel", "内核", "カーネル", "核心");
    public static string StorageLine(string free, string total, string fs) => T($"{free} free of {total} · {fs}", $"共 {total}，剩余 {free} · {fs}",
        $"{total} 中 {free} 空き · {fs}", $"共 {total}，剩餘 {free} · {fs}");
    public static string Restart => T("Restart", "重启", "再起動", "重新啟動");
    public static string RestartBody => T("Restarting the Launcher closes the app running on the handheld. Restarting the handheld ends this connection until it is back.",
        "重启启动器会关闭掌机上正在运行的应用；重启掌机会断开这次连接，等它开机后再连。",
        "ランチャーを再起動すると、携帯ゲーム機で実行中のアプリが終了します。携帯ゲーム機を再起動すると、起動し直すまでこの接続は切れます。",
        "重新啟動啟動器會關閉掌機上正在運行的應用；重新啟動掌機會中斷這次連線，等它開機後再連。");
    public static string RestartLauncher => T("Restart Launcher", "重启启动器", "ランチャーを再起動", "重新啟動啟動器");
    public static string RestartHandheld => T("Restart handheld", "重启掌机", "携帯ゲーム機を再起動", "重新啟動掌機");
    public static string RestartLauncherTitle => T("Restart the handheld's Launcher?", "重启掌机的启动器？", "携帯ゲーム機のランチャーを再起動しますか？", "重新啟動掌機的啟動器？");
    public static string RestartLauncherBody => T("The app running on the handheld closes.", "掌机上正在运行的应用会被关闭。", "携帯ゲーム機で実行中のアプリは終了します。", "掌機上正在運行的應用會被關閉。");
    public static string RestartHandheldTitle => T("Restart the handheld?", "重启掌机？", "携帯ゲーム機を再起動しますか？", "重新啟動掌機？");
    public static string RestartHandheldBody => T("The handheld restarts and this connection ends. Connect again once it is back.", "掌机会重启，这次连接随之断开。等它开机后再连接。",
        "携帯ゲーム機が再起動し、この接続は切れます。起動したらもう一度接続してください。", "掌機會重新啟動，這次連線隨之中斷。等它開機後再連線。");
    public static string LauncherRestarting => T("The handheld's Launcher is restarting.", "掌机的启动器正在重启。", "携帯ゲーム機のランチャーを再起動しています。", "掌機的啟動器正在重新啟動。");
    public static string HandheldRestarting => T("The handheld is restarting.", "掌机正在重启。", "携帯ゲーム機を再起動しています。", "掌機正在重新啟動。");
    public static string UpdateFromFile => T("Update from a file", "从文件更新", "ファイルから更新", "從檔案更新");
    public static string UpdateFromFileBody => T("A signed Launcher bundle (.gizlet) runs after the handheld restarts. A runtime image (.sqfs) is used by the apps opened afterwards.",
        "签名的启动器包（.gizlet）在掌机重启后生效；runtime 镜像（.sqfs）对之后打开的应用生效。",
        "署名付きランチャーバンドル（.gizlet）は携帯ゲーム機の再起動後に使われます。ランタイムイメージ（.sqfs）はその後に開くアプリで使われます。",
        "簽名的啟動器包（.gizlet）在掌機重新啟動後生效；runtime 映像檔（.sqfs）對之後開啟的應用生效。");
    public static string UpdateLauncherFile => T("Launcher bundle…", "启动器包…", "ランチャーバンドル…", "啟動器包…");
    public static string UpdateRuntimeFile => T("Runtime image…", "Runtime 镜像…", "ランタイムイメージ…", "Runtime 映像檔…");
    public static string Done => T("Done.", "完成。", "完了しました。", "完成。");
    public static string HandheldLog => T("Log", "日志", "ログ", "日誌");
    public static string ShowLog => T("Show log", "显示日志", "ログを表示", "顯示日誌");
    public static string LogSource => T("Log source", "日志来源", "ログソース", "日誌來源");
    public static string LogSourceAll => T("All (this boot)", "全部（本次开机）", "すべて（今回の起動）", "全部（本次開機）");
    public static string LogSourceSession => T("Launcher and apps (console)", "Launcher 和应用（控制台）", "Launcher とアプリ（コンソール）", "Launcher 與應用（主控台）");
    public static string LogSourcePower => T("Power & sleep", "电源与休眠", "電源とスリープ", "電源與休眠");
    public static string LogSourceRemote => T("Remote Connection", "远程连接", "リモート接続", "遠端連線");
    public static string LogSourceAi => T("AI gateway", "AI 网关", "AI ゲートウェイ", "AI 閘道");
    public static string LogSourceService(string name) => T($"Service · {name}", $"服务 · {name}", $"サービス · {name}", $"服務 · {name}");
    public static string HandheldLogClearedHint => T(
        "History cleared. Click Refresh to show new log lines only.",
        "已清空历史日志，点击「刷新」仅显示之后的新日志。",
        "履歴を消去しました。「更新」を押すと以降の新しいログのみ表示します。",
        "已清空歷史日誌，點擊「重新整理」僅顯示之後的新日誌。");
    public static string HandheldLogEmpty => T("No log lines yet.", "暂无日志。", "ログはまだありません。", "暫無日誌。");

    // USB reverse network sharing
    public static string ConnectedViaUsb => T("Connected via USB", "已通过 USB 连接", "USB で接続済み", "已透過 USB 連線");
    public static string SharePcInternet => T("Share this PC's internet", "共享本机网络给掌机", "この PC のインターネットを共有", "共享本機網路給掌機");
    public static string UsbSharingOn => T("Connected via USB · Sharing internet", "已通过 USB 连接 · 正在共享网络", "USB で接続済み · インターネット共有中", "已透過 USB 連線 · 正在共享網路");
    public static string UsbSharingOff => T("Connected via USB · Internet sharing off", "已通过 USB 连接 · 未共享网络", "USB で接続済み · インターネット共有オフ", "已透過 USB 連線 · 未共享網路");
    public static string UsbGamepadChip => T("Gamepad", "手柄", "ゲームパッド", "手把");
    public static string UseAsGamepad => T("Use as PC gamepad", "作为电脑手柄", "ゲームパッドとして使う", "作為電腦手把");
    public static string UsbStatus(bool sharing, bool gamepadActive)
    {
        if (!gamepadActive) return sharing ? UsbSharingOn : UsbSharingOff;
        return sharing
            ? T("Connected via USB · Sharing internet · Gamepad active",
                "已通过 USB 连接 · 正在共享网络 · 手柄已启用",
                "USB で接続済み · インターネット共有中 · ゲームパッド有効",
                "已透過 USB 連線 · 正在共享網路 · 手把已啟用")
            : T("Connected via USB · Gamepad active",
                "已通过 USB 连接 · 手柄已启用",
                "USB で接続済み · ゲームパッド有効",
                "已透過 USB 連線 · 手把已啟用");
    }
    public static string UsbSignedOutHint => T(
        "Internet sharing works without signing in. Sign in to Gizlet below to manage apps and files over USB.",
        "无需登录即可共享网络。登录后可通过 USB 管理应用和文件。",
        "サインインせずにインターネット共有を使えます。USB でアプリやファイルを管理するには下でサインインしてください。",
        "無需登入即可共享網路。登入後可透過 USB 管理應用與檔案。");
    public static string UsbHandheldUnsignedHint => T(
        "Not signed in on the handheld yet — open Settings → Remote Connection on the handheld to sign in using this PC's internet.",
        "掌机尚未登录 — 可直接用这台电脑共享的网络，在掌机的 设置 → 远程连接 里登录。",
        "携帯ゲーム機はまだサインインしていません。この PC の共有インターネットを使って、携帯ゲーム機の 設定 → リモート接続 からサインインできます。",
        "掌機尚未登入 — 可直接用這台電腦共享的網路，在掌機的 設定 → 遠端連線 裡登入。");
    public static string UsbOtherAccountHint => T(
        "Signed in to another Gizlet account — internet sharing only.",
        "已登录其他 Gizlet 账号 — 仅共享网络。",
        "別の Gizlet アカウントでサインイン済み — インターネット共有のみ。",
        "已登入其他 Gizlet 帳號 — 僅共享網路。");

    public static string Size(long bytes) =>
        bytes >= 1_000_000_000 ? string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e9:0.#} GB") : string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e6:0} MB");

    public static string Error(Exception e) => e switch
    {
        LocalTransferException local => LocalTransferError(local),
        GizletException { Error: GizletError.DiskVerifyFailed, Offset: var offset } => CardVerifyFailed(offset),
        GizletException { Error: GizletError.DiskWriteFailed, Detail: var detail } => DiskWriteFailed(detail),
        GizletException { Error: GizletError.ImageBadLayout, Detail: var detail } => ImageBadLayout(detail),
        GizletException { Error: GizletError.CardUpdateBootFilesRestoreFailed, Detail: var detail } => CardBootFilesRestoreFailed(detail),
        GizletException g => Error(g.Error),
        HttpRequestException or TaskCanceledException => T("the network did not answer", "网络没有响应", "ネットワークから応答がありません", "網路沒有響應"),
        _ => e.Message,
    };

    static string LocalTransferLead(LocalTransferStage stage, string name)
    {
        if (name.Length > 0)
        {
            return stage switch
            {
                LocalTransferStage.Scan => T(
                    $"Couldn't scan source “{name}” on this PC",
                    $"无法扫描电脑上的源文件「{name}」",
                    $"この PC のソース「{name}」をスキャンできません",
                    $"無法掃描電腦上的來源檔案「{name}」"),
                LocalTransferStage.Open => T(
                    $"Couldn't open source file “{name}” on this PC",
                    $"无法打开电脑上的源文件「{name}」",
                    $"この PC のソースファイル「{name}」を開けません",
                    $"無法開啟電腦上的來源檔案「{name}」"),
                LocalTransferStage.Write => T(
                    $"Couldn't write “{name}” on this PC",
                    $"无法写入电脑上的目标文件「{name}」",
                    $"この PC の「{name}」に書き込めません",
                    $"無法寫入電腦上的目標檔案「{name}」"),
                _ => T(
                    $"Couldn't read source file “{name}” on this PC",
                    $"无法读取电脑上的源文件「{name}」",
                    $"この PC のソースファイル「{name}」を読み取れません",
                    $"無法讀取電腦上的來源檔案「{name}」"),
            };
        }
        return stage switch
        {
            LocalTransferStage.Scan => T(
                "Couldn't scan the selected files on this PC",
                "无法扫描电脑上所选的文件",
                "この PC で選択したファイルをスキャンできません",
                "無法掃描電腦上所選的檔案"),
            LocalTransferStage.Open => T(
                "Couldn't open the source file on this PC",
                "无法打开电脑上的源文件",
                "この PC のソースファイルを開けません",
                "無法開啟電腦上的來源檔案"),
            LocalTransferStage.Write => T(
                "Couldn't write the destination file on this PC",
                "无法写入电脑上的目标文件",
                "この PC の保存先ファイルに書き込めません",
                "無法寫入電腦上的目標檔案"),
            _ => T(
                "Couldn't read the source file on this PC",
                "无法读取电脑上的源文件",
                "この PC のソースファイルを読み取れません",
                "無法讀取電腦上的來源檔案"),
        };
    }

    /// <summary>Localized, actionable message for a local PC file I/O failure during handheld or TF card transfer.</summary>
    public static string LocalTransferError(LocalTransferException e)
    {
        if (e.Kind == LocalTransferFailureKind.VirtualSource)
        {
            return T(
                "The selected item does not have a regular local file path on this PC (such as an MTP phone, archive preview, or virtual shell folder). Copy it to a regular local folder (such as Desktop) and try again.",
                "所选项目不是电脑上的常规本地文件路径（例如手机 MTP 设备、压缩包内预览或虚拟目录）。请先将文件复制到电脑本地普通文件夹（如桌面）后再试。",
                "選択された項目にはこの PC 上の通常のローカルパスがありません（MTP 機器、圧縮ファイル内プレビュー、仮想フォルダーなど）。PC の通常のローカルフォルダー（デスクトップなど）にコピーしてからやり直してください。",
                "所選項目不是電腦上的一般本機檔案路徑（例如手機 MTP 裝置、壓縮檔內預覽或虛擬資料夾）。請先將檔案複製到電腦本機一般資料夾（如桌面）後再試。");
        }

        var lead = LocalTransferLead(e.Stage, e.DisplayName);
        var includeOs = e.Kind is LocalTransferFailureKind.DeviceUnavailable or LocalTransferFailureKind.Other;
        var detail = e.FormatReasonDetail(includeOs);
        var enDetail = detail is { Length: > 0 } ? $" ({detail})" : "";
        var cjkDetail = detail is { Length: > 0 } ? $"（{detail}）" : "";
        var writing = e.Stage == LocalTransferStage.Write;

        return e.Kind switch
        {
            LocalTransferFailureKind.DeviceUnavailable when writing => T(
                $"{lead}: the destination drive, card reader, or virtual/cloud volume is unavailable{enDetail}. Choose a regular local folder on this PC (such as Desktop) and try again.",
                $"{lead}：目标磁盘、读卡器或虚拟网盘不可用{cjkDetail}。请改选电脑本地普通文件夹（如桌面）后重试。",
                $"{lead}：保存先のドライブ、カードリーダー、または仮想／クラウドドライブが利用できません{cjkDetail}。PC の通常のローカルフォルダー（デスクトップなど）を選んでやり直してください。",
                $"{lead}：目標磁碟、讀卡機或虛擬雲端磁碟無法使用{cjkDetail}。請改選電腦本機一般資料夾（如桌面）後重試。"),
            LocalTransferFailureKind.DeviceUnavailable => T(
                $"{lead}: its drive, card reader, or virtual/cloud volume is unavailable{enDetail}. Copy the file to a regular local folder on this PC (such as Desktop) and try again.",
                $"{lead}：所在磁盘、读卡器或虚拟网盘不可用{cjkDetail}。请先将文件复制到电脑本地普通文件夹（如桌面）后再试。",
                $"{lead}：ドライブ、カードリーダー、または仮想／クラウドドライブが利用できません{cjkDetail}。PC の通常のローカルフォルダー（デスクトップなど）にコピーしてからやり直してください。",
                $"{lead}：所在磁碟、讀卡機或虛擬雲端磁碟無法使用{cjkDetail}。請先將檔案複製到電腦本機一般資料夾（如桌面）後再試。"),
            LocalTransferFailureKind.NotFound when writing => T(
                $"{lead}: the destination folder no longer exists{enDetail}. Check that its drive is still connected and choose the folder again.",
                $"{lead}：目标文件夹不存在{cjkDetail}。请确认所在磁盘仍已连接后重新选择保存目录。",
                $"{lead}：保存先フォルダーが見つかりません{cjkDetail}。ドライブが接続されているか確認して、もう一度保存先を選んでください。",
                $"{lead}：目標資料夾不存在{cjkDetail}。請確認所在磁碟仍已連線後重新選擇儲存目錄。"),
            LocalTransferFailureKind.NotFound => T(
                $"{lead}: the file or folder could not be found{enDetail}. Check that it wasn't moved or deleted and its drive is still connected.",
                $"{lead}：找不到该文件或所在路径{cjkDetail}。请确认文件未被移动或删除，且所在磁盘仍已连接。",
                $"{lead}：ファイルまたはパスが見つかりません{cjkDetail}。移動・削除されていないか、ドライブが接続されたままか確認してください。",
                $"{lead}：找不到該檔案或所在路徑{cjkDetail}。請確認檔案未被移動或刪除，且所在磁碟仍已連線。"),
            LocalTransferFailureKind.AccessDenied when writing => T(
                $"{lead}: Windows denied permission to write there{enDetail}. Choose a writable local folder (such as Desktop or Downloads) and try again.",
                $"{lead}：没有写入权限{cjkDetail}。请改选可写的本地文件夹（如桌面或下载）后重试。",
                $"{lead}：書き込み権限がありません{cjkDetail}。書き込み可能なローカルフォルダー（デスクトップやダウンロードなど）を選んでやり直してください。",
                $"{lead}：沒有寫入權限{cjkDetail}。請改選可寫入的本機資料夾（如桌面或下載）後重試。"),
            LocalTransferFailureKind.AccessDenied => T(
                $"{lead}: Windows denied permission to read it{enDetail}. Check file permissions, or copy it to a regular local folder (such as Desktop) and try again.",
                $"{lead}：没有读取权限{cjkDetail}。请检查文件权限，或先复制到桌面等本地普通文件夹后再试。",
                $"{lead}：読み取り権限がありません{cjkDetail}。アクセス権を確認するか、デスクトップなどのローカルフォルダーにコピーしてからやり直してください。",
                $"{lead}：沒有讀取權限{cjkDetail}。請檢查檔案權限，或先複製到桌面等本機一般資料夾後再試。"),
            LocalTransferFailureKind.FileInUse => T(
                $"{lead}: it is in use by another program{enDetail}. Close the program using it and try again.",
                $"{lead}：文件正被其他程序占用{cjkDetail}。请关闭正在使用该文件的程序后重试。",
                $"{lead}：別のプログラムで使用中です{cjkDetail}。そのプログラムを閉じてからやり直してください。",
                $"{lead}：檔案正被其他程式使用{cjkDetail}。請關閉正在使用該檔案的程式後重試。"),
            LocalTransferFailureKind.DiskFull => T(
                $"{lead}: the destination drive is out of space{enDetail}. Free up space or choose another local folder and try again.",
                $"{lead}：目标磁盘空间不足{cjkDetail}。请清理磁盘空间或改选其他本地文件夹后重试。",
                $"{lead}：保存先ドライブの空き容量が不足しています{cjkDetail}。空き容量を確保するか、別のローカルフォルダーを選んでやり直してください。",
                $"{lead}：目標磁碟空間不足{cjkDetail}。請清理磁碟空間或改選其他本機資料夾後重試。"),
            LocalTransferFailureKind.FileChanged => T(
                $"{lead}: the file changed while it was being read. Wait for other programs to finish writing or syncing it, then try again.",
                $"{lead}：文件在读取过程中发生了变化。请等待其他程序写入或同步完成后再试。",
                $"{lead}：読み取り中にファイルが変更されました。他のプログラムによる書き込みや同期が終わってからやり直してください。",
                $"{lead}：檔案在讀取過程中發生了變化。請等待其他程式寫入或同步完成後再試。"),
            LocalTransferFailureKind.NestingTooDeep => T(
                $"{lead}: folders are nested more than {LocalTransferScan.MaxDepth} levels deep.",
                $"{lead}：文件夹嵌套超过了 {LocalTransferScan.MaxDepth} 层。",
                $"{lead}：フォルダーの階層が {LocalTransferScan.MaxDepth} 段階を超えています。",
                $"{lead}：資料夾巢狀層數超過了 {LocalTransferScan.MaxDepth} 層。"),
            _ when writing => T(
                $"{lead}{enDetail}. Check that the destination folder is writable, or choose a regular local folder on this PC and try again.",
                $"{lead}{cjkDetail}。请确认目标位置可写，或改选电脑本地普通文件夹后重试。",
                $"{lead}{cjkDetail}。保存先が書き込み可能か確認するか、PC の通常のローカルフォルダーを選んでやり直してください。",
                $"{lead}{cjkDetail}。請確認目標位置可寫入，或改選電腦本機一般資料夾後重試。"),
            _ => T(
                $"{lead}{enDetail}. Check that the file is accessible on this PC, or copy it to a regular local folder (such as Desktop) and try again.",
                $"{lead}{cjkDetail}。请确认电脑上的源文件可正常读取，或先复制到桌面等本地普通文件夹后再试。",
                $"{lead}{cjkDetail}。この PC でファイルが読み取れるか確認するか、デスクトップなどのローカルフォルダーにコピーしてからやり直してください。",
                $"{lead}{cjkDetail}。請確認電腦上的來源檔案可正常讀取，或先複製到桌面等本機一般資料夾後再試。"),
        };
    }

    public static string Error(GizletError error) => error switch
    {
        GizletError.PackageUnreadable => T("the package is not a valid .gzl file", "安装包不是有效的 .gzl 文件", "有効な.gzlファイルではありません", "安裝包不是有效的 .gzl 檔案"),
        GizletError.PackageTooLarge => T("the package is too large", "安装包太大", "パッケージが大きすぎます", "安裝包太大"),
        GizletError.PackageBadPath or GizletError.PackageLink or GizletError.PackageDuplicatePath or GizletError.PackageEncrypted =>
            T("the package contains files that cannot be installed safely", "安装包里有无法安全安装的文件", "安全にインストールできないファイルがパッケージに含まれています", "安裝包里有無法安全安裝的檔案"),
        GizletError.PackageNoManifest or GizletError.PackageBadManifest => T("the package's manifest.json is missing or invalid", "安装包的 manifest.json 缺失或无效", "パッケージのmanifest.jsonが見つからないか、無効です", "安裝包的 manifest.json 缺失或無效"),
        GizletError.PackageChecksums => T("the package's files do not match its CHECKSUMS", "安装包内的文件与 CHECKSUMS 不一致", "パッケージのファイルがCHECKSUMSと一致しません", "安裝包內的檔案與 CHECKSUMS 不一致"),
        GizletError.PackageMissingAsset => T("a companion .gzla asset pack required by this package is missing", "缺少此安装包所需的配套 .gzla 资源包", "このパッケージに必要な .gzla アセットパックが見つかりません", "缺少此安裝包所需的配套 .gzla 資源包"),
        GizletError.PackageBadAsset => T("a companion .gzla asset pack is damaged or does not match the package", "配套的 .gzla 资源包已损坏或与安装包不匹配", "付属の .gzla アセットパックが破損しているか、パッケージと一致しません", "配套的 .gzla 資源包已損壞或與安裝包不相符"),
        GizletError.AssetReuseInvalid => T("the installed asset pack failed verification and must be downloaded again", "已安装的资源包校验未通过，需要重新下载", "インストール済みのアセットパックの検証に失敗したため、再ダウンロードが必要です", "已安裝的資源包驗證未通過，需要重新下載"),
        GizletError.PackageService => T("background services do not run on Windows", "后台服务不能在 Windows 上运行", "バックグラウンドサービスはWindowsでは動作しません", "後台服務不能在 Windows 上運行"),
        GizletError.PackageWrongPlatform => T("the package is not for Windows on this PC's processor", "这个安装包不适用于这台电脑的 Windows 和处理器", "このパッケージはこのPCのWindowsまたはプロセッサーに対応していません", "這個安裝包不適用於這台電腦的 Windows 和處理器"),
        GizletError.PackageNoEntry or GizletError.PackageEntryNotExecutable => T("the package's program is not a Windows program for this PC", "安装包里的程序不是适用于这台电脑的 Windows 程序", "パッケージのプログラムはこのPCのWindowsで実行できません", "安裝包里的程式不是適用於這台電腦的 Windows 程式"),
        GizletError.PackageDownloadMismatch => T("the download was damaged; try again", "下载的文件已损坏，请重试", "ダウンロードしたファイルが破損しています。もう一度お試しください", "下載的檔案已損壞，請重試"),
        GizletError.AppDataLink => T("the app's shared folder path contains a link or junction", "应用的共享文件夹路径中存在符号链接或目录联接", "アプリの共有フォルダーのパスにリンクまたはジャンクションがあります", "應用程式的共用資料夾路徑中有符號連結或目錄連接點"),
        GizletError.AppRunning => T("the app is running; close it first", "应用正在运行，请先关闭", "アプリは実行中です。先に終了してください", "應用正在運行，請先關閉"),
        GizletError.AppNotInstalled => T("the app is not installed", "应用未安装", "アプリはインストールされていません", "應用未安裝"),
        GizletError.ProfileNotFound => T("the profile no longer exists", "这个 Profile 已不存在", "プロフィールはすでに削除されています", "這個 Profile 已不存在"),
        GizletError.ProfileCurrent => T("the current profile cannot be deleted", "不能删除当前 Profile", "使用中のプロフィールは削除できません", "不能刪除目前 Profile"),
        GizletError.ProfileLast => T("the last profile cannot be deleted", "不能删除最后一个 Profile", "最後のプロフィールは削除できません", "不能刪除最後一個 Profile"),
        GizletError.ProfileBadName => T("choose another name (1 to 40 characters, not used by another profile)", "请换一个名称（1 到 40 个字符，不能与其他 Profile 重复）", "ほかのプロフィールで使われていない名前を1～40文字で入力してください", "請換一個名稱（1 到 40 個字符，不能與其他 Profile 重復）"),
        GizletError.StoreUnavailable => T("the Store cannot be reached", "无法连接商店", "ストアに接続できません", "無法連接商店"),
        GizletError.StoreNoPackage => T("there is no package for this PC", "没有适合这台电脑的安装包", "このPC用のパッケージがありません", "沒有適合這台電腦的安裝包"),
        GizletError.StoreNotReady => T("the release is still being checked; try again in a minute", "这个版本还在检查中，请一分钟后再试", "リリースを確認中です。1分ほどしてからお試しください", "這個版本還在檢查中，請一分鐘後再試"),
        GizletError.DownloadTimedOut => T("the download timed out; check the connection and try again", "下载超时，请检查网络后重试", "ダウンロードがタイムアウトしました。ネットワーク接続を確認してもう一度お試しください", "下載逾時，請檢查網路後重試"),
        GizletError.StoreLauncherUpgradeRequired => T("this release requires a newer version of Gizlet Launcher", "此版本需要更新 Gizlet 启动器后才能安装", "このリリースをインストールするには新しいバージョンの Gizlet ランチャーが必要です", "此版本需要更新 Gizlet 啟動器後才能安裝"),
        GizletError.CardInboxUpgradeRequired => CardInboxUpgradeRequired,
        GizletError.AssetRequired => T("a required asset pack cannot be removed", "必需的资源包无法卸载", "必須のアセットパックは削除できません", "必需的資源包無法解除安裝"),
        GizletError.AssetVersionOutdated => T("this expansion pack is no longer available for the installed version; update the base app first", "当前版本对应的扩展包已被回收，请先更新应用本体后再下载", "この拡張パックは現在のバージョンでは取得できません。先にアプリ本体を更新してください", "目前版本對應的擴充包已被回收，請先更新應用本體後再下載"),
        GizletError.AssetSlotMissing => T("a required local game asset is not configured yet — open Assets & Expansions to bind or scan it", "缺少必需的本地游戏资源 — 请打开「资源与扩展包」绑定路径或扫描", "必須のローカルゲームアセットが未設定です。「アセットと拡張パック」から指定またはスキャンしてください", "缺少必需的本機遊戲資源 — 請開啟「資源與擴充包」綁定路徑或掃描"),
        GizletError.AssetSlotOffline => T("the bound local asset path or removable card is currently offline", "已绑定的本地资源路径或原厂 TF 卡当前不在线", "指定済みのローカルアセットまたはリムーバブルカードがオフラインです", "已綁定的本機資源路徑或原廠 TF 卡目前離線"),
        GizletError.SensitivePathForbidden => T("this system or sensitive folder cannot be scanned or bound", "不允许扫描或绑定此系统或敏感目录", "このシステムまたは機密フォルダーはスキャン・指定できません", "不允許掃描或綁定此系統或敏感資料夾"),
        GizletError.SignatureInvalid => T("the signature is not valid", "签名无效", "署名が無効です", "簽名無效"),
        GizletError.UpdateBadManifest => T("the update information is invalid", "更新信息无效", "更新情報が無効です", "更新資訊無效"),
        GizletError.UpdateDownloadMismatch => T("the downloaded installer does not match", "下载的安装程序校验不一致", "ダウンロードしたインストーラーが一致しません", "下載的安裝程式驗證不一致"),
        GizletError.UpdatePublisher => T("the installer is not signed by Gizlet", "安装程序没有 Gizlet 的签名", "インストーラーにはGizletの署名がありません", "安裝程式沒有 Gizlet 的簽名"),
        GizletError.ImageBadChecksum => T("the image does not match its checksum", "镜像校验不一致", "イメージのチェックサムが一致しません", "映像檔驗證不一致"),
        GizletError.ImageBadLayout => ImageBadLayout(null),
        GizletError.ImageNotLocal => T(
            @"the image must be on a local drive (network and \\wsl$ paths are not supported); copy it to a local folder and try again",
            @"镜像文件必须位于本机磁盘（不支持网络路径或 \\wsl$ 路径），请先复制到本地文件夹再试",
            @"イメージはローカルドライブに置く必要があります（ネットワークや \\wsl$ パスは非対応）。ローカルフォルダーにコピーしてからやり直してください",
            @"映像檔必須位於本機磁碟（不支援網路路徑或 \\wsl$ 路徑），請先複製到本機資料夾再試"),
        GizletError.ImageNotRegularFile => T(
            "the image must be a regular local file (not a symbolic link or folder); copy the file to a local folder and try again",
            "镜像必须是本地常规文件（不能是符号链接或文件夹），请先复制实体文件到本地再试",
            "イメージは通常のローカルファイルである必要があります（シンボリックリンクやフォルダー不可）。実体ファイルをローカルにコピーしてからやり直してください",
            "映像檔必須是本機一般檔案（不能是符號連結或資料夾），請先複製實體檔案到本機再試"),
        GizletError.ImageTooLarge => T("the image is larger than the card", "镜像比卡还大", "イメージがカードの容量を超えています", "映像檔比卡還大"),
        GizletError.DiskChanged => T("the card changed or was taken out; nothing was written", "卡被更换或拔出，未写入任何内容", "カードが交換または取り外されたため、書き込みは行われませんでした", "卡被更換或拔出，未寫入任何內容"),
        GizletError.DiskNotEligible => T("this disk may not be written", "不允许写入这个磁盘", "このディスクには書き込めません", "不允許寫入這個磁碟"),
        GizletError.DiskWriteFailed => DiskWriteFailed(null),
        GizletError.DiskVerifyFailed => CardVerifyFailed(null),
        GizletError.CardUpdateIncompatible => T("The card and image need matching Gizlet OS partitions and the local profiles layout. Nothing was written.",
            "卡片与镜像须使用相同的质子 OS 分区及本地用户资料布局。没有写入任何内容。",
            "カードとイメージのGizlet OSパーティションおよびローカルプロフィールの構成が一致している必要があります。書き込みは行われませんでした。",
            "卡片與映像檔須使用相同的質子 OS 分割區及本機使用者資料配置。沒有寫入任何內容。"),
        GizletError.CardUpdateModel => T("Cannot verify that this image supports this card's board and display. Keep this card and use a spare card for a fresh installation.",
            "无法确认这个镜像支持这张卡的主板和屏幕。请保留这张卡，用另一张卡全新安装。",
            "このイメージがこのカードのボードと画面に対応しているか確認できません。このカードはそのままにして、予備のカードに新しくインストールしてください。",
            "無法確認這個映像檔支援這張卡的主機板和螢幕。請保留這張卡，用另一張卡全新安裝。"),
        GizletError.HandheldWrongTarget => T("the package is not for this handheld", "这个包不适用于这台掌机", "このパッケージはこの携帯ゲーム機向けではありません", "這個包不適用於這台掌機"),
        GizletError.HandheldNeedsFull => T("the package needs a full-tier handheld", "这个包需要 full 档的掌机", "このパッケージにはfullティアの携帯ゲーム機が必要です", "這個包需要 full 檔的掌機"),
        GizletError.HandheldBadId => T("the package's ID is not valid", "包 ID 无效", "パッケージのIDが無効です", "包 ID 無效"),
        GizletError.CardToolMissing => T("the card tool (gizlet-card) is missing or is not the one this Launcher was installed with; reinstall the Launcher", "读写卡的工具（gizlet-card）缺失，或不是随这个启动器安装的那一个，请重新安装启动器", "カードツール（gizlet-card）が見つからないか、ランチャーに付属のものと一致しません。ランチャーを再インストールしてください", "讀寫卡的工具（gizlet-card）缺失，或不是隨這個啟動器安裝的那一個，請重新安裝啟動器"),
        GizletError.CardUpdateBootFiles => T("Cannot safely preserve setup.ini or authorized_keys on GIZLETBOOT. Nothing was written.",
            "无法安全保留 GIZLETBOOT 上的 setup.ini 或 authorized_keys。没有写入任何内容。",
            "GIZLETBOOT 上の setup.ini または authorized_keys を安全に退避できませんでした。書き込みは行われませんでした。",
            "無法安全保留 GIZLETBOOT 上的 setup.ini 或 authorized_keys。沒有寫入任何內容。"),
        GizletError.CardUpdateBootFilesRestoreFailed => CardBootFilesRestoreFailed(null),
        GizletError.CardUpdateDowngrade => T("This card already uses the 4-partition storage-v2 layout and cannot be updated with an older Gizlet OS image. Use a newer Gizlet OS image, or choose Erase and write… to start fresh. Nothing was written.",
            "这张卡已使用新版 4 分区（storage-v2）存储布局，无法用旧版质子 OS 镜像保留数据更新。请改用新版质子 OS 镜像，或选择「抹掉并写入…」重新刷卡。没有写入任何内容。",
            "このカードは 4 パーティション（storage-v2）構成のため、古い Gizlet OS イメージではデータを保持したまま更新できません。新しい Gizlet OS イメージを使うか、「消去して書き込む…」で新しく書き込んでください。書き込みは行われませんでした。",
            "這張卡已使用新版 4 分割區（storage-v2）儲存配置，無法用舊版質子 OS 映像檔保留資料更新。請改用新版質子 OS 映像檔，或選擇「清除並寫入…」重新刷卡。沒有寫入任何內容。"),
        _ => error.ToString(),
    };

    public static string ImageBadLayout(string? detail)
    {
        var trimmed = detail?.Trim();
        return trimmed is { Length: > 0 }
            ? T($"the file is not a valid Gizlet OS image ({trimmed})",
                $"这个文件不是有效的质子 OS 镜像（{trimmed}）",
                $"有効な Gizlet OS イメージではありません（{trimmed}）",
                $"這個檔案不是有效的質子 OS 映像檔（{trimmed}）")
            : T("the file is not a valid Gizlet OS image",
                "这个文件不是有效的质子 OS 镜像",
                "有効な Gizlet OS イメージではありません",
                "這個檔案不是有效的質子 OS 映像檔");
    }

    public static string DiskWriteFailed(string? detail)
    {
        var trimmed = detail?.Trim();
        return trimmed is { Length: > 0 }
            ? T($"writing failed ({trimmed}); the card may need to be written again",
                $"写入失败（{trimmed}），可能需要重新写卡",
                $"書き込みに失敗しました（{trimmed}）。カードに書き込み直す必要がある場合があります",
                $"寫入失敗（{trimmed}），可能需要重新寫卡")
            : T("writing failed; the card may need to be written again",
                "写入失败，可能需要重新写卡",
                "書き込みに失敗しました。カードに書き込み直す必要がある場合があります",
                "寫入失敗，可能需要重新寫卡");
    }

    public static string CardBootFilesRestoreFailed(string? detail) => detail is { Length: > 0 }
        ? T($"The system was updated, but setup.ini or authorized_keys could not be written back and verified on GIZLETBOOT ({detail}). Copy them back to GIZLETBOOT manually. Details were saved to device/launcher.log.",
            $"系统已更新，但没能将 setup.ini 或 authorized_keys 写回 GIZLETBOOT 并完成校验（{detail}）。请手动把它们拷回 GIZLETBOOT 根目录。详细日志已写入 device/launcher.log。",
            $"システムは更新されましたが、setup.ini または authorized_keys を GIZLETBOOT に書き戻して検証できませんでした（{detail}）。手動で GIZLETBOOT のルートへ戻してください。詳細は device/launcher.log に記録されています。",
            $"系統已更新，但沒能將 setup.ini 或 authorized_keys 寫回 GIZLETBOOT 並完成驗證（{detail}）。請手動把它們拷回 GIZLETBOOT 根目錄。詳細日誌已寫入 device/launcher.log。")
        : T("The system was updated, but setup.ini or authorized_keys could not be written back and verified on GIZLETBOOT. Copy them back to GIZLETBOOT manually. Details were saved to device/launcher.log.",
            "系统已更新，但没能将 setup.ini 或 authorized_keys 写回 GIZLETBOOT 并完成校验。请手动把它们拷回 GIZLETBOOT 根目录。详细日志已写入 device/launcher.log。",
            "システムは更新されましたが、setup.ini または authorized_keys を GIZLETBOOT に書き戻して検証できませんでした。手動で GIZLETBOOT のルートへ戻してください。詳細は device/launcher.log に記録されています。",
            "系統已更新，但沒能將 setup.ini 或 authorized_keys 寫回 GIZLETBOOT 並完成驗證。請手動把它們拷回 GIZLETBOOT 根目錄。詳細日誌已寫入 device/launcher.log。");

    public static string StorageLayoutLabel => T("Storage layout", "存储分区", "ストレージ構成", "儲存分割區");
    public static string StorageV2Layout => T("4-partition (GIZLETDATA)", "4 分区（GIZLETDATA）", "4 パーティション（GIZLETDATA）", "4 分割區（GIZLETDATA）");
    public static string StorageV1Upgradeable => T("3-partition (upgradeable in handheld Settings)", "3 分区（可在掌机设置中无损升级为 4 分区）", "3 パーティション（携帯ゲーム機の設定から 4 パーティションへアップグレード可能）", "3 分割區（可在掌機設定中無損升級為 4 分割區）");
    public static string OpenGizletData => T("Open GIZLETDATA", "打开 GIZLETDATA", "GIZLETDATA を開く", "開啟 GIZLETDATA");
    public static string StorageV2FreeSummary(string userFree, string systemFree) => T(
        $"{userFree} (GIZLETDATA) · {systemFree} (System)",
        $"{userFree}（GIZLETDATA）· {systemFree}（系统）",
        $"{userFree}（GIZLETDATA）· {systemFree}（システム）",
        $"{userFree}（GIZLETDATA）· {systemFree}（系統）");
    public static string CardStorageV2Notice => T(
        "This card uses the 4-partition layout (GIZLETDATA). App changes made here apply at the handheld's next start; you can also copy .gzl files straight into GIZLETDATA\\apps\\ when the card is not open here.",
        "这张卡使用新版 4 分区布局（GIZLETDATA）。在这里添加的应用改动会在掌机下次开机时生效；未在此打开卡时，也可以直接在资源管理器里把 .gzl 拷进 GIZLETDATA\\apps\\。",
        "このカードは 4 パーティション構成（GIZLETDATA）です。ここで加えたアプリの変更は次回起動時に適用されます。カードを開いていないときは GIZLETDATA\\apps\\ へ直接 .gzl ファイルをコピーすることもできます。",
        "這張卡使用新版 4 分割區配置（GIZLETDATA）。在這裡新增的應用變更會在掌機下次開機時生效；未在此開啟卡時，也可以直接在檔案總管裡把 .gzl 拷進 GIZLETDATA\\apps\\。");
}
