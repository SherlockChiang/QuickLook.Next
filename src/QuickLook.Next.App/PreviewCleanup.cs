using System.Runtime.ExceptionServices;

namespace QuickLook.Next.App;

// Compose once on the UI thread. A failing control must not strand the remaining
// presenters, and the caller must still see the failure before opening new content.
internal sealed class PreviewCleanup(params Action[] steps)
{
    public void Run()
    {
        List<Exception>? failures = null;
        foreach (var step in steps)
        {
            try { step(); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }

        if (failures is { Count: 1 })
            ExceptionDispatchInfo.Throw(failures[0]);
        if (failures is not null)
            throw new AggregateException(failures);
    }
}
