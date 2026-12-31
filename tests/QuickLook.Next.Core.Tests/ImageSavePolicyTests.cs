using QuickLook.Next.App;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class ImageSavePolicyTests
{
    [Theory]
    [InlineData("photo.JPG", false, ".jpg")]
    [InlineData("photo.heic", false, ".jpg")]
    [InlineData("photo.arw", false, ".jpg")]
    [InlineData("photo.avif", true, ".png")]
    [InlineData("screenshot.png", false, ".png")]
    [InlineData("drawing.svg", false, ".png")]
    [InlineData("frame.gif", false, ".png")]
    [InlineData("no extension", false, ".png")]
    public void Photos_stay_photos_and_the_rest_loses_nothing(string source, bool transparent, string expected)
        => Assert.Equal(expected, ImageSavePolicy.ExtensionOf(ImageSavePolicy.FormatFor(source, transparent)));

    [Theory]
    [InlineData(@"C:\a.jpg", ".jpg")]
    [InlineData(@"C:\a.JPEG", ".jpg")]
    [InlineData(@"C:\a.PNG", ".png")]
    [InlineData(@"C:\a.webp", null)]
    [InlineData(@"C:\a", null)]
    public void The_chosen_name_decides_what_is_written(string target, string? expected)
        => Assert.Equal(expected, ImageSavePolicy.FormatOf(target) is { } format ? ImageSavePolicy.ExtensionOf(format) : null);

    [Theory]
    [InlineData(@"C:\Pictures\sea.jpg", "{0} (cropped)", "sea (cropped).jpg")]
    [InlineData(@"C:\Pictures\sea.jpg", "{0}", "sea (3).jpg")]
    [InlineData(@"C:\Pictures\v1.2 {0}.jpg", "{0} (cropped)", "v1.2 {0} (cropped).jpg")]
    [InlineData("album/what?.jpg", "{0}", "what_.jpg")]
    [InlineData("album/con.jpg", "{0}", "_con.jpg")]
    public void The_suggested_name_is_valid_and_free(string source, string format, string expected)
    {
        string[] taken = ["sea.jpg", "sea (2).jpg", "sea.png"];
        Assert.Equal(expected, ImageSavePolicy.Suggest(source, format, ImageFileFormat.Jpeg, taken.Contains));
    }

    [Fact]
    public void A_long_name_leaves_room_for_the_rest()
    {
        string name = ImageSavePolicy.Suggest(new string('n', 250) + ".jpg", "{0} (cropped)", ImageFileFormat.Jpeg, _ => false);
        Assert.InRange(name.Length, 100, 200);
        Assert.EndsWith("n (cropped).jpg", name);
    }

    [Fact]
    public void A_folder_that_has_every_name_does_not_stop_it()
        => Assert.EndsWith(".jpg", ImageSavePolicy.Suggest("a.jpg", "{0}", ImageFileFormat.Jpeg, _ => true));
}
