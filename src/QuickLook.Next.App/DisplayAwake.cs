using System.Runtime.InteropServices;

namespace QuickLook.Next.App;

/// <summary>Keeps the display on, as Windows itself does for a video. UI thread only, because Windows ties it to the thread.</summary>
internal static class DisplayAwake
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x1;
    private const uint DisplayRequired = 0x2;
    private static bool _on;

    public static void Set(bool on)
    {
        if (_on != on && SetThreadExecutionState(on ? Continuous | SystemRequired | DisplayRequired : Continuous) != 0)
            _on = on;
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
