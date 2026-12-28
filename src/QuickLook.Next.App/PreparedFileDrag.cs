using Windows.Foundation;
using Windows.Storage;

namespace QuickLook.Next.App;

/// <summary>What was on screen, and the small picture made of it.</summary>
internal sealed record DragLook(WindowPicture Shown, DragPicture Small);

/// <summary>
/// What a drag needs, fetched when the mouse goes down. A drag whose handler has to wait begins without its
/// picture, so the gestures of this app hold it back until both are here.
/// </summary>
internal sealed class PreparedFileDrag(
    FileTransferOffer offer, Task<IStorageItem[]?> items, Task<DragLook?> look, double fractionX, double fractionY, Func<Rect>? place)
{
    public FileTransferOffer Offer => offer;
    public Task<IStorageItem[]?> Items => items;
    public bool Ready => items.IsCompleted && look.IsCompleted;

    /// <summary>Null without a picture. The drag is worth more than its looks.</summary>
    public DragLook? Look => look.IsCompletedSuccessfully ? look.Result : null;

    /// <summary>Where the mouse holds the picture.</summary>
    public (double X, double Y) Fraction => (fractionX, fractionY);

    /// <summary>Where the picture is at home now, or nothing if it stays there during the drag.</summary>
    public Rect Place => place?.Invoke() ?? Rect.Empty;
}
