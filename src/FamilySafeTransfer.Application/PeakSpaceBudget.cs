using System.Text;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>Conservative planning budget, not a reservation or a promise about arbitrary future storage growth.</summary>
public sealed class PeakSpaceBudget
{
    public const int CurrentSchemaVersion = 1;
    public const long MinimumReserveBytes = 64L * 1024 * 1024;
    private PeakSpaceBudget(TransferManifest manifest, long unit)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (unit is < 512 or > 4 * 1024 * 1024 || (unit & (unit - 1)) != 0) throw new DomainException("SPACE_ALLOCATION_UNIT_UNSUPPORTED");
        ManifestDigest = manifest.Digest; AllocationUnitBytes = unit;
        try
        {
            long payload = 0, pathBytes = 0;
            foreach (TransferEntry entry in manifest.Plan.Entries)
            {
                if (entry.Kind == TransferEntryKind.File) payload = checked(payload + Round(entry.Length, unit));
                pathBytes = checked(pathBytes + Encoding.UTF8.GetByteCount(entry.SourcePath) + Encoding.UTF8.GetByteCount(entry.DestinationRelativePath.Value));
            }
            PlannedAllocatedPayloadBytes = payload;
            // Budget every exclusive stage beside every final. Do not rely on successful release or reuse to save space.
            AdditionalRetainedStageBytes = manifest.Plan.Direction == TransferDirection.WindowsToAndroid
                && manifest.Plan.AndroidPublicationPolicy == AndroidPublicationPolicy.ExplicitExclusiveCreate ? payload : 0;
            DirectoryAndEntryAllowanceBytes = checked(manifest.Plan.Entries.Count * unit);
            SafetyReserveBytes = Math.Max(MinimumReserveBytes, checked(payload + AdditionalRetainedStageBytes) / 100);
            JournalAllowanceBytes = checked(MinimumReserveBytes + manifest.Plan.Entries.Count * 32768L + pathBytes * 16);
            // On Windows conservatively include local evidence too, even when the journal happens to be on another volume.
            RequiredDestinationBytes = checked(payload + AdditionalRetainedStageBytes + DirectoryAndEntryAllowanceBytes + SafetyReserveBytes
                + (manifest.Plan.Destination.Kind == EndpointKind.Windows ? JournalAllowanceBytes : 0));
        }
        catch (OverflowException) { throw new DomainException("SPACE_BUDGET_OVERFLOW"); }
        using JobAuditHash hash = new("SmartPhoneTransfer/PeakSpaceBudget/v1");
        hash.Add(ManifestDigest); hash.Add(unit); hash.Add(PlannedAllocatedPayloadBytes); hash.Add(AdditionalRetainedStageBytes);
        hash.Add(DirectoryAndEntryAllowanceBytes); hash.Add(SafetyReserveBytes); hash.Add(RequiredDestinationBytes); hash.Add(JournalAllowanceBytes); Digest = hash.Finish();
    }
    private static long Round(long length, long unit) => length == 0 ? 0 : checked(((length - 1) / unit + 1) * unit);
    public string ManifestDigest { get; }
    public long AllocationUnitBytes { get; }
    public long PlannedAllocatedPayloadBytes { get; }
    public long AdditionalRetainedStageBytes { get; }
    public long DirectoryAndEntryAllowanceBytes { get; }
    public long SafetyReserveBytes { get; }
    public long RequiredDestinationBytes { get; }
    public long JournalAllowanceBytes { get; }
    public string Digest { get; }
    public bool SpaceReserved => false;
    public static PeakSpaceBudget Create(TransferManifest manifest, long allocationUnitBytes) => new(manifest, allocationUnitBytes);
    public bool Fits(long availableBytes) => availableBytes >= 0 && availableBytes >= RequiredDestinationBytes;
}

public sealed record DestinationSpaceObservation(PeakSpaceBudget Budget, long AvailableBytes, DateTimeOffset ObservedUtc)
{
    public void RequireFor(TransferManifest manifest)
    {
        if (Budget is null || Budget.ManifestDigest != manifest.Digest || ObservedUtc.Offset != TimeSpan.Zero
            || ObservedUtc > DateTimeOffset.UtcNow || !Budget.Fits(AvailableBytes)) throw new DomainException("DESTINATION_PEAK_SPACE_NOT_CONFIRMED");
    }
}
