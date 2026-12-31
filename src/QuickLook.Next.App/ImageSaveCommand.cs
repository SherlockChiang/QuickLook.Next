using System.IO;
using Microsoft.UI;
using Microsoft.Windows.Storage.Pickers;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

/// <summary>
/// Saves the shown picture or a part of it as a new file, turned the way the user sees it. The shown file itself
/// is never changed.
/// </summary>
internal sealed class ImageSaveCommand(
    CancellationToken lifetime,
    PreviewFileTransfer transfer,
    Func<ShownImagePixels?> capture,
    Func<nint> getWindow,
    Action<string> status)
{
    /// <summary>The question for the place is open, or the picture is on its way. The preview must not close behind it.</summary>
    public bool IsOpen { get; private set; }

    /// <param name="region">The part to save, or null for the whole.</param>
    /// <returns>Whether there is a new file now.</returns>
    public async Task<bool> RunAsync(ImageRegion? region)
    {
        if (IsOpen || transfer.Capture() is not { } offer || capture() is not { } shown)
            return false;
        IsOpen = true;
        try
        {
            string source = offer.Paths[0];
            // The name in an archive says nothing about a folder of this computer.
            string? folder = offer.FromArchive ? null : Path.GetDirectoryName(source);
            string nameFormat = region is not null ? UiStrings.Get("ImageSaveCutName")
                : shown.QuarterTurns != 0 ? UiStrings.Get("ImageSaveTurnedName") : "{0}";
            ImageFileFormat format = ImageSavePolicy.FormatFor(source, shown.HasTransparency);
            string name = await Task.Run(() => ImageSavePolicy.Suggest(
                source, nameFormat, format, file => folder is not null && File.Exists(Path.Combine(folder, file))));
            return await PickAsync(folder, name, format) is { } target
                && await SaveAsync(shown, region, target, format);
        }
        catch (Exception ex)
        {
            Failed(ex);
            return false;
        }
        finally { IsOpen = false; }
    }

    /// <param name="format">For a name that asks for none of the kinds that can be written.</param>
    internal async Task<bool> SaveAsync(ShownImagePixels shown, ImageRegion? region, string target, ImageFileFormat format)
    {
        // The question about replacing a file was for exactly this name.
        bool replace = true;
        if (ImageSavePolicy.FormatOf(target) is { } wanted)
            format = wanted;
        else
            (target, replace) = (target + ImageSavePolicy.ExtensionOf(format), false);
        string name = Path.GetFileName(target);
        status(UiStrings.Get("ImageSaving"));
        long start = Environment.TickCount64;
        try
        {
            var metadata = format == ImageFileFormat.Jpeg ? shown.ReadMetadataAsync(lifetime) : null;
            // The preview may close meanwhile; the file the user asked for is still written.
            (int Width, int Height) read = default;
            using var bitmap = await shown.ReadAsync(region, (pixels, width, height) =>
            {
                read = (width, height);
                return ImageFileWriter.Take(pixels, width, height, shown.QuarterTurns, format);
            }, lifetime);
            if (bitmap is null)
            {
                status(UiStrings.Get("ImageSaveFailed"));
                return false;
            }
            await ImageFileWriter.WriteAsync(target, replace, bitmap, format, metadata is null ? null : await metadata, lifetime);
            DiagLog.Write("App", $"image saved; {read.Width}x{read.Height} {format}; {Environment.TickCount64 - start}ms");
            bool smaller = region is null
                ? read.Width < shown.Source.Width : region.ScaledWidth < shown.Source.Width || read.Width < region.Width;
            status(UiStrings.Format(
                UiStrings.Get(smaller ? "ImageSavedSmaller" : "ImageSaved"), name, bitmap.PixelWidth, bitmap.PixelHeight));
            return true;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            Failed(ex, name);
            return false;
        }
        // The encoder holds on to the pixels, 180 MB of a phone photo, until it is collected.
        finally { _ = Task.Run(GC.Collect); }
    }

    private void Failed(Exception ex, string? name = null)
    {
        DiagLog.Write("App", $"image not saved: {ex.HResult:X8}");
        // Windows gives either for a file that is in use, such as the one on screen.
        const int sharingViolation = unchecked((int)0x80070020);
        status(name is not null && (ex is UnauthorizedAccessException || ex.HResult == sharingViolation)
            ? UiStrings.Format(UiStrings.Get("ImageSaveDenied"), name) : UiStrings.Get("ImageSaveFailed"));
    }

    private async Task<string?> PickAsync(string? folder, string name, ImageFileFormat format)
    {
        var picker = new FileSavePicker(Win32Interop.GetWindowIdFromWindow(getWindow()))
        {
            SettingsIdentifier = "ImageSave",
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            SuggestedFileName = name,
            DefaultFileExtension = ImageSavePolicy.ExtensionOf(format),
        };
        // Beside the original, wherever the last picture went.
        try { picker.SuggestedFolder = folder ?? ""; }
        catch (ArgumentException) { DiagLog.Write("App", "the folder of the image cannot be suggested"); }
        ImageFileFormat other = format == ImageFileFormat.Jpeg ? ImageFileFormat.Png : ImageFileFormat.Jpeg;
        foreach (ImageFileFormat choice in (ReadOnlySpan<ImageFileFormat>)[format, other])
            picker.FileTypeChoices.Add(
                UiStrings.Get(choice == ImageFileFormat.Jpeg ? "ImageSaveJpeg" : "ImageSavePng"),
                choice == ImageFileFormat.Jpeg ? [".jpg", ".jpeg"] : [".png"]);
        return (await picker.PickSaveFileAsync())?.Path;
    }
}
