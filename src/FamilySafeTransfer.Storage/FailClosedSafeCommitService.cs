using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

public sealed class FailClosedSafeCommitService : ISafeCommitService
{
    public ValueTask<CommitResult> PublishNoClobberAsync(
        CommitRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            new CommitResult(
                CommitOutcome.Unsupported,
                "SafeCommitUnavailable",
                "No filesystem-specific no-clobber primitive has been proven for this endpoint."));
    }
}

