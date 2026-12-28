using QuickLook.Next.App;
using Xunit;

namespace QuickLook.Next.Core.Tests;

public sealed class PageJumpPolicyTests
{
    [Theory]
    [InlineData("1", 3000, 0)]
    [InlineData("3000", 3000, 2999)]
    [InlineData(" ００４２ ", 50, 41)]
    [InlineData("0", 5, null)]
    [InlineData("1", 0, null)]
    [InlineData("51", 50, null)]
    [InlineData("1.5", 3, null)]
    [InlineData("1,2", 40, null)]
    [InlineData("-5", 40, null)]
    [InlineData(" ", 40, null)]
    [InlineData("999999999999999999999", int.MaxValue, null)]
    public void Page_numbers_are_one_based_and_bounded(string text, int count, int? expected)
        => Assert.Equal(expected, PageJumpPolicy.Target(text, count));

    [Fact]
    public void An_estimated_page_can_become_invalid_while_editing()
    {
        Assert.Equal(199, PageJumpPolicy.Target("200", 210));
        Assert.Null(PageJumpPolicy.Target("200", 197));
    }
}
