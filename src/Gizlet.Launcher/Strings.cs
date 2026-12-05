using System.Globalization;
using Gizlet.Core;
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

    public static string AppName => T("Gizlet Launcher", "Gizlet 启动器", "Gizletランチャー", "Gizlet 啟動器");
    public static string Apps => T("Apps", "应用", "アプリ", "應用");
    public static string Store => T("Store", "商店", "ストア", "商店");
    public static string Flash => T("Flash a card", "刷写 TF 卡", "カード書き込み", "刷寫 TF 卡");
    public static string Settings => T("Settings", "设置", "設定", "設定");
    public static string Cancel => T("Cancel", "取消", "キャンセル", "取消");
    public static string Close => T("Close", "关闭", "閉じる", "關閉");
    public static string Retry => T("Try again", "重试", "再試行", "重試");
    public static string Refresh => T("Refresh", "刷新", "更新", "刷新");
    public static string Delete => T("Delete", "删除", "削除", "刪除");
    public static string Rename => T("Rename", "重命名", "名前を変更", "重新命名");
    public static string Save => T("Save", "保存", "保存", "保存");
    public static string Loading => T("Loading…", "加载中…", "読み込み中…", "加載中…");

    // Apps
    public static string Favorites => T("Favorites", "收藏", "お気に入り", "收藏");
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
    public static string Results(string query) => T($"Results for “{query}”", $"“{query}”的搜索结果", $"「{query}」の検索結果", $"“{query}”的搜尋結果");
    public static string NothingFound => T("Nothing found for Windows.", "没有找到能在 Windows 上运行的应用。", "Windows向けの結果はありません。", "沒有找到能在 Windows 上運行的應用。");
    public static string NothingForWindows => T("No apps for this PC yet.", "暂时还没有适合这台电脑的应用。", "このPCに対応するアプリはまだありません。", "暫時還沒有適合這台電腦的應用。");
    public static string StoreOffline => T("The Store cannot be reached. Check the internet connection.", "无法连接商店，请检查网络。", "ストアに接続できません。ネットワーク接続を確認してください。", "無法連接商店，請檢查網路。");
    public static string Get => T("Install", "安装", "インストール", "安裝");
    public static string InstalledBadge => T("Installed", "已安装", "インストール済み", "已安裝");
    public static string Back => T("Back", "返回", "戻る", "返回");
    public static string Screenshots => T("Screenshots", "截图", "スクリーンショット", "螢幕截圖");
    public static string Controls => T("Controls", "操作", "操作方法", "操作");
    public static string Details => T("Details", "详情", "詳細", "詳情");
    public static string License => T("License", "许可证", "ライセンス", "許可證");
    public static string Developer => T("Developer", "开发者", "開発者", "開發者");
    public static string ViewOnWeb => T("View on gizlet.io", "在 gizlet.io 查看", "gizlet.ioで見る", "在 gizlet.io 查看");
    public static string LoadMore => T("Load more", "加载更多", "さらに読み込む", "加載更多");
    public static string Game => T("Game", "游戏", "ゲーム", "遊戲");
    public static string App => T("App", "应用", "アプリ", "應用");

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
    public static string DownloadImage => T("Download", "下载", "ダウンロード", "下載");
    public static string NotDownloaded => T("Not downloaded", "尚未下载", "未ダウンロード", "尚未下載");
    public static string BoardName(string board)
    {
        if (board.Length == 0) return T("Gizlet OS", "质子 OS", "Gizlet OS", "質子 OS");
        var model = board.Split('/')[^1].ToUpperInvariant();
        return T($"Gizlet OS ({model})", $"质子 OS（{model}）", $"Gizlet OS ({model})", $"質子 OS（{model}）");
    }
    public static string AvailableImage(string name, string tag) => T($"{name} {tag} is available", $"{name} {tag} 可下载", $"{name} {tag}をダウンロードできます", $"{name} {tag} 可下載");
    public static string GetImageInUpdates => T("Download a system image in Updates.", "请在「更新」中下载系统镜像。", "「更新」でシステムイメージをダウンロードしてください。", "請在「更新」中下載系統映像檔。");
    public static string Updates => T("Updates", "更新", "更新", "更新");
    public static string GizletOsForR36S => T("Gizlet OS for R36S", "R36S 的质子 OS", "R36S用Gizlet OS", "R36S 的質子 OS");
    public static string LatestOsRelease(string tag) => T($"Latest release: {tag}", $"最新发布版本：{tag}", $"最新リリース：{tag}", $"最新發佈版本：{tag}");
    public static string OsCheckFailed => T("Could not check for Gizlet OS updates.", "无法检查质子 OS 更新。", "Gizlet OSの更新を確認できませんでした。", "無法檢查質子 OS 更新。");
    public static string OpenFlash => T("Open Flash", "前往刷机", "カード書き込みを開く", "前往刷寫");
    public static string CurrentVersion(string version) => T($"Gizlet Launcher {version}", $"Gizlet 启动器 {version}", $"Gizletランチャー {version}", $"Gizlet 啟動器 {version}");
    public static string CheckNow => T("Check now", "立即检查", "今すぐ確認", "立即檢查");
    public static string Checking => T("Checking…", "正在检查…", "確認中…", "正在檢查…");
    public static string UpToDate => T("You have the latest version.", "已是最新版本。", "最新バージョンを使用しています。", "已是最新版本。");
    public static string LastChecked(DateTimeOffset when) => T($"Last checked {when.LocalDateTime:t}", $"上次检查 {when.LocalDateTime:t}", $"最終確認：{when.LocalDateTime:t}", $"上次檢查 {when.LocalDateTime:t}");
    public static string UpdateCheckFailed => T("Could not check for updates. The Launcher keeps working; it will try again shortly.", "检查更新失败。启动器可以照常使用，稍后会再试。", "更新を確認できませんでした。ランチャーは引き続き使用できます。しばらくしてから再試行します。", "檢查更新失敗。啟動器可以照常使用，稍後會再試。");
    public static string StartWithWindows => T("Open Gizlet Launcher when I sign in to Windows", "登录 Windows 后打开 Gizlet 启动器", "Windowsへのサインイン時にGizletランチャーを開く", "登入 Windows 後開啟 Gizlet 啟動器");
    public static string DataFolder => T("Data folder", "数据文件夹", "データフォルダー", "資料夾");
    public static string OpenFolder => T("Open folder", "打开文件夹", "フォルダーを開く", "開啟資料夾");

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
    public static string FlashIntro => T("Install or update Gizlet OS on an R36S TF card.", "在 R36S 的 TF 卡上安装或更新质子 OS。", "R36SのTFカードにGizlet OSをインストールまたは更新します。", "在 R36S 的 TF 卡上安裝或更新質子 OS。");
    public static string ChooseCard => T("1. Card", "1. 选择 TF 卡", "1. カード", "1. 選擇 TF 卡");
    public static string NoCards => T("Insert the TF card in a card reader. Only USB and SD card readers are listed; this PC's own disks never are.",
        "请把 TF 卡插入读卡器。这里只列出 USB 和 SD 读卡器，电脑自身的磁盘不会出现。", "TFカードをカードリーダーに挿入してください。USBまたはSDカードリーダーのみが表示され、このPCのディスクは表示されません。", "請把 TF 卡插入讀卡機。這裡只列出 USB 和 SD 讀卡機，電腦自身的磁碟不會出現。");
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
    public static string CardUpdated => T("Gizlet OS was updated and your data was kept. You can now eject the card.",
        "质子 OS 已更新，卡上的数据已保留。现在可以弹出卡片。", "Gizlet OSを更新しました。データは保持されています。カードを取り出せます。",
        "質子 OS 已更新，卡上的資料已保留。現在可以退出卡片。");
    public static string CardUpdateFailed(string reason) => T($"Could not update the card. {reason}", $"无法更新卡片。{reason}",
        $"カードを更新できませんでした。{reason}", $"無法更新卡片。{reason}");
    public static string EraseTitle => T("Erase this card?", "清空这张卡？", "このカードを消去しますか？", "清空這張卡？");
    public static string EraseBody => T("Everything on this card will be erased and cannot be recovered.", "卡上的所有数据都会被清除，无法恢复。", "このカードのデータはすべて消去され、復元できません。", "卡上的所有資料都會被清除，無法恢復。");
    public static string TypeToConfirm(string name) => T($"To confirm, type {name}", $"请输入“{name}”以确认", $"確認のため「{name}」と入力してください", $"請輸入“{name}”以確認");
    public static string Erase => T("Erase and write", "清空并写入", "消去して書き込む", "清空並寫入");
    public static string CardChanged => T("The card changed since it was chosen. Check it and confirm again.", "选择之后卡发生了变化，请检查后重新确认。", "選択後にカードが変わりました。カードを確認してから、もう一度お試しください。", "選擇之後卡發生了變化，請檢查後重新確認。");
    public static string PreparingImage => T("Preparing the image…", "正在准备镜像…", "イメージを準備中…", "正在準備映像檔…");
    public static string AskingPermission => T("Windows asks for permission to write the card…", "Windows 正在请求写卡权限…", "Windowsがカードへの書き込み許可を求めています…", "Windows 正在請求寫卡權限…");
    public static string PermissionDenied => T("Permission was not given. Nothing was written.", "没有获得权限，未写入任何内容。", "承認されなかったため、書き込みは行われませんでした。", "沒有獲得權限，未寫入任何內容。");
    public static string StageChecking => T("Checking the card and image…", "正在检查卡和镜像…", "カードとイメージを確認中…", "正在檢查卡和映像檔…");
    public static string StageWriting => T("Writing…", "正在写入…", "書き込み中…", "正在寫入…");
    public static string StageVerifying => T("Reading back to verify…", "正在读回校验…", "読み戻して検証中…", "正在讀取驗證…");
    public static string FlashDone => T("Done. Eject the card, put it in the R36S and switch it on.", "完成。弹出卡，插进 R36S 开机。", "完了しました。カードを取り出し、R36Sに挿入して電源を入れてください。", "完成。彈出卡，插進 R36S 開機。");
    public static string FlashFailed(string why) => T($"The card was not written: {why}", $"写卡失败：{why}", $"カードに書き込めませんでした：{why}", $"寫卡失敗：{why}");
    public static string NothingWritten => T("Nothing was written.", "未写入任何内容。", "書き込みは行われませんでした。", "未寫入任何內容。");
    public static string HelperUntrusted => T("the card writer is not the one this Launcher was installed with", "写卡程序不是随这个启动器安装的那一个", "カード書き込みツールがランチャーに付属のものと一致しません", "寫卡程式不是隨這個啟動器安裝的那一個");
    public static string Logs => T("Logs", "日志", "ログ", "日誌");
    public static string LogsIntro => T("Review the log for private details before pasting it into a GitHub issue.", "将日志粘贴到 GitHub Issue 前，请检查是否包含私人信息。", "GitHubでIssueを作成する前に、ログに個人情報が含まれていないか確認してください。", "將日誌貼上到 GitHub Issue 前，請檢查是否包含私人資訊。");
    public static string NoLogs => T("No launcher logs yet.", "暂无启动器日志。", "ランチャーのログはまだありません。", "暫無啟動器日誌。");
    public static string LogReadFailed => T("Could not read the launcher log.", "无法读取启动器日志。", "ランチャーのログを読み込めません。", "無法讀取啟動器日誌。");
    public static string CopyLogs => T("Copy logs", "复制日志", "ログをコピー", "複製日誌");
    public static string LogsCopied => T("Logs copied.", "已复制日志。", "ログをコピーしました。", "已複製日誌。");
    public static string OpenGitHubIssue => T("Open GitHub Issue", "打开 GitHub Issue", "GitHubのIssueフォームを開く", "開啟 GitHub Issue");

    public static string Size(long bytes) =>
        bytes >= 1_000_000_000 ? string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e9:0.#} GB") : string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e6:0} MB");

    public static string Error(Exception e) => e switch
    {
        GizletException g => Error(g.Error),
        HttpRequestException or TaskCanceledException => T("the network did not answer", "网络没有响应", "ネットワークから応答がありません", "網路沒有響應"),
        _ => e.Message,
    };

    public static string Error(GizletError error) => error switch
    {
        GizletError.PackageUnreadable => T("the package is not a valid .gzl file", "安装包不是有效的 .gzl 文件", "有効な.gzlファイルではありません", "安裝包不是有效的 .gzl 檔案"),
        GizletError.PackageTooLarge => T("the package is too large", "安装包太大", "パッケージが大きすぎます", "安裝包太大"),
        GizletError.PackageBadPath or GizletError.PackageLink or GizletError.PackageDuplicatePath or GizletError.PackageEncrypted =>
            T("the package contains files that cannot be installed safely", "安装包里有无法安全安装的文件", "安全にインストールできないファイルがパッケージに含まれています", "安裝包里有無法安全安裝的檔案"),
        GizletError.PackageNoManifest or GizletError.PackageBadManifest => T("the package's manifest.json is missing or invalid", "安装包的 manifest.json 缺失或无效", "パッケージのmanifest.jsonが見つからないか、無効です", "安裝包的 manifest.json 缺失或無效"),
        GizletError.PackageChecksums => T("the package's files do not match its CHECKSUMS", "安装包内的文件与 CHECKSUMS 不一致", "パッケージのファイルがCHECKSUMSと一致しません", "安裝包內的檔案與 CHECKSUMS 不一致"),
        GizletError.PackageService => T("background services do not run on Windows", "后台服务不能在 Windows 上运行", "バックグラウンドサービスはWindowsでは動作しません", "後台服務不能在 Windows 上運行"),
        GizletError.PackageWrongPlatform => T("the package is not for Windows on this PC's processor", "这个安装包不适用于这台电脑的 Windows 和处理器", "このパッケージはこのPCのWindowsまたはプロセッサーに対応していません", "這個安裝包不適用於這台電腦的 Windows 和處理器"),
        GizletError.PackageNoEntry or GizletError.PackageEntryNotExecutable => T("the package's program is not a Windows program for this PC", "安装包里的程序不是适用于这台电脑的 Windows 程序", "パッケージのプログラムはこのPCのWindowsで実行できません", "安裝包里的程式不是適用於這台電腦的 Windows 程式"),
        GizletError.PackageDownloadMismatch => T("the download was damaged; try again", "下载的文件已损坏，请重试", "ダウンロードしたファイルが破損しています。もう一度お試しください", "下載的檔案已損壞，請重試"),
        GizletError.AppRunning => T("the app is running; close it first", "应用正在运行，请先关闭", "アプリは実行中です。先に終了してください", "應用正在運行，請先關閉"),
        GizletError.AppNotInstalled => T("the app is not installed", "应用未安装", "アプリはインストールされていません", "應用未安裝"),
        GizletError.AppOtherRepository => T("an app with the same ID from another source is installed", "已安装了来自其他来源、ID 相同的应用", "同じIDのアプリが別の配布元からインストールされています", "已安裝了來自其他來源、ID 相同的應用"),
        GizletError.ProfileNotFound => T("the profile no longer exists", "这个 Profile 已不存在", "プロフィールはすでに削除されています", "這個 Profile 已不存在"),
        GizletError.ProfileCurrent => T("the current profile cannot be deleted", "不能删除当前 Profile", "使用中のプロフィールは削除できません", "不能刪除目前 Profile"),
        GizletError.ProfileLast => T("the last profile cannot be deleted", "不能删除最后一个 Profile", "最後のプロフィールは削除できません", "不能刪除最後一個 Profile"),
        GizletError.ProfileBadName => T("choose another name (1 to 40 characters, not used by another profile)", "请换一个名称（1 到 40 个字符，不能与其他 Profile 重复）", "ほかのプロフィールで使われていない名前を1～40文字で入力してください", "請換一個名稱（1 到 40 個字符，不能與其他 Profile 重復）"),
        GizletError.StoreUnavailable => T("the Store cannot be reached", "无法连接商店", "ストアに接続できません", "無法連接商店"),
        GizletError.StoreNoPackage => T("there is no package for this PC", "没有适合这台电脑的安装包", "このPC用のパッケージがありません", "沒有適合這台電腦的安裝包"),
        GizletError.StoreNotReady => T("the release is still being checked; try again in a minute", "这个版本还在检查中，请一分钟后再试", "リリースを確認中です。1分ほどしてからお試しください", "這個版本還在檢查中，請一分鐘後再試"),
        GizletError.SignatureInvalid => T("the signature is not valid", "签名无效", "署名が無効です", "簽名無效"),
        GizletError.UpdateBadManifest => T("the update information is invalid", "更新信息无效", "更新情報が無効です", "更新資訊無效"),
        GizletError.UpdateDownloadMismatch => T("the downloaded installer does not match", "下载的安装程序校验不一致", "ダウンロードしたインストーラーが一致しません", "下載的安裝程式驗證不一致"),
        GizletError.UpdatePublisher => T("the installer is not signed by Gizlet", "安装程序没有 Gizlet 的签名", "インストーラーにはGizletの署名がありません", "安裝程式沒有 Gizlet 的簽名"),
        GizletError.ImageBadChecksum => T("the image does not match its checksum", "镜像校验不一致", "イメージのチェックサムが一致しません", "映像檔驗證不一致"),
        GizletError.ImageBadLayout => T("the file is not an R36S card image", "这个文件不是 R36S 的镜像", "このファイルはR36S用のカードイメージではありません", "這個檔案不是 R36S 的映像檔"),
        GizletError.ImageTooLarge => T("the image is larger than the card", "镜像比卡还大", "イメージがカードの容量を超えています", "映像檔比卡還大"),
        GizletError.DiskChanged => T("the card changed or was taken out; nothing was written", "卡被更换或拔出，未写入任何内容", "カードが交換または取り外されたため、書き込みは行われませんでした", "卡被更換或拔出，未寫入任何內容"),
        GizletError.DiskNotEligible => T("this disk may not be written", "不允许写入这个磁盘", "このディスクには書き込めません", "不允許寫入這個磁碟"),
        GizletError.DiskWriteFailed => T("writing failed; the card may need to be written again", "写入失败，可能需要重新写卡", "書き込みに失敗しました。カードに書き込み直す必要がある場合があります", "寫入失敗，可能需要重新寫卡"),
        GizletError.DiskVerifyFailed => T("the card did not read back as written; try another card or reader", "读回校验不一致，请换一张卡或读卡器", "読み戻したデータが書き込んだ内容と一致しません。別のカードかリーダーをお試しください", "讀取驗證不一致，請換一張卡或讀卡機"),
        GizletError.CardUpdateIncompatible => T("The card and image need matching Gizlet OS partitions and the local profiles layout. Nothing was written.",
            "卡片与镜像须使用相同的质子 OS 分区及本地用户资料布局。没有写入任何内容。",
            "カードとイメージのGizlet OSパーティションおよびローカルプロフィールの構成が一致している必要があります。書き込みは行われませんでした。",
            "卡片與映像檔須使用相同的質子 OS 分割區及本機使用者資料配置。沒有寫入任何內容。"),
        GizletError.CardUpdateBootFiles => T("Use the Gizlet OS update script to keep setup.ini and authorized_keys on the boot partition. Nothing was written.",
            "请使用质子 OS 更新脚本保留启动分区上的 setup.ini 和 authorized_keys。没有写入任何内容。",
            "起動パーティションのsetup.iniとauthorized_keysを保持するには、Gizlet OS更新スクリプトを使ってください。書き込みは行われませんでした。",
            "請使用質子 OS 更新指令碼保留開機分割區上的 setup.ini 和 authorized_keys。沒有寫入任何內容。"),
        _ => error.ToString(),
    };
}
