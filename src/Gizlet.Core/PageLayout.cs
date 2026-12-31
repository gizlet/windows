namespace Gizlet.Core;

/// <summary>Horizontal width tier for top-level Launcher pages.</summary>
public enum PageWidth
{
    /// <summary>Readable width for forms, settings, and single-column management pages (1100 DIPs).</summary>
    Standard = 0,

    /// <summary>Wide catalogue width for Store shelves and multi-column card grids (1680 DIPs).</summary>
    Wide = 1,
}

/// <summary>Resolved viewport width, content width, and pixel-snapped horizontal offset for a page frame.</summary>
public readonly record struct PageFrameMetrics(double ViewportWidth, double ContentWidth, double OffsetX);

/// <summary>
/// Resolved column count and physical-pixel-aligned track geometry for a responsive card grid.
/// Any remainder physical pixels are distributed across leading columns so the rightmost card aligns
/// flush with the container width without sub-pixel border blur or right-edge overflow.
/// </summary>
public readonly record struct AdaptiveGridMetrics(
    int Columns,
    double ItemWidth,
    double ColumnSpacing,
    double RasterizationScale,
    long BaseItemPixels,
    int ExtraPixels,
    long GapPixels)
{
    /// <summary>Left offset in DIPs for zero-based <paramref name="column"/>.</summary>
    public double ColumnLeft(int column)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, Columns);
        if (RasterizationScale <= 0 || !double.IsFinite(RasterizationScale))
        {
            return column * (ItemWidth + ColumnSpacing);
        }
        var itemPixels = (column * BaseItemPixels) + Math.Min(column, ExtraPixels);
        var gapPixels = column * GapPixels;
        return (itemPixels + gapPixels) / RasterizationScale;
    }

    /// <summary>Width in DIPs for zero-based <paramref name="column"/>.</summary>
    public double ColumnWidth(int column)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(column, Columns);
        if (RasterizationScale <= 0 || !double.IsFinite(RasterizationScale))
        {
            return ItemWidth;
        }
        var pixels = BaseItemPixels + (column < ExtraPixels ? 1 : 0);
        return pixels / RasterizationScale;
    }

    /// <summary>Total width in DIPs occupied by <paramref name="count"/> columns (clamped to <see cref="Columns"/>).</summary>
    public double SpanWidth(int count)
    {
        var used = Math.Clamp(count, 0, Columns);
        if (used == 0) return 0;
        var last = used - 1;
        return ColumnLeft(last) + ColumnWidth(last);
    }
}

/// <summary>
/// Platform-independent page framing, adaptive multi-column card grid sizing, and HiDPI physical-pixel
/// snapping shared by the Launcher's WinUI 3 layout panels.
/// </summary>
public static class PageLayout
{
    /// <summary>Maximum readable content width for forms, settings, and single-column management pages.</summary>
    public const double StandardMaxWidth = 1100;

    /// <summary>Maximum content width for catalogue and multi-column card-grid pages such as the Store.</summary>
    public const double WideMaxWidth = 1680;

    const double SnapEpsilon = 1e-4;
    const double MaxPixelExtent = 1_000_000_000.0;

    /// <summary>Maximum content width in DIPs for <paramref name="width"/>.</summary>
    public static double MaxWidthFor(PageWidth width) => width switch
    {
        PageWidth.Wide => WideMaxWidth,
        _ => StandardMaxWidth,
    };

    /// <summary>
    /// Computes the horizontal content width and centered, physical-pixel-snapped offset for a page frame.
    /// Viewports narrower than or equal to <paramref name="maxWidth"/> fill the full width at offset 0.
    /// Unconstrained measurements (infinite or NaN) fall back to <paramref name="maxWidth"/> at offset 0.
    /// </summary>
    public static PageFrameMetrics ComputeFrame(double availableWidth, double maxWidth, double rasterizationScale = 1.0)
    {
        var cap = double.IsFinite(maxWidth) && maxWidth > 0 ? maxWidth : StandardMaxWidth;
        if (!double.IsFinite(availableWidth))
        {
            return new PageFrameMetrics(cap, cap, 0);
        }
        if (availableWidth <= 0)
        {
            return new PageFrameMetrics(0, 0, 0);
        }
        var contentWidth = Math.Min(availableWidth, cap);
        var rawOffset = (availableWidth - contentWidth) / 2.0;
        var offsetX = SnapRoundToPixel(rawOffset, rasterizationScale);
        return new PageFrameMetrics(availableWidth, contentWidth, offsetX);
    }

