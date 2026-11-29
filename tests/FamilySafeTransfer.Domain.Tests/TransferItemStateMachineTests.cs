using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Domain.Tests;

public sealed class TransferItemStateMachineTests
{
    [Theory]
    [InlineData(TransferItemState.Planned, TransferItemState.Pending)]
    [InlineData(TransferItemState.Transferring, TransferItemState.Transferred)]
    [InlineData(TransferItemState.ReadyToCommit, TransferItemState.Committing)]
    [InlineData(TransferItemState.VerifyingFinal, TransferItemState.Verified)]
    [InlineData(TransferItemState.Paused, TransferItemState.Pending)]
    public void EnsureTransition_AllowsExplicitStateMachineEdges(TransferItemState from, TransferItemState to)
    {
        TransferItemStateMachine.EnsureTransition(from, to);
    }

    [Theory]
    [InlineData(TransferItemState.Planned, TransferItemState.Verified)]
    [InlineData(TransferItemState.Transferring, TransferItemState.Verified)]
    [InlineData(TransferItemState.Committing, TransferItemState.Verified)]
    [InlineData(TransferItemState.Verified, TransferItemState.Pending)]
    [InlineData(TransferItemState.Cancelled, TransferItemState.Transferring)]
    public void EnsureTransition_RejectsSkippedOrTerminalEdges(TransferItemState from, TransferItemState to)
    {
        Assert.Throws<DomainException>(() => TransferItemStateMachine.EnsureTransition(from, to));
    }
}

