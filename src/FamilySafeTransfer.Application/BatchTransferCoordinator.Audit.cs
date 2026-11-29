using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed partial class BatchTransferCoordinator
{
    private async ValueTask<JobAuditReport> AuditAsync(BatchTransferPlan batch, JobAuditRequest request, DeviceIdentity device,
        List<BatchTransferItemResult> results, IProgress<BatchTransferProgress>? progress, BatchReportBuilder report,
        bool hadPipelineFailures, CancellationToken token)
    {
        TransferPlan plan = batch.Plan;
        bool download = plan.Direction == TransferDirection.AndroidToWindows;
        List<JobAuditEntry> observations = [];
        Dictionary<string, IReadOnlyDictionary<string, AndroidDirectoryEntry>> listings = new(StringComparer.Ordinal);
        for (int index = 0; index < plan.Entries.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            TransferEntry entry = plan.Entries[index];
            string final = download ? WindowsPath(plan.Destination.Root, entry.DestinationRelativePath.Value)
                : AndroidPath(plan.Destination.Root, entry.DestinationRelativePath.Value).Canonical;
            JobAuditEntry observation;
            try
            {
                if (entry.Kind == TransferEntryKind.Directory)
                {
                    if (download)
                    {
                        _ = await _transport.InventoryAsync(plan.JobId, device, CanonicalAndroidPath.Parse(entry.SourcePath), token).ConfigureAwait(false);
                        EnsureLocalDirectory(final, create: false);
                    }
                    else
                    {
                        EnsureLocalDirectory(entry.SourcePath, create: false);
                        _ = await _transport.InventoryAsync(plan.JobId, device, CanonicalAndroidPath.Parse(final), token).ConfigureAwait(false);
                    }
                    observation = JobAuditEntry.ObserveDirectory(request, index);
                }
                else
                {
                    FileEvidence source = await SourceEvidence(plan, device, entry, token).ConfigureAwait(false);
                    report.ObserveHash(source, source: true);
                    FileEvidence? destination = await ExistingEvidence(plan, device, final, token, listings).ConfigureAwait(false);
                    report.ObserveHash(destination, source: false);
                    observation = JobAuditEntry.ObserveFile(request, index, source, destination);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or DomainException)
            { observation = JobAuditEntry.ReadFailed(request, index); }
            observations.Add(observation);
            if (observation.Status != JobAuditEntryStatus.Matched)
            {
                TransferItemState state = observation.Status == JobAuditEntryStatus.SourceChanged ? TransferItemState.SourceChanged
                    : observation.Status == JobAuditEntryStatus.ReadFailed ? TransferItemState.Failed : TransferItemState.DestinationChanged;
                results.Add(new(entry.SourcePath, final, state, observation.Status == JobAuditEntryStatus.ReadFailed
                    ? "FINAL_AUDIT_READ_FAILED" : "FINAL_AUDIT_CONTENT_MISMATCH"));
            }
            progress?.Report(new("FinalAudit", index + 1, plan.Entries.Count,
                entry.SourcePath, (index + 1) / (double)plan.Entries.Count * 100d));
        }
        progress?.Report(new("AuditScope", 0, plan.Entries.Count, plan.Source.Root, null));
        JobAuditScope scope = await ObserveSourceScopeAsync(request, device, report, token).ConfigureAwait(false);
        if (!scope.Exact)
            results.Add(new(plan.Source.Root, plan.Destination.Root, TransferItemState.SourceChanged, "SOURCE_SCOPE_ADDED_REMOVED_OR_RENAMED"));
        return JobAuditReport.Create(request, observations, scope, hadPipelineFailures);
    }

    private async ValueTask<JobAuditScope> ObserveSourceScopeAsync(JobAuditRequest request, DeviceIdentity device,
        BatchReportBuilder report, CancellationToken token)
    {
        JobAuditDefinition definition = request.Definition;
        TransferPlan plan = definition.Manifest.Plan;
        bool android = plan.Source.Kind == EndpointKind.Android;
        List<AuditSourceEntry> observed = [];
        HashSet<string> identities = new(StringComparer.Ordinal);
        Queue<(AuditSourceEntry Entry, bool Traverse)> pending = new();
        Dictionary<string, IReadOnlyDictionary<string, AndroidDirectoryEntry>> rootListings = new(StringComparer.Ordinal);
        HashSet<string> selectedRoots = android ? definition.Roots.Select(static entry => entry.Path).ToHashSet(StringComparer.Ordinal) : [];
        try
        {
            foreach (AuditSourceEntry root in definition.Roots)
            {
                token.ThrowIfCancellationRequested();
                definition.EnsureSelectedPath(root.Path);
                if (android)
                {
                    string parent = root.Path[..root.Path.LastIndexOf('/')];
                    if (!rootListings.TryGetValue(parent, out IReadOnlyDictionary<string, AndroidDirectoryEntry>? children))
                    {
                        Dictionary<string, AndroidDirectoryEntry> unique = new(StringComparer.Ordinal);
                        foreach (AndroidDirectoryEntry child in await _transport.InventoryAsync(plan.JobId, device,
                            CanonicalAndroidPath.Parse(parent), token).ConfigureAwait(false))
                            if (selectedRoots.Contains(child.Path.Canonical) && !unique.TryAdd(child.Path.Canonical, child))
                                throw new DomainException("Source root listing is duplicated.");
                        children = unique;
                        rootListings.Add(parent, children);
                    }
                    children.TryGetValue(root.Path, out AndroidDirectoryEntry? found);
                    if (found is not null)
                        pending.Enqueue((new(found.Path.Canonical, SourceKind(found.Kind)), root.Kind == AuditSourceKind.Directory));
                }
                else
                    pending.Enqueue((new(root.Path, SourceKind(File.GetAttributes(root.Path))), root.Kind == AuditSourceKind.Directory));
            }
            while (pending.TryDequeue(out var current))
            {
                token.ThrowIfCancellationRequested();
                AuditSourceEntry entry = current.Entry;
                definition.EnsureSelectedPath(entry.Path);
                if (observed.Count >= MaximumEntries || !identities.Add(definition.SourceKey(entry.Path)))
                    throw new DomainException("Scope inventory is duplicated or exceeds the supported bound.");
                observed.Add(entry);
                if (!current.Traverse || entry.Kind != AuditSourceKind.Directory) continue;
                if (android)
                {
                    foreach (AndroidDirectoryEntry child in await _transport.InventoryAsync(plan.JobId, device,
                        CanonicalAndroidPath.Parse(entry.Path), token).ConfigureAwait(false))
                    {
                        string path = child.Path.Canonical;
                        definition.EnsureSelectedPath(path);
                        if (path[..path.LastIndexOf('/')] != entry.Path || observed.Count + pending.Count >= MaximumEntries)
                            throw new DomainException("Scope child escaped its parent or resource budget.");
                        pending.Enqueue((new(path, SourceKind(child.Kind)), true));
                    }
                }
                else
                {
                    EnsureLocalDirectory(entry.Path, create: false);
                    foreach (string child in Directory.EnumerateFileSystemEntries(entry.Path))
                    {
                        definition.EnsureSelectedPath(child);
                        if (observed.Count + pending.Count >= MaximumEntries) throw new DomainException("Scope exceeds its resource budget.");
                        pending.Enqueue((new(child, SourceKind(File.GetAttributes(child))), true));
                    }
                }
            }
            return Capture(complete: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or DomainException)
        { return Capture(complete: false); }
        JobAuditScope Capture(bool complete)
        {
            JobAuditScope scope = JobAuditScope.Capture(request, observed, complete, complete ? "AUDIT_SCOPE_OBSERVED" : "AUDIT_SCOPE_INCOMPLETE");
            if (!scope.Exact)
            {
                // Same observed names and types; never re-enumerate or change the audit verdict for presentation.
                SourceScopeIssue issue = !complete ? SourceScopeIssue.ReadFailed : scope.Unsupported > 0
                    ? SourceScopeIssue.UnsupportedHierarchy : SourceScopeIssue.None;
                try { report.ObserveScopeDetails(SourceScopeInspection.Capture(definition.Manifest, observed, issue == SourceScopeIssue.None, issue)); }
                catch (DomainException) { /* The durable scope summary still records uncertainty if detail exceeds its bounds. */ }
            }
            return scope;
        }
    }

    private static AuditSourceKind SourceKind(AndroidDirectoryEntryKind kind) => kind switch
    {
        AndroidDirectoryEntryKind.File => AuditSourceKind.File,
        AndroidDirectoryEntryKind.Directory => AuditSourceKind.Directory,
        AndroidDirectoryEntryKind.Unsupported => AuditSourceKind.Unsupported,
        _ => throw new DomainException("Unknown source-scope entry kind."),
    };

    private static AuditSourceKind SourceKind(FileAttributes attributes) =>
        (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0 ? AuditSourceKind.Unsupported
        : attributes.HasFlag(FileAttributes.Directory) ? AuditSourceKind.Directory : AuditSourceKind.File;
}
