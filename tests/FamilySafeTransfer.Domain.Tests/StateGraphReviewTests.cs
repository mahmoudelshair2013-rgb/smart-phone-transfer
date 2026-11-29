using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Domain.Tests;

/// <summary>Exhaustive enum-edge checks, not proof of filesystem or crash/power-loss behavior.</summary>
public sealed class StateGraphReviewTests
{
    [Fact]
    public void EveryEdgeIntoVerified_RequiresVerifyingFinal()
    {
        foreach (TransferItemState from in Enum.GetValues<TransferItemState>())
            if (TransferItemStateMachine.CanTransition(from, TransferItemState.Verified))
                Assert.Equal(TransferItemState.VerifyingFinal, from);
    }

    [Fact]
    public void TerminalResults_CannotBeBlindlyReplayed()
    {
        TransferItemState[] terminal = [TransferItemState.Verified, TransferItemState.AlreadyVerified,
            TransferItemState.Conflict, TransferItemState.SourceChanged, TransferItemState.DestinationChanged,
            TransferItemState.AccessDenied, TransferItemState.Missing, TransferItemState.Cancelled];
        foreach (TransferItemState from in terminal)
            foreach (TransferItemState to in Enum.GetValues<TransferItemState>())
                Assert.False(TransferItemStateMachine.CanTransition(from, to));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(999)]
    public void UnknownStates_DoNotCreateTransitions(int invalid)
    {
        foreach (TransferItemState state in Enum.GetValues<TransferItemState>())
        {
            Assert.False(TransferItemStateMachine.CanTransition((TransferItemState)invalid, state));
            Assert.False(TransferItemStateMachine.CanTransition(state, (TransferItemState)invalid));
        }
    }
}
