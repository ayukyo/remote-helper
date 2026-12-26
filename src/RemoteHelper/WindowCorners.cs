using System.Runtime.InteropServices;

namespace RemoteHelper;

/// <summary>
/// 给原生窗口保留圆润的四角。Win10 没有 DWM 窗口圆角，因此直接裁出圆角窗口区域；
/// 最大化时移除裁切以铺满工作区，还原或改变尺寸时重新应用。仅影响外观，不改变窗口尺寸契约。
/// </summary>
internal static class WindowCorners
{
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr gdiObject);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr window, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    internal static int CornerDiameter(int radiusDip, int dpi)
    {
        if (radiusDip <= 0) throw new ArgumentOutOfRangeException(nameof(radiusDip));
        if (dpi <= 0) throw new ArgumentOutOfRangeException(nameof(dpi));
        return Math.Max(2, (int)Math.Round(radiusDip * 2d * dpi / 96d, MidpointRounding.AwayFromZero));
    }

    internal static void Apply(Form form, int radiusDip)
    {
        ArgumentNullException.ThrowIfNull(form);
        _ = CornerDiameter(radiusDip, 96);
        EventHandler refresh = (_, _) => Refresh(form, radiusDip);
        form.HandleCreated += refresh;
        form.Resize += refresh;
        form.DpiChanged += (_, _) => Refresh(form, radiusDip);
        if (form.IsHandleCreated) Refresh(form, radiusDip);
    }

    private static void Refresh(Form form, int radiusDip)
    {
        if (form.IsDisposed || !form.IsHandleCreated) return;
        IntPtr region = IntPtr.Zero;
        if (form.WindowState == FormWindowState.Normal)
        {
            int diameter = CornerDiameter(radiusDip, form.DeviceDpi);
            region = CreateRoundRectRgn(0, 0, form.Width + 1, form.Height + 1, diameter, diameter);
            if (region == IntPtr.Zero) return;
        }
        if (SetWindowRgn(form.Handle, region, true) == 0 && region != IntPtr.Zero)
            DeleteObject(region);
    }
}
