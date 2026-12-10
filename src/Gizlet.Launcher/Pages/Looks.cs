using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Gizlet.Launcher.Pages;

/// <summary>The small pieces the publish console and the handheld pages are drawn with: tones, tiles, pills, dots and notices.</summary>
static class Looks
{
    /// <summary>How something stands, and so its colors: dev builds caution, the stable release success.</summary>
    public enum Tone
    {
        Neutral,
        Accent,
        Success,
        Caution,
        Critical,
    }

    /// <summary>A tone's fill and its foreground, as theme brushes.</summary>
    public static (string Fill, string Text) Brushes(Tone tone) => tone switch
    {
        Tone.Accent => ("AccentFillColorDefaultBrush", "AccentTextFillColorPrimaryBrush"),
        Tone.Success => ("SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush"),
        Tone.Caution => ("SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush"),
        Tone.Critical => ("SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush"),
        _ => ("SubtleFillColorSecondaryBrush", "TextFillColorSecondaryBrush"),
    };

    public static FontFamily Mono() => new("Cascadia Mono, Consolas");

    /// <summary>A glyph on a rounded square tinted with its tone.</summary>
    public static Grid Tile(string glyph, Tone tone, double size)
    {
        var icon = Ui.Themed<FontIcon>("FontIcon", $"Foreground=\"{{ThemeResource {Brushes(tone).Text}}}\"");
        icon.Glyph = glyph;
        icon.FontSize = Math.Round(size * 0.44);
        return Tile(icon, tone, size);
    }

    public static Grid Tile(UIElement content, Tone tone, double size)
    {
        // The accent's fill is the solid accent color; a light wash of it is the tile.
        var plate = Ui.Themed<Border>("Border", $"Background=\"{{ThemeResource {Brushes(tone).Fill}}}\"");
        plate.CornerRadius = new CornerRadius(size / 4);
        if (tone == Tone.Accent) plate.Opacity = 0.14;
        var tile = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Top };
        tile.Children.Add(plate);
        tile.Children.Add(content);
        return tile;
    }

    /// <summary>A rounded label in its tone's colors.</summary>
    public static Border Pill(string text, Tone tone)
    {
        var (fill, foreground) = tone == Tone.Accent ? ("SubtleFillColorSecondaryBrush", "AccentTextFillColorPrimaryBrush") : Brushes(tone);
        var label = Ui.Themed<TextBlock>("TextBlock", $"Foreground=\"{{ThemeResource {foreground}}}\"");
        label.Text = text;
        label.FontSize = 12;
        label.FontWeight = FontWeights.SemiBold;
        var pill = Ui.Themed<Border>("Border", $"Background=\"{{ThemeResource {fill}}}\"");
        pill.Child = label;
        pill.Padding = new Thickness(8, 1, 8, 2);
        pill.CornerRadius = new CornerRadius(10);
        pill.VerticalAlignment = VerticalAlignment.Center;
        return pill;
    }

    /// <summary>A small colored dot, for whether the Store shows the gizlet.</summary>
    public static Microsoft.UI.Xaml.Shapes.Ellipse Dot(Tone tone)
    {
        var brush = tone == Tone.Neutral ? "TextFillColorTertiaryBrush" : Brushes(tone).Text;
        var dot = Ui.Themed<Microsoft.UI.Xaml.Shapes.Ellipse>("Ellipse", $"Fill=\"{{ThemeResource {brush}}}\"");
        dot.Width = 8;
        dot.Height = 8;
        dot.VerticalAlignment = VerticalAlignment.Center;
        return dot;
    }

    /// <summary>A glyph in its tone's color, such as a check for a package found.</summary>
    public static FontIcon ToneGlyph(string glyph, Tone tone)
    {
        var icon = Ui.Themed<FontIcon>("FontIcon", $"Foreground=\"{{ThemeResource {Brushes(tone).Text}}}\"");
        icon.Glyph = glyph;
        icon.FontSize = 14;
        return icon;
    }

    /// <summary>A hairline between rows, starting <paramref name="indent"/> in.</summary>
    public static Border Divider(double indent = 0)
    {
        var line = Ui.Themed<Border>("Border", "Background=\"{ThemeResource DividerStrokeColorDefaultBrush}\"");
        line.Height = 1;
        line.Margin = new Thickness(indent, 0, 0, 0);
        return line;
    }

    /// <summary>A warning or failure on a tint of its tone, with its glyph.</summary>
    public static Border Notice(string text, Tone tone = Tone.Caution, string glyph = "\uE7BA")
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = ToneGlyph(glyph, tone);
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 3, 0, 0);
        grid.Children.Add(icon);
        var body = Ui.Text(text);
        body.IsTextSelectionEnabled = true;
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        var box = Ui.Themed<Border>("Border", $"Background=\"{{ThemeResource {Brushes(tone).Fill}}}\"");
        box.Child = grid;
        box.Padding = new Thickness(12, 8, 12, 9);
        box.CornerRadius = new CornerRadius(6);
        return box;
    }
}
