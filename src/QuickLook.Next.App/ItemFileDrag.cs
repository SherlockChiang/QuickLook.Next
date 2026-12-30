using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace QuickLook.Next.App;

/// <summary>
/// Takes files out of a list with the mouse. CanDrag belongs on the container: a row whose content has it loses
/// the mouse to that content with every press, and WinUI then forgets the click.
/// </summary>
internal static class ItemFileDrag
{
    /// <param name="prepare">Gets the item under the mouse. Null if it is no file to give away.</param>
    public static void Attach(ListViewBase view, Func<PreviewFileTransfer> transfer, Func<object?, PreparedFileDrag?> prepare)
        => view.ContainerContentChanging += (_, args) =>
        {
            var container = args.ItemContainer;
            if (args.InRecycleQueue || container.CanDrag)
                return;
            container.CanDrag = true;
            container.DragStarting += (sender, start) => transfer().Start(start, prepare(((SelectorItem)sender).Content));
            container.DropCompleted += (_, drop) => transfer().Ended(drop.DropResult);
        };
}
