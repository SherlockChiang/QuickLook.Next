using System.Globalization;
using System.IO;
using QuickLook.Next.Core;

namespace QuickLook.Next.App;

internal enum ImageFileFormat
{
    Jpeg,
    Png,
}

/// <summary>Which kind of file a picture is saved as, and under which name.</summary>
internal static class ImageSavePolicy
{
    // Room for what is added to it, in a folder with a long path as well.
    private const int LongestName = 160;

    public static string ExtensionOf(ImageFileFormat format) => format == ImageFileFormat.Jpeg ? ".jpg" : ".png";

    /// <summary>Photos stay photos. Everything else keeps its sharp edges and its transparent parts.</summary>
    public static ImageFileFormat FormatFor(string source, bool transparent)
    {
        string extension = Path.GetExtension(source).ToLowerInvariant();
        bool photo = IsJpeg(extension) || extension is ".heic" or ".heif" or ".avif" or ".jxl" || ImageCodecPolicy.IsCameraRaw(extension);
        return photo && !transparent ? ImageFileFormat.Jpeg : ImageFileFormat.Png;
    }

    /// <summary>What the chosen name asks for, or null if this is no kind of file that can be written.</summary>
    public static ImageFileFormat? FormatOf(string target)
    {
        string extension = Path.GetExtension(target).ToLowerInvariant();
        return IsJpeg(extension) ? ImageFileFormat.Jpeg : extension == ".png" ? ImageFileFormat.Png : null;
    }

    /// <summary>A name that is still free, so that a hasty Enter replaces nothing.</summary>
    /// <param name="source">The path of the file, or its path in an archive.</param>
    /// <param name="nameFormat">Says with {0} for the old name what was done to the picture.</param>
    /// <param name="exists">Whether the folder already has a file of that name.</param>
    public static string Suggest(string source, string nameFormat, ImageFileFormat format, Func<string, bool> exists)
    {
        string stem = Path.GetFileNameWithoutExtension(ArchiveExportName.From(source, LongestName));
        string wanted = string.Format(CultureInfo.InvariantCulture, nameFormat, stem), extension = ExtensionOf(format);
        string name = wanted + extension;
        for (int count = 2; count < 1000 && exists(name); count++)
            name = $"{wanted} ({count}){extension}";
        return name;
    }

    private static bool IsJpeg(string extension) => extension is ".jpg" or ".jpeg" or ".jpe" or ".jfif";
}
