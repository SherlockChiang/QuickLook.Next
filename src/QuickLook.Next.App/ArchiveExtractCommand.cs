using System.IO;
using QuickLook.Next.Core;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace QuickLook.Next.App;

/// <summary>Saves files from an archive where the user wants them.</summary>
internal sealed class ArchiveExtractCommand(PreviewFileTransfer transfer, Func<nint> getWindow, Action<string> status)
{
    /// <summary>For one go. The archive is not trusted with what it claims to hold.</summary>
    public const long MaxBytes = 4L * 1024 * 1024 * 1024;

    private static readonly TimeSpan ProgressStep = TimeSpan.FromMilliseconds(250);
    private CancellationTokenSource? _work;

    /// <summary>The question for the place is open, or files are on their way. The preview must not close behind it.</summary>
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

    /// <summary>Several files, or folders with all that is in them.</summary>
    /// <param name="plan">Gets the chosen folder.</param>
    /// <param name="shown">Ends with the preview, which holds the archive open.</param>
    public async Task RunAsync(
        Func<string, ArchiveExtractPlan> plan, Func<CancellationToken, Task<ArchiveReader>> open, CancellationToken shown)
    {
        if (IsOpen)
            return;
        IsOpen = true;
        try
        {
            if (await PickFolderAsync() is { } folder)
                await ExtractAsync(folder.Path, plan, open, shown);
        }
        catch (Exception ex) { Failed(ex); }
        finally { IsOpen = false; }
    }

    /// <summary>Ends the work that is under way, if there is any.</summary>
    public bool TryStop()
    {
        if (_work is not { IsCancellationRequested: false } work)
            return false;
        work.Cancel();
        return true;
    }

    internal async Task ExtractAsync(
        string folder, Func<string, ArchiveExtractPlan> plan, Func<CancellationToken, Task<ArchiveReader>> open, CancellationToken shown)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(shown);
        _work = work;
        try
        {
            var files = await Task.Run(() => plan(folder), work.Token);
            var read = await open(work.Token);
            long start = Environment.TickCount64, said = start;
            var (failed, _) = await ArchiveBatchWriter.WriteAsync(files, read, MaxBytes, done =>
            {
                long now = Environment.TickCount64;
                if (now - said < ProgressStep.TotalMilliseconds)
                    return;
                said = now;
                status(UiStrings.Format(UiStrings.Get("ExtractingItems"), done, files.Files.Count));
            }, work.Token);
            DiagLog.Write("App", $"archive extracted; files={files.Files.Count - failed}; {Environment.TickCount64 - start}ms");
            string text = UiStrings.Format(UiStrings.Get("ExtractedItems"), files.Files.Count - failed, NameOf(folder));
            status(files.Skipped + failed is > 0 and var missing
                ? text + " " + UiStrings.Format(UiStrings.Get("EntriesLeftOut"), missing) : text);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { status(UiStrings.Get("ExtractStopped")); }
        catch (Exception ex) { Failed(ex); }
        finally { _work = null; }
    }

    private void Failed(Exception ex)
    {
        DiagLog.Write("App", $"archive extraction failed: {ex.HResult:X8}");
        status(UiStrings.Get("ExtractSelectionFailed"));
    }

    // The root of a drive has no name of its own.
    private static string NameOf(string folder)
        => Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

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

    private async Task<StorageFolder?> PickFolderAsync()
    {
        var picker = new FolderPicker
        {
            SettingsIdentifier = "ArchiveExtract",
            SuggestedStartLocation = PickerLocationId.Downloads,
        };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, getWindow());
        return await picker.PickSingleFolderAsync();
    }
}
