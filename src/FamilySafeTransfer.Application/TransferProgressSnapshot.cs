namespace FamilySafeTransfer.Application;

public enum TransferProgressStage
{
    Preparing = 1,
    VerifyingSource = 2,
    TransferringPayload = 3,
    VerifyingStage = 4,
    Committing = 5,
    VerifyingFinal = 6,
    Completed = 7,
    Stopped = 8,
}

public sealed record TransferProgressSnapshot
{
    public TransferProgressSnapshot(
        TransferProgressStage stage,
        int overallPercentage,
        long completedBytes,
        long totalBytes,
        string evidenceCode)
    {
        if (overallPercentage is < 0 or > 100
            || completedBytes < 0
            || totalBytes < 0
            || completedBytes > totalBytes
            || string.IsNullOrWhiteSpace(evidenceCode))
        {
            throw new ArgumentOutOfRangeException(nameof(overallPercentage), "Transfer progress is structurally invalid.");
        }

        Stage = stage;
        OverallPercentage = overallPercentage;
        CompletedBytes = completedBytes;
        TotalBytes = totalBytes;
        EvidenceCode = evidenceCode;
    }

    public TransferProgressStage Stage { get; }

    public int OverallPercentage { get; }

    public long CompletedBytes { get; }

    public long TotalBytes { get; }

    public string EvidenceCode { get; }
}
