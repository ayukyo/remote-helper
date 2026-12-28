namespace RemoteHelper;

/// <summary>窗口启动尺寸只由物理显示屏尺寸决定，不依赖表单边框或当前客户端大小。</summary>
internal static class WindowSizing
{
    private const int ScaleNumerator = 2;
    private const int ScaleDenominator = 3;

    // 防止小屏幕上按比例算出的窗口无法使用；仅在目标尺寸更小时收紧下限，绝不把默认窗口撑大。
    private static readonly Size UsableMinimum = new(720, 520);

    private static int Scale(int length) => Math.Max(1, (int)((long)length * ScaleNumerator / ScaleDenominator));

    internal static Size ComputeInitialSize(Size displayBounds)
    {
        if (displayBounds.Width <= 0 || displayBounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(displayBounds), "显示屏尺寸必须为正数。");

        return new Size(Scale(displayBounds.Width), Scale(displayBounds.Height));
    }

    internal static Size ComputeMinimumSize(Size initialWindowSize)
    {
        return new Size(
            Math.Min(UsableMinimum.Width, initialWindowSize.Width),
            Math.Min(UsableMinimum.Height, initialWindowSize.Height));
    }

    /// <summary>主窗口与独立工作台首次打开时使用同一默认外框，避免各自维护尺寸而漂移。</summary>
    internal static void ApplyDefaultWindowSize(Form window)
    {
        Size initialWindowSize = ComputeInitialSize(Screen.PrimaryScreen?.Bounds.Size ?? new Size(1920, 1080));
        window.MinimumSize = ComputeMinimumSize(initialWindowSize);
        window.Size = initialWindowSize;
    }
}
