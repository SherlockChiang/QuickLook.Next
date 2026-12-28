using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using QuickLook.Next.Core;
using Windows.System;

namespace QuickLook.Next.App;

internal sealed class PreviewKeyboardHook : IDisposable
{
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const int MK_CONTROL = 0x0008;
    private const int VK_SPACE = 0x20;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;

    private readonly nint _hwnd;
    private readonly Func<bool> _shouldHandleSpace;
    private readonly Action _onSpace;
    public Func<VirtualKey, bool, bool>? OnAltArrow { get; init; }
    private readonly Func<bool> _onEscape;
    private readonly Func<VirtualKey, bool, bool, bool, bool> _onKey;
    private readonly Func<int, int, int, bool, bool> _onMouseWheel;
    private readonly SUBCLASSPROC _subclassProc;
    private readonly nuint _subclassId;
    private bool _installed;
    private bool _disposed;
    private bool _escapeDownHandled;

    public PreviewKeyboardHook(
        nint hwnd,
        Func<bool> shouldHandleSpace,
        Action onSpace,
        Func<bool> onEscape,
        Func<VirtualKey, bool, bool, bool, bool> onKey,
        Func<int, int, int, bool, bool> onMouseWheel)
    {
        _hwnd = hwnd;
        _shouldHandleSpace = shouldHandleSpace;
        _onSpace = onSpace;
        _onEscape = onEscape;
        _onKey = onKey;
        _onMouseWheel = onMouseWheel;
        _subclassProc = WndProc;
        _subclassId = (nuint)GetHashCode();
        _installed = SetWindowSubclass(_hwnd, _subclassProc, _subclassId, nint.Zero);
        DiagLog.Write("App", $"keyboard hook install hwnd=0x{_hwnd:X}; installed={_installed}; lastError={Marshal.GetLastWin32Error()}");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_installed)
        {
            bool removed = RemoveWindowSubclass(_hwnd, _subclassProc, _subclassId);
            DiagLog.Write("App", $"keyboard hook remove hwnd=0x{_hwnd:X}; removed={removed}; lastError={Marshal.GetLastWin32Error()}");
            _installed = false;
        }
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam, nuint subclassId, nint refData)
    {
        bool repeat = (lParam.ToInt64() & (1L << 30)) != 0;
        // With HWND-only focus (for example after an image resize), there is no XAML KeyDown
        // route. Consume handled Esc here so the same key cannot also reach the root handler.
        if (wParam == VK_ESCAPE && (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN))
        {
            if (!repeat)
                _escapeDownHandled = _onEscape();
            if (_escapeDownHandled)
                return 0;
        }
        if (wParam == VK_ESCAPE && (msg == WM_KEYUP || msg == WM_SYSKEYUP))
        {
            bool handled = _escapeDownHandled;
            _escapeDownHandled = false;
            if (handled)
                return 0;
        }

        if (msg == WM_SYSKEYDOWN && (wParam == (int)VirtualKey.Left || wParam == (int)VirtualKey.Right) && KeyDown(VK_MENU)
            && OnAltArrow?.Invoke((VirtualKey)(int)wParam, repeat) == true)
            return 0;

        if (msg == WM_KEYDOWN && GetFocus() == hwnd && !KeyDown(VK_MENU)
            && _onKey((VirtualKey)(int)wParam, KeyDown(VK_CONTROL), KeyDown(VK_SHIFT), repeat))
            return 0;

        if (msg == WM_MOUSEWHEEL)
        {
            int delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
            var point = new POINT
            {
                X = unchecked((short)(lParam.ToInt64() & 0xFFFF)),
                Y = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF)),
            };
            bool controlDown = (wParam.ToInt64() & MK_CONTROL) != 0;
            if (delta != 0 && ScreenToClient(hwnd, ref point) && _onMouseWheel(delta, point.X, point.Y, controlDown))
                return 0;
        }

        if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN || msg == WM_KEYUP || msg == WM_SYSKEYUP)
            && wParam == VK_SPACE
            && !ModifierKeyDown()
            && _shouldHandleSpace()
            && !FocusedControlUsesSpace())
        {
            // Only the message tells a new press from a held key: the release goes to Explorer
            // when the press closes this window.
            if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && !repeat)
            {
                DiagLog.Write("App", "keyboard hook handled Space down");
                _onSpace();
            }
            return 0;
        }

        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private static bool ModifierKeyDown()
        => KeyDown(VK_SHIFT) || KeyDown(VK_CONTROL) || KeyDown(VK_MENU);

    private static bool FocusedControlUsesSpace()
        => FocusManager.GetFocusedElement() is Control;

    private static bool KeyDown(int key) => (GetKeyState(key) & 0x8000) != 0;

    private delegate nint SUBCLASSPROC(nint hWnd, uint uMsg, nint wParam, nint lParam, nuint uIdSubclass, nint dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hWnd, SUBCLASSPROC pfnSubclass, nuint uIdSubclass, nint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hWnd, SUBCLASSPROC pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint uMsg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetFocus();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(nint hWnd, ref POINT lpPoint);
}
