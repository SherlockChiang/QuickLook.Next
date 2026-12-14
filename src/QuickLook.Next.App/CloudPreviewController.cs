using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// The window owns the shared modal dialog. This controller owns the consent
// sequence, download deadline and progress UI for one preview generation.
internal sealed class CloudPreviewController(
    PreviewSession sessionState,
    Func<string, CancellationToken, Task<bool>> confirmHydration,
    Action revealProgress,
    Action<string, string, FileProbe, string> showMetadata,
    TextBlock StatusText,
    Border CloudProgressPanel,
    TextBlock CloudProgressText,
    ProgressBar CloudProgressBar)
{
    public static readonly TimeSpan CloudPreviewTimeout = TimeSpan.FromSeconds(45);

    public async Task<CloudFileAvailability?> EnsureAvailableAsync(
        PreviewSessionSnapshot session, CloudFileAvailability availability)
    {
        var (generation, previewToken, path, _) = session;
        if (availability != CloudFileAvailability.Local)
        {
            if (!await confirmHydration(path, previewToken))
            {
                if (!sessionState.IsCurrent(generation, previewToken)) return null;
                FileProbe declinedProbe = FallbackFileProbe.CreateMetadataOnlyProbe(path);
                showMetadata(
                    $"cloud-declined-{generation}",
                    path,
                    declinedProbe,
                    UiStrings.CloudDownloadDeclined);
                return null;
            }
            if (!sessionState.IsCurrent(generation, previewToken)) return null;
            ShowCloudProgress(path);
            revealProgress();
            DiagLog.Write("App", $"cloud placeholder detected gen={generation}; path={path}");
            CloudHydrationResult hydration = await HydrateCloudFileAsync(
                path, generation, previewToken);
            if (!sessionState.IsCurrent(generation, previewToken)) return null;
            if (hydration != CloudHydrationResult.Completed)
            {
                FileProbe deferredProbe = FallbackFileProbe.CreateMetadataOnlyProbe(path);
                showMetadata(
                    $"cloud-deferred-{generation}",
                    path,
                    deferredProbe,
                    hydration == CloudHydrationResult.LimitExceeded
                        ? UiStrings.Format(
                            UiStrings.CloudDownloadTooLargeFormat,
                            PreviewMetadataFormatter.FormatBytes(CloudHydrationPolicy.MaxDownloadBytes))
                        : UiStrings.CloudDownloadDeferred);
                return null;
            }
            availability = CloudFileAvailability.Local;
            DiagLog.Write("App", $"cloud hydration completed gen={generation}; path={path}");
        }
        return availability;
    }

    private async Task<CloudHydrationResult> HydrateCloudFileAsync(
        string path,
        int generation,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CloudPreviewTimeout);
        int progressActive = 1;
        IProgress<(long Downloaded, long Length)> progress = new Progress<(long Downloaded, long Length)>(value =>
        {
            if (Volatile.Read(ref progressActive) == 0
                || !sessionState.IsCurrent(generation, cancellationToken))
                return;
            UpdateCloudProgress(path, value.Downloaded, value.Length);
        });
        try
        {
            return await Task.Run(async () =>
            {
                StorageFile cloudFile = await StorageFile.GetFileFromPathAsync(path).AsTask(timeout.Token);
                BasicProperties properties = await cloudFile.GetBasicPropertiesAsync().AsTask(timeout.Token);
                long declaredLength = properties.Size > long.MaxValue ? -1 : (long)properties.Size;
                if (!CloudHydrationPolicy.IsDeclaredLengthAllowed(declaredLength))
                    return CloudHydrationResult.LimitExceeded;
                using IRandomAccessStreamWithContentType randomAccess =
                    await cloudFile.OpenReadAsync().AsTask(timeout.Token);
                using Stream stream = randomAccess.AsStreamForRead(bufferSize: 1);
                return await CloudHydrationReader.ReadAsync(stream, declaredLength, progress, timeout.Token);
            }, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CloudHydrationResult.Deferred;
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or NotSupportedException
                                   or ArgumentException
                                   or System.Runtime.InteropServices.COMException)
        {
            DiagLog.Write("App", "cloud hydration failed: " + ex.Message);
            return CloudHydrationResult.Deferred;
        }
        finally
        {
            Interlocked.Exchange(ref progressActive, 0);
            if (sessionState.IsCurrent(generation, cancellationToken))
                ResetCloudProgressUi();
        }
    }

    private void ShowCloudProgress(string path)
    {
        string message = UiStrings.Format(
            UiStrings.DownloadingCloudFileFormat,
            Path.GetFileName(path));
        StatusText.Text = message;
        CloudProgressText.Text = message;
        CloudProgressBar.Value = 0;
        CloudProgressBar.IsIndeterminate = true;
        CloudProgressPanel.Visibility = Visibility.Visible;
    }

    private void UpdateCloudProgress(string path, long downloaded, long length)
    {
        string message;
        if (length > 0)
        {
            int percent = CloudHydrationPolicy.ProgressPercent(downloaded, length);
            message = UiStrings.Format(
                UiStrings.DownloadingCloudFileProgressFormat,
                Path.GetFileName(path),
                percent,
                PreviewMetadataFormatter.FormatBytes(downloaded),
                PreviewMetadataFormatter.FormatBytes(length));
            CloudProgressBar.IsIndeterminate = false;
            CloudProgressBar.Value = percent;
        }
        else
        {
            message = UiStrings.Format(
                UiStrings.DownloadingCloudFileBytesFormat,
                Path.GetFileName(path),
                PreviewMetadataFormatter.FormatBytes(downloaded));
            CloudProgressBar.IsIndeterminate = true;
        }

        StatusText.Text = message;
        CloudProgressText.Text = message;
    }

    public void ResetCloudProgressUi()
    {
        CloudProgressPanel.Visibility = Visibility.Collapsed;
        CloudProgressBar.IsIndeterminate = false;
        CloudProgressBar.Value = 0;
        CloudProgressText.Text = "";
    }
}
