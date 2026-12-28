using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>What shows through the transparent parts of an image.</summary>
internal enum ImageBackground { Window, Checkerboard, White, Black }

/// <summary>
/// Where the picture of the <see cref="ImageBackdropPattern"/> goes in DIPs: this many of its columns and
/// rows, each enlarged by the scale.
/// </summary>
internal readonly record struct ImageBackdropPlace(
    double Left, double Top, double Columns, double Rows, double ScaleX, double ScaleY);

internal static class ImageBackgroundPolicy
{
    private const double CellDips = 8;

    public static ImageBackground Parse(string? setting)
        => setting switch
        {
            "checkerboard" => ImageBackground.Checkerboard,
            "white" => ImageBackground.White,
            "black" => ImageBackground.Black,
            _ => ImageBackground.Window,
        };

    public static string ToSetting(ImageBackground background)
        => background switch
        {
            ImageBackground.Checkerboard => "checkerboard",
            ImageBackground.White => "white",
            ImageBackground.Black => "black",
            _ => "window",
        };

    public static ImageBackground Next(ImageBackground background)
        => background == ImageBackground.Black ? ImageBackground.Window : background + 1;

    public static ImageBackdropKind? KindOf(ImageBackground background)
        => background switch
        {
            ImageBackground.Checkerboard => ImageBackdropKind.Checkerboard,
            ImageBackground.White => ImageBackdropKind.White,
            ImageBackground.Black => ImageBackdropKind.Black,
            _ => null,
        };

    /// <summary>
    /// The background ends on whole physical pixels inside the image, so that it never shows as a line
    /// around an opaque edge. The checkerboard starts at the corner of the image and moves with it. For an
    /// enlarged image it can begin up to two cells before the viewport, which cuts them off.
    /// </summary>
    public static ImageBackdropPlace? Place(
        ImageBackdropKind kind, ImageViewLayout image, double viewportWidth, double viewportHeight, double dpi)
    {
        const double Rounding = 0.01;
        double Inner(double dips) => Math.Ceiling(dips * dpi - Rounding) / dpi;
        double Outer(double dips) => Math.Floor(dips * dpi + Rounding) / dpi;
        double left = Math.Max(0, Inner(image.Left));
        double top = Math.Max(0, Inner(image.Top));
        double right = Outer(Math.Min(viewportWidth, image.Left + image.Width));
        double bottom = Outer(Math.Min(viewportHeight, image.Top + image.Height));
        if (!(right > left) || !(bottom > top))
            return null;

        if (kind != ImageBackdropKind.Checkerboard)
        {
            const int Size = ImageBackdropPattern.PlainSize;
            return new ImageBackdropPlace(left, top, Size, Size, (right - left) / Size, (bottom - top) / Size);
        }
        double cell = CellSize(viewportWidth, viewportHeight);
        left = image.Left < 0 ? image.Left % (2 * cell) : left;
        top = image.Top < 0 ? image.Top % (2 * cell) : top;
        return new ImageBackdropPlace(left, top, (right - left) / cell, (bottom - top) / cell, cell, cell);
    }

    // The checkerboard covers any window. Beyond four thousand DIPs its cells become larger.
    private static double CellSize(double viewportWidth, double viewportHeight)
        => CellDips * Math.Max(1, Math.Ceiling(
            Math.Max(viewportWidth, viewportHeight) / (CellDips * (ImageBackdropPattern.Cells - 2))));
}
