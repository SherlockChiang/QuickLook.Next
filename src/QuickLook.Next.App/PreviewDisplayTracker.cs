using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewDisplayTracker
{
    private readonly DispatcherQueueTimer _timer;
    private readonly Func<AppWindow> _getWindow;
    private readonly Func<bool> _isFullscreen;
    private readonly Action<nint> _displayChanged;
    private nint _sourceWindow;
    private ulong? _sourceDisplay;

    public PreviewDisplayTracker(
        DispatcherQueue dispatcher,
        Func<AppWindow> getWindow,
        Func<bool> isFullscreen,
        Action<nint> displayChanged)
    {
        _getWindow = getWindow;
        _isFullscreen = isFullscreen;
        _displayChanged = displayChanged;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) => UpdateDisplay(usePrimaryFallback: false);
    }

    public void Track(nint sourceWindow, bool usePrimaryFallback)
    {
        if (sourceWindow == 0 && !usePrimaryFallback)
            return;

        if (usePrimaryFallback || _sourceWindow != sourceWindow)
            _sourceDisplay = null;
        _sourceWindow = sourceWindow;
        UpdateDisplay(usePrimaryFallback);
        if (_sourceWindow != 0 && !_timer.IsRunning)
            _timer.Start();
    }

    public void Stop()
    {
        _timer.Stop();
        _sourceWindow = 0;
        _sourceDisplay = null;
    }

    private void UpdateDisplay(bool usePrimaryFallback)
    {
        if (_isFullscreen())
            return;

        try
        {
            DisplayArea? source = PreviewWindowSizer.GetSourceDisplay(_sourceWindow);
            DisplayArea? target = source;
            if (source is null)
            {
                Stop();
                if (usePrimaryFallback)
                    target = DisplayArea.Primary;
            }
            if (target is null || _sourceDisplay == target.DisplayId.Value)
                return;

            // Watch the Explorer display, so dragging the preview itself does not snap it back.
            if (PreviewWindowSizer.MoveToDisplay(_getWindow(), target))
            {
                DiagLog.Write("App", $"preview moved to display={target.DisplayId.Value}; source={(source is null ? "primary" : "Explorer")}");
                _displayChanged(_sourceWindow);
            }
            _sourceDisplay = target.DisplayId.Value;
        }
        catch (Exception ex)
        {
            Stop();
            DiagLog.Write("App", $"preview display tracking failed: {ex.Message}");
        }
    }
}
