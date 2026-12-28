using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed class PreviewDialogs(FrameworkElement root)
{
    private readonly SemaphoreSlim _modalDialogGate = new(1, 1);

    public bool IsOpen { get; private set; }
    public event Action? Opening;

    public Task<bool> ConfirmCloudHydrationAsync(string path, CancellationToken token)
        => ConfirmAsync(
            UiStrings.CloudDownloadConsentTitle,
            UiStrings.Format(
                UiStrings.CloudDownloadConsentMessageFormat,
                Path.GetFileName(path),
                UiStrings.UnknownFileSize,
                PreviewMetadataFormatter.FormatBytes(CloudHydrationPolicy.MaxDownloadBytes)),
            UiStrings.DownloadForPreview, token);

    public Task<bool> ConfirmDeleteAsync(string path, CancellationToken token)
        => ConfirmAsync(
            UiStrings.DeleteFileTitle,
            UiStrings.Format(UiStrings.DeleteFileMessage, Path.GetFileName(path)),
            UiStrings.MoveToRecycleBin, token);

    private async Task<bool> ConfirmAsync(string title, string message, string action, CancellationToken cancellationToken)
    {
        await _modalDialogGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                PrimaryButtonText = action,
                CloseButtonText = UiStrings.Cancel,
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root.XamlRoot,
            };
            Opening?.Invoke();
            IsOpen = true;
            var dispatcher = root.DispatcherQueue;
            var showOperation = dialog.ShowAsync();
            using CancellationTokenRegistration registration = cancellationToken.Register(
                () => dispatcher.TryEnqueue(() =>
                {
                    try { dialog.Hide(); }
                    catch { }
                }));
            ContentDialogResult result = await showOperation;
            return !cancellationToken.IsCancellationRequested && result == ContentDialogResult.Primary;
        }
        finally
        {
            IsOpen = false;
            _modalDialogGate.Release();
        }
    }
}
