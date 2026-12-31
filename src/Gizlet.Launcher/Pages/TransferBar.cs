using System.Diagnostics;
using Gizlet.Core;
using Gizlet.Core.Store;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static Gizlet.Launcher.Pages.Looks;

namespace Gizlet.Launcher.Pages;

/// <summary>Immutable state rendered by <see cref="TransferBar"/>.</summary>
sealed record TransferBarState(
    string Title,
    double? Fraction,
    int? Percent,
    int? ItemIndex,
    int? ItemCount,
    long? BytesDone,
    long? TotalBytes,
    double? BytesPerSecond,
    TimeSpan? EstimatedRemaining,
    Action? Cancel = null)
{
    /// <summary>Creates a bar state from a <see cref="TransferSnapshot"/>.</summary>
    public static TransferBarState From(string title, TransferSnapshot snapshot, Action? cancel = null) => new(
        Title: title,
        Fraction: snapshot.Fraction,
        Percent: snapshot.Percent,
        ItemIndex: snapshot.ItemIndex > 0 ? snapshot.ItemIndex : null,
        ItemCount: snapshot.ItemCount > 0 ? snapshot.ItemCount : null,
        BytesDone: snapshot.BytesDone,
        TotalBytes: snapshot.TotalBytes,
        BytesPerSecond: snapshot.BytesPerSecond,
        EstimatedRemaining: snapshot.EstimatedRemaining,
        Cancel: cancel);
    /// <summary>Creates a bar state from a <see cref="StoreDownloadSnapshot"/>.</summary>
    public static TransferBarState FromStoreDownload(string title, StoreDownloadSnapshot snapshot, Action? cancel = null)
    {
        var t = snapshot.Transfer;
        var canCancel = cancel is not null && snapshot.Stage is not (StoreDownloadStage.Installing or StoreDownloadStage.Cancelling);
        return new TransferBarState(
            Title: title,
            Fraction: t.Fraction,
            Percent: t.Percent,
            ItemIndex: t.ItemIndex > 0 ? t.ItemIndex : null,
            ItemCount: t.ItemCount > 0 ? t.ItemCount : null,
            BytesDone: t.BytesDone > 0 || t.TotalBytes is > 0 ? t.BytesDone : null,
            TotalBytes: t.TotalBytes,
            BytesPerSecond: t.BytesPerSecond,
            EstimatedRemaining: t.EstimatedRemaining,
            Cancel: canCancel ? cancel : null);
    }
}

/// <summary>
/// Transfer progress bar shared by the remote Handheld page, offline TF Card page, Store detail page,
/// and Settings → Store Download Center. Renders as a viewport-pinned bottom bar by default, or as
/// an inline Fluent card when <paramref name="inline"/> is <see langword="true"/>.
/// Throttles high-frequency progress ticks to at most once every 100 ms while immediately rendering
/// state transitions and completion.
/// </summary>
sealed class TransferBar : UserControl
{
    static readonly TimeSpan ThrottleInterval = TimeSpan.FromMilliseconds(100);

    readonly TextBlock titleText;
    readonly Border countPill;
    readonly TextBlock countText;
    readonly TextBlock percentText;
    readonly Button cancelButton;
    readonly ProgressBar progressBar;
    readonly Grid detailRow;
    readonly TextBlock bytesText;
    readonly TextBlock speedEtaText;
    readonly DispatcherQueueTimer throttleTimer;

    Action? cancelAction;
    TransferBarState? pendingState;
    long lastAppliedTimestamp;

