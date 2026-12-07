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
    public static string Flash => T("TF card", "TF 卡", "TFカード", "TF 卡");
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
    public static string NothingFound => T("Nothing found.", "没有找到。", "見つかりませんでした。", "沒有找到。");
    public static string NothingForWindows => T("The Store has nothing yet.", "商店里暂时还没有作品。", "ストアにはまだ何もありません。", "商店裡暫時還沒有作品。");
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
    public static string NoImageYet => T("No Gizlet OS image is on this PC yet. This page downloads the newest one by itself while this PC is online.",
        "这台电脑上还没有质子 OS 镜像。联网时，这个页面会自动下载最新的镜像。",
        "このPCにはまだGizlet OSイメージがありません。オンラインのとき、このページが最新のイメージを自動でダウンロードします。",
        "這台電腦上還沒有質子 OS 映像檔。連網時，這個頁面會自動下載最新的映像檔。");
    public static string Updates => T("Updates", "更新", "更新", "更新");
    public static string LatestOsRelease(string tag) => T($"Latest release: {tag}", $"最新发布版本：{tag}", $"最新リリース：{tag}", $"最新發佈版本：{tag}");
    public static string OsCheckFailed => T("Could not check for Gizlet OS updates.", "无法检查质子 OS 更新。", "Gizlet OSの更新を確認できませんでした。", "無法檢查質子 OS 更新。");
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
    public static string FlashIntro => T("Write Gizlet OS to the TF card of an R36S or R36MAX2, or open a Gizlet OS card to manage its apps and files.",
        "为 R36S 或 R36MAX2 的 TF 卡写入质子 OS，或打开一张质子 OS 卡，管理上面的应用和文件。",
        "R36S・R36MAX2のTFカードにGizlet OSを書き込むか、Gizlet OSのカードを開いてアプリとファイルを管理します。",
        "為 R36S 或 R36MAX2 的 TF 卡寫入質子 OS，或開啟一張質子 OS 卡，管理上面的應用和檔案。");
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
    public static string FlashDone => T("Done. Eject the card, put it in the handheld's TF1 slot and switch it on.", "完成。弹出卡，插进掌机的 TF1 卡槽后开机。", "完了しました。カードを取り出し、携帯機のTF1スロットに挿入して電源を入れてください。", "完成。彈出卡，插進掌機的 TF1 卡槽後開機。");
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
    public static string SystemUpgrade(string from, string to) => $"{BoardName("")} {from} → {to}";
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
    public static string SystemNoImage => T("No Gizlet OS image for this handheld is on this PC yet.", "这台电脑上还没有这台掌机的质子 OS 镜像。", "このPCにはまだこの携帯ゲーム機のGizlet OSイメージがありません。", "這台電腦上還沒有這台掌機的質子 OS 映像檔。");
    public static string ImageChecking => T("Checking for the newest Gizlet OS…", "正在查询最新的质子 OS…", "最新のGizlet OSを確認中…", "正在查詢最新的質子 OS…");
    public static string ImageDownloading(string tag, double? fraction, bool unpacking)
    {
        var percent = fraction is { } f ? string.Create(CultureInfo.CurrentCulture, $" {f:P0}") : "";
        return unpacking
            ? T($"Unpacking Gizlet OS {tag}…{percent}", $"正在解压质子 OS {tag}…{percent}", $"Gizlet OS {tag}を展開中…{percent}", $"正在解壓質子 OS {tag}…{percent}")
            : T($"Downloading Gizlet OS {tag}, the newest…{percent}", $"正在下载最新的质子 OS {tag}…{percent}", $"最新のGizlet OS {tag}をダウンロード中…{percent}", $"正在下載最新的質子 OS {tag}…{percent}");
    }
    public static string ImageDownloadingSystem(string tag, double? fraction)
    {
        var percent = fraction is { } f ? string.Create(CultureInfo.CurrentCulture, $" {f:P0}") : "";
        return T($"Downloading the Runtime and Launcher of Gizlet OS {tag}…{percent}", $"正在下载质子 OS {tag} 的 Runtime 和 Launcher…{percent}",
            $"Gizlet OS {tag}のRuntimeとLauncherをダウンロード中…{percent}", $"正在下載質子 OS {tag} 的 Runtime 和 Launcher…{percent}");
    }
    public static string ImageCurrent(string tag) => T($"Gizlet OS {tag}, the newest, is on this PC.", $"这台电脑上已有最新的质子 OS {tag}。", $"最新のGizlet OS {tag}がこのPCにあります。", $"這台電腦上已有最新的質子 OS {tag}。");
    public static string ImageOffline(string? cached) => cached is null
        ? T("No Gizlet OS image is on this PC, and the Gizlet site cannot be reached to download one. Connect to the internet, then try again.",
            "这台电脑上没有质子 OS 镜像，也连不上 Gizlet 网站下载。请连上网络后再试。",
            "このPCにGizlet OSイメージがなく、Gizletサイトに接続できないためダウンロードもできません。インターネットに接続してから、もう一度お試しください。",
            "這台電腦上沒有質子 OS 映像檔，也連不上 Gizlet 網站下載。請連上網路後再試。")
        : T($"Offline: Gizlet OS {cached}, downloaded earlier, is used. A newer one is looked for once the Gizlet site can be reached.",
            $"离线：使用之前下载的质子 OS {cached}。能连上 Gizlet 网站时会再查询更新的版本。",
            $"オフライン：以前ダウンロードしたGizlet OS {cached}を使います。Gizletサイトに接続できるようになると、新しいものを確認します。",
            $"離線：使用之前下載的質子 OS {cached}。能連上 Gizlet 網站時會再查詢更新的版本。");
    public static string ImageFailed(string? newest, string? cached)
    {
        var name = newest is null ? T("The newest Gizlet OS", "最新的质子 OS", "最新のGizlet OS", "最新的質子 OS") : T($"Gizlet OS {newest}", $"质子 OS {newest}", $"Gizlet OS {newest}", $"質子 OS {newest}");
        return cached is null
            ? T($"{name} could not be downloaded.", $"{name} 没能下载。", $"{name}をダウンロードできませんでした。", $"{name} 沒能下載。")
            : T($"{name} could not be downloaded, so Gizlet OS {cached}, downloaded earlier, is used.", $"{name} 没能下载，所以使用之前下载的质子 OS {cached}。",
                $"{name}をダウンロードできなかったため、以前ダウンロードしたGizlet OS {cached}を使います。", $"{name} 沒能下載，所以使用之前下載的質子 OS {cached}。");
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
    public static string UpdateNoImage(string? reason) => reason is null
        ? T("No Gizlet OS image for this handheld is on this PC yet. This page downloads the newest one by itself while this PC is online; try again then.",
            "这台电脑上还没有这台掌机的质子 OS 镜像。联网时，这个页面会自动下载最新的镜像，之后再试。",
            "このPCにはまだこの携帯ゲーム機のGizlet OSイメージがありません。オンラインのとき、このページが最新のイメージを自動でダウンロードします。その後もう一度お試しください。",
            "這台電腦上還沒有這台掌機的質子 OS 映像檔。連網時，這個頁面會自動下載最新的映像檔，之後再試。")
        : T($"No Gizlet OS image for this handheld is on this PC, and the newest could not be downloaded: {reason}. Connect to the internet, then try again.",
            $"这台电脑上没有这台掌机的质子 OS 镜像，也没能下载最新的：{reason}。请连上网络后再试。",
            $"このPCにこの携帯ゲーム機のGizlet OSイメージがなく、最新のものもダウンロードできませんでした：{reason}。インターネットに接続してから、もう一度お試しください。",
            $"這台電腦上沒有這台掌機的質子 OS 映像檔，也沒能下載最新的：{reason}。請連上網路後再試。");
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
    public static string ServiceBody => T("A service runs in the background on the handheld as root and may start when the handheld starts. As in the Store, it needs your confirmation.",
        "服务会在掌机后台以 root 身份运行，可能开机自启。和在商店里安装服务一样，需要你确认。",
        "サービスは携帯ゲーム機のバックグラウンドで root として動作し、起動時に自動で開始することがあります。ストアと同じく確認が必要です。",
        "服務會在掌機後台以 root 身分運行，可能開機自啟。和在商店裡安裝服務一樣，需要你確認。");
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

    public static string Day(DateTimeOffset when)
    {
        var local = when.ToLocalTime();
        return T(local.ToString("MMM d", CultureInfo.GetCultureInfo("en-US")), $"{local.Month} 月 {local.Day} 日", $"{local.Month}月{local.Day}日", $"{local.Month} 月 {local.Day} 日");
    }
    public static string DayTime(DateTimeOffset when) => string.Create(CultureInfo.InvariantCulture, $"{Day(when)} {when.ToLocalTime():HH:mm}");
    public static string FileSize(long bytes) => bytes < 1000 ? string.Create(CultureInfo.CurrentCulture, $"{bytes} B") : bytes < 1_000_000 ? string.Create(CultureInfo.CurrentCulture, $"{bytes / 1e3:0} KB") : Size(bytes);

    public static string CardError(Exception e) => e switch
    {
        Core.Card.CardToolException { Code: Core.Card.CardToolException.NoSpace, Needed: { } needed, Free: { } free } => SpaceShort(Math.Max(0, needed - free)),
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
        GizletError.ImageBadLayout => T("the file is not an R36S or R36MAX2 card image", "这个文件不是 R36S 或 R36MAX2 的镜像", "このファイルはR36S・R36MAX2用のカードイメージではありません", "這個檔案不是 R36S 或 R36MAX2 的映像檔"),
        GizletError.ImageTooLarge => T("the image is larger than the card", "镜像比卡还大", "イメージがカードの容量を超えています", "映像檔比卡還大"),
        GizletError.DiskChanged => T("the card changed or was taken out; nothing was written", "卡被更换或拔出，未写入任何内容", "カードが交換または取り外されたため、書き込みは行われませんでした", "卡被更換或拔出，未寫入任何內容"),
        GizletError.DiskNotEligible => T("this disk may not be written", "不允许写入这个磁盘", "このディスクには書き込めません", "不允許寫入這個磁碟"),
        GizletError.DiskWriteFailed => T("writing failed; the card may need to be written again", "写入失败，可能需要重新写卡", "書き込みに失敗しました。カードに書き込み直す必要がある場合があります", "寫入失敗，可能需要重新寫卡"),
        GizletError.DiskVerifyFailed => T("the card did not read back as written; try another card or reader", "读回校验不一致，请换一张卡或读卡器", "読み戻したデータが書き込んだ内容と一致しません。別のカードかリーダーをお試しください", "讀取驗證不一致，請換一張卡或讀卡機"),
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
        GizletError.CardUpdateBootFiles => T("Use the Gizlet OS update script to keep setup.ini and authorized_keys on the boot partition. Nothing was written.",
            "请使用质子 OS 更新脚本保留启动分区上的 setup.ini 和 authorized_keys。没有写入任何内容。",
            "起動パーティションのsetup.iniとauthorized_keysを保持するには、Gizlet OS更新スクリプトを使ってください。書き込みは行われませんでした。",
            "請使用質子 OS 更新指令碼保留開機分割區上的 setup.ini 和 authorized_keys。沒有寫入任何內容。"),
        _ => error.ToString(),
    };
}
