using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Domain.Tests;

public sealed class VerificationEvidenceTests
{
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "baaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void IsStrictMatch_RequiresEveryLengthAndDigestToMatch()
    {
        FileEvidence evidence = Evidence(42, HashA);
        VerificationEvidence result = new(evidence, evidence, evidence, evidence);

        Assert.True(result.IsStrictMatch);
    }

    [Fact]
    public void IsStrictMatch_DetectsSameLengthContentChange()
    {
        FileEvidence expected = Evidence(42, HashA);
        FileEvidence changed = Evidence(42, HashB);
        VerificationEvidence result = new(expected, expected, changed, expected);

        Assert.False(result.IsStrictMatch);
    }

    [Fact]
    public void Sha256Digest_RejectsEmptyEvidence()
    {
        Assert.Throws<ArgumentException>(() => new Sha256Digest(string.Empty));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void Sha256Digest_RejectsMalformedEvidence(string value)
    {
        Assert.Throws<DomainException>(() => new Sha256Digest(value));
    }

    private static FileEvidence Evidence(long length, string digest) =>
        new(length, new Sha256Digest(digest), DateTimeOffset.UtcNow, "synthetic-test");
}
