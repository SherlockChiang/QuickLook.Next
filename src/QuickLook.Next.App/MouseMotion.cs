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

    private readonly record struct NativePoint(int X, int Y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
}
