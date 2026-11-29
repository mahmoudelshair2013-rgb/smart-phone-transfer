namespace FamilySafeTransfer.Domain;

public sealed record TransferEntry
{
    public TransferEntry(
        string sourcePath,
        ValidatedRelativePath destinationRelativePath,
        TransferEntryKind kind,
        long length)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentNullException.ThrowIfNull(destinationRelativePath);
        if (sourcePath.Contains('\0') || sourcePath.Any(char.IsControl))
        {
            throw new DomainException("Source path contains an unsupported control character.");
        }

        if (length < 0 || (kind == TransferEntryKind.Directory && length != 0))
        {
            throw new DomainException("Transfer entry length is invalid for its type.");
        }

        SourcePath = sourcePath;
        DestinationRelativePath = destinationRelativePath;
        Kind = kind;
        Length = length;
    }

    public string SourcePath { get; }

    public ValidatedRelativePath DestinationRelativePath { get; }

    public TransferEntryKind Kind { get; }

    public long Length { get; }
}
