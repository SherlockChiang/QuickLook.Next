using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>What follows the mouse in place of several files. It lies outside of the window and is only drawn.</summary>
internal sealed partial class DragCountCard : UserControl
{
    public DragCountCard() => InitializeComponent();

    public double Density => XamlRoot?.RasterizationScale is > 0 and var scale ? scale : 1;

    /// <summary>Null if it cannot be drawn. The drag is worth more than its looks.</summary>
    public async Task<WindowPicture?> DrawAsync(int count)
    {
        try
        {
            Count.Text = UiStrings.Format(UiStrings.Get("ItemCount"), count);
            UpdateLayout();
            var picture = new RenderTargetBitmap();
            await picture.RenderAsync(Card);
            var pixels = await picture.GetPixelsAsync();
            return new WindowPicture(picture.PixelWidth, picture.PixelHeight, pixels.ToArray());
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", $"drag card failed: {ex.HResult:X8}");
            return null;
        }
    }
}
