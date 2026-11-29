using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed partial class AndroidReconciliationProbe
{
    public async ValueTask<NativeProbeArtifactInspection> InspectAsync(NativeProbeArtifactTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target); cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset started = DateTimeOffset.UtcNow;
        Endpoint destination = target.Manifest.Plan.Destination;
        DeviceIdentity device = destination.Device ?? throw new DomainException("Native probe inspection needs its bound Android device.");
        try
        {
            // One bounded, complete parent listing for both exact names. Never hash/open a possible artifact's content.
            IReadOnlyList<AndroidDirectoryEntry> listing = await _transport.InventoryAsync(target.Manifest.Plan.JobId, device,
                CanonicalAndroidPath.Parse(destination.Root), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (listing is null || listing.Count is < 0 or > 100_000) throw new DomainException("Native probe inventory exceeds its transport bound.");
            int declaredCount = listing.Count;
            HashSet<string> unique = new(StringComparer.Ordinal);
            NativeProbeArtifactPresence source = NativeProbeArtifactPresence.Missing, final = NativeProbeArtifactPresence.Missing;
            foreach (AndroidDirectoryEntry entry in listing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry?.Path is null || unique.Count >= 100_000) throw new DomainException("Native probe inventory contains an invalid entry.");
                string path = entry.Path.Canonical;
                if (!Enum.IsDefined(entry.Kind) || path[..path.LastIndexOf('/')] != destination.Root || !unique.Add(path))
                    throw new DomainException("Native probe inventory is duplicated or escaped its exact parent.");
                NativeProbeArtifactPresence presence = entry.Kind switch
                {
                    AndroidDirectoryEntryKind.File => NativeProbeArtifactPresence.FileContentNotRead,
                    AndroidDirectoryEntryKind.Directory => NativeProbeArtifactPresence.Directory,
                    _ => NativeProbeArtifactPresence.Unsupported,
                };
                if (path == target.Paths[0]) source = presence;
                if (path == target.Paths[1]) final = presence;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (unique.Count != declaredCount || listing.Count != declaredCount) throw new DomainException("Native probe inventory coverage changed.");
            return NativeProbeArtifactInspection.Capture(target, source, final, NativeProbeInspectionIssue.None, started, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DomainException or InvalidOperationException)
        { return NativeProbeArtifactInspection.Unavailable(target, NativeProbeInspectionIssue.ReadFailed, started); }
    }
}
