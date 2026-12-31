using System.Globalization;
using Gizlet.Core;
using Gizlet.Core.Library;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Gizlet.Launcher;

/// <summary>Small builders for a code-only WinUI interface, using the Fluent theme resources.</summary>
static class Ui
{
    /// <summary>A style or other app-wide resource. Theme brushes go through <see cref="Themed{T}"/>.</summary>
    public static T Resource<T>(string key) => (T)Application.Current.Resources[key];

    const string Presentation = "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"";

    /// <summary>
    /// An element whose brushes are {ThemeResource} references, so they follow the light or dark
    /// theme of the window it is shown in and change with it. A theme brush cannot be read from the
    /// application's resources in code.
    /// </summary>
    internal static T Themed<T>(string element, string brushes) where T : DependencyObject =>
        (T)Microsoft.UI.Xaml.Markup.XamlReader.Load($"<{element} {Presentation} {brushes} />");

    public static TextBlock Text(string text, string style = "BodyTextBlockStyle", bool wrap = true) => new()
    {
        Text = text,
        Style = Resource<Style>(style),
        TextWrapping = wrap ? TextWrapping.WrapWholeWords : TextWrapping.NoWrap,
        TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
    };

    public static TextBlock Secondary(string text, string style = "CaptionTextBlockStyle", bool wrap = true)
    {
        var block = Themed<TextBlock>("TextBlock", "Foreground=\"{ThemeResource TextFillColorSecondaryBrush}\"");
        block.Text = text;
        block.Style = Resource<Style>(style);
        block.TextWrapping = wrap ? TextWrapping.WrapWholeWords : TextWrapping.NoWrap;
        block.TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        return block;
    }

    public static TextBlock Title(string text) => Text(text, "TitleTextBlockStyle");

    public static TextBlock Subtitle(string text) => Text(text, "SubtitleTextBlockStyle");

    public static TextBlock Strong(string text, bool wrap = true) => Text(text, "BodyStrongTextBlockStyle", wrap);

    public static FontIcon Glyph(string glyph, double size = 16) => new() { Glyph = glyph, FontSize = size };

    public static StackPanel Stack(double spacing, params UIElement[] children) => Stack(Orientation.Vertical, spacing, children);

    public static StackPanel Row(double spacing, params UIElement[] children) => Stack(Orientation.Horizontal, spacing, children);

    static StackPanel Stack(Orientation orientation, double spacing, UIElement[] children)
    {
        var panel = new StackPanel { Orientation = orientation, Spacing = spacing };
        foreach (var child in children) panel.Children.Add(child);
        if (orientation == Orientation.Horizontal)
        {
            foreach (var child in children)
            {
                if (child is FrameworkElement element && element.VerticalAlignment == VerticalAlignment.Stretch) element.VerticalAlignment = VerticalAlignment.Center;
            }
        }
        return panel;
    }

    /// <summary>A Fluent settings card: a rounded, raised surface.</summary>
    public static Border Card(UIElement child, double padding = 16)
    {
        var card = Themed<Border>("Border", "Background=\"{ThemeResource CardBackgroundFillColorDefaultBrush}\" BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\"");
        card.Child = child;
        card.Padding = new Thickness(padding);
        card.CornerRadius = new CornerRadius(8);
        card.BorderThickness = new Thickness(1);
        return card;
    }

