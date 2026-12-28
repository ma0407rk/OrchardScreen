using OrchardScreen.Desktop.Display;

namespace OrchardScreen.Desktop.Tests;

public class AspectSizingTests
{
    private static readonly AspectFrame Wide = new(1920, 1080, 16, 56);

    [Theory]
    [InlineData(1, -1300, -80, -4, 820, -1300, -80, -4, 696)] // left
    [InlineData(2, 100, 200, 1396, 800, 100, 200, 1396, 976)] // right
    [InlineData(3, 100, 200, 800, 976, 100, 200, 1396, 976)] // top
    [InlineData(6, 100, 200, 800, 976, 100, 200, 1396, 976)] // bottom
    public void DraggingOneEdgeUsesOnlyThePicture(int edge, int left, int top, int right, int bottom,
        int x1, int y1, int x2, int y2)
    {
        var result = Wide.Resize(new(left, top, right, bottom), (SizingEdge)edge);
        Assert.Equal(new SizingRect(x1, y1, x2, y2), result);
    }

    // For a 16:9 picture, (1280 + 9, 720 - 16) projects to (1280,720).
    [Theory]
    [InlineData(4, 9, -16, 1305, 760)]
    [InlineData(5, 0, -16, 1296, 760)]
    [InlineData(7, 9, 0, 1305, 776)]
    [InlineData(8, 0, 0, 1296, 776)]
    public void CornersTrackBothAxesAndKeepTheOppositeCorner(int edge, int x1, int y1, int x2, int y2)
    {
        var result = Wide.Resize(new(0, 0, 1305, 760), (SizingEdge)edge);
        Assert.Equal(new SizingRect(x1, y1, x2, y2), result);
    }

    [Theory]
    [InlineData(3440, 1440, 1720, 720)]
    [InlineData(5120, 1440, 1600, 450)]
    [InlineData(1080, 1920, 540, 960)]
    public void FittingTrimsOnlyTheBars(int x, int y, int w, int h)
    {
        var frame = new AspectFrame(x, y, 32, 112);
        Assert.Equal((w + 32, h + 112), frame.Fit(w + 230, h + 112));
        Assert.Equal((w + 32, h + 112), frame.Fit(w + 32, h + 400));
    }

    [Fact]
    public void BothTrackingLimitsConstrainEitherEdge()
    {
        var frame = Wide with { MinWidth = 336, MinHeight = 326, MaxWidth = 1936, MaxHeight = 956 };
        Assert.Equal(new SizingRect(-296, 0, 200, 326), frame.Resize(new(0, 0, 200, 600), SizingEdge.Left));
        Assert.Equal(new SizingRect(0, 0, 1616, 956), frame.Resize(new(0, 0, 1936, 600), SizingEdge.Right));
        Assert.Equal(new SizingRect(0, 0, 1616, 956), frame.Resize(new(0, 0, 336, 1400), SizingEdge.Bottom));
    }

    [Theory]
    [InlineData(1366, 768)]
    [InlineData(5120, 1440)]
    [InlineData(1080, 1920)]
    public void RoundingDoesNotLeaveWholeBarsOrShrinkAgainAfterTheDrag(int x, int y)
    {
        var frame = new AspectFrame(x, y, 16, 56);
        for (int width = 300; width < 2000; width++)
        {
            var rect = frame.Resize(new(0, 0, width, 800), SizingEdge.Right);
            int w = rect.Right - 16, h = rect.Bottom - 56;
            double scale = Math.Min(w / (double)x, h / (double)y);
            Assert.True(w - x * scale < 1 && h - y * scale < 1);
            Assert.Equal((rect.Right, rect.Bottom), frame.Fit(rect.Right, rect.Bottom));
        }
    }
}
