using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public static class PlanFactory
{
    public static TransferPlan CreateStrictCopyPlan(
        TransferDirection direction,
        Endpoint source,
        Endpoint destination,
        CapabilityProfile capabilityProfile,
        IEnumerable<TransferEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(capabilityProfile);
        if (!capabilityProfile.SupportsExact64BitStat || !capabilityProfile.SupportsStrictSha256)
        {
            throw new DomainException("Strict copy planning requires exact 64-bit stat and SHA-256 capabilities.");
        }

        if (direction == TransferDirection.WindowsToAndroid && !capabilityProfile.SupportsNoClobberCommit)
        {
            throw new DomainException("Android upload planning is blocked until safe no-clobber commit is demonstrated.");
        }

        return TransferPlan.Create(
            JobId.New(),
            direction,
            OperationMode.Copy,
            VerificationPolicy.StrictSha256,
            source,
            destination,
            capabilityProfile,
            entries);
    }
}
