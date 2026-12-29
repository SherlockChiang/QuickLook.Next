using Xunit;

namespace QuickLook.Next.App;

public sealed class FileZoneMarkTests : IDisposable
{
    private readonly string _file = Path.GetTempFileName();

    public void Dispose() => File.Delete(_file);

    [Fact]
    public void MarkIsReadFromTheFile()
    {
        Assert.Null(FileZoneMark.Read(_file));
        foreach (int zone in new[] { 0, 2, 3, 4 })
        {
            FileZoneMark.Write(_file, zone);
            Assert.Equal(zone, FileZoneMark.Read(_file));
        }
        File.WriteAllText(_file + ":Zone.Identifier", "[ZoneTransfer]\r\nReferrerUrl=https://example.com/\r\nzoneid = 1");
        Assert.Equal(FileZoneMark.Internet, FileZoneMark.Read(_file));
    }

    [Fact]
    public void FileThatIsGoneIsNotTrusted() => Assert.Equal(FileZoneMark.Internet, FileZoneMark.Read(_file + "-gone"));

    [Theory]
    [InlineData("[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=about:internet", 3)]
    [InlineData("[ZoneTransfer]\nzoneid=1\n", 1)]
    [InlineData("ZoneId=0", 0)]
    [InlineData("ZoneId=9", 3)]
    [InlineData("ZoneId=-1", 3)]
    [InlineData("ZoneId=", 3)]
    [InlineData("", 3)]
    [InlineData("[\0Z\0o\0n\0e\0", 3)]
    public void OddMarkCountsAsTheInternet(string text, int zone) => Assert.Equal(zone, FileZoneMark.Parse(text));
}
