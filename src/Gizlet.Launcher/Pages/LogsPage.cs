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
    ScrollViewer? attachedScroller;
    bool pendingLiveUpdate;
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
            AttachScroller();
            if (Volatile.Read(ref visible) != 0 && log.Text.Length > 0) ScrollToBottom();
        };
        log.SelectionChanged += (_, _) => FlushPendingLiveUpdate();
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
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = Ui.Title(S.Logs);
        var intro = Ui.Secondary(S.LogsIntro, "BodyTextBlockStyle");
        var actions = Ui.Wrap(8, Ui.Button(S.Refresh, Refresh), copy, clear, issue);
        var header = Ui.Stack(12, title, intro, actions);
        header.Margin = new Thickness(0, 0, 0, 12);

        status.Margin = new Thickness(0, 12, 0, 0);
        status.Visibility = Visibility.Collapsed;

        Grid.SetRow(header, 0);
        Grid.SetRow(log, 1);
        Grid.SetRow(status, 2);

        root.Children.Add(header);
        root.Children.Add(log);
        root.Children.Add(status);
        Content = Ui.PageFrame(root, new Thickness(32, 16, 32, 24));
        UpdateButtons();
    }

    public override void Shown()
    {
        Volatile.Write(ref visible, 1);
        AttachScroller();
        App.LogChanged -= OnLogChanged;
        App.LogChanged += OnLogChanged;
        _ = LoadAsync(liveRefresh: false);
    }

    public override void Hidden() => Detach();

    void Detach()
    {
        Volatile.Write(ref visible, 0);
        pendingLiveUpdate = false;
        App.LogChanged -= OnLogChanged;
        if (attachedScroller is not null)
        {
            attachedScroller.ViewChanged -= OnScrollerViewChanged;
            attachedScroller = null;
        }
    }

    public override void Refresh()
    {
        pendingLiveUpdate = false;
        _ = LoadAsync(liveRefresh: false);
    }

    void OnLogChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref visible) == 0) return;
        if (Interlocked.Exchange(ref refreshQueued, 1) != 0) return;
        if (!dispatcher.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref refreshQueued, 0);
            if (Volatile.Read(ref visible) == 0) return;
            // Defer live updates while the user is reading older lines or holding a selection so
            // replacing TextBox.Text never jumps the viewport or clears selected text.
            if (!IsNearBottom() || log.SelectionLength > 0)
            {
                pendingLiveUpdate = true;
                return;
            }
            pendingLiveUpdate = false;
            _ = LoadAsync(liveRefresh: true);
        }))
        {
            Interlocked.Exchange(ref refreshQueued, 0);
        }
    }

    void AttachScroller()
    {
        if (FindDescendant<ScrollViewer>(log) is not { } scroller) return;
        if (ReferenceEquals(attachedScroller, scroller)) return;
        if (attachedScroller is not null) attachedScroller.ViewChanged -= OnScrollerViewChanged;
        attachedScroller = scroller;
        attachedScroller.ViewChanged += OnScrollerViewChanged;
    }

    void OnScrollerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => FlushPendingLiveUpdate();

    void FlushPendingLiveUpdate()
    {
        if (!pendingLiveUpdate || Volatile.Read(ref visible) == 0) return;
        if (!IsNearBottom() || log.SelectionLength > 0) return;
        pendingLiveUpdate = false;
        _ = LoadAsync(liveRefresh: true);
    }

    async Task LoadAsync(bool liveRefresh)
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
            SetStatus(S.LogReadFailed);
            UpdateButtons();
            return;
        }
        if (generation != loadGeneration) return;
        if (liveRefresh && (!IsNearBottom() || log.SelectionLength > 0))
        {
            pendingLiveUpdate = true;
            return;
        }
        if (!string.Equals(log.Text, text, StringComparison.Ordinal))
        {
            log.Text = text;
        }
        if (text.Length == 0 && status.Text != S.LogsCleared)
        {
            SetStatus(S.NoLogs);
        }
        else if (text.Length > 0 && (status.Text == S.NoLogs || status.Text == S.LogsCleared || status.Text == S.LogReadFailed || status.Text == S.LogClearFailed))
        {
            SetStatus("");
        }
        UpdateButtons();
        if (text.Length > 0) ScrollToBottom();
    }

    void Copy()
    {
        var data = new DataPackage();
        data.SetText(log.Text);
        Clipboard.SetContent(data);
        Clipboard.Flush();
        SetStatus(S.LogsCopied);
    }

    async Task ClearAsync()
    {
        try
        {
            await App.ClearLogAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SetStatus(S.LogClearFailed);
            return;
        }
        pendingLiveUpdate = false;
        SetStatus(S.LogsCleared);
        await LoadAsync(liveRefresh: false);
    }

    void SetStatus(string text)
    {
        status.Text = text;
        status.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void UpdateButtons()
    {
        var hasText = log.Text.Length > 0;
        copy.IsEnabled = hasText;
        clear.IsEnabled = hasText;
    }

    bool IsNearBottom()
    {
        AttachScroller();
        if (attachedScroller is null) return true;
        return attachedScroller.ScrollableHeight <= 0 || attachedScroller.VerticalOffset >= attachedScroller.ScrollableHeight - 24;
    }

    void ScrollToBottom()
    {
        dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (Volatile.Read(ref visible) == 0) return;
            log.UpdateLayout();
            AttachScroller();
            if (attachedScroller is not null)
            {
                attachedScroller.ChangeView(null, attachedScroller.ScrollableHeight, null, disableAnimation: true);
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
