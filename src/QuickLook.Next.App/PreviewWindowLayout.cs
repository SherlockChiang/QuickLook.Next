using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// Sizes the preview window for its content. A visible window stays on screen while it changes
// between previews: its content is transparent until the reveal, and hiding it instead costs
// several display frames and makes the whole window blink on every switch.
internal sealed class PreviewWindowLayout(
    Window window, FrameworkElement root, FrameworkElement titleBar,
    PreviewWindowController controller, Func<bool> isVisible, Func<bool> isPending, Func<double> selectionRowHeight)
{
    public (uint Width, uint Height) GetRasterDecodeTargetSize()
        => PreviewWindowBounds.DecodeTarget(GetMaxContentSize(PreviewWindowBounds.Raster), WindowDpiScale);

    public void ResizeForTextContent(double width, double height, bool raiseWindow = true)
        => ResizeWindowForContent(width, height, PreviewWindowBounds.Text, raiseWindow);

    public void ResizeForPreview(PreviewWindowBounds bounds, PreviewRenderResult result)
        => ResizeWindowForContent(bounds.ContentWidth(result.Width), result.Height, bounds);

    public event Action<bool>? FullscreenChanged;

    public bool IsFullscreen { get; private set; }

    public (double Width, double Height) GetMaxContentSize(PreviewWindowBounds bounds)
    {
        var (width, height) = PreviewWindowSizer.GetMaxContentSize(
            GetWindowId(), bounds.MaxWidth, bounds.MaxHeight, WindowDpiScale);
        return (width, Math.Max(1, height - selectionRowHeight()));
    }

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

    private void ResizeWindowForContent(
        double contentWidth,
        double contentHeight,
        PreviewWindowBounds bounds,
        bool raiseWindow = true)
    {
        if (IsFullscreen)
            return;

        SizeInt32 size = PreviewWindowSizer.GetWindowSizeForContent(
            GetWindowId(),
            contentWidth,
            contentHeight + selectionRowHeight(),
            bounds.MaxWidth,
            bounds.MaxHeight,
            WindowDpiScale);
        DiagLog.Write("App", $"window resize content={contentWidth:0}x{contentHeight:0}; target={size.Width}x{size.Height}; visible={isVisible()}; pending={isPending()}; raise={raiseWindow}");
        AppWindow appWindow = GetAppWindow();
        PointInt32 position = PreviewWindowSizer.GetCenteredPosition(GetWindowId(), size) ?? appWindow.Position;
        PointInt32 currentPosition = appWindow.Position;
        SizeInt32 currentSize = appWindow.Size;
        if (PreviewWindowPolicy.NeedsMoveOrResize(
                (currentPosition.X, currentPosition.Y), (currentSize.Width, currentSize.Height),
                (position.X, position.Y), (size.Width, size.Height)))
            appWindow.MoveAndResize(new RectInt32(position.X, position.Y, size.Width, size.Height));
        // A late update, such as a decoded animation, must not cover what the user moved on to.
        raiseWindow &= isPending();
        if (raiseWindow && isVisible())
            controller.Raise(activate: false);
    }

    /// <summary>Keeps the size of the content when the row above it comes or goes.</summary>
    public void GrowBy(double height)
    {
        AppWindow appWindow = GetAppWindow();
        if (height == 0 || IsFullscreen
            || appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized })
            return;
        SizeInt32 size = appWindow.Size;
        appWindow.Resize(new SizeInt32(size.Width, size.Height + (int)Math.Round(height * WindowDpiScale)));
    }

    public void CenterPreviewWindowInCurrentDisplay(AppWindow appWindow)
    {
        PointInt32? position = PreviewWindowSizer.GetCenteredPosition(GetWindowId(), appWindow.Size);
        if (position is { } point)
            appWindow.Move(point);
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
            FullscreenChanged?.Invoke(true);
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
            FullscreenChanged?.Invoke(false);
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "fullscreen exit failed: " + ex.Message);
        }
    }

    public WindowId GetWindowId()
        => Win32Interop.GetWindowIdFromWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
}
