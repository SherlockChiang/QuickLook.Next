using System.IO;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal enum PreviewHeroKind
{
    None,
    Package,
    Office,
    Executable,
    Certificate,
}

internal static class PreviewHeroPolicy
{
    public static PreviewHeroKind Classify(PreviewReady ready, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsDatabasePath(path) || ready.OfficeLayout is not null)
            return PreviewHeroKind.None;
        if (IsPackagePreview(ready, path))
            return PreviewHeroKind.Package;
        if (IsOfficePreviewWithImages(ready))
            return PreviewHeroKind.Office;
        if (IsExecutablePreview(ready, path))
            return PreviewHeroKind.Executable;
        if (ready.Kind == "certificate")
            return PreviewHeroKind.Certificate;
        return PreviewHeroKind.None;
    }

    public static bool ShouldLoad(PreviewReady ready, string? path)
        => Classify(ready, path) != PreviewHeroKind.None;

    public static int ThumbnailSizeFor(PreviewHeroKind kind)
        => kind switch
        {
            PreviewHeroKind.Package or PreviewHeroKind.Executable => 512,
            PreviewHeroKind.Certificate => 256,
            _ => 0,
        };

    public static bool IsDatabasePath(string path)
    {
        string fileName = Path.GetFileName(path);
        return fileName.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(path).ToLowerInvariant()
                is ".sqlite" or ".sqlite3" or ".db" or ".db3" or ".s3db" or ".sqlite-shm" or ".sqlite-wal" or ".mdb" or ".accdb";
    }

    public static bool IsPackagePreview(PreviewReady ready, string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ready.Kind == "package"
            || ext is ".apk" or ".apks" or ".aab" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle";
    }

    public static bool IsExecutablePreview(PreviewReady ready, string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ready.Kind == "executable"
            || ext is ".exe" or ".dll" or ".sys" or ".scr" or ".cpl" or ".ocx";
    }

    public static bool IsOfficePreviewWithImages(PreviewReady ready)
    {
        if (ready.Kind != "office" || string.IsNullOrWhiteSpace(ready.TextContent))
            return false;

        foreach (string line in ready.TextContent.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string trimmed = line.Trim();
            if (!trimmed.StartsWith("Images:", StringComparison.OrdinalIgnoreCase))
                continue;
            return !trimmed.Equals("Images: 0", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }
}
