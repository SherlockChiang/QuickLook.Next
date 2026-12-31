using QuickLook.Next.Contracts;
using QuickLook.Next.Core;
using Xunit;

namespace QuickLook.Next.App;

public sealed class ArchiveExtractPlanTests
{
    private const string Target = @"C:\out";

    private static PreviewListingItem File(string path, long size = 1, bool encrypted = false)
        => new(path[(path.LastIndexOf('/') + 1)..], path, path[..(path.LastIndexOf('/') + 1)], false) { Size = size, IsEncrypted = encrypted };

    private static PreviewListingItem Folder(string path)
    {
        string name = path.TrimEnd('/');
        return new(name[(name.LastIndexOf('/') + 1)..], path, name[..(name.LastIndexOf('/') + 1)], true);
    }

    private static string[] TargetsOf(ArchiveExtractPlan plan) => [.. plan.Files.Select(file => file.Target)];

    [Fact]
    public void FolderBringsAllThatIsInItAndNothingElse()
    {
        PreviewListingItem[] items =
            [Folder("docs/"), Folder("docs/deep/"), Folder("docs/none/"), File("docs/a.txt", 5), File("docs/deep/b.txt", 7), File("c.txt", 9), File("docs2/x.txt")];
        var plan = ArchiveExtractPlan.Create(items, ["docs/", "c.txt"], Target);
        Assert.Equal([@"C:\out\c.txt", @"C:\out\docs\a.txt", @"C:\out\docs\deep\b.txt"], TargetsOf(plan).Order());
        Assert.Equal([@"C:\out\docs", @"C:\out\docs\deep", @"C:\out\docs\none"], plan.Folders);
        Assert.Equal([@"C:\out\docs", @"C:\out\c.txt"], plan.Roots);
        Assert.Equal((21, 0), (plan.Bytes, plan.Skipped));
        // Chosen inside of a folder, a row goes to the target itself.
        Assert.Equal([@"C:\out\deep\b.txt"], TargetsOf(ArchiveExtractPlan.Create(items, ["docs/deep/"], Target)));
        Assert.Empty(ArchiveExtractPlan.Create(items, ["gone.txt"], Target).Files);
    }

    [Fact]
    public void NoEntryLeavesTheTargetOrTakesTheNameOfAnother()
    {
        PreviewListingItem[] items =
        [
            Folder("../"), File("../a.txt"), File("../A.TXT"), File("../a.txt "), Folder("../v1.2/"), File("../v1.2"),
            File("../CON"), File("..\\..\\evil.exe") with { ParentPath = "../" }, File("C:/x.txt") with { ParentPath = "../" },
        ];
        var plan = ArchiveExtractPlan.Create(items, ["../"], Target);
        Assert.Equal([@"C:\out\file"], plan.Roots);
        Assert.Equal(8, plan.Files.Count + plan.Folders.Count - 1);
        string[] all = [.. TargetsOf(plan), .. plan.Folders];
        Assert.Equal(all.Length, all.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(all, path => Assert.True(Path.GetFullPath(path) == path && (path + @"\").StartsWith(@"C:\out\file\")));
        Assert.Contains(@"C:\out\file\A (2).TXT", all, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(@"C:\out\file\a (3).txt", all, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(@"C:\out\file\v1.2", all);
        Assert.Contains(@"C:\out\file\v1 (2).2", all);
        Assert.Contains(@"C:\out\file\_CON", all);
        Assert.Contains(@"C:\out\file\evil.exe", all);
    }

    [Fact]
    public void WhatLiesInTheTargetKeepsItsName()
    {
        PreviewListingItem[] items = [Folder("docs/"), File("docs/a.txt"), File("a.txt"), File("a (2).txt")];
        HashSet<string> there = [@"C:\out\docs", @"C:\out\a.txt", @"C:\out\docs\a.txt"];
        var plan = ArchiveExtractPlan.Create(items, ["docs/", "a.txt", "a (2).txt"], Target, there.Contains);
        Assert.Equal([@"C:\out\docs (2)"], plan.Folders);
        Assert.Equal([@"C:\out\a (2) (2).txt", @"C:\out\a (2).txt", @"C:\out\docs (2)\a.txt"], TargetsOf(plan).Order());
    }

    [Fact]
    public void FilesThatCannotBeReadAreCounted()
    {
        PreviewListingItem[] items =
            [Folder("d/"), File("d/secret", encrypted: true), File("d/large", NativeAbi.MaxArchiveEntryOutputBytes + 1), File("d/most", NativeAbi.MaxArchiveEntryOutputBytes), File("d/odd", -5)];
        var plan = ArchiveExtractPlan.Create(items, ["d/"], Target);
        Assert.Equal(2, plan.Skipped);
        Assert.Equal(["d/most", "d/odd"], plan.Files.Select(file => file.Entry));
        Assert.Equal(NativeAbi.MaxArchiveEntryOutputBytes, plan.Bytes);
    }

    [Fact]
    public void ManyEntriesWithOneNameOrInEachOtherComeToAnEnd()
    {
        var same = Enumerable.Range(0, ListingFilter.MaxItems + 10).Select(i => File($"{i}/", 1) with { Path = $"{i}/x?", ParentPath = "" }).ToArray();
        var plan = ArchiveExtractPlan.Create(same, same.Select(item => item.Path), Target);
        Assert.Equal(ListingFilter.MaxItems, plan.Files.Count);
        Assert.Equal(ListingFilter.MaxItems, TargetsOf(plan).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        PreviewListingItem[] loop = [Folder("a/") with { ParentPath = "a/" }, File("a/b.txt")];
        Assert.Single(ArchiveExtractPlan.Create(loop, ["a/"], Target).Files);
    }
}
