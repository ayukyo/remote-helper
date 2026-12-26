namespace RemoteHelper;

/// <summary>
/// Hit testing for the borderless desktop shell. The page draws the window controls
/// and the top drag strip; Windows still owns moving, resizing and maximizing.
/// </summary>
internal static class WindowChrome
{
    internal const int HitClient = 1;
    internal const int HitCaption = 2;
    internal const int HitLeft = 10;
    internal const int HitRight = 11;
    internal const int HitTop = 12;
    internal const int HitTopLeft = 13;
    internal const int HitTopRight = 14;
    internal const int HitBottom = 15;
    internal const int HitBottomLeft = 16;
    internal const int HitBottomRight = 17;

    internal const int CaptionHeightDip = 44;
    internal const int WindowButtonsWidthDip = 144;
    internal const int ResizeBorderDip = 6;

    internal static int HitTest(Point client, Size size, bool maximized, int dpi)
    {
        if (size.Width <= 0 || size.Height <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        if (dpi <= 0) throw new ArgumentOutOfRangeException(nameof(dpi));
        if (client.X < 0 || client.Y < 0 || client.X >= size.Width || client.Y >= size.Height) return 0;

        double scale = dpi / 96d;
        int caption = (int)Math.Ceiling(CaptionHeightDip * scale);
        int buttons = (int)Math.Ceiling(WindowButtonsWidthDip * scale);
        // Leave the painted controls interactive. Everywhere else along the top
        // strip is a native caption: drag to move, double-click to maximize.
        if (client.Y < caption && client.X < size.Width - buttons) return HitCaption;
        if (maximized) return HitClient;

        int edge = Math.Max(4, (int)Math.Round(ResizeBorderDip * scale));
        bool left = client.X < edge;
        bool right = client.X >= size.Width - edge;
        bool top = client.Y < edge;
        bool bottom = client.Y >= size.Height - edge;
        if (top && left) return HitTopLeft;
        if (top && right) return HitTopRight;
        if (bottom && left) return HitBottomLeft;
        if (bottom && right) return HitBottomRight;
        if (left) return HitLeft;
        if (right) return HitRight;
        if (top) return HitTop;
        if (bottom) return HitBottom;
        return HitClient;
    }
}
