using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// Sidebar "Virtual LAN" page: hosts the local <c>gizlet-lan</c> Router Dashboard inside WinUI 3
/// <see cref="WebView2"/> (using one-time <c>127.0.0.1</c> launch tokens) and offers one-click
/// UAC elevation via <see cref="Services.VirtualLanService"/> when the daemon is not running yet.
/// </summary>
sealed class LanPage : LauncherPage
{
    readonly TextBlock statusText = Ui.Secondary("");
    readonly Button reloadButton;
    readonly Button openBrowserButton;
    readonly Button stopButton;
    readonly Button enableButton;
    readonly Button checkButton;
    readonly TextBlock errorText;
    readonly StackPanel setupPanel;
    readonly WebView2 webView = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        Visibility = Visibility.Collapsed,
    };
    bool webInitialized;
    bool loadedOnce;

    public LanPage(Services.Launcher launcher) : base(launcher)
    {
        reloadButton = Ui.Button(S.Refresh, () => _ = LoadDashboardAsync());
        openBrowserButton = Ui.Button(S.VirtualLanOpenBrowser, () => _ = OpenInBrowserAsync());
        stopButton = Ui.Button(S.VirtualLanStop, () => Launcher.VirtualLan.StopDaemon());
        enableButton = Ui.Button(S.VirtualLanEnable, () => _ = EnableAsync(), accent: true);
        checkButton = Ui.Button(S.Refresh, () => _ = RefreshAndLoadAsync());

        errorText = Ui.Themed<TextBlock>("TextBlock", "Foreground=\"{ThemeResource SystemFillColorCriticalBrush}\"");
        errorText.TextWrapping = TextWrapping.Wrap;
        errorText.HorizontalAlignment = HorizontalAlignment.Center;
        errorText.MaxWidth = 480;
        errorText.Visibility = Visibility.Collapsed;

        setupPanel = new StackPanel
        {
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 520,
            Padding = new Thickness(24),
        };
        setupPanel.Children.Add(new FontIcon { Glyph = "\uE968", FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center });
        var setupTitle = Ui.Title(S.VirtualLanEnable);
        setupTitle.HorizontalAlignment = HorizontalAlignment.Center;
        setupPanel.Children.Add(setupTitle);
        var intro = Ui.Secondary(S.VirtualLanIntro, "BodyTextBlockStyle");
        intro.TextWrapping = TextWrapping.Wrap;
        intro.TextAlignment = TextAlignment.Center;
        setupPanel.Children.Add(intro);
        setupPanel.Children.Add(errorText);
        var setupActions = Ui.Row(8, enableButton, checkButton);
        setupActions.HorizontalAlignment = HorizontalAlignment.Center;
        setupPanel.Children.Add(setupActions);

        var header = new Grid { Padding = new Thickness(24, 14, 24, 12), ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titles = new StackPanel { Spacing = 2 };
        titles.Children.Add(Ui.Title(S.VirtualLan));
        titles.Children.Add(statusText);
        Grid.SetColumn(titles, 0);
        header.Children.Add(titles);

        var barActions = Ui.Row(8, reloadButton, openBrowserButton, stopButton);
        barActions.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(barActions, 1);
        header.Children.Add(barActions);

        var body = new Grid();
        body.Children.Add(setupPanel);
        body.Children.Add(webView);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(header, 0);
        Grid.SetRow(body, 1);
        root.Children.Add(header);
        root.Children.Add(body);
        Content = root;

        UpdateView();
    }

    public override void Shown()
    {
        base.Shown();
        Launcher.VirtualLan.Changed -= OnLanChanged;
        Launcher.VirtualLan.Changed += OnLanChanged;
        UpdateView();
        _ = RefreshAndLoadAsync();
    }

    public override void Hidden()
    {
        base.Hidden();
        Launcher.VirtualLan.Changed -= OnLanChanged;
    }

    public override void Refresh() => _ = RefreshAndLoadAsync();

    void OnLanChanged(object? sender, EventArgs e)
    {
        UpdateView();
        if (Launcher.VirtualLan.DaemonReachable && !loadedOnce)
        {
            _ = LoadDashboardAsync();
        }
    }

    async Task RefreshAndLoadAsync()
    {
        await Launcher.VirtualLan.RefreshAsync();
        UpdateView();
        if (Launcher.VirtualLan.DaemonReachable)
        {
            await LoadDashboardAsync();
        }
    }

    async Task EnableAsync()
    {
        await Launcher.VirtualLan.EnableDaemonAsync();
        UpdateView();
        if (Launcher.VirtualLan.DaemonReachable)
        {
            await LoadDashboardAsync();
        }
    }

    async Task LoadDashboardAsync()
    {
        if (!Launcher.VirtualLan.DaemonReachable) return;
        var dark = ActualTheme == ElementTheme.Dark;
        var uri = await Launcher.VirtualLan.MintDashboardUriAsync(dark, S.Language);
        if (uri is null) return;
        try
        {
            if (!webInitialized)
            {
                await webView.EnsureCoreWebView2Async();
                webView.CoreWebView2.NavigationStarting += (_, args) =>
                {
                    if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var target)
                        && !string.Equals(target.Scheme, "about", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(target.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase))
                    {
                        args.Cancel = true;
                        if (target.Scheme is "http" or "https") Services.Launcher.OpenUrl(target);
                    }
                };
                webView.CoreWebView2.NewWindowRequested += (_, args) =>
                {
                    args.Handled = true;
                    if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) && target.Scheme is "http" or "https")
                    {
                        Services.Launcher.OpenUrl(target);
                    }
                };
                webInitialized = true;
            }
            loadedOnce = true;
            webView.Source = uri;
        }
        catch (Exception e)
        {
            App.Log(e);
        }
    }

    async Task OpenInBrowserAsync()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var uri = await Launcher.VirtualLan.MintDashboardUriAsync(dark, S.Language);
        if (uri is not null) Services.Launcher.OpenUrl(uri);
    }

    void UpdateView()
    {
        var lan = Launcher.VirtualLan;
        var reachable = lan.DaemonReachable;
        reloadButton.Visibility = reachable ? Visibility.Visible : Visibility.Collapsed;
        openBrowserButton.Visibility = reachable ? Visibility.Visible : Visibility.Collapsed;
        stopButton.Visibility = reachable ? Visibility.Visible : Visibility.Collapsed;
        setupPanel.Visibility = reachable ? Visibility.Collapsed : Visibility.Visible;
        webView.Visibility = reachable ? Visibility.Visible : Visibility.Collapsed;
        enableButton.IsEnabled = !lan.Starting;

        if (!string.IsNullOrEmpty(lan.Error))
        {
            errorText.Text = lan.Error;
            errorText.Visibility = Visibility.Visible;
        }
        else
        {
            errorText.Visibility = Visibility.Collapsed;
        }

        if (!reachable)
        {
            loadedOnce = false;
            statusText.Text = lan.Starting ? S.VirtualLanStarting : S.VirtualLanNotRunning;
        }
        else if (lan.Status.Mode == "host")
        {
            statusText.Text = S.VirtualLanHosting(lan.Status.GatewayName ?? "Gateway", lan.Status.Ipv4 ?? "10.199.0.1", lan.Status.Peers.Count);
        }
        else if (lan.Status.Mode == "client" && lan.Status.State == "connected")
        {
            statusText.Text = S.VirtualLanConnected(lan.Status.GatewayName ?? "Gateway", lan.Status.Ipv4 ?? "");
        }
        else
        {
            statusText.Text = S.VirtualLanReady(lan.Status.DashboardPort);
        }
    }
}
