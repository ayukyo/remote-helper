namespace RemoteHelper;

/// <summary>
/// 无边框窗口的最大化 / 还原。PerMonitorV2 窗口拖到另一块显示屏后，WinForms
/// 会把带非零原点的 MaximizedBounds 再偏移一次，导致最大化窗口落到屏外。
/// 仅限制工作区大小，让 Windows 在当前显示屏的工作区原点摆放窗口。
/// </summary>
internal static class WindowMaximizer
{
    internal static Rectangle BoundsFor(Rectangle workingArea)
    {
        if (workingArea.Width <= 0 || workingArea.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(workingArea));
        return new Rectangle(0, 0, workingArea.Width, workingArea.Height);
    }

}
