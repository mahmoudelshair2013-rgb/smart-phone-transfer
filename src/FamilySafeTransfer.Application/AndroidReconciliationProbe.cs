using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>No payload/write/helper capability is available through this dependency.</summary>
public sealed partial class AndroidReconciliationProbe(IReadOnlyAndroidTransport transport) : IReadOnlyReconciliationProbe, IReadOnlyNativeProbeArtifactInspector
{
    private readonly IReadOnlyAndroidTransport _transport = transport ?? throw new ArgumentNullException(nameof(transport));

    public async ValueTask<ReconciliationObservation> InspectAsync(ReconciliationTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        cancellationToken.ThrowIfCancellationRequested();
        if (target.Endpoint.Kind != EndpointKind.Android || target.Endpoint.Device is not { } device)
            throw new DomainException("Android inspection requires an exact bound device and mapping.");
        string root = target.Endpoint.Root;
        string relative = target.Path[(root.Length + 1)..];
        string[] segments = relative.Split('/');
        string parent = root;
        try
        {
            for (int index = 0; index < segments.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string expected = parent + '/' + segments[index];
                IReadOnlyList<AndroidDirectoryEntry> listing = await _transport.InventoryAsync(target.Manifest.Plan.JobId, device,
                    CanonicalAndroidPath.Parse(parent), cancellationToken).ConfigureAwait(false);
                if (listing.Count > 100_000) throw new DomainException("Reconciliation inventory exceeds the transport bound.");
                AndroidDirectoryEntry? found = null;
                HashSet<string> unique = new(StringComparer.Ordinal);
                foreach (AndroidDirectoryEntry entry in listing)
                {
                    string path = entry.Path.Canonical;
                    if (!Enum.IsDefined(entry.Kind) || path[..path.LastIndexOf('/')] != parent || !unique.Add(path))
                        throw new DomainException("Reconciliation inventory is duplicated or escaped its parent.");
                    if (path == expected) found = entry;
                }
                if (found is null) return ReconciliationObservation.Capture(target, ReconciliationObjectKind.Missing);
                if (found.Kind == AndroidDirectoryEntryKind.Unsupported || (index < segments.Length - 1 && found.Kind != AndroidDirectoryEntryKind.Directory))
                    return ReconciliationObservation.Capture(target, ReconciliationObjectKind.Unsupported);
                if (index == segments.Length - 1)
                {
                    if (found.Kind == AndroidDirectoryEntryKind.Directory) return ReconciliationObservation.Capture(target, ReconciliationObjectKind.Directory);
                    if (_transport is IAndroidDescriptorEvidenceReader descriptorReader)
                    {
                        ReconciliationObservation observed = await descriptorReader.ReadDescriptorEvidenceAsync(target, cancellationToken).ConfigureAwait(false);
                        if (observed.TargetDigest != target.Digest || observed.Kind != ReconciliationObjectKind.File
                            || observed.Identity?.State != FileObjectIdentityState.AndroidDescriptorBoundRead)
                            throw new DomainException("ANDROID_DESCRIPTOR_BINDING_MISMATCH");
                        return observed;
                    }
                    FileEvidence evidence = await _transport.ReadEvidenceAsync(target.Manifest.Plan.JobId, device,
                        CanonicalAndroidPath.Parse(target.Path), cancellationToken).ConfigureAwait(false);
                    return ReconciliationObservation.Capture(target, ReconciliationObjectKind.File, evidence);
                }
                parent = expected;
            }
            throw new DomainException("Empty reconciliation target.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or DomainException or InvalidOperationException)
        { return ReconciliationObservation.Capture(target, ReconciliationObjectKind.Unreadable); }
    }
}