    /// <summary>
    /// Computes responsive column count and pixel-aligned column widths for an auto-fill card grid.
    /// </summary>
    public static AdaptiveGridMetrics ComputeGrid(
        double availableWidth,
        double minItemWidth,
        double columnSpacing,
        double rasterizationScale = 1.0,
        int maxColumns = int.MaxValue)
    {
        var min = double.IsFinite(minItemWidth) && minItemWidth > 0 ? minItemWidth : 1.0;
        var spacing = double.IsFinite(columnSpacing) && columnSpacing >= 0 ? columnSpacing : 0.0;
        var scale = double.IsFinite(rasterizationScale) && rasterizationScale > 0 ? rasterizationScale : 1.0;
        var capColumns = Math.Max(1, maxColumns);
        var gapPx = (long)Math.Round(Math.Min(spacing * scale, MaxPixelExtent), MidpointRounding.AwayFromZero);

        if (!double.IsFinite(availableWidth))
        {
            var fallbackPx = (long)Math.Floor(Math.Min(min * scale, MaxPixelExtent) + SnapEpsilon);
            return new AdaptiveGridMetrics(1, fallbackPx / scale, spacing, scale, fallbackPx, 0, gapPx);
        }
        if (availableWidth <= 0)
        {
            return new AdaptiveGridMetrics(1, 0, spacing, scale, 0, 0, gapPx);
        }

        var pitch = min + spacing;
        var rawColumns = Math.Floor((availableWidth + spacing + SnapEpsilon) / pitch);
        var columns = rawColumns >= capColumns
            ? capColumns
            : Math.Max(1, (int)rawColumns);

        var totalPx = (long)Math.Floor(Math.Min(availableWidth * scale, MaxPixelExtent) + SnapEpsilon);
        var totalGapPx = (long)(columns - 1) * gapPx;
        var itemsPx = Math.Max(0L, totalPx - totalGapPx);
        var basePx = itemsPx / columns;
        var extraPx = (int)(itemsPx - (basePx * columns));
        return new AdaptiveGridMetrics(columns, basePx / scale, spacing, scale, basePx, extraPx, gapPx);
    }

    /// <summary>
    /// Rounds a non-negative DIP value to the nearest physical pixel boundary so centered margins stay
    /// balanced within 1 physical pixel on fractional DPI scales (125%, 150%, 175%) without overflowing.
    /// </summary>
    public static double SnapRoundToPixel(double dips, double rasterizationScale)
    {
        if (!double.IsFinite(dips) || dips <= 0) return 0;
        if (!double.IsFinite(rasterizationScale) || rasterizationScale <= 0) return dips;
        return Math.Floor((dips * rasterizationScale) + 0.5) / rasterizationScale;
    }

    /// <summary>
    /// Floors a non-negative DIP value down to the nearest physical pixel boundary so card widths
    /// stay crisp on fractional DPI scales (125%, 150%, 175%) and never overflow.
    /// </summary>
    public static double SnapFloorToPixel(double dips, double rasterizationScale)
    {
        if (!double.IsFinite(dips) || dips <= 0) return 0;
        if (!double.IsFinite(rasterizationScale) || rasterizationScale <= 0) return dips;
        return Math.Floor((dips * rasterizationScale) + SnapEpsilon) / rasterizationScale;
    }

    /// <summary>
    /// Ceils a non-negative DIP value up to the nearest physical pixel boundary so measured panel sizes
    /// never lose a sub-pixel fraction on fractional DPI scales and trigger unintended wrapping.
    /// </summary>
    public static double SnapCeilToPixel(double dips, double rasterizationScale)
    {
        if (!double.IsFinite(dips) || dips <= 0) return dips > 0 ? dips : 0;
        if (!double.IsFinite(rasterizationScale) || rasterizationScale <= 0) return dips;
        return Math.Ceiling((dips * rasterizationScale) - SnapEpsilon) / rasterizationScale;
    }
}
