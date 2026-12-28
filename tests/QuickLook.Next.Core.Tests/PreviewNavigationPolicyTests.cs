using Xunit;

namespace QuickLook.Next.App;

public sealed class PreviewNavigationPolicyTests
{
    [Theory]
    [InlineData((int)PreviewNavigationKey.Left)]
    [InlineData((int)PreviewNavigationKey.Up)]
    [InlineData((int)PreviewNavigationKey.PageUp)]
    public void Previous_keys_turn_one_page_back(int keyValue)
        => Assert.Equal(
            PreviewNavigationAction.PreviousPage,
            PreviewNavigationPolicy.Resolve(
                pagesVisible: true,
                imageVisible: false,
                modifierDown: false,
                (PreviewNavigationKey)keyValue));

    [Theory]
    [InlineData((int)PreviewNavigationKey.Right)]
    [InlineData((int)PreviewNavigationKey.Down)]
    [InlineData((int)PreviewNavigationKey.PageDown)]
    public void Next_keys_turn_one_page_forward(int keyValue)
        => Assert.Equal(
            PreviewNavigationAction.NextPage,
            PreviewNavigationPolicy.Resolve(
                pagesVisible: true,
                imageVisible: false,
                modifierDown: false,
                (PreviewNavigationKey)keyValue));

    [Theory]
    [InlineData((int)PreviewNavigationKey.Left, (int)PreviewNavigationAction.PreviousImage)]
    [InlineData((int)PreviewNavigationKey.Up, (int)PreviewNavigationAction.PreviousImage)]
    [InlineData((int)PreviewNavigationKey.Right, (int)PreviewNavigationAction.NextImage)]
    [InlineData((int)PreviewNavigationKey.Down, (int)PreviewNavigationAction.NextImage)]
    public void Image_arrow_keys_move_between_siblings(
        int keyValue,
        int expectedValue)
        => Assert.Equal(
            (PreviewNavigationAction)expectedValue,
            PreviewNavigationPolicy.Resolve(
                pagesVisible: false,
                imageVisible: true,
                modifierDown: false,
                (PreviewNavigationKey)keyValue));

    [Theory]
    [InlineData((int)PreviewNavigationKey.Left, (int)PreviewNavigationAction.PreviousFile)]
    [InlineData((int)PreviewNavigationKey.Up, (int)PreviewNavigationAction.PreviousFile)]
    [InlineData((int)PreviewNavigationKey.Right, (int)PreviewNavigationAction.NextFile)]
    [InlineData((int)PreviewNavigationKey.Down, (int)PreviewNavigationAction.NextFile)]
    public void Unhandled_arrows_can_navigate_other_file_previews(int keyValue, int expectedValue)
        => Assert.Equal(
            (PreviewNavigationAction)expectedValue,
            PreviewNavigationPolicy.Resolve(
                pagesVisible: false,
                imageVisible: false,
                modifierDown: false,
                (PreviewNavigationKey)keyValue,
                fileNavigationAvailable: true));

    [Fact]
    public void Turning_pages_keeps_the_arrow_keys_from_switching_files()
        => Assert.Equal(
            PreviewNavigationAction.NextPage,
            PreviewNavigationPolicy.Resolve(
                pagesVisible: true,
                imageVisible: false,
                modifierDown: false,
                PreviewNavigationKey.Down,
                fileNavigationAvailable: true));

    [Fact]
    public void Page_navigation_has_priority_when_transient_image_state_is_still_present()
        => Assert.Equal(
            PreviewNavigationAction.NextPage,
            PreviewNavigationPolicy.Resolve(
                pagesVisible: true,
                imageVisible: true,
                modifierDown: false,
                PreviewNavigationKey.Right));

    [Theory]
    [InlineData(true, false, (int)PreviewNavigationKey.Right)]
    [InlineData(false, true, (int)PreviewNavigationKey.Left)]
    public void Modifier_chords_remain_owned_by_zoom_pan_and_controls(
        bool pagesVisible,
        bool imageVisible,
        int keyValue)
        => Assert.Equal(
            PreviewNavigationAction.None,
            PreviewNavigationPolicy.Resolve(
                pagesVisible,
                imageVisible,
                modifierDown: true,
                (PreviewNavigationKey)keyValue));

    [Fact]
    public void Hidden_previews_do_not_consume_navigation_keys()
        => Assert.Equal(
            PreviewNavigationAction.None,
            PreviewNavigationPolicy.Resolve(
                pagesVisible: false,
                imageVisible: false,
                modifierDown: false,
                PreviewNavigationKey.Right));

    [Fact]
    public void Shell_neighbor_result_maps_native_status_and_rejects_malformed_output()
    {
        byte[] output = new byte[64];
        byte[] path = System.Text.Encoding.UTF8.GetBytes(@"C:\图片\02.png");
        path.CopyTo(output, 0);

        Assert.Equal(
            new ShellNeighborResult(ShellNeighborStatus.Found, @"C:\图片\02.png"),
            ShellNeighborResult.FromNative(path.Length, output));
        Assert.Equal(ShellNeighborStatus.None, ShellNeighborResult.FromNative(0, output).Status);
        Assert.Equal(ShellNeighborResult.Unavailable, ShellNeighborResult.FromNative(-1, output));
        Assert.Equal(ShellNeighborResult.Unavailable, ShellNeighborResult.FromNative(output.Length + 1, output));

        byte[] relative = System.Text.Encoding.UTF8.GetBytes("02.png");
        Assert.Equal(ShellNeighborResult.Unavailable, ShellNeighborResult.FromNative(relative.Length, relative));

        static ShellNeighborResult Map(string line)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(line);
            return ShellNeighborResult.FromNative(bytes.Length, bytes);
        }
        ShellNeighborResult uncertain = Map("C:\\2.cr3\tC:\\2.jpg\t<first=1>\t<one-of>");
        Assert.Equal((ShellNeighborStatus.Found, @"C:\2.jpg"), (uncertain.Status, uncertain.Path));
        Assert.Equal([@"C:\2.cr3", @"C:\2.jpg"], uncertain.Alternatives);
        // Several files have to be marked, and all have to be paths.
        Assert.Equal(ShellNeighborResult.Unavailable, Map("C:\\2.cr3\tC:\\2.jpg"));
        Assert.Equal(ShellNeighborResult.Unavailable, Map("C:\\2.cr3\t2.jpg\t<one-of>"));
        Assert.Equal(ShellNeighborResult.Unavailable, Map("C:\\2.cr3\t<one-of>"));
    }

    [Fact]
    public void Sibling_navigation_wraps_and_requires_the_active_path()
    {
        string[] paths = [@"C:\Pictures\01.png", @"C:\Pictures\02.png"];
        Assert.Equal(paths[1], ImageFilmstripPlanner.GetRelativePath(paths, paths[0], -1));
        Assert.Equal(paths[1], ImageFilmstripPlanner.GetRelativePath(paths, paths[0], 1));
        Assert.Equal(paths[0], ImageFilmstripPlanner.GetRelativePath(paths, paths[1], 1));
        Assert.Null(ImageFilmstripPlanner.GetRelativePath(paths, @"C:\Other\01.png", 1));
        Assert.Null(ImageFilmstripPlanner.GetRelativePath([paths[0]], paths[0], 1));
    }
}
