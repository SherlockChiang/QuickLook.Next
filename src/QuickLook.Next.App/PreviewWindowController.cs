using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewWindowController
{
    private readonly Window _window;
    private readonly Func<nint> _hwndProvider;
    private readonly Func<PreviewWindowLevel> _windowLevelProvider;

    public PreviewWindowController(
        Window window,
        Func<nint> hwndProvider,
        Func<PreviewWindowLevel> windowLevelProvider)
    {
        _window = window;
        _hwndProvider = hwndProvider;
        _windowLevelProvider = windowLevelProvider;
    }

    public void Raise(bool activate)
    {
        using var trace = DiagLog.TraceScope("App", $"window raise activate={activate}", 50);
        nint hwnd = _hwndProvider();
        uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW;
        if (!activate)
            flags |= SWP_NOACTIVATE;

        SetNoActivateStyle(enabled: false);
        RaiseInConfiguredBand(hwnd, flags);
        if (activate)
            Activate();
    }

    public void ApplyConfiguredLevel(bool previewVisible)
    {
        if (!previewVisible)
        {
            ReleaseTopmost();
            return;
        }

        nint hwnd = _hwndProvider();
        bool applied = SetWindowPos(
            hwnd,
            GetConfiguredInsertAfter(),
            0,
            0,
            0,
            0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        DiagLog.Write(
            "App",
            $"window apply level={_windowLevelProvider()}; ok={applied}; lastError={Marshal.GetLastWin32Error()}");
    }

    public void RaiseForExplorerMove(nint explorerWindow)
    {
        if (explorerWindow != 0 && GetForegroundWindow() == explorerWindow)
            Raise(activate: false);
    }

    public void RestoreShellFocusIfOwned(nint shellWindow)
    {
        if (shellWindow != 0 && GetForegroundWindow() == _hwndProvider() && IsWindowVisible(shellWindow))
            SetForegroundWindow(shellWindow);
    }

    public void Activate()
    {
        nint hwnd = _hwndProvider();
        _window.Activate();
        EnsureForegroundInputOwnership(hwnd);
    }

    public void ReleaseTopmost()
    {
        bool ok = SetWindowPos(
            _hwndProvider(),
            HWND_NOTOPMOST,
            0,
            0,
            0,
            0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        DiagLog.Write("App", $"window release topmost ok={ok}; lastError={Marshal.GetLastWin32Error()}");
    }

    public void SetNoActivateStyle(bool enabled)
    {
        nint hwnd = _hwndProvider();
        nint ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        nint next = enabled ? ex | WS_EX_NOACTIVATE : ex & ~WS_EX_NOACTIVATE;
        if (next != ex)
        {
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, next);
            DiagLog.Write("App", $"window no-activate style enabled={enabled}; lastError={Marshal.GetLastWin32Error()}");
        }
    }

    public void ShowNoActivate()
    {
        using var trace = DiagLog.TraceScope("App", "window show no-activate", 50);
        nint hwnd = _hwndProvider();
        SetNoActivateStyle(enabled: false);
        bool shown = ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        DiagLog.Write("App", $"window ShowWindow(SW_SHOWNOACTIVATE) result={shown}; lastError={Marshal.GetLastWin32Error()}");
        RaiseInConfiguredBand(hwnd, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    public void Hide()
    {
        bool hidden = ShowWindow(_hwndProvider(), SW_HIDE);
        DiagLog.Write("App", $"window ShowWindow(SW_HIDE) result={hidden}; lastError={Marshal.GetLastWin32Error()}");
    }

    private static void EnsureForegroundInputOwnership(nint hwnd)
    {
        nint sourceForeground = GetForegroundWindow();
        uint currentThread = GetCurrentThreadId();
        uint sourceThread = sourceForeground != nint.Zero
            ? GetWindowThreadProcessId(sourceForeground, out _)
            : 0;
        bool attached = false;
        int attachError = 0;
        if (sourceForeground != hwnd && sourceThread != 0 && sourceThread != currentThread)
        {
            attached = AttachThreadInput(currentThread, sourceThread, attach: true);
            if (!attached)
                attachError = Marshal.GetLastWin32Error();
        }

        bool foregroundSet;
        nint previousActive;
        nint previousFocus;
        bool detached = true;
        int detachError = 0;
        try
        {
            foregroundSet = SetForegroundWindow(hwnd);
            previousActive = SetActiveWindow(hwnd);
            previousFocus = SetFocus(hwnd);
        }
        finally
        {
            if (attached)
            {
                detached = AttachThreadInput(currentThread, sourceThread, attach: false);
                if (!detached)
                    detachError = Marshal.GetLastWin32Error();
            }
        }

        nint finalForeground = GetForegroundWindow();
        DiagLog.Write(
            "App",
            $"window foreground ownership source=0x{sourceForeground:X}; sourceTid={sourceThread}; uiTid={currentThread}; " +
            $"attached={attached}/{attachError}; setForeground={foregroundSet}; previousActive=0x{previousActive:X}; " +
            $"previousFocus=0x{previousFocus:X}; final=0x{finalForeground:X}; owns={finalForeground == hwnd}; " +
            $"detached={detached}/{detachError}");
    }

    private void RaiseInConfiguredBand(nint hwnd, uint flags)
    {
        PreviewWindowLevel level = _windowLevelProvider();
        bool raised = SetWindowPos(hwnd, GetInsertAfter(level), 0, 0, 0, 0, flags);
        // HWND_NOTOPMOST leaves a window that is already in the ordinary band where it is, even
        // behind Explorer. HWND_TOP brings it to the front of that band.
        if (level != PreviewWindowLevel.AlwaysOnTop)
            raised &= SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, flags | SWP_NOACTIVATE);
        DiagLog.Write(
            "App",
            $"window raise level={level}; flags=0x{flags:X}; ok={raised}; lastError={Marshal.GetLastWin32Error()}");
    }

    private nint GetConfiguredInsertAfter()
        => GetInsertAfter(_windowLevelProvider());

    private static nint GetInsertAfter(PreviewWindowLevel level)
        => level == PreviewWindowLevel.AlwaysOnTop ? HWND_TOPMOST : HWND_NOTOPMOST;

    private const int GWL_EXSTYLE = -20;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private static readonly nint HWND_TOP = 0;
    private static readonly nint HWND_NOTOPMOST = new(-2);
    private static readonly nint HWND_TOPMOST = new(-1);
    private static readonly nint WS_EX_NOACTIVATE = new(0x08000000);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool attach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint SetActiveWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint hWnd);

}
