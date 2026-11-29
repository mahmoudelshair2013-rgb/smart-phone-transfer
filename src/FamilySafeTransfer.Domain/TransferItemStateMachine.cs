namespace FamilySafeTransfer.Domain;

public static class TransferItemStateMachine
{
    public static bool CanTransition(TransferItemState from, TransferItemState to) => from switch
    {
        TransferItemState.Planned => to is TransferItemState.Pending or TransferItemState.Cancelled,
        TransferItemState.Pending => to is TransferItemState.Transferring
            or TransferItemState.AlreadyVerified
            or TransferItemState.Conflict
            or TransferItemState.SourceChanged
            or TransferItemState.Missing
            or TransferItemState.AccessDenied
            or TransferItemState.Paused
            or TransferItemState.Cancelled,
        TransferItemState.Transferring => to is TransferItemState.Transferred
            or TransferItemState.Failed
            or TransferItemState.Paused
            or TransferItemState.Cancelled,
        TransferItemState.Transferred => to is TransferItemState.VerifyingStage or TransferItemState.Failed,
        TransferItemState.VerifyingStage => to is TransferItemState.ReadyToCommit
            or TransferItemState.SourceChanged
            or TransferItemState.DestinationChanged
            or TransferItemState.Failed,
        TransferItemState.ReadyToCommit => to is TransferItemState.Committing
            or TransferItemState.Conflict
            or TransferItemState.Paused
            or TransferItemState.Cancelled,
        TransferItemState.Committing => to is TransferItemState.VerifyingFinal
            or TransferItemState.Conflict
            or TransferItemState.DestinationChanged
            or TransferItemState.Failed,
        TransferItemState.VerifyingFinal => to is TransferItemState.Verified
            or TransferItemState.SourceChanged
            or TransferItemState.DestinationChanged
            or TransferItemState.Failed,
        TransferItemState.Paused => to is TransferItemState.Pending or TransferItemState.Cancelled,
        TransferItemState.Failed => to is TransferItemState.Pending or TransferItemState.Cancelled,
        _ => false,
    };

    public static void EnsureTransition(TransferItemState from, TransferItemState to)
    {
        if (!CanTransition(from, to))
        {
            throw new DomainException($"Unsafe transfer-item transition: {from} -> {to}.");
        }
    }
}
