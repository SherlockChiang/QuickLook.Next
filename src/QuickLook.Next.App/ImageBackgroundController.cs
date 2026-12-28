using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// The background behind transparent images. The choice holds for all of them and is remembered. Its
/// button is in the toolbar only while an image has transparent parts; the menu and the key work then too.
/// The decode process shares each background once, when an image needs it for the first time.
/// </summary>
internal sealed class ImageBackgroundController
{
    // The zoom controls, the presets and the space around the buttons on the right.
    private const double OtherToolbarWidth = 384;
    private const double ButtonWidth = 44;

    private readonly ImageViewPresenter[] _images;
    private readonly Button _button;
    private readonly FrameworkElement _buttons;
    private readonly FrameworkElement _toolbar;
    private readonly Action<string> _changed;
    private readonly RasterHostSupervisor _host;
    private readonly CancellationToken _lifetime;
    private readonly Dictionary<ImageBackdropKind, ICompositionSurface> _surfaces = [];
    private bool _opening;
    private bool _slideshow;

    /// <param name="changed">Shows and announces the name of the new background.</param>
    public ImageBackgroundController(
        ImageViewPresenter[] images, Button button, FrameworkElement buttons, FrameworkElement toolbar,
        RasterHostSupervisor host, CancellationToken lifetime, Action<string> changed)
    {
        (_images, _button, _buttons, _toolbar, _changed) = (images, button, buttons, toolbar, changed);
        (_host, _lifetime) = (host, lifetime);
        Current = ImageBackgroundPolicy.Parse(AppSettings.Current.ImageBackground);
        foreach (ImageViewPresenter image in images)
        {
            image.TransparencyChanged += () =>
            {
                UpdateButton();
                _ = DrawAsync();
            };
        }
        // The graphics card may have lost them together with the process.
        host.HostReplaced += requestId =>
        {
            _surfaces.Clear();
            _ = DrawAsync();
        };
        _toolbar.SizeChanged += (_, _) => UpdateButton();
        _buttons.SizeChanged += (_, _) => UpdateButton();
        _button.Click += (_, _) => ShowNext();
        Label();
    }

    public ImageBackground Current { get; private set; }

    /// <summary>A slideshow is black around its images, and so behind them unless something else was chosen.</summary>
    public bool Slideshow
    {
        set
        {
            _slideshow = value;
            _ = DrawAsync();
        }
    }

    public bool IsAvailable => Array.Exists(_images, image => image.HasTransparency);

    public static string NameOf(ImageBackground background)
        => UiStrings.Get(background switch
        {
            ImageBackground.Checkerboard => "ImageBackgroundCheckerboard",
            ImageBackground.White => "ImageBackgroundWhite",
            ImageBackground.Black => "ImageBackgroundBlack",
            _ => "ImageBackgroundWindow",
        });

    public void ShowNext()
    {
        if (IsAvailable)
            Show(ImageBackgroundPolicy.Next(Current));
    }

    public void Show(ImageBackground background)
    {
        if (background == Current)
            return;
        Current = background;
        AppSettings.SaveImageBackground(ImageBackgroundPolicy.ToSetting(background));
        _ = DrawAsync();
        _changed(Label());
    }

    private ImageBackdropKind? Drawn
        => ImageBackgroundPolicy.KindOf(
            _slideshow && Current == ImageBackground.Window ? ImageBackground.Black : Current);

    // What is drawn stays until its replacement has come. After that, changes take effect immediately.
    private async Task DrawAsync()
    {
        if (_opening)
            return;
        _opening = true;
        try
        {
            while (IsAvailable && Drawn is { } kind && !_surfaces.ContainsKey(kind))
                _surfaces[kind] = await OpenAsync(kind);
        }
        catch (Exception ex)
        {
            // The window shows through until the next transparent image asks again.
            DiagLog.Write("App", "image backdrop unavailable: " + ex.Message);
        }
        finally
        {
            _opening = false;
        }
        ImageBackdropKind drawn = Drawn ?? default;
        ICompositionSurface? surface = Drawn is null ? null : _surfaces.GetValueOrDefault(drawn);
        foreach (ImageViewPresenter image in _images)
            image.SetBackdrop(drawn, surface);
    }

    private async Task<ICompositionSurface> OpenAsync(ImageBackdropKind kind)
    {
        nint handle = await _host.OpenImageBackdropAsync(kind, _lifetime);
        if (handle == 0)
            throw new InvalidOperationException("the host shared none");
        var (surface, result) = CompositionInterop.CreateSurfaceForHandle(
            ElementCompositionPreview.GetElementVisual(_button).Compositor, handle);
        return surface ?? throw new InvalidOperationException($"surface failed 0x{result:X8}");
    }

    private string Label()
    {
        string label = UiStrings.Format(UiStrings.Get("ImageBackgroundFormat"), NameOf(Current));
        AutomationProperties.SetName(_button, label);
        ToolTipService.SetToolTip(_button, label + " (B)");
        return label;
    }

    private void UpdateButton()
    {
        // Between two images nothing is shown. The button stays, so that it does not flicker while browsing.
        if (!IsAvailable && !Array.Exists(_images, image => image.HasContent))
            return;
        bool shown = _button.Visibility == Visibility.Visible;
        double others = _buttons.ActualWidth - (shown ? ButtonWidth : 0);
        bool show = IsAvailable && OtherToolbarWidth + others + ButtonWidth <= _toolbar.ActualWidth;
        if (show != shown)
            _button.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
}
