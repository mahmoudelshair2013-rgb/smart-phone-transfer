namespace FamilySafeTransfer.Domain;

public readonly record struct Sha256Digest
{
    public Sha256Digest(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length != 64 || value.Any(static character => !Uri.IsHexDigit(character)))
        {
            throw new DomainException("SHA-256 evidence must contain exactly 64 hexadecimal characters.");
        }

        Value = value.ToLowerInvariant();
    }

    public string Value { get; }

    public override string ToString() => Value;
}

public sealed record FileEvidence
{
    public FileEvidence(long length, Sha256Digest digest, DateTimeOffset observedAtUtc, string method)
    {
        if (length < 0)
        {
            throw new DomainException("Evidence length cannot be negative.");
        }

        if (digest.Value is null)
            throw new DomainException("Evidence requires an initialized SHA-256 digest.");

        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        Length = length;
        Digest = digest;
        ObservedAtUtc = observedAtUtc.ToUniversalTime();
        Method = method.Trim();
    }

    public long Length { get; }

    public Sha256Digest Digest { get; }

    public DateTimeOffset ObservedAtUtc { get; }

    public string Method { get; }
}

public sealed record VerificationEvidence(
    FileEvidence SourceBefore,
    FileEvidence StagedDestination,
    FileEvidence SourceAfter,
    FileEvidence FinalDestination)
{
    public bool IsStrictMatch =>
        SourceBefore.Length == StagedDestination.Length
        && SourceBefore.Length == SourceAfter.Length
        && SourceBefore.Length == FinalDestination.Length
        && SourceBefore.Digest == StagedDestination.Digest
        && SourceBefore.Digest == SourceAfter.Digest
        && SourceBefore.Digest == FinalDestination.Digest;
}
