namespace FamilySafeTransfer.Domain;

public enum EndpointKind
{
    Windows = 1,
    Android = 2,
}

public enum TransferDirection
{
    AndroidToWindows = 1,
    WindowsToAndroid = 2,
}

public enum OperationMode
{
    Copy = 1,
    VerifyOnly = 2,
}

public enum VerificationPolicy
{
    StrictSha256 = 1,
    ExplicitSizeOnlyUnverified = 2,
}

public enum TransferEntryKind
{
    File = 1,
    Directory = 2,
}

public enum CommitOutcome
{
    Published = 1,
    Conflict = 2,
    Unsupported = 3,
    Uncertain = 4,
}

public enum AndroidPublicationPolicy
{
    AtomicNoReplace = 1,
    ExplicitExclusiveCreate = 2,
}

public enum JobOutcome
{
    Verified = 1,
    CompletedWithWarnings = 2,
    CompletedUnverified = 3,
    NeedsAttention = 4,
    Failed = 5,
    Cancelled = 6,
}

public enum TransferItemState
{
    Planned = 1,
    Pending = 2,
    Transferring = 3,
    Transferred = 4,
    VerifyingStage = 5,
    ReadyToCommit = 6,
    Committing = 7,
    VerifyingFinal = 8,
    Verified = 9,
    AlreadyVerified = 10,
    Conflict = 11,
    SourceChanged = 12,
    DestinationChanged = 13,
    AccessDenied = 14,
    Missing = 15,
    Failed = 16,
    Paused = 17,
    Cancelled = 18,
}

