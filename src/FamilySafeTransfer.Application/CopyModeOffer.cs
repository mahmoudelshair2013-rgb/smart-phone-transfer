using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>Checks that the approved wording and the final plan ask for the same kind of evidence.
/// This does not grant a device, source, destination or publication capability.</summary>
public sealed class CopyModeOffer
{
    private CopyModeOffer(TransferDirection direction, bool allowFast)
    {
        if (direction is not (TransferDirection.AndroidToWindows or TransferDirection.WindowsToAndroid))
            throw new DomainException("COPY_OFFER_DIRECTION_UNSUPPORTED");
        Direction = direction;
        CanSelectLengthOnly = allowFast && direction == TransferDirection.AndroidToWindows;
    }

    public TransferDirection Direction { get; }
    public VerificationPolicy Default => VerificationPolicy.StrictSha256;
    public bool CanSelectLengthOnly { get; }

    public static CopyModeOffer Ordinary(TransferDirection direction) => new(direction, allowFast: false);

    /// <summary>Wording after the owner checks the actual Selected Reader capability. Not a copy grant.</summary>
    public static CopyModeOffer ForSelectedRead(TransferDirection direction, bool admitted) => new(direction, admitted);

#if FST_G4_JOURNAL_LAB
    public static CopyModeOffer ScopedLab(TransferDirection direction, bool admittedDestination) => new(direction, admittedDestination);
#endif

    public VerificationPolicy ConfirmSelection(VerificationPolicy requested) => requested switch
    {
        VerificationPolicy.StrictSha256 => requested,
        VerificationPolicy.ExplicitSizeOnlyUnverified when CanSelectLengthOnly => requested,
        _ => throw new DomainException("COPY_OFFER_MODE_NOT_AVAILABLE"),
    };

    public void RequireApprovedPlan(VerificationPolicy chosen, TransferPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Direction != Direction || plan.Mode != OperationMode.Copy || plan.VerificationPolicy != ConfirmSelection(chosen))
            throw new DomainException("COPY_OFFER_PLAN_DOES_NOT_MATCH_CHOICE");
    }
}
