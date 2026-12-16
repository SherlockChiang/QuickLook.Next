using QuickLook.Next.Contracts;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

// The failed preview may still be pending. Never derive retry or diagnostics
// from a previous successful preview's committed path.
internal sealed class PreviewErrorController(PreviewCoordinator coordinator)
{
    private PreviewSession Session => coordinator.Session;

    public bool TryBind(PreviewSessionSnapshot session, PreviewFailure failure, string? phase, out PreviewErrorContext context)
    {
        PreviewFailureDiagnostic diagnostics = CreatePreviewFailureDiagnostics(
            session, failure.ErrorCode, failure.ReportedFormat, phase ?? failure.Phase);
        return Session.TryBindError(session, failure.CanRetry, diagnostics, out context);
    }

    public bool CanFocus(PreviewErrorContext context)
        => Session.IsCurrentError(context) && Session.ShouldFocusContent();

    public string? RetryPath => Session.ErrorContext is { CanRetry: true } context && Session.IsCurrentError(context)
        ? context.Path
        : null;

    public string? SerializeCurrentDiagnostics()
        => Session.ErrorContext is { } context && Session.IsCurrentError(context)
            ? PreviewFailureDiagnostics.Serialize(context.Diagnostics)
            : null;

    private PreviewFailureDiagnostic CreatePreviewFailureDiagnostics(
        PreviewSessionSnapshot session,
        string errorCode,
        string? reportedFormat,
        string? phase)
    {
        PreviewLifecycleTiming? timing = coordinator.Timing is { } current
            && current.Generation == session.Generation
                ? current
                : null;
        FileProbe? probe = coordinator.CurrentProbe;
        if (!string.Equals(probe?.Path, session.Path, StringComparison.OrdinalIgnoreCase))
            probe = null;
        return PreviewFailureDiagnostics.Create(
            errorCode,
            phase ?? timing?.CurrentPhase,
            timing?.CorrelationId ?? 0,
            ApplicationVersion.Current,
            reportedFormat,
            probe?.Extension,
            probe?.Kind,
            probe?.Size ?? -1);
    }
}
