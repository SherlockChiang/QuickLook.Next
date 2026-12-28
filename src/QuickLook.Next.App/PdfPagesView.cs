using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace QuickLook.Next.App;

/// <summary>The PDF pages with the marks above them. Only an element itself can change its cursor.</summary>
internal sealed partial class PdfPagesView : Grid
{
    private InputSystemCursorShape _cursor = InputSystemCursorShape.Arrow;

    public void ShowCursor(bool overText)
    {
        InputSystemCursorShape shape = overText ? InputSystemCursorShape.IBeam : InputSystemCursorShape.Arrow;
        if (_cursor == shape)
            return;
        _cursor = shape;
        ProtectedCursor = InputSystemCursor.Create(shape);
    }
}
