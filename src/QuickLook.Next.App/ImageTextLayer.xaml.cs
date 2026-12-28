using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace QuickLook.Next.App;

/// <summary>Marks the recognized text of an image and what is selected of it, exactly over that image.</summary>
internal sealed partial class ImageTextLayer : UserControl
{
    private readonly RectangleGeometry _clip = new();
    private InputSystemCursorShape? _cursor;

    public ImageTextLayer()
    {
        InitializeComponent();
        Clip = _clip;
        // Beside its buttons, the bar is not part of the image.
        Bar.PointerPressed += (_, e) => e.Handled = true;
        Bar.DoubleTapped += (_, e) => e.Handled = true;
        Bar.PointerMoved += (_, e) =>
        {
            ShowCursor(overText: false);
            e.Handled = true;
        };
        string close = UiStrings.Get("CloseImageText");
        AutomationProperties.SetName(CloseButton, close);
        ToolTipService.SetToolTip(CloseButton, close + " (Esc)");
    }

    public event Action? CopyRequested;
    public event Action? CloseRequested;

    public void ShowBusy()
    {
        LineBoxes.Data = SelectedBoxes.Data = null;
        AutomationProperties.SetName(this, "");
        Busy.IsActive = true;
        Busy.Visibility = Visibility.Visible;
        CopyButton.Visibility = Visibility.Collapsed;
        Info.Text = UiStrings.Get("ImageTextReading");
    }

    /// <param name="text">All of it, for screen readers.</param>
    public void ShowLines(IEnumerable<(double X, double Y)[]> boxes, string text)
    {
        LineBoxes.Data = ToGeometry(boxes);
        AutomationProperties.SetName(this, text);
        Busy.IsActive = false;
        Busy.Visibility = Visibility.Collapsed;
        CopyButton.Visibility = Visibility.Visible;
    }

    public void ShowSelection(IEnumerable<(double X, double Y)[]> boxes, string info, string copy)
    {
        SelectedBoxes.Data = ToGeometry(boxes);
        Info.Text = info;
        AutomationProperties.SetName(CopyButton, copy);
        ToolTipService.SetToolTip(CopyButton, copy + " (Ctrl+C)");
    }

    /// <param name="bounds">The view of the image.</param>
    /// <param name="scaleX">From pixels of the text to the view.</param>
    /// <param name="scaleY">From pixels of the text to the view.</param>
    /// <param name="hasText">Whether there is text in a part of the view, which the bar should not cover.</param>
    public void Follow(Rect bounds, ImageViewLayout image, double scaleX, double scaleY, Func<Rect, bool> hasText)
    {
        Visibility = Visibility.Visible;
        Margin = new Thickness(bounds.X, bounds.Y, 0, 0);
        (Width, Height) = (bounds.Width, bounds.Height);
        _clip.Rect = new Rect(0, 0, bounds.Width, bounds.Height);
        Place.Matrix = new Matrix(scaleX, 0, 0, scaleY, image.Left, image.Top);
        Bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        (double width, double height) = (Bar.DesiredSize.Width, Bar.DesiredSize.Height);
        double left = Math.Max(0, (bounds.Width - width) / 2);
        double lowest = Math.Max(0, bounds.Height - height);
        (double top, double bottom) = (Math.Min(12, lowest), Math.Max(0, lowest - 12));
        bool down = hasText(new Rect(left, top, width, height)) && !hasText(new Rect(left, bottom, width, height));
        Canvas.SetLeft(Bar, left);
        Canvas.SetTop(Bar, down ? bottom : top);
    }

    public void Hide()
    {
        Visibility = Visibility.Collapsed;
        Busy.IsActive = false;
        LineBoxes.Data = SelectedBoxes.Data = null;
        AutomationProperties.SetName(this, "");
    }

    public void ShowCursor(bool overText)
    {
        InputSystemCursorShape shape = overText ? InputSystemCursorShape.IBeam : InputSystemCursorShape.Arrow;
        if (_cursor == shape)
            return;
        _cursor = shape;
        ProtectedCursor = InputSystemCursor.Create(shape);
    }

    internal static PathGeometry ToGeometry(IEnumerable<(double X, double Y)[]> boxes)
    {
        var geometry = new PathGeometry { FillRule = FillRule.Nonzero };
        foreach ((double X, double Y)[] corners in boxes)
        {
            var figure = new PathFigure { StartPoint = new Point(corners[0].X, corners[0].Y), IsClosed = true };
            foreach ((double x, double y) in corners.AsSpan(1))
                figure.Segments.Add(new LineSegment { Point = new Point(x, y) });
            geometry.Figures.Add(figure);
        }
        return geometry;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e) => CopyRequested?.Invoke();
    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
