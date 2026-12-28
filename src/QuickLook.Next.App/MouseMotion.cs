using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;

namespace QuickLook.Next.App;

/// <summary>WinUI also reports a mouse that rests while the window changes below it.</summary>
internal sealed class MouseMotion
{
    private NativePoint _last;

    /// <summary>Touch and pen always count.</summary>
    public bool IsReal(PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
            return true;
        if (!GetCursorPos(out NativePoint at) || at == _last)
            return false;
        _last = at;
        return true;
    }

    /// <summary>Where the mouse is in the window, even while another program handles its moves.</summary>
    public static Windows.Foundation.Point? Position(nint window, double scale)
        => GetCursorPos(out NativePoint at) && ScreenToClient(window, ref at)
            ? new Windows.Foundation.Point(at.X / scale, at.Y / scale) : null;

    /// <summary>Whether no other window lies between the mouse and this one.</summary>
    public static bool IsOver(nint window)
        => GetCursorPos(out NativePoint at) && GetAncestor(WindowFromPoint(at), RootWindow) == window;

    /// <summary>The main button, which is the right one for a left-handed mouse.</summary>
    public static bool IsButtonHeld()
        => (GetAsyncKeyState(GetSystemMetrics(ButtonsSwapped) != 0 ? RightButton : LeftButton) & 0x8000) != 0;

    private const uint RootWindow = 2;
    private const int ButtonsSwapped = 23, LeftButton = 1, RightButton = 2;

    private readonly record struct NativePoint(int X, int Y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ScreenToClient(nint window, ref NativePoint point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint kind);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
