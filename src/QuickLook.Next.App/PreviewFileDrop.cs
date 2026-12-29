using Microsoft.UI.Xaml;
using QuickLook.Next.Core;
using System.IO;
using Windows.ApplicationModel.DataTransfer;

namespace QuickLook.Next.App;

/// <summary>Accept only explicit filesystem items. A drop never moves, copies or launches the files.</summary>
internal sealed class PreviewFileDrop(PreviewNavigationWorkflow navigation, PreviewSession session, PreviewDialogs dialogs, PreviewFileTransfer transfer,
    ArchiveEntryExporter exporter)
{
    private const int ItemLimit = 512;
    private long _lastDrop;

    public void Attach(UIElement root)
    {
        root.AllowDrop = true;
        root.DragOver += OnDragOver;
        root.Drop += OnDrop;
    }

    private bool Accepts(DragEventArgs e)
        => !transfer.Dragging && !exporter.Busy && !dialogs.IsOpen && e.AllowedOperations.HasFlag(DataPackageOperation.Copy)
            && e.DataView.Contains(StandardDataFormats.StorageItems);

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (transfer.Dragging)
        {
            // The picture has only just left its place. A sign that forbids the drop would hide it here.
            e.AcceptedOperation = transfer.OverShare ? DataPackageOperation.Copy : DataPackageOperation.None;
            e.DragUIOverride.IsGlyphVisible = e.DragUIOverride.IsCaptionVisible = false;
            e.Handled = true;
            return;
        }
        if (!Accepts(e))
            return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = UiStrings.Get("DropToPreview");
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (transfer.Dragging)
        {
            // The end of the drag does the sharing, also where Windows reports no drop.
            e.AcceptedOperation = transfer.OverShare ? DataPackageOperation.Copy : DataPackageOperation.None;
            e.Handled = true;
            return;
        }
        if (!Accepts(e))
            return;
        e.Handled = true;
        e.AcceptedOperation = DataPackageOperation.None;
        var deferral = e.GetDeferral();
        int generation = session.Generation;
        long id = ++_lastDrop;
        var paths = new List<string>();
        bool partial;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var items = await e.DataView.GetStorageItemsAsync().AsTask(timeout.Token);
            if (id != _lastDrop || dialogs.IsOpen || generation != session.Generation)
                return;
            foreach (var item in items.Take(ItemLimit))
            {
                string path = item.Path;
                if (path.Length is > 0 and <= 32767 && Path.IsPathFullyQualified(path)
                    && !path.StartsWith(@"\\.\", StringComparison.Ordinal)
                    && !path.StartsWith(@"\\?\", StringComparison.Ordinal))
                    paths.Add(path);
            }
            if (paths.Count == 0)
                return;
            partial = paths.Count < items.Count;
            e.AcceptedOperation = DataPackageOperation.Copy;
        }
        catch (Exception ex)
        {
            DiagLog.Write("App", $"read dropped files failed: {ex.HResult:X8}");
            return;
        }
        finally { deferral.Complete(); }

        try { await navigation.OpenDroppedAsync(paths, partial, generation); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagLog.Write("App", $"drop preview failed: {ex.HResult:X8}"); }
    }
}
