using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal sealed record PreviewHeader(TextBlock Title, TextBlock Meta, TextBlock Kind, TextBlock Status);

internal sealed class PreviewChromePresenter(
    Window window,
    PreviewCoordinator coordinator,
    PreviewInfoRailPresenter rail,
    PreviewHeader header,
    PreviewDetailList details,
    TextBlock zoom,
    Action<ImageZoomPreset>? setZoomPreset = null)
{
    private (string RequestId, PreviewMetadata Metadata)? _office;

    public void ShowLoading(string path)
    {
        _office = null;
        window.Title = header.Title.Text = System.IO.Path.GetFileName(path);
        SetStatus(UiStrings.Format(UiStrings.OpeningFileFormat, window.Title));
    }

    public void Show(PreviewReady ready, bool showRasterTools)
    {
        var metadata = PreviewMetadataFormatter.Build(ready, coordinator.Session.CurrentPath, coordinator.CurrentProbe);
        _office = ready.OfficeLayout is null ? null : (ready.RequestId, metadata);
        window.Title = header.Title.Text = metadata.Title;
        header.Kind.Text = metadata.Kind;
        rail.SetEnabled(showRasterTools);
        ShowMetadata(metadata);
    }

    public void UpdateOfficePageCount(string requestId, int total)
    {
        if (_office is not { } current || current.RequestId != requestId || !coordinator.Session.IsCurrentRequest(requestId))
            return;
        ShowMetadata(current.Metadata with { Dimensions = PreviewMetadataFormatter.FormatPageCount(total) });
    }

    private void ShowMetadata(PreviewMetadata metadata)
    {
        header.Meta.Text = metadata.BuildSummary(UiStrings.EmptyValue, UiStrings.PreviewModifiedMetadataFormat);
        details.Show(
        [
            new(UiStrings.Get("PreviewDetailDimensions"), metadata.Dimensions),
            new(UiStrings.Get("PreviewDetailSize"), metadata.Size),
            new(UiStrings.Get("PreviewDetailType"), metadata.Type),
            new(UiStrings.Get("PreviewDetailModified"), metadata.Modified),
            new(UiStrings.Get("PreviewDetailPath"), metadata.PathText),
        ]);
    }

    public void ShowError(string title, string message)
    {
        _office = null;
        header.Title.Text = title;
        header.Meta.Text = message;
        header.Kind.Text = UiStrings.ErrorKind;
        SetStatus(UiStrings.Format(UiStrings.Get("PreviewErrorStatusFormat"), message));
    }

    public void SetStatus(string status) => header.Status.Text = status;

    public void Reset()
    {
        _office = null;
        window.Title = header.Title.Text = UiStrings.AppName;
        header.Meta.Text = UiStrings.Ready;
        header.Kind.Text = UiStrings.ReadyKind;
        rail.SetEnabled(false);
        details.Show([]);
        zoom.Text = UiStrings.FitZoom;
        setZoomPreset?.Invoke(ImageZoomPreset.Fit);
    }
}
