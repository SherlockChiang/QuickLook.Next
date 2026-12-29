using System.IO;
using Windows.Storage;

namespace QuickLook.Next.App;

/// <summary>Where files from archives lie for other programs.</summary>
internal static class ArchiveExportFolder
{
    public static string Find()
    {
        try
        {
            // What an installed package writes to the temporary folder of the user is kept from other programs.
            return Path.Combine(ApplicationData.Current.TemporaryFolder.Path, "app-export");
        }
        catch (InvalidOperationException)
        {
            return Path.Combine(Path.GetTempPath(), "QuickLookNext", "app-export");
        }
    }
}
