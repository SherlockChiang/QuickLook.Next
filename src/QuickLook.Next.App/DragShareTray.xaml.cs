using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QuickLook.Next.Core;
using Windows.Foundation;

namespace QuickLook.Next.App;

/// <summary>
/// The place to share a dragged file, shown at the top of the window while a drag rises. It follows the mouse
/// itself, because the title bar gets no events of a drag.
/// </summary>
public sealed partial class DragShareTray : UserControl
{
    private const double Reach = 84;
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan Leave = TimeSpan.FromMilliseconds(200);
    private readonly DispatcherQueueTimer _timer;
    private FrameworkElement? _titleBar;
    private Func<double, Point?> _mouse = _ => null;
    private Func<bool> _overWindow = () => false;
    private Func<bool> _held = MouseMotion.IsButtonHeld;
    private Func<bool> _reducedMotion = () => true;
    private DragShareGesture? _gesture;
    private bool _shown, _released;

    public DragShareTray()
    {
        InitializeComponent();
        _timer = DispatcherQueue.CreateTimer();
        _timer.Tick += (_, _) =>
        {
            if (_gesture is null)
                Visibility = Visibility.Collapsed;
            else
                Follow();
        };
    }

    internal void Attach(PreviewWindowLayout layout, FrameworkElement titleBar, Func<bool> reducedMotion)
    {
        _titleBar = titleBar;
        _mouse = scale => MouseMotion.Position(layout.WindowHandle, scale);
        _overWindow = () => MouseMotion.IsOver(layout.WindowHandle);
        _reducedMotion = reducedMotion;
    }

    /// <summary>Letting go of the file now shares it.</summary>
    public bool Armed => _gesture?.Armed == true;

    public void Begin()
    {
        bool still = _reducedMotion();
        Tray.OpacityTransition = still ? null : new ScalarTransition { Duration = TimeSpan.FromMilliseconds(150) };
        Tray.TranslationTransition = still ? null : new Vector3Transition { Duration = TimeSpan.FromMilliseconds(200) };
        _gesture = new DragShareGesture();
        _released = false;
        Show(offered: false);
        Visibility = Visibility.Visible;
        _timer.Interval = Step;
        _timer.IsRepeating = true;
        _timer.Start();
    }

    /// <summary>True if the file was let go here. Esc ends a drag with the button still down.</summary>
    public bool End()
    {
        if (_gesture is null)
            return false;
        Follow();
        bool share = Armed && _released;
        DiagLog.Write("App", $"share tray; offered={_shown}; armed={Armed}; released={_released}; over window={_overWindow()}");
        _gesture = null;
        Show(offered: false);
        _timer.Stop();
        _timer.Interval = Leave;
        _timer.IsRepeating = false;
        _timer.Start();
        return share;
    }

    private void Follow()
    {
        // Where the button went up decides. The mouse can be elsewhere when Windows reports the end.
        if (_released || _gesture is not { } gesture || XamlRoot is not { } root)
            return;
        _released = !_held();
        bool wasArmed = gesture.Armed;
        Point at = _mouse(root.RasterizationScale) ?? new Point(-1, -1);
        bool inside = at.X >= 0 && at.Y >= 0 && at.X < root.Size.Width && at.Y < root.Size.Height && _overWindow();
        gesture.Move(at.Y, inside, (_titleBar?.ActualHeight ?? 0) + Reach);
        if (gesture.Offered != _shown || gesture.Armed != wasArmed)
            Show(gesture.Offered);
    }

    private void Show(bool offered)
    {
        _shown = offered;
        Hint.Text = UiStrings.Get(Armed ? "ShareDragRelease" : "ShareDragHint");
        VisualStateManager.GoToState(this, Armed ? "Ready" : "Waiting", false);
        Tray.Opacity = offered ? 1 : 0;
        Tray.Translation = new Vector3(0, offered ? 0 : -32, 0);
    }
}
