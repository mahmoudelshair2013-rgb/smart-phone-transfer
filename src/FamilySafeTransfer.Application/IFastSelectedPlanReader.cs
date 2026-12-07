using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>Pre-consent planning can read only names and file metadata, never payloads.</summary>
public interface IFastSelectedPlanReader : IAndroidSourceStampReader
{
    public ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath directory, CancellationToken token);
}
