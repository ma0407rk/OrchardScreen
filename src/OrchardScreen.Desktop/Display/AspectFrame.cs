namespace OrchardScreen.Desktop.Display;

// Edges follow the WMSZ_* order. All dimensions, including the title bar and borders, are physical pixels.
internal enum SizingEdge { Left = 1, Right, Top, TopLeft, TopRight, Bottom, BottomLeft, BottomRight }

internal readonly record struct SizingRect(int Left, int Top, int Right, int Bottom);

internal readonly record struct AspectFrame(int SourceWidth, int SourceHeight, int ChromeWidth, int ChromeHeight,
    int MinWidth = 0, int MinHeight = 0, int MaxWidth = int.MaxValue, int MaxHeight = int.MaxValue)
{
    public SizingRect Resize(SizingRect proposed, SizingEdge edge)
    {
        double w = proposed.Right - proposed.Left - ChromeWidth;
        double h = proposed.Bottom - proposed.Top - ChromeHeight;
        double x = SourceWidth, y = SourceHeight;
        double scale = edge switch
        {
            SizingEdge.Left or SizingEdge.Right => w / x,
            SizingEdge.Top or SizingEdge.Bottom => h / y,
            // Project the dragged corner onto the diagonal through the opposite corner.
            // Both axes contribute continuously, even when the pointer crosses the diagonal.
            _ => (w * x + h * y) / (x * x + y * y)
        };
        var (width, height) = SizeAt(scale);
        int left = edge is SizingEdge.Left or SizingEdge.TopLeft or SizingEdge.BottomLeft
            ? proposed.Right - width : proposed.Left;
        int top = edge is SizingEdge.Top or SizingEdge.TopLeft or SizingEdge.TopRight
            ? proposed.Bottom - height : proposed.Top;
        return new(left, top, left + width, top + height);
    }

    // Remove bars without growing over neighbouring windows. Reapplying after layout must be a no-op.
    public (int Width, int Height) Fit(int width, int height)
    {
        int w = width - ChromeWidth, h = height - ChromeHeight;
        long excess = (long)w * SourceHeight - (long)h * SourceWidth;
        if (excess < SourceHeight && excess > -SourceWidth && width >= MinWidth && height >= MinHeight &&
            width <= MaxWidth && height <= MaxHeight) return (width, height);
        return SizeAt(Math.Min(w / (double)SourceWidth, h / (double)SourceHeight));
    }

    private (int Width, int Height) SizeAt(double scale)
    {
        double min = Math.Max(Math.Max(1, MinWidth - ChromeWidth) / (double)SourceWidth,
            Math.Max(1, MinHeight - ChromeHeight) / (double)SourceHeight);
        double max = Math.Min((MaxWidth - ChromeWidth) / (double)SourceWidth,
            (MaxHeight - ChromeHeight) / (double)SourceHeight);
        scale = Math.Max(min, Math.Min(scale, max));

        int w = (int)Math.Round(scale * SourceWidth);
        int h = (int)Math.Round(scale * SourceHeight);
        // Rounding down the short side can leave several whole pixels empty on an ultrawide display.
        // Keep any remainder below one pixel so fitting again yields the same outer size.
        long excess = (long)w * SourceHeight - (long)h * SourceWidth;
        if (excess >= SourceHeight) h++;
        if (excess <= -SourceWidth) w++;
        return (w + ChromeWidth, h + ChromeHeight);
    }
}
