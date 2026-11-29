using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Domain.Tests;

public sealed class CanonicalAndroidPathTests
{
    [Theory]
    [InlineData("/sdcard", "/storage/emulated/0")]
    [InlineData("/sdcard/DCIM/صور", "/storage/emulated/0/DCIM/صور")]
    [InlineData("/storage/emulated/0/Download", "/storage/emulated/0/Download")]
    public void Parse_NormalizesSupportedSharedStorageAliases(string input, string expected)
    {
        CanonicalAndroidPath path = CanonicalAndroidPath.Parse(input);

        Assert.Equal(expected, path.Canonical);
        Assert.Equal(input, path.Original);
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("/sdcard2/file")]
    [InlineData("/sdcard/../secret")]
    [InlineData("/sdcard//file")]
    [InlineData("/sdcard/file\nname")]
    [InlineData("sdcard/file")]
    public void Parse_RejectsOutsideTraversalAndMalformedPaths(string input)
    {
        Assert.Throws<DomainException>(() => CanonicalAndroidPath.Parse(input));
    }

    [Fact]
    public void Contains_UsesCanonicalSegmentBoundary()
    {
        CanonicalAndroidPath root = CanonicalAndroidPath.Parse("/sdcard/DCIM");

        Assert.True(root.Contains(CanonicalAndroidPath.Parse("/storage/emulated/0/DCIM/Camera/a.jpg")));
        Assert.False(root.Contains(CanonicalAndroidPath.Parse("/storage/emulated/0/DCIM2/a.jpg")));
    }
}

