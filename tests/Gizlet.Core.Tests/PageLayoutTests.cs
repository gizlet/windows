namespace Gizlet.Core.Tests;

public class PageLayoutTests
{
    [Fact]
    public void MaxWidthForReturnsExpectedTiers()
    {
        Assert.Equal(1100, PageLayout.MaxWidthFor(PageWidth.Standard));
        Assert.Equal(1680, PageLayout.MaxWidthFor(PageWidth.Wide));
    }

    [Theory]
    [InlineData(672, PageLayout.StandardMaxWidth, 1.0, 672, 672, 0)]
    [InlineData(920, PageLayout.StandardMaxWidth, 1.0, 920, 920, 0)]
    [InlineData(1100, PageLayout.StandardMaxWidth, 1.0, 1100, 1100, 0)]
    [InlineData(1276, PageLayout.StandardMaxWidth, 1.25, 1276, 1100, 88)]
    [InlineData(1660, PageLayout.StandardMaxWidth, 1.0, 1660, 1100, 280)]
    [InlineData(2300, PageLayout.StandardMaxWidth, 1.0, 2300, 1100, 600)]
    [InlineData(3180, PageLayout.StandardMaxWidth, 1.0, 3180, 1100, 1040)]
    [InlineData(920, PageLayout.WideMaxWidth, 1.0, 920, 920, 0)]
    [InlineData(1660, PageLayout.WideMaxWidth, 1.0, 1660, 1660, 0)]
    [InlineData(1680, PageLayout.WideMaxWidth, 1.0, 1680, 1680, 0)]
    [InlineData(2300, PageLayout.WideMaxWidth, 1.0, 2300, 1680, 310)]
    [InlineData(3180, PageLayout.WideMaxWidth, 1.0, 3180, 1680, 750)]
    public void ComputeFrameCentersWideViewportsAndFillsNarrowViewports(
        double available,
        double maxWidth,
        double scale,
        double expectedViewport,
        double expectedContent,
        double expectedOffset)
    {
        var frame = PageLayout.ComputeFrame(available, maxWidth, scale);
        Assert.Equal(expectedViewport, frame.ViewportWidth, 6);
        Assert.Equal(expectedContent, frame.ContentWidth, 6);
        Assert.Equal(expectedOffset, frame.OffsetX, 6);
        Assert.True(frame.OffsetX + frame.ContentWidth <= frame.ViewportWidth + 1e-9);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public void ComputeFrameSnapsOffsetToWholePhysicalPixelsAtEveryDpiScale(double scale)
    {
        foreach (var maxWidth in new[] { PageLayout.StandardMaxWidth, PageLayout.WideMaxWidth })
        {
            for (var viewport = 600; viewport <= 3200; viewport += 17)
            {
                var frame = PageLayout.ComputeFrame(viewport, maxWidth, scale);
                var physicalOffset = frame.OffsetX * scale;
                Assert.True(Math.Abs(physicalOffset - Math.Round(physicalOffset)) < 1e-9,
                    $"Offset {frame.OffsetX} at scale {scale} is not a whole physical pixel ({physicalOffset}).");
                Assert.True(frame.OffsetX >= 0);
                Assert.True(frame.OffsetX + frame.ContentWidth <= frame.ViewportWidth + 1e-9);
                var rightMargin = frame.ViewportWidth - (frame.OffsetX + frame.ContentWidth);
                Assert.True(Math.Abs(rightMargin - frame.OffsetX) <= (1.0 / scale) + 1e-9,
                    $"Left ({frame.OffsetX}) and right ({rightMargin}) margins diverged by more than 1 physical pixel.");
            }
        }
    }

    [Fact]
    public void ComputeFrameHandlesUnconstrainedAndDegenerateInputsSafely()
    {
        var infinite = PageLayout.ComputeFrame(double.PositiveInfinity, PageLayout.WideMaxWidth, 1.5);
        Assert.Equal(PageLayout.WideMaxWidth, infinite.ViewportWidth);
        Assert.Equal(PageLayout.WideMaxWidth, infinite.ContentWidth);
        Assert.Equal(0, infinite.OffsetX);

        var nan = PageLayout.ComputeFrame(double.NaN, PageLayout.StandardMaxWidth, 1.0);
        Assert.Equal(PageLayout.StandardMaxWidth, nan.ViewportWidth);
        Assert.Equal(PageLayout.StandardMaxWidth, nan.ContentWidth);
        Assert.Equal(0, nan.OffsetX);

        var zero = PageLayout.ComputeFrame(0, PageLayout.StandardMaxWidth, 1.0);
        Assert.Equal(new PageFrameMetrics(0, 0, 0), zero);

        var negative = PageLayout.ComputeFrame(-50, PageLayout.StandardMaxWidth, 1.0);
        Assert.Equal(new PageFrameMetrics(0, 0, 0), negative);

        var badScale = PageLayout.ComputeFrame(1500, PageLayout.StandardMaxWidth, 0);
        Assert.Equal(200, badScale.OffsetX);
    }

    [Theory]
    [InlineData(608, 3)]   // 720 narrow window
    [InlineData(700, 3)]   // 1024 CI virtual screen
    [InlineData(856, 4)]   // 1180 restored default window
    [InlineData(1042, 5)]  // 1366 maximized laptop
    [InlineData(1212, 6)]  // 1920 @ 125% maximized
    [InlineData(1596, 6)]  // 1920 @ 100% maximized (capped at 6 columns -> 2 full rows of 6 for 12 cards)
    [InlineData(1616, 6)]  // 2560 / 4K inside WideMaxWidth (1680 - 64)
    public void ComputeGridMatchesDiscoverShelfBreakpoints(double innerWidth, int expectedColumns)
    {
        var grid = PageLayout.ComputeGrid(innerWidth, minItemWidth: 176, columnSpacing: 12, rasterizationScale: 1.0, maxColumns: 6);
        Assert.Equal(expectedColumns, grid.Columns);
        Assert.Equal(innerWidth, grid.SpanWidth(grid.Columns), 6);
    }

    [Theory]
    [InlineData(608, 1)]   // 720 narrow window
    [InlineData(700, 1)]   // 1024 CI virtual screen
    [InlineData(856, 1)]   // 1180 restored default window
    [InlineData(1042, 2)]  // 1366 maximized laptop
    [InlineData(1212, 2)]  // 1920 @ 125% maximized
    [InlineData(1596, 3)]  // 1920 @ 100% maximized
    [InlineData(1616, 3)]  // 2560 / 4K inside WideMaxWidth (1680 - 64)
    public void ComputeGridMatchesStoreCatalogueListBreakpoints(double innerWidth, int expectedColumns)
    {
        var grid = PageLayout.ComputeGrid(innerWidth, minItemWidth: 460, columnSpacing: 12, rasterizationScale: 1.0);
        Assert.Equal(expectedColumns, grid.Columns);
        Assert.Equal(innerWidth, grid.SpanWidth(grid.Columns), 6);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public void ComputeGridMaintainsZeroOverflowExactPixelAlignmentAndMonotonicColumns(double scale)
    {
        foreach (var (minWidth, maxCols) in new[] { (176.0, 6), (460.0, int.MaxValue), (260.0, 4) })
        {
            var previousColumns = 0;
            for (var width = 200; width <= 2400; width += 19)
            {
                var grid = PageLayout.ComputeGrid(width, minWidth, columnSpacing: 12, rasterizationScale: scale, maxColumns: maxCols);
                Assert.True(grid.Columns >= 1);
                Assert.True(grid.Columns >= previousColumns,
                    $"Column count decreased from {previousColumns} to {grid.Columns} as width grew to {width}.");
                previousColumns = grid.Columns;

                var fullSpan = grid.SpanWidth(grid.Columns);
                Assert.True(fullSpan <= width + 1e-9, $"Grid overflowed {width}: {fullSpan}.");
                Assert.True(width - fullSpan < (1.0 / scale) + 1e-9,
                    $"Grid left more than 1 physical pixel gap at right edge ({width - fullSpan} DIPs at scale {scale}).");

                for (var col = 0; col < grid.Columns; col++)
                {
                    var leftPx = grid.ColumnLeft(col) * scale;
                    var widthPx = grid.ColumnWidth(col) * scale;
                    Assert.True(Math.Abs(leftPx - Math.Round(leftPx)) < 1e-9);
                    Assert.True(Math.Abs(widthPx - Math.Round(widthPx)) < 1e-9);
                    if (col > 0)
                    {
                        var prevRight = grid.ColumnLeft(col - 1) + grid.ColumnWidth(col - 1);
                        Assert.Equal(12.0, grid.ColumnLeft(col) - prevRight, 6);
                    }
                }
            }
        }
    }

    [Fact]
    public void ComputeGridHandlesDegenerateInputsAndBoundsChecks()
    {
        var narrow = PageLayout.ComputeGrid(120, minItemWidth: 176, columnSpacing: 12, rasterizationScale: 1.0);
        Assert.Equal(1, narrow.Columns);
        Assert.Equal(120, narrow.ColumnWidth(0));

        var infinite = PageLayout.ComputeGrid(double.PositiveInfinity, minItemWidth: 176, columnSpacing: 12, rasterizationScale: 1.25);
        Assert.Equal(1, infinite.Columns);
        Assert.Equal(176, infinite.ColumnWidth(0));
        Assert.Equal(0, infinite.ColumnLeft(0));

        var zero = PageLayout.ComputeGrid(0, minItemWidth: 176, columnSpacing: 12);
        Assert.Equal(1, zero.Columns);
        Assert.Equal(0, zero.ColumnWidth(0));
        Assert.Equal(0, zero.SpanWidth(0));

        Assert.Throws<ArgumentOutOfRangeException>(() => zero.ColumnLeft(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => zero.ColumnLeft(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => zero.ColumnWidth(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => zero.ColumnWidth(1));
    }

    [Theory]
    [InlineData(100.0, 1.25, 100.0, 100.0, 100.0)]
    [InlineData(218.0, 1.25, 217.6, 218.4, 218.4)]
    [InlineData(200.0, 1.5, 200.0, 200.0, 200.0)]
    [InlineData(10.5, 1.5, 10.0, 10.666667, 10.666667)]
    [InlineData(10.2, 1.5, 10.0, 10.0, 10.666667)]
    public void PixelSnapHelpersPreserveExactPixelsAndBoundFractionalScales(
        double dips,
        double scale,
        double expectedFloor,
        double expectedRound,
        double expectedCeil)
    {
        Assert.Equal(expectedFloor, PageLayout.SnapFloorToPixel(dips, scale), 5);
        Assert.Equal(expectedRound, PageLayout.SnapRoundToPixel(dips, scale), 5);
        Assert.Equal(expectedCeil, PageLayout.SnapCeilToPixel(dips, scale), 5);
    }
}
