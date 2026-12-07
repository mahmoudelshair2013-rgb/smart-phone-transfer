using System.Text;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>
/// An owner's point observation, not native-volume proof or a reservation.
/// Unknown identity, allocation unit or available space cannot pass the budget guard.
/// </summary>
public sealed record LengthOnlyVolumeSpaceSample(ulong? VolumeIdentity, long? AvailableBytes,
    long? AllocationUnitBytes, DateTimeOffset ObservedUtc);

/// <summary>
/// Conservative arithmetic for one initial, unrenamed length-only download plan.
/// Ledger estimates do not enforce SQLite limits, pin a volume, or reserve free space.
/// </summary>
public sealed class LengthOnlyWindowsSpaceBudget
{
    public const long MinimumReserveBytes = PeakSpaceBudget.MinimumReserveBytes;
    public static readonly TimeSpan MaximumSampleAge = TimeSpan.FromSeconds(30);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private LengthOnlyWindowsSpaceBudget(FastDownloadAdmission admission, TransferPlan plan,
        long destinationUnit, long ledgerUnit)
    {
        admission.RequireObservedPlan(plan);
        RequireUnit(destinationUnit);
        RequireUnit(ledgerUnit);
        JobId = plan.JobId;
        PlanDigest = plan.Digest;
        LeaseGeneration = admission.LeaseGeneration;
        DestinationAllocationUnitBytes = destinationUnit;
        LedgerAllocationUnitBytes = ledgerUnit;
        EntryCount = plan.Entries.Count;
        try
        {
            long allocatedPayload = 0;
            long pathBytes = 0;
            foreach (TransferEntry entry in plan.Entries)
            {
                if (entry.Kind == TransferEntryKind.File)
                    allocatedPayload = checked(allocatedPayload + Round(entry.Length, destinationUnit));
                pathBytes = checked(pathBytes + StrictUtf8.GetByteCount(entry.SourcePath)
                    + StrictUtf8.GetByteCount(entry.DestinationRelativePath.Value));
            }

            PlannedAllocatedPayloadBytes = allocatedPayload;
            // Budget all selected stages at once; no credit for future publication/release.
            DirectoryAndEntryAllowanceBytes = checked(EntryCount * 2L * destinationUnit);
            PayloadSafetyReserveBytes = Math.Max(MinimumReserveBytes, allocatedPayload / 100);
            RequiredDestinationBytes = checked(allocatedPayload + DirectoryAndEntryAllowanceBytes + PayloadSafetyReserveBytes);

            // Match the existing conservative evidence model, then explicitly account for
            // main DB, WAL and auxiliary names. These are estimates, not enforced caps.
            EstimatedLedgerDatabaseBytes = Round(checked(MinimumReserveBytes + EntryCount * 32768L + pathBytes * 16L), ledgerUnit);
            EstimatedLedgerWalBytes = Round(checked(EstimatedLedgerDatabaseBytes * 2L), ledgerUnit);
            EstimatedLedgerAuxiliaryBytes = Round(8L * 1024 * 1024, ledgerUnit);
            LedgerSafetyReserveBytes = Round(MinimumReserveBytes, ledgerUnit);
            RequiredLedgerBytes = checked(EstimatedLedgerDatabaseBytes + EstimatedLedgerWalBytes
                + EstimatedLedgerAuxiliaryBytes + LedgerSafetyReserveBytes);
            RequiredSameVolumeBytes = checked(RequiredDestinationBytes + RequiredLedgerBytes);
        }
        catch (OverflowException) { throw new DomainException("LENGTH_ONLY_SPACE_BUDGET_OVERFLOW"); }
        catch (EncoderFallbackException) { throw new DomainException("LENGTH_ONLY_SPACE_PATH_NOT_UTF8"); }
    }

    public JobId JobId { get; }
    public string PlanDigest { get; }
    public Guid LeaseGeneration { get; }
    public int EntryCount { get; }
    public long DestinationAllocationUnitBytes { get; }
    public long LedgerAllocationUnitBytes { get; }
    public long PlannedAllocatedPayloadBytes { get; }
    public long DirectoryAndEntryAllowanceBytes { get; }
    public long PayloadSafetyReserveBytes { get; }
    public long RequiredDestinationBytes { get; }
    public long EstimatedLedgerDatabaseBytes { get; }
    public long EstimatedLedgerWalBytes { get; }
    public long EstimatedLedgerAuxiliaryBytes { get; }
    public long LedgerSafetyReserveBytes { get; }
    public long RequiredLedgerBytes { get; }
    public long RequiredSameVolumeBytes { get; }
    public bool SpaceReserved => false;

    public static LengthOnlyWindowsSpaceBudget Create(FastDownloadAdmission admission, TransferPlan observedInitialPlan,
        long destinationAllocationUnitBytes, long ledgerAllocationUnitBytes)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(observedInitialPlan);
        return new(admission, observedInitialPlan, destinationAllocationUnitBytes, ledgerAllocationUnitBytes);
    }

    /// <summary>
    /// Checks the supplied samples only. The owner must obtain them from the exact retained
    /// destination/ledger volumes and revalidate its live plan and lease before effects.
    /// </summary>
    public void RequireSufficient(LengthOnlyVolumeSpaceSample? destination, LengthOnlyVolumeSpaceSample? ledger,
        DateTimeOffset nowUtc)
    {
        if (nowUtc == default || nowUtc.Offset != TimeSpan.Zero)
            throw new DomainException("LENGTH_ONLY_SPACE_CLOCK_UNCONFIRMED");
        RequireSample(destination, DestinationAllocationUnitBytes, nowUtc);
        RequireSample(ledger, LedgerAllocationUnitBytes, nowUtc);
        if (destination!.VolumeIdentity == ledger!.VolumeIdentity)
        {
            // Equal labels are not proof that both observations identify one native volume.
            // Once the owner establishes that binding, both samples must cover the total.
            if (DestinationAllocationUnitBytes != LedgerAllocationUnitBytes)
                throw new DomainException("LENGTH_ONLY_SPACE_SAME_VOLUME_UNIT_CHANGED");
            if (destination.AvailableBytes < RequiredSameVolumeBytes || ledger.AvailableBytes < RequiredSameVolumeBytes)
                throw new DomainException("LENGTH_ONLY_SPACE_SHARED_VOLUME_INSUFFICIENT");
        }
        else if (destination.AvailableBytes < RequiredDestinationBytes || ledger.AvailableBytes < RequiredLedgerBytes)
            throw new DomainException("LENGTH_ONLY_SPACE_SEPARATE_VOLUME_INSUFFICIENT");
    }

    private static void RequireSample(LengthOnlyVolumeSpaceSample? sample, long expectedUnit, DateTimeOffset nowUtc)
    {
        if (sample is null || sample.VolumeIdentity is null || sample.AvailableBytes is null or < 0
            || sample.AllocationUnitBytes != expectedUnit || sample.ObservedUtc == default
            || sample.ObservedUtc.Offset != TimeSpan.Zero || sample.ObservedUtc > nowUtc
            || nowUtc - sample.ObservedUtc > MaximumSampleAge)
            throw new DomainException("LENGTH_ONLY_SPACE_SAMPLE_UNCONFIRMED");
    }

    private static void RequireUnit(long unit)
    {
        if (unit is < 512 or > 4 * 1024 * 1024 || (unit & (unit - 1)) != 0)
            throw new DomainException("LENGTH_ONLY_SPACE_ALLOCATION_UNIT_UNSUPPORTED");
    }

    private static long Round(long length, long unit) => length == 0 ? 0 : checked(((length - 1) / unit + 1) * unit);
}