    public TransferBar(bool inline = false, string? cancelAutomationId = null)
    {
        Visibility = Visibility.Collapsed;

        titleText = Ui.Strong("", wrap: false);
        titleText.VerticalAlignment = VerticalAlignment.Center;

        countText = Ui.Themed<TextBlock>("TextBlock", "Foreground=\"{ThemeResource TextFillColorSecondaryBrush}\"");
        countText.FontSize = 12;
        countText.FontFamily = Mono();
        countText.FontWeight = FontWeights.SemiBold;
        countPill = Ui.Themed<Border>("Border", "Background=\"{ThemeResource SubtleFillColorSecondaryBrush}\"");
        countPill.Child = countText;
        countPill.Padding = new Thickness(8, 1, 8, 2);
        countPill.CornerRadius = new CornerRadius(10);
        countPill.VerticalAlignment = VerticalAlignment.Center;
        countPill.Visibility = Visibility.Collapsed;

        percentText = Ui.Strong("", wrap: false);
        percentText.FontFamily = Mono();
        percentText.VerticalAlignment = VerticalAlignment.Center;
        percentText.Visibility = Visibility.Collapsed;

        cancelButton = new Button { Content = S.Cancel, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        Ui.AutomationName(cancelButton, S.Cancel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(cancelButton, cancelAutomationId ?? "TransferBarCancel");
        cancelButton.Click += (_, _) => cancelAction?.Invoke();

        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(titleText);
        Grid.SetColumn(countPill, 1);
        header.Children.Add(countPill);
        Grid.SetColumn(percentText, 2);
        header.Children.Add(percentText);
        Grid.SetColumn(cancelButton, 3);
        header.Children.Add(cancelButton);

        progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        bytesText = Ui.Secondary("", wrap: false);
        bytesText.FontFamily = Mono();
        speedEtaText = Ui.Secondary("", wrap: false);
        speedEtaText.FontFamily = Mono();

        detailRow = new Grid { ColumnSpacing = 12, Visibility = Visibility.Collapsed };
        detailRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        detailRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        detailRow.Children.Add(bytesText);
        Grid.SetColumn(speedEtaText, 1);
        detailRow.Children.Add(speedEtaText);

        var body = Ui.Stack(6, header, progressBar, detailRow);
        if (inline)
        {
            Content = Ui.Card(body, 12);
        }
        else
        {
            var surface = Ui.Themed<Border>("Border",
                "Background=\"{ThemeResource LayerFillColorDefaultBrush}\" BorderBrush=\"{ThemeResource DividerStrokeColorDefaultBrush}\"");
            surface.BorderThickness = new Thickness(0, 1, 0, 0);
            surface.Child = Ui.PageFrame(body, new Thickness(32, 10, 32, 12));
            Content = surface;
        }

        throttleTimer = DispatcherQueue.CreateTimer();
        throttleTimer.IsRepeating = false;
        throttleTimer.Tick += (_, _) =>
        {
            if (pendingState is { } next)
            {
                pendingState = null;
                Apply(next);
            }
        };
    }

    /// <summary>Updates or collapses (<paramref name="state"/> is null) the bar, marshaling to the UI thread.</summary>
    public void Update(TransferBarState? state, bool immediate = false)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => Update(state, immediate));
            return;
        }
        if (state is null)
        {
            throttleTimer.Stop();
            pendingState = null;
            cancelAction = null;
            Visibility = Visibility.Collapsed;
            return;
        }
        var now = Stopwatch.GetTimestamp();
        var elapsed = lastAppliedTimestamp == 0 ? ThrottleInterval : Stopwatch.GetElapsedTime(lastAppliedTimestamp, now);
        if (immediate || Visibility == Visibility.Collapsed || elapsed >= ThrottleInterval)
        {
            throttleTimer.Stop();
            pendingState = null;
            Apply(state);
            return;
        }
        pendingState = state;
        if (!throttleTimer.IsRunning)
        {
            var remaining = ThrottleInterval - elapsed;
            throttleTimer.Interval = remaining > TimeSpan.FromMilliseconds(1) ? remaining : TimeSpan.FromMilliseconds(1);
            throttleTimer.Start();
        }
    }

    void Apply(TransferBarState state)
    {
        lastAppliedTimestamp = Stopwatch.GetTimestamp();
        Visibility = Visibility.Visible;
        titleText.Text = state.Title;

        if (state.ItemIndex is > 0 and { } index && state.ItemCount is > 0 and { } total)
        {
            countText.Text = $"{index} / {total}";
            countPill.Visibility = Visibility.Visible;
        }
        else
        {
            countPill.Visibility = Visibility.Collapsed;
        }

        if (state.Percent is { } pct)
        {
            percentText.Text = $"{Math.Clamp(pct, 0, 100)}%";
            percentText.Visibility = Visibility.Visible;
        }
        else
        {
            percentText.Visibility = Visibility.Collapsed;
        }

        cancelAction = state.Cancel;
        cancelButton.Visibility = state.Cancel is not null ? Visibility.Visible : Visibility.Collapsed;

        if (state.Fraction is { } fraction)
        {
            progressBar.IsIndeterminate = false;
            progressBar.Value = Math.Clamp(fraction * 100, 0, 100);
        }
        else
        {
            progressBar.IsIndeterminate = true;
        }

        var bytesLabel = state.BytesDone is { } done
            ? state.TotalBytes is > 0 and { } totalBytes
                ? $"{S.TransferSize(done)} / {S.TransferSize(totalBytes)}"
                : done > 0 ? S.TransferSize(done) : ""
            : "";

        var rightParts = new List<string>(2);
        if (state.BytesPerSecond is > 0 and { } bps) rightParts.Add(S.TransferSpeed(bps));
        if (state.EstimatedRemaining is { } eta) rightParts.Add(S.TransferEta(eta));
        var rightLabel = string.Join(" · ", rightParts);

        bytesText.Text = bytesLabel;
        speedEtaText.Text = rightLabel;
        detailRow.Visibility = bytesLabel.Length > 0 || rightLabel.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Creates a theme-aware non-hit-testable drop-target overlay shown while dragging files over a file list.</summary>
    public static Border CreateDropOverlay(string caption, out TextBlock captionBlock)
    {
        var wash = Ui.Themed<Border>("Border", "Background=\"{ThemeResource AccentFillColorDefaultBrush}\"");
        wash.CornerRadius = new CornerRadius(8);
        wash.Opacity = 0.08;

        var glyph = ToneGlyph("\uE898", Tone.Accent);
        glyph.FontSize = 24;
        glyph.HorizontalAlignment = HorizontalAlignment.Center;

        captionBlock = Ui.Strong(caption, wrap: true);
        captionBlock.HorizontalAlignment = HorizontalAlignment.Center;
        captionBlock.TextAlignment = TextAlignment.Center;

        var center = Ui.Stack(8, glyph, captionBlock);
        center.HorizontalAlignment = HorizontalAlignment.Center;
        center.VerticalAlignment = VerticalAlignment.Center;

        var inner = new Grid { Padding = new Thickness(24) };
        inner.Children.Add(wash);
        inner.Children.Add(center);

        var frame = Ui.Themed<Border>("Border", "BorderBrush=\"{ThemeResource AccentFillColorDefaultBrush}\"");
        frame.BorderThickness = new Thickness(2);
        frame.CornerRadius = new CornerRadius(8);
        frame.Child = inner;
        frame.IsHitTestVisible = false;
        frame.Visibility = Visibility.Collapsed;
        return frame;
    }
}
