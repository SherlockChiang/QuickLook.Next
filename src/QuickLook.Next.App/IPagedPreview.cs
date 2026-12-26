namespace QuickLook.Next.App;

/// <summary>A preview whose pages the arrow keys, Page Up, Page Down and the page bar turn.</summary>
internal interface IPagedPreview
{
    bool CanTurnPages { get; }
    bool GoToPreviousPage();
    bool GoToNextPage();
}
