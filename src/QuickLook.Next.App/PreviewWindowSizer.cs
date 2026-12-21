using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace QuickLook.Next.App;

internal static class PreviewWindowSizer
{
    private const double WindowHorizontalChrome = 48;
    private const double WindowVerticalChrome = 72;
    private const double MinWindowWidth = 360;
    private const double MinWindowHeight = 260;
    private const double MaxWindowScreenRatio = 0.86;

    public static DisplayArea? GetSourceDisplay(nint hwnd)
        => hwnd != 0 && IsWindow(hwnd)
            ? DisplayArea.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd), DisplayAreaFallback.None)
            : null;

    public static bool MoveToDisplay(AppWindow window, DisplayArea target)
    {
        DisplayArea? current = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Nearest);
        if (current?.DisplayId.Value == target.DisplayId.Value)
            return false;

        if (GetDesktopWorkArea(target) is not { } workArea)
            return false;

        SizeInt32 size = window.Size;
        // Keep the window within the new display so Windows assigns its DPI immediately.
        size = new SizeInt32(Math.Min(size.Width, workArea.Width), Math.Min(size.Height, workArea.Height));
        PointInt32 position = GetCenteredPosition(workArea, size);
        window.MoveAndResize(new RectInt32(position.X, position.Y, size.Width, size.Height));
        return DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.None)?.DisplayId.Value == target.DisplayId.Value;
    }

    public static double GetWindowScale(nint hwnd, double xamlScale)
    {
        uint dpi = GetDpiForWindow(hwnd);
        return dpi > 0 ? dpi / 96.0 : NormalizeScale(xamlScale);
    }

    public static (double Width, double Height) GetMaxContentSize(
        WindowId windowId,
        double preferredMaxWidth,
        double preferredMaxHeight,
        double rasterizationScale)
    {
        var maxWindow = GetMaxWindowSizeInDips(windowId, preferredMaxWidth, preferredMaxHeight, rasterizationScale);
        return (
            Math.Max(1, maxWindow.Width - WindowHorizontalChrome),
            Math.Max(1, maxWindow.Height - WindowVerticalChrome));
    }

    public static SizeInt32 GetWindowSizeForContent(
        WindowId windowId,
        double contentWidth,
        double contentHeight,
        double preferredMaxWidth,
        double preferredMaxHeight,
        double rasterizationScale)
    {
        double scale = NormalizeScale(rasterizationScale);
        var maxWindow = GetMaxWindowSizeInDips(windowId, preferredMaxWidth, preferredMaxHeight, scale);
        if (!double.IsFinite(contentWidth) || contentWidth <= 0)
            contentWidth = MinWindowWidth - WindowHorizontalChrome;
        if (!double.IsFinite(contentHeight) || contentHeight <= 0)
            contentHeight = MinWindowHeight - WindowVerticalChrome;

        double width = Math.Clamp(contentWidth + WindowHorizontalChrome, MinWindowWidth, maxWindow.Width);
        double height = Math.Clamp(contentHeight + WindowVerticalChrome, MinWindowHeight, maxWindow.Height);
        return new SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale));
    }

    public static PointInt32? GetCenteredPosition(WindowId windowId, SizeInt32 size)
    {
        try
        {
            DisplayArea? displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Nearest);
            if (displayArea is null || GetDesktopWorkArea(displayArea) is not { } workArea)
                return null;

            return GetCenteredPosition(workArea, size);
        }
        catch
        {
            return null;
        }
    }

    internal static RectInt32? GetDesktopWorkArea(DisplayArea displayArea)
    {
        nint monitor = Win32Interop.GetMonitorFromDisplayId(displayArea.DisplayId);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
            return null;

        // rcWork is already in virtual desktop coordinates, including negative origins.
        MonitorRect work = info.WorkArea;
        return new RectInt32(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top);
    }

    private static PointInt32 GetCenteredPosition(RectInt32 workArea, SizeInt32 size)
    {
        int x = workArea.X + Math.Max(0, (workArea.Width - size.Width) / 2);
        int y = workArea.Y + Math.Max(0, (workArea.Height - size.Height) / 2);
        return new PointInt32(x, y);
    }

    private static (double Width, double Height) GetMaxWindowSizeInDips(
        WindowId windowId,
        double preferredMaxWidth,
        double preferredMaxHeight,
        double rasterizationScale)
    {
        double scale = NormalizeScale(rasterizationScale);
        double screenMaxWidth = preferredMaxWidth;
        double screenMaxHeight = preferredMaxHeight;

        try
        {
            DisplayArea? displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Nearest);
            if (displayArea is not null && GetDesktopWorkArea(displayArea) is { } workArea)
            {
                screenMaxWidth = Math.Max(MinWindowWidth, workArea.Width / scale * MaxWindowScreenRatio);
                screenMaxHeight = Math.Max(MinWindowHeight, workArea.Height / scale * MaxWindowScreenRatio);
            }
        }
        catch
        {
            // DisplayArea is best-effort; fall back to the conservative per-kind caps.
        }

        return (
            Math.Max(MinWindowWidth, Math.Min(preferredMaxWidth, screenMaxWidth)),
            Math.Max(MinWindowHeight, Math.Min(preferredMaxHeight, screenMaxHeight)));
    }

    private static double NormalizeScale(double scale)
        => double.IsFinite(scale) && scale > 0 ? scale : 1.0;

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public MonitorRect Monitor;
        public MonitorRect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);
}
