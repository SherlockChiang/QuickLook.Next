using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewHeroPresenter(
    DispatcherQueue dispatcherQueue,
    PreviewSession session,
    NativeThumbnailScheduler thumbnailScheduler,
    Func<bool> isCloudOrigin,
    Func<Task> ensureParserHostStartedAsync,
    Func<ParserHostSupervisor?> getParserSupervisor,
    FrameworkElement ListingPanel,
    FrameworkElement ListingHeroFrame,
    Image ListingHeroImage,
    FrameworkElement ListingFolderHeroIcon,
    FrameworkElement ListingArchiveHeroIcon,
    FrameworkElement TextPreviewContainer,
    FrameworkElement TextHeroPanel,
    FrameworkElement TextHeroFrame,
    Image TextHeroImage,
    TextBlock TextHeroTitle,
    TextBlock TextHeroSubtitle)
{
    public void StartLoad(PreviewReady ready)
    {
        string? path = session.CurrentPath;
        if (string.IsNullOrWhiteSpace(path) || !PreviewHeroPolicy.ShouldLoad(ready, path))
        {
            if (ready.Listing is not null && ListingPanel.Visibility == Visibility.Visible)
                ShowListingFallback(ready);
            else
                Clear();
            return;
        }

        int generation = session.Generation;
        CancellationToken token = session.Token;
        string? parentPreviewRequestId = session.CurrentRequestId;
        bool cloudOrigin = isCloudOrigin();
        Task.Run(async () =>
        {
            if (!session.IsCurrent(generation, token) || !session.IsCurrentPath(path))
                return null;
            return await LoadRasterAsync(
                ready,
                path,
                cloudOrigin,
                parentPreviewRequestId,
                generation,
                token);
        }, token).ContinueWith(task =>
        {
            if (task.IsFaulted || task.IsCanceled || task.Result is null)
                return;

            dispatcherQueue.TryEnqueue(() =>
            {
                if (!session.IsCurrent(generation, session.Token) || !session.IsCurrentPath(path))
                    return;

                ImageSource? source = CreateBitmapSource(task.Result);
                if (source is null)
                    return;

                if (ListingPanel.Visibility == Visibility.Visible)
                {
                    ListingHeroImage.Source = source;
                    ListingHeroImage.Visibility = Visibility.Visible;
                    ListingFolderHeroIcon.Visibility = Visibility.Collapsed;
                    ListingArchiveHeroIcon.Visibility = Visibility.Collapsed;
                    ListingHeroFrame.Visibility = Visibility.Visible;
                }
                else if (TextPreviewContainer.Visibility == Visibility.Visible)
                {
                    TextHeroImage.Source = source;
                    TextHeroTitle.Text = ready.Title;
                    TextHeroSubtitle.Text = BuildSubtitle(ready, path);
                    TextHeroFrame.Visibility = Visibility.Visible;
                    TextHeroPanel.Visibility = Visibility.Visible;
                }
            });
        }, TaskScheduler.Default);
    }

    private async Task<NativeRasterImage?> LoadRasterAsync(
        PreviewReady ready,
        string path,
        bool cloudOrigin,
        string? parentPreviewRequestId,
        int generation,
        CancellationToken token)
    {
        if (cloudOrigin)
            return null;

        PreviewHeroKind kind = PreviewHeroPolicy.Classify(ready, path);
        int size = PreviewHeroPolicy.ThumbnailSizeFor(kind);
        switch (kind)
        {
            case PreviewHeroKind.Package:
                {
                    await ensureParserHostStartedAsync();
                    if (!session.IsCurrent(generation, token)
                        || !string.Equals(session.CurrentRequestId, parentPreviewRequestId, StringComparison.Ordinal))
                        return null;
                    NativeRasterImage? icon = await getParserSupervisor()!.ExtractHeroRasterAsync(
                        path, "package", parentPreviewRequestId, token);
                    return icon ?? await thumbnailScheduler.LoadAsync(path, size, NativeThumbnailPriority.Foreground, cacheOnly: false, token);
                }
            case PreviewHeroKind.Office:
                {
                    await ensureParserHostStartedAsync();
                    if (!session.IsCurrent(generation, token)
                        || !string.Equals(session.CurrentRequestId, parentPreviewRequestId, StringComparison.Ordinal))
                        return null;
                    return await getParserSupervisor()!.ExtractHeroRasterAsync(
                        path, "office", parentPreviewRequestId, token);
                }
            case PreviewHeroKind.Executable:
            case PreviewHeroKind.Certificate:
                return await thumbnailScheduler.LoadAsync(path, size, NativeThumbnailPriority.Foreground, cacheOnly: false, token);
            default:
                return null;
        }
    }

    public void ShowListingFallback(PreviewReady ready)
    {
        bool isFolder = ready.Listing?.ListingKind.Equals(
            "folder",
            StringComparison.OrdinalIgnoreCase) == true;
        bool isArchive = ready.Listing?.ListingKind.Equals(
            "archive",
            StringComparison.OrdinalIgnoreCase) == true;
        ListingHeroImage.Source = null;
        ListingHeroImage.Visibility = Visibility.Collapsed;
        ListingFolderHeroIcon.Visibility = isFolder ? Visibility.Visible : Visibility.Collapsed;
        ListingArchiveHeroIcon.Visibility = isArchive ? Visibility.Visible : Visibility.Collapsed;
        ListingHeroFrame.Visibility = isFolder || isArchive ? Visibility.Visible : Visibility.Collapsed;
    }

    public void Clear()
    {
        TextHeroImage.Source = null;
        TextHeroTitle.Text = "";
        TextHeroSubtitle.Text = "";
        TextHeroPanel.Visibility = Visibility.Collapsed;
        TextHeroFrame.Visibility = Visibility.Collapsed;
        ListingHeroImage.Source = null;
        ListingHeroImage.Visibility = Visibility.Collapsed;
        ListingFolderHeroIcon.Visibility = Visibility.Collapsed;
        ListingArchiveHeroIcon.Visibility = Visibility.Collapsed;
        ListingHeroFrame.Visibility = Visibility.Collapsed;
    }

    private static string BuildSubtitle(PreviewReady ready, string path)
    {
        string ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        return ready.Kind switch
        {
            "office" => string.IsNullOrEmpty(ext)
                ? UiStrings.OfficeEmbeddedImagePreview
                : UiStrings.Format(UiStrings.OfficeEmbeddedImagePreviewFormat, ext),
            "package" => UiStrings.PackageHeroSubtitle,
            "executable" => UiStrings.ExecutableHeroSubtitle,
            "certificate" => UiStrings.CertificateHeroSubtitle,
            _ => ext,
        };
    }

    public static ImageSource? CreateBitmapSource(NativeRasterImage raster)
    {
        if (raster.Width <= 0 || raster.Height <= 0 || raster.Bgra.Length < raster.Width * raster.Height * 4)
            return null;

        try
        {
            var bitmap = new WriteableBitmap(raster.Width, raster.Height);
            using (Stream stream = bitmap.PixelBuffer.AsStream())
            {
                stream.Write(raster.Bgra, 0, raster.Width * raster.Height * 4);
            }
            bitmap.Invalidate();
            return bitmap;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", "preview hero bitmap failed: " + ex.Message);
            return null;
        }
    }
}
