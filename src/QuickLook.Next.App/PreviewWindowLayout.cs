using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// This is the only owner of the temporary hide used to avoid showing a resize
// between two previews. The window still owns the preview's logical visibility.
internal sealed class PreviewWindowLayout(
    Window window, FrameworkElement root, FrameworkElement titleBar,
    PreviewWindowController controller, Func<bool> isVisible, Func<bool> isPending)
{
    private const double MaxTextWindowWidth = 1440;
    private const double MaxTextWindowHeight = 1000;

    public (double Width, double Height) GetMaxTextContentSize()
        => GetMaxContentSize(MaxTextWindowWidth, MaxTextWindowHeight);

    public void ResizeForTextContent(double width, double height, bool raiseWindow = true)
        => ResizeWindowForContent(width, height, MaxTextWindowWidth, MaxTextWindowHeight, raiseWindow);

    public bool IsFullscreen { get; private set; }
    public bool IsTemporarilyHidden { get; private set; }

    public void EndTransition() => IsTemporarilyHidden = false;

    public (double Width, double Height) GetMaxContentSize(double preferredMaxWidth, double preferredMaxHeight)
        => PreviewWindowSizer.GetMaxContentSize(GetWindowId(), preferredMaxWidth, preferredMaxHeight, WindowDpiScale);

    public double WindowDpiScale
        => PreviewWindowSizer.GetWindowScale(WinRT.Interop.WindowNative.GetWindowHandle(window), RasterizationScale);

    public double RasterizationScale
    {
        get
        {
            double scale = root.XamlRoot?.RasterizationScale ?? 1.0;
            return double.IsFinite(scale) && scale > 0 ? scale : 1.0;
        }
    }

    public void ResizeWindowForContent(
        double contentWidth,
        double contentHeight,
        double maxWidth,
        double maxHeight,
        bool raiseWindow = true)
    {
        if (IsFullscreen)
            return;

        SizeInt32 size = PreviewWindowSizer.GetWindowSizeForContent(
            GetWindowId(),
            contentWidth,
            contentHeight,
            maxWidth,
            maxHeight,
            WindowDpiScale);
        DiagLog.Write("App", $"window resize content={contentWidth:0}x{contentHeight:0}; target={size.Width}x{size.Height}; visible={isVisible()}; pending={isPending()}; raise={raiseWindow}");
        TemporarilyHideWindowForTransitionResize();
        AppWindow appWindow = GetAppWindow();
        PointInt32? position = PreviewWindowSizer.GetCenteredPosition(GetWindowId(), size);
        if (position is { } point)
            appWindow.MoveAndResize(new RectInt32(point.X, point.Y, size.Width, size.Height));
        else
            appWindow.Resize(size);
        if (raiseWindow && isVisible())
            controller.Raise(activate: false);
    }

    public void CenterPreviewWindowInCurrentDisplay(AppWindow appWindow)
    {
        PointInt32? position = PreviewWindowSizer.GetCenteredPosition(GetWindowId(), appWindow.Size);
        if (position is { } point)
            appWindow.Move(point);
    }

    private void TemporarilyHideWindowForTransitionResize()
    {
        if (!PreviewWindowPolicy.ShouldHideForResize(isPending(), isVisible(), IsTemporarilyHidden))
            return;

        try { GetAppWindow().Hide(); }
        catch { controller.Hide(); }
        DiagLog.Write("App", "window temporarily hidden for transition resize");
        IsTemporarilyHidden = true;
    }

    public AppWindow GetAppWindow()
        => AppWindow.GetFromWindowId(GetWindowId());

    public void ToggleFullscreen()
    {
        try
        {
            if (IsFullscreen)
            {
                ExitFullscreen();
                return;
            }

            GetAppWindow().SetPresenter(AppWindowPresenterKind.FullScreen);
            titleBar.Visibility = Visibility.Collapsed;
            IsFullscreen = true;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "fullscreen transition failed: " + ex.Message);
        }
    }

    public void ExitFullscreen()
    {
        if (!IsFullscreen)
            return;
        try
        {
            GetAppWindow().SetPresenter(AppWindowPresenterKind.Default);
            titleBar.Visibility = Visibility.Visible;
            IsFullscreen = false;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "fullscreen exit failed: " + ex.Message);
        }
    }

    public WindowId GetWindowId()
        => Win32Interop.GetWindowIdFromWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
}