    public static Button Button(string text, Action click, string? glyph = null, bool accent = false)
    {
        var button = new Button
        {
            Content = glyph is null ? text : Row(8, Glyph(glyph, 14), new TextBlock { Text = text }),
        };
        if (accent) button.Style = Resource<Style>("AccentButtonStyle");
        AutomationName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    public static void AutomationName(DependencyObject element, string name) =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(element, name);

    public static global::Windows.UI.Color? Color(string? hex)
    {
        if (hex is not { Length: 7 } || hex[0] != '#' || !uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)) return null;
        return ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    /// <summary>An app's icon on its own colour, or its initial when it has none.</summary>
    public static Border AppIcon(Uri? icon, string? color, string name, double size)
    {
        var background = Color(color) ?? ColorHelper.FromArgb(255, 0x37, 0x49, 0x78);
        var border = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 5),
            Background = new SolidColorBrush(background),
        };
        if (icon is not null)
        {
            border.Child = new Image
            {
                Source = new BitmapImage(icon) { DecodePixelWidth = (int)(size * 2), DecodePixelType = DecodePixelType.Logical },
                Stretch = Stretch.UniformToFill,
            };
        }
        else
        {
            border.Child = new TextBlock
            {
                Text = name.Length > 0 ? name[..1].ToUpper(CultureInfo.CurrentCulture) : "?",
                FontSize = size / 2,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        return border;
    }

    /// <summary>An icon or cover with the DEV marker in its top-left corner when the app follows the dev
    /// update channel; as it was otherwise. Scales down on compact icons so the badge never clips.</summary>
    public static FrameworkElement DevMarked(FrameworkElement art, bool dev)
    {
        if (!dev) return art;
        var compact = !double.IsNaN(art.Width) && art.Width <= 40;
        var label = Themed<TextBlock>("TextBlock", "Foreground=\"{ThemeResource TextOnAccentFillColorPrimaryBrush}\"");
        label.Text = S.DevMarker;
        label.FontSize = compact ? 8 : 10;
        label.FontWeight = FontWeights.Bold;
        label.CharacterSpacing = compact ? 0 : 40;
        var marker = Themed<Border>("Border", "Background=\"{ThemeResource AccentFillColorDefaultBrush}\" BorderBrush=\"{ThemeResource CardBackgroundFillColorDefaultBrush}\"");
        marker.Child = label;
        marker.Padding = compact ? new Thickness(3, 0, 3, 1) : new Thickness(5, 1, 5, 2);
        marker.BorderThickness = new Thickness(1);
        marker.CornerRadius = new CornerRadius(compact ? 3 : 4);
        marker.Margin = new Thickness(compact ? 2 : 3);
        marker.HorizontalAlignment = HorizontalAlignment.Left;
        marker.VerticalAlignment = VerticalAlignment.Top;
        AutomationName(marker, S.ChannelDev);
        // The size and place of the art itself, so the marker sits on its corner, not the slot's.
        var holder = new Grid
        {
            Width = art.Width,
            Height = art.Height,
            HorizontalAlignment = art.HorizontalAlignment,
            VerticalAlignment = art.VerticalAlignment,
        };
        holder.Children.Add(art);
        holder.Children.Add(marker);
        return holder;
    }

    public static Border Badge(string text, bool accent = false)
    {
        var label = Themed<TextBlock>("TextBlock", $"Foreground=\"{{ThemeResource {(accent ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush")}}}\"");
        label.Text = text;
        label.FontSize = 12;
        var badge = Themed<Border>("Border", $"Background=\"{{ThemeResource {(accent ? "AccentFillColorDefaultBrush" : "ControlFillColorSecondaryBrush")}}}\"");
        badge.Child = label;
        badge.Padding = new Thickness(8, 2, 8, 2);
        badge.CornerRadius = new CornerRadius(10);
        badge.VerticalAlignment = VerticalAlignment.Center;
        return badge;
    }

    /// <summary>
    /// A tag for something already on the card, waiting for the handheld: outlined in the accent colour with a
    /// card glyph, unlike the filled tags of the changes made on this PC.
    /// </summary>
    public static Border OutlinedBadge(string text, string glyph = "\uE88E")
    {
        var icon = Themed<FontIcon>("FontIcon", "Foreground=\"{ThemeResource AccentTextFillColorPrimaryBrush}\"");
        icon.Glyph = glyph;
        icon.FontSize = 12;
        var label = Themed<TextBlock>("TextBlock", "Foreground=\"{ThemeResource AccentTextFillColorPrimaryBrush}\"");
        label.Text = text;
        label.FontSize = 12;
        label.TextWrapping = TextWrapping.WrapWholeWords;
        var badge = Themed<Border>("Border", "BorderBrush=\"{ThemeResource AccentFillColorDefaultBrush}\" Background=\"{ThemeResource SubtleFillColorTransparentBrush}\"");
        badge.Child = LeadingRow(6, icon, label);
        badge.BorderThickness = new Thickness(1);
        badge.Padding = new Thickness(8, 1, 8, 2);
        badge.CornerRadius = new CornerRadius(10);
        badge.HorizontalAlignment = HorizontalAlignment.Left;
        badge.VerticalAlignment = VerticalAlignment.Center;
        AutomationName(badge, text);
        return badge;
    }

    /// <summary>Maximum readable content width for standard pages, as Windows' own settings pages use.</summary>
    public const double PageMaxWidth = PageLayout.StandardMaxWidth;

    /// <summary>
    /// A theme matching the <see cref="XamlRoot"/>'s content tree, so <see cref="ContentDialog"/>s
    /// hosted in the sibling popup root follow an explicit Light or Dark setting.
    /// </summary>
    public static ElementTheme ThemeOf(XamlRoot? root) =>
        root?.Content is FrameworkElement element ? element.ActualTheme : ElementTheme.Default;

    /// <summary>
    /// An <see cref="InfoBar"/> that collapses out of layout while closed so parent <see cref="StackPanel"/>
    /// spacing and margins do not leave blank gaps.
    /// </summary>
    public static InfoBar InfoBar(bool closable = true)
    {
        var bar = new InfoBar { IsClosable = closable, Visibility = Visibility.Collapsed };
        bar.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.InfoBar.IsOpenProperty, static (sender, _) =>
        {
            var info = (InfoBar)sender;
            info.Visibility = info.IsOpen ? Visibility.Visible : Visibility.Collapsed;
        });
        return bar;
    }

    /// <summary>
    /// Places a fixed leading element (glyph, dot, spinner, badge or prefix) beside a star-sized
    /// element so text wraps or trims within the remaining width instead of clipping in a horizontal StackPanel.
    /// </summary>
    public static Grid LeadingRow(double spacing, FrameworkElement leading, FrameworkElement content, VerticalAlignment leadingAlign = VerticalAlignment.Center)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        leading.VerticalAlignment = leadingAlign;
        grid.Children.Add(leading);
        content.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        return grid;
    }

    /// <summary>
    /// Places a primary title beside trailing badges/tags so the title trims or wraps when space is tight
    /// instead of pushing the trailing badges out of view.
    /// </summary>
    public static Grid InlineTitle(FrameworkElement primary, params UIElement[] trailing)
    {
        var grid = new Grid { ColumnSpacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        primary.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(primary);
        if (trailing.Length > 0)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            FrameworkElement right = trailing.Length == 1 && trailing[0] is FrameworkElement single
                ? single
                : Row(6, trailing);
            right.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(right, 1);
            grid.Children.Add(right);
        }
        return grid;
    }

    /// <summary>A left-to-right wrapping panel for chips, pills and action buttons.</summary>
    public static WrapPanel Wrap(double spacing, params UIElement[] children)
    {
        var panel = new WrapPanel(spacing, spacing, centerVertically: true);
        foreach (var child in children)
        {
            if (child is FrameworkElement element && element.VerticalAlignment == VerticalAlignment.Stretch) element.VerticalAlignment = VerticalAlignment.Center;
            panel.Children.Add(child);
        }
        return panel;
    }

    public static ScrollViewer Scroll(UIElement content) => new()
    {
        Content = content,
        HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };

    /// <summary>
    /// Caps page content at the tier width for <paramref name="width"/> and centers it on wider viewports
    /// without setting <c>MaxWidth</c> on a stretched <see cref="Grid"/>, which triggers WinUI's
    /// <c>ArrangeCore</c> offset bug on viewports wider than the cap.
    /// </summary>
    public static Panel PageFrame(UIElement content, Thickness padding, PageWidth width = PageWidth.Standard)
    {
        var holder = new Grid { Padding = padding, HorizontalAlignment = HorizontalAlignment.Stretch };
        holder.Children.Add(content);
        var host = new PageHost(width);
        host.Children.Add(holder);
        return host;
    }

    /// <summary>A page's padding and maximum width, centered cleanly on wide viewports.</summary>
    public static FrameworkElement Page(UIElement content, PageWidth width = PageWidth.Standard) =>
        Scroll(PageFrame(content, new Thickness(32, 16, 32, 32), width));

    public static async Task<bool> ConfirmAsync(XamlRoot root, string title, string body, string primary, bool destructive = false)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ThemeOf(root),
            Title = title,
            Content = Text(body),
            PrimaryButtonText = primary,
            CloseButtonText = S.Cancel,
            DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public static async Task AlertAsync(XamlRoot root, string title, string body)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ThemeOf(root),
            Title = title,
            Content = Text(body),
            CloseButtonText = S.Close,
            DefaultButton = ContentDialogButton.Close,
        };
        await dialog.ShowAsync();
    }

    /// <summary>Asks for a line of text; null when cancelled.</summary>
    public static async Task<string?> AskAsync(XamlRoot root, string title, string label, string initial, string primary)
    {
        var box = new TextBox { Header = label, Text = initial, MaxLength = 40 };
        box.SelectAll();
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ThemeOf(root),
            Title = title,
            Content = box,
            PrimaryButtonText = primary,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text : null;
    }

    /// <summary>
    /// Arranges a single page container up to its <see cref="PageWidth"/> cap, centered on wider viewports
    /// while stretching to the full viewport width, avoiding WinUI's <c>MaxWidth</c> +
    /// <c>HorizontalAlignment.Stretch</c> offset bug.
    /// </summary>
    sealed class PageHost(PageWidth pageWidth) : Panel
    {
        readonly double maxWidth = PageLayout.MaxWidthFor(pageWidth);

        double RasterizationScale() => XamlRoot?.RasterizationScale ?? 1.0;

        protected override global::Windows.Foundation.Size MeasureOverride(global::Windows.Foundation.Size available)
        {
            var metrics = PageLayout.ComputeFrame(available.Width, maxWidth, RasterizationScale());
            var height = 0.0;
            foreach (var child in Children)
            {
                child.Measure(new global::Windows.Foundation.Size(metrics.ContentWidth, available.Height));
                height = Math.Max(height, child.DesiredSize.Height);
            }
            return new global::Windows.Foundation.Size(metrics.ViewportWidth, height);
        }

        protected override global::Windows.Foundation.Size ArrangeOverride(global::Windows.Foundation.Size final)
        {
            var metrics = PageLayout.ComputeFrame(final.Width, maxWidth, RasterizationScale());
            foreach (var child in Children)
            {
                child.Arrange(new global::Windows.Foundation.Rect(metrics.OffsetX, 0, metrics.ContentWidth, final.Height));
            }
            return final;
        }
    }

    /// <summary>
    /// Lays children out in an auto-fill multi-column grid whose column count adapts to the available width.
    /// Each row aligns its cells to the row's tallest item and distributes remainder physical pixels across
    /// leading columns so the rightmost card sits flush with the container edge.
    /// </summary>
    public sealed class AdaptiveGridPanel(
        double minItemWidth,
        double columnSpacing,
        double rowSpacing,
        int maxColumns = int.MaxValue) : Panel
    {
        double RasterizationScale() => XamlRoot?.RasterizationScale ?? 1.0;

        protected override global::Windows.Foundation.Size MeasureOverride(global::Windows.Foundation.Size available)
        {
            var visible = new List<UIElement>(Children.Count);
            foreach (var child in Children)
            {
                if (child.Visibility != Visibility.Collapsed) visible.Add(child);
            }
            var finite = double.IsFinite(available.Width);
            if (visible.Count == 0) return new global::Windows.Foundation.Size(finite ? Math.Max(0, available.Width) : 0, 0);

            var scale = RasterizationScale();
            var metrics = PageLayout.ComputeGrid(available.Width, minItemWidth, columnSpacing, scale, maxColumns);
            var totalHeight = 0.0;
            var rowCount = 0;
            for (var i = 0; i < visible.Count; i += metrics.Columns)
            {
                var end = Math.Min(i + metrics.Columns, visible.Count);
                var rowHeight = 0.0;
                for (var j = i; j < end; j++)
                {
                    var col = j - i;
                    visible[j].Measure(new global::Windows.Foundation.Size(metrics.ColumnWidth(col), double.PositiveInfinity));
                    rowHeight = Math.Max(rowHeight, visible[j].DesiredSize.Height);
                }
                rowHeight = PageLayout.SnapCeilToPixel(rowHeight, scale);
                if (rowCount > 0) totalHeight += rowSpacing;
                totalHeight += rowHeight;
                rowCount++;
            }
            var measuredWidth = finite
                ? Math.Max(0, available.Width)
                : metrics.SpanWidth(Math.Min(visible.Count, metrics.Columns));
            return new global::Windows.Foundation.Size(measuredWidth, PageLayout.SnapCeilToPixel(totalHeight, scale));
        }

        protected override global::Windows.Foundation.Size ArrangeOverride(global::Windows.Foundation.Size final)
        {
            var visible = new List<UIElement>(Children.Count);
            foreach (var child in Children)
            {
                if (child.Visibility != Visibility.Collapsed) visible.Add(child);
            }
            if (visible.Count == 0) return final;

            var scale = RasterizationScale();
            var metrics = PageLayout.ComputeGrid(final.Width, minItemWidth, columnSpacing, scale, maxColumns);
            var y = 0.0;
            for (var i = 0; i < visible.Count; i += metrics.Columns)
            {
                var end = Math.Min(i + metrics.Columns, visible.Count);
                var rowHeight = 0.0;
                for (var j = i; j < end; j++)
                {
                    rowHeight = Math.Max(rowHeight, visible[j].DesiredSize.Height);
                }
                rowHeight = PageLayout.SnapCeilToPixel(rowHeight, scale);
                for (var j = i; j < end; j++)
                {
                    var col = j - i;
                    visible[j].Arrange(new global::Windows.Foundation.Rect(metrics.ColumnLeft(col), y, metrics.ColumnWidth(col), rowHeight));
                }
                y += rowHeight + rowSpacing;
            }
            return final;
        }
    }

    /// <summary>
    /// Lays its children out left to right, starting a new line when the next one does not fit. Each child gets
    /// its line's height, so children of different heights line up by their own vertical alignment.
    /// </summary>
    public sealed class WrapPanel(double columnSpacing, double rowSpacing, bool centerVertically = false) : Panel
    {
        const double WrapTolerance = 0.5;

        public WrapPanel(double spacing) : this(spacing, spacing)
        {
        }

        double CeilToPixel(double dips) => PageLayout.SnapCeilToPixel(dips, XamlRoot?.RasterizationScale ?? 1.0);

        protected override global::Windows.Foundation.Size MeasureOverride(global::Windows.Foundation.Size available)
        {
            double x = 0, y = 0, line = 0, width = 0;
            foreach (var child in Children)
            {
                if (child.Visibility == Visibility.Collapsed) continue;
                child.Measure(new global::Windows.Foundation.Size(available.Width, double.PositiveInfinity));
                var size = child.DesiredSize;
                if (x > 0 && x + size.Width > available.Width + WrapTolerance)
                {
                    y += line + rowSpacing;
                    x = line = 0;
                }
                width = Math.Max(width, x + size.Width);
                x += size.Width + columnSpacing;
                line = Math.Max(line, size.Height);
            }
            var measuredWidth = CeilToPixel(width);
            if (!double.IsInfinity(available.Width) && !double.IsNaN(available.Width))
            {
                measuredWidth = Math.Min(measuredWidth, available.Width);
            }
            return new global::Windows.Foundation.Size(measuredWidth, CeilToPixel(y + line));
        }

        protected override global::Windows.Foundation.Size ArrangeOverride(global::Windows.Foundation.Size final)
        {
            var visible = new List<UIElement>(Children.Count);
            foreach (var child in Children)
            {
                if (child.Visibility != Visibility.Collapsed) visible.Add(child);
            }
            var y = 0.0;
            var start = 0;
            while (start < visible.Count)
            {
                double width = 0, line = 0;
                var end = start;
                while (end < visible.Count)
                {
                    var size = visible[end].DesiredSize;
                    if (end > start && width + size.Width > final.Width + WrapTolerance) break;
                    width += size.Width + columnSpacing;
                    line = Math.Max(line, size.Height);
                    end++;
                }
                var x = 0.0;
                for (var i = start; i < end; i++)
                {
                    var child = visible[i];
                    var childWidth = Math.Min(child.DesiredSize.Width, Math.Max(0, final.Width - x));
                    var childHeight = centerVertically && child is FrameworkElement element && element.VerticalAlignment == VerticalAlignment.Stretch
                        ? Math.Min(child.DesiredSize.Height, line)
                        : line;
                    var childY = y + (line - childHeight) / 2;
                    child.Arrange(new global::Windows.Foundation.Rect(x, childY, childWidth, childHeight));
                    x += childWidth + columnSpacing;
                }
                y += line + rowSpacing;
                start = end;
            }
            return final;
        }
    }
}

