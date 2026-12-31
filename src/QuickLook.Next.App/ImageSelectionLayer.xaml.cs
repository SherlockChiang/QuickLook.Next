using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace QuickLook.Next.App;

/// <summary>Draws the selected part of an image and its buttons, exactly over that image.</summary>
internal sealed partial class ImageSelectionLayer : UserControl
{
    private readonly RectangleGeometry _clip = new();
    private readonly string _hint = UiStrings.Get("ImageRegionHint");
    private InputSystemCursorShape? _cursor;

    public ImageSelectionLayer()
    {
        InitializeComponent();
        Clip = _clip;
        // Beside its buttons, the bar is not part of the image.
        Bar.PointerPressed += (_, e) => e.Handled = true;
        Bar.DoubleTapped += (_, e) => e.Handled = true;
        Bar.PointerMoved += (_, e) =>
        {
            ShowCursor(InputSystemCursorShape.Arrow);
            e.Handled = true;
        };
        Describe(CopyButton, UiStrings.Get("CopyImageRegion"), " (Enter)");
        Describe(TextButton, UiStrings.Get("CopyImageRegionText"), " (T)");
        Describe(SaveButton, UiStrings.Get("SaveImageRegion"), " (Ctrl+S)");
        Describe(CancelButton, UiStrings.Get("CancelImageRegion"), " (Esc)");
    }

    public event Action? CopyRequested;
    public event Action? SaveRequested;
    public event Action? CancelRequested;
    public event Action? TextRequested;

    public bool CanReadText { get; set; }

    /// <param name="rect">Where the selected part is, or null as long as there is none.</param>
    /// <param name="size">Its size in pixels, as it will be copied or saved.</param>
    public void Show(Rect bounds, ImageViewLayout? rect, string size)
    {
        Visibility = Visibility.Visible;
        Margin = new Thickness(bounds.X, bounds.Y, 0, 0);
        (Width, Height) = (bounds.Width, bounds.Height);
        _clip.Rect = Whole.Rect = new Rect(0, 0, bounds.Width, bounds.Height);
        CopyButton.Visibility = SaveButton.Visibility = Frame.Visibility = Grips.Visibility =
            rect is null ? Visibility.Collapsed : Visibility.Visible;
        TextButton.Visibility = rect is null || !CanReadText ? Visibility.Collapsed : Visibility.Visible;
        Info.Text = rect is null ? _hint : size;
        Bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        (double barWidth, double barHeight) = (Bar.DesiredSize.Width, Bar.DesiredSize.Height);
        if (rect is not { } area)
        {
            Hole.Rect = default;
            Place(Bar, Math.Max(0, (bounds.Width - barWidth) / 2), Math.Min(12, Math.Max(0, bounds.Height - barHeight)));
            return;
        }

        // Far zoomed in, the part can be much larger than the window. Its sides are then out of sight.
        const double beyond = 20;
        double left = Math.Clamp(area.Left, -beyond, bounds.Width + beyond);
        double top = Math.Clamp(area.Top, -beyond, bounds.Height + beyond);
        double right = Math.Clamp(area.Left + area.Width, -beyond, bounds.Width + beyond);
        double bottom = Math.Clamp(area.Top + area.Height, -beyond, bounds.Height + beyond);
        Hole.Rect = new Rect(left, top, right - left, bottom - top);
        // The frame lies around the selected pixels, not on them.
        Place(Frame, left - 2, top - 2);
        (Frame.Width, Frame.Height) = (right - left + 4, bottom - top + 4);
        ReadOnlySpan<(double X, double Y)> at =
            [(0, 0), (0.5, 0), (1, 0), (0, 0.5), (1, 0.5), (0, 1), (0.5, 1), (1, 1)];
        for (int i = 0; i < at.Length; i++)
            Place(Grips.Children[i], left + (right - left) * at[i].X - 4.5, top + (bottom - top) * at[i].Y - 4.5);
        (double x, double y) = ImageRegionSelector.PlaceBar(area, barWidth, barHeight, bounds.Width, bounds.Height);
        Place(Bar, x, y);
    }

    public void Hide() => Visibility = Visibility.Collapsed;

    public void ShowCursor(ImageRegionGrip grip)
    {
        InputSystemCursorShape shape = grip switch
        {
            ImageRegionGrip.Inside => InputSystemCursorShape.SizeAll,
            ImageRegionGrip.Left or ImageRegionGrip.Right => InputSystemCursorShape.SizeWestEast,
            ImageRegionGrip.Top or ImageRegionGrip.Bottom => InputSystemCursorShape.SizeNorthSouth,
            ImageRegionGrip.Left | ImageRegionGrip.Top or ImageRegionGrip.Right | ImageRegionGrip.Bottom
                => InputSystemCursorShape.SizeNorthwestSoutheast,
            ImageRegionGrip.Right | ImageRegionGrip.Top or ImageRegionGrip.Left | ImageRegionGrip.Bottom
                => InputSystemCursorShape.SizeNortheastSouthwest,
            _ => InputSystemCursorShape.Cross,
        };
        ShowCursor(shape);
    }

    private void ShowCursor(InputSystemCursorShape shape)
    {
        if (_cursor == shape)
            return;
        _cursor = shape;
        ProtectedCursor = InputSystemCursor.Create(shape);
    }

    private static void Describe(Button button, string name, string key)
    {
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name + key);
    }

    private static void Place(UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
    }

    private void OnCopyClick(object sender, RoutedEventArgs e) => CopyRequested?.Invoke();
    private void OnSaveClick(object sender, RoutedEventArgs e) => SaveRequested?.Invoke();
    private void OnTextClick(object sender, RoutedEventArgs e) => TextRequested?.Invoke();
    private void OnCancelClick(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();
}
