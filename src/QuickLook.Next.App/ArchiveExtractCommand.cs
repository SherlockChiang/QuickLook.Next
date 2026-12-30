using System.IO;
using QuickLook.Next.Core;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace QuickLook.Next.App;

/// <summary>Saves a file from an archive where the user wants it.</summary>
internal sealed class ArchiveExtractCommand(PreviewFileTransfer transfer, Func<nint> getWindow, Action<string> status)
{
    /// <summary>The question for the place is open. The preview must not close behind it.</summary>
    public bool IsOpen { get; private set; }

    public async Task RunAsync(FileTransferOffer? offer)
    {
        if (offer is not { FromArchive: true } || IsOpen)
            return;
        IsOpen = true;
        try
        {
            // First of all, so that nobody chooses a place for a file that cannot be read.
            if (await transfer.PrepareAsync(offer) is not [var source])
                return;
            // The preview can go on while the question for the place is open.
            using var copy = offer.Claim();
            if (await PickAsync(source.Name) is not { } target)
                return;
            string from = source.Path, to = target.Path;
            // Copies the mark of a file from the internet as well.
            await Task.Run(() => File.Copy(from, to, overwrite: true));
            status(UiStrings.Format(UiStrings.Get("ExtractedTo"), target.Name));
        }
        catch (OperationCanceledException) when (offer.Token.IsCancellationRequested) { }
        catch (Exception ex) { transfer.Failed(offer, ex); }
        finally { IsOpen = false; }
    }

    private async Task<StorageFile?> PickAsync(string name)
    {
        string extension = Path.GetExtension(name);
        bool plain = extension.Length > 1 && extension.Skip(1).All(char.IsAsciiLetterOrDigit);
        var picker = new FileSavePicker
        {
            SettingsIdentifier = "ArchiveExtract",
            SuggestedStartLocation = PickerLocationId.Downloads,
            SuggestedFileName = plain ? Path.GetFileNameWithoutExtension(name) : name,
        };
        // A single dot stands for a name that is kept as it is.
        picker.FileTypeChoices.Add(
            plain ? UiStrings.Format(UiStrings.ListingTypedFileFormat, extension[1..].ToUpperInvariant()) : UiStrings.ListingFileTypeDisplay,
            [plain ? extension : "."]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, getWindow());
        return await picker.PickSaveFileAsync();
    }
}
