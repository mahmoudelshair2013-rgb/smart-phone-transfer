using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Domain.Tests;

public sealed class WindowsPathPolicyTests
{
    [Theory]
    [InlineData("صور/العائلة 🎉.jpg")]
    [InlineData("Documents/my file's copy (1).pdf")]
    [InlineData("Download/.nomedia")]
    public void ValidateRelativePath_AcceptsNamesThatAreSafeAsData(string input)
    {
        ValidatedRelativePath result = WindowsPathPolicy.ValidateRelativePath(input);

        Assert.NotEmpty(result.Value);
        Assert.NotEmpty(result.ComparisonKey);
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("CON")]
    [InlineData("AUX.txt")]
    [InlineData("folder/name.")]
    [InlineData("folder/name ")]
    [InlineData("folder/a:b.txt")]
    [InlineData("C:\\absolute.txt")]
    [InlineData("\\\\server\\share\\file")]
    public void ValidateRelativePath_RejectsUnsafeWindowsMappings(string input)
    {
        Assert.Throws<DomainException>(() => WindowsPathPolicy.ValidateRelativePath(input));
    }

    [Fact]
    public void ComparisonKey_DetectsCaseAndCanonicalUnicodeEquivalence()
    {
        ValidatedRelativePath composed = WindowsPathPolicy.ValidateRelativePath("Café/PHOTO.JPG");
        ValidatedRelativePath decomposed = WindowsPathPolicy.ValidateRelativePath("Cafe\u0301/photo.jpg");

        Assert.Equal(composed.ComparisonKey, decomposed.ComparisonKey);
    }
}