/// <summary>A page the main window shows; built again when the profile, language or theme changes.</summary>
abstract class LauncherPage : UserControl
{
    protected LauncherPage(Services.Launcher launcher) => Launcher = launcher;

    protected Services.Launcher Launcher { get; }

    protected static MainWindow Window => App.Current!.Window!;

    protected async Task UninstallAsync(InstalledApp app, InfoBar status)
    {
        try
        {
            var name = app.Manifest.NameIn(S.Language);
            if (!await Ui.ConfirmAsync(XamlRoot, S.UninstallTitle(name), S.UninstallBody, S.Uninstall, destructive: true)) return;
            await Launcher.UninstallAsync(app.Id);
            status.IsOpen = false;
            status.ActionButton = null;
        }
        catch (Exception error)
        {
            status.Severity = InfoBarSeverity.Error;
            status.Title = S.Error(error);
            status.Message = "";
            status.ActionButton = null;
            status.IsOpen = true;
        }
    }

    /// <summary>F5.</summary>
    public virtual void Refresh()
    {
    }

    /// <summary>Ctrl+F.</summary>
    public virtual bool FocusSearch() => false;

    /// <summary>The page is shown again after another one.</summary>
    public virtual void Shown()
    {
    }

    public virtual void Hidden()
    {
    }
}
