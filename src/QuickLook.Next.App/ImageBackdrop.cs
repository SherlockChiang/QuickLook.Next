using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace QuickLook.Next.App;

/// <summary>
/// Draws the chosen background behind one image. The surface of an image cuts a hole into everything
/// that the App draws below it: only another shared surface shows through its transparent parts, or else
/// the material of the window. So the background is one too.
/// </summary>
internal sealed class ImageBackdrop(UIElement image, Action<SpriteVisual> place)
{
    private SpriteVisual? _fill;
    private ICompositionSurface? _surface;

    public void Show(ICompositionSurface? surface, ImageBackdropPlace? placed)
    {
        if (surface is null || placed is not { } at)
        {
            if (_fill is not null)
                _fill.IsVisible = false;
            return;
        }
        if (_fill is null)
        {
            _fill = ElementCompositionPreview.GetElementVisual(image).Compositor.CreateSpriteVisual();
            place(_fill);
        }
        if (!ReferenceEquals(_surface, surface))
        {
            CompositionBrush? previous = _fill.Brush;
            CompositionSurfaceBrush brush = _fill.Compositor.CreateSurfaceBrush(surface);
            // One cell is one unit of the sprite, from the top left corner.
            brush.Stretch = CompositionStretch.None;
            brush.HorizontalAlignmentRatio = brush.VerticalAlignmentRatio = 0;
            brush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.NearestNeighbor;
            _fill.Brush = brush;
            _surface = surface;
            previous?.Dispose();
        }
        // A sprite smaller than the surface cuts off the rest.
        _fill.Size = new Vector2((float)at.Columns, (float)at.Rows);
        _fill.Scale = new Vector3((float)at.ScaleX, (float)at.ScaleY, 1);
        _fill.Offset = new Vector3((float)at.Left, (float)at.Top, 0);
        _fill.IsVisible = true;
    }
}
