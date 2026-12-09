using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Gizlet.Launcher.Pages;

sealed class LogsPage : LauncherPage
{
    readonly DispatcherQueue dispatcher = DispatcherQueue.GetForCurrentThread();
    readonly TextBox log = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        FontFamily = new FontFamily("Consolas"),
        TextWrapping = TextWrapping.NoWrap,
        VerticalAlignment = VerticalAlignment.Stretch,
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    readonly TextBlock status = Ui.Secondary("");
    readonly Button copy;
    readonly Button clear;
    int visible;
    int refreshQueued;
    int loadGeneration;

    public LogsPage(Services.Launcher launcher) : base(launcher)
    {
        ScrollViewer.SetVerticalScrollBarVisibility(log, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(log, ScrollBarVisibility.Auto);
        Ui.AutomationName(log, S.Logs);
        log.Loaded += (_, _) =>
        {
            if (Volatile.Read(ref visible) != 0 && log.Text.Length > 0) ScrollToBottom();
        };
        Unloaded += (_, _) => Detach();

        copy = Ui.Button(S.CopyLogs, Copy);
        clear = Ui.Button(S.ClearLogs, () => _ = ClearAsync());
        var issue = new HyperlinkButton
        {
            Content = S.OpenGitHubIssue,
            NavigateUri = new Uri("https://github.com/gizlet/windows/issues/new"),
        };

        var root = new Grid
        {
            Padding = new Thickness(32, 16, 32, 24),
            MaxWidth = 1100,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            RowSpacing = 12,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = Ui.Title(S.Logs);
        var intro = Ui.Secondary(S.LogsIntro, "BodyTextBlockStyle");
        var actions = Ui.Row(8, Ui.Button(S.Refresh, Refresh), copy, clear, issue);

        Grid.SetRow(title, 0);
        Grid.SetRow(intro, 1);
        Grid.SetRow(actions, 2);
        Grid.SetRow(log, 3);
        Grid.SetRow(status, 4);

        root.Children.Add(title);
        root.Children.Add(intro);
        root.Children.Add(actions);
        root.Children.Add(log);
        root.Children.Add(status);
        Content = root;
        UpdateButtons();
    }

    public override void Shown()
    {
        Volatile.Write(ref visible, 1);
        App.LogChanged -= OnLogChanged;
        App.LogChanged += OnLogChanged;
        _ = LoadAsync(scrollToBottom: true);
    }

    public override void Hidden() => Detach();

    void Detach()
    {
        Volatile.Write(ref visible, 0);
        App.LogChanged -= OnLogChanged;
    }

    public override void Refresh() => _ = LoadAsync(scrollToBottom: true);

    void OnLogChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref visible) == 0) return;
        if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        if (!dispatcher.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref refreshQueued, 0);
            if (Volatile.Read(ref visible) == 0) return;
            _ = LoadAsync(scrollToBottom: IsNearBottom());
        }))
        {
            Interlocked.Exchange(ref refreshQueued, 0);
        }
    }

    async Task LoadAsync(bool scrollToBottom)
    {
        var generation = ++loadGeneration;
        string text;
        try
        {
            text = await App.ReadLogAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (generation != loadGeneration) return;
            log.Text = "";
            status.Text = S.LogReadFailed;
            UpdateButtons();
            return;
        }
        if (generation != loadGeneration) return;
        if (!string.Equals(log.Text, text, StringComparison.Ordinal))
        {
            log.Text = text;
        }
        if (text.Length == 0 && status.Text != S.LogsCleared)
        {
            status.Text = S.NoLogs;
        }
        else if (text.Length > 0 && (status.Text == S.NoLogs || status.Text == S.LogsCleared || status.Text == S.LogReadFailed || status.Text == S.LogClearFailed))
        {
            status.Text = "";
        }
        UpdateButtons();
        if (scrollToBottom && text.Length > 0) ScrollToBottom();
    }

    void Copy()
    {
        var data = new DataPackage();
        data.SetText(log.Text);
        Clipboard.SetContent(data);
        Clipboard.Flush();
        status.Text = S.LogsCopied;
    }

    async Task ClearAsync()
    {
        try
        {
            await App.ClearLogAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            status.Text = S.LogClearFailed;
            return;
        }
        status.Text = S.LogsCleared;
        await LoadAsync(scrollToBottom: true);
    }

    void UpdateButtons()
    {
        var hasText = log.Text.Length > 0;
        copy.IsEnabled = hasText;
        clear.IsEnabled = hasText;
    }

    bool IsNearBottom()
    {
        if (FindDescendant<ScrollViewer>(log) is not { } scroller) return true;
        return scroller.ScrollableHeight <= 0 || scroller.VerticalOffset >= scroller.ScrollableHeight - 24;
    }

    void ScrollToBottom()
    {
        dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (Volatile.Read(ref visible) == 0) return;
            log.UpdateLayout();
            if (FindDescendant<ScrollViewer>(log) is { } scroller)
            {
                scroller.ChangeView(null, scroller.ScrollableHeight, null, disableAnimation: true);
            }
        });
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
