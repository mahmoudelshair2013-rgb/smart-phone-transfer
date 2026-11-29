using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed class ReadOnlyReconciliationService(IReadOnlyReconciliationJournal journal, IReadOnlyReconciliationProbe probe,
    IReadOnlySourceScopeInspector scopeInspector)
{
    private readonly IReadOnlyReconciliationJournal _journal = journal ?? throw new ArgumentNullException(nameof(journal));
    private readonly IReadOnlyReconciliationProbe _probe = probe ?? throw new ArgumentNullException(nameof(probe));
    private readonly IReadOnlySourceScopeInspector _scopeInspector = scopeInspector ?? throw new ArgumentNullException(nameof(scopeInspector));

    public ValueTask<ReadOnlyReconciliationReport> InspectAsync(TransferPlan expectedPlan, DeviceIdentity selectedDevice,
        CancellationToken cancellationToken) => InspectCoreAsync(expectedPlan, selectedDevice, null, null, cancellationToken);

    public ValueTask<ReadOnlyReconciliationReport> InspectAsync(TransferManifest expectedManifest, DeviceIdentity selectedDevice,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedManifest);
        return InspectCoreAsync(expectedManifest.Plan, selectedDevice, expectedManifest.Digest, null, cancellationToken);
    }

    internal ValueTask<ReadOnlyReconciliationReport> InspectReviewedAsync(TransferManifest expectedManifest,
        SavedManifestOrigin expectedOrigin, DeviceIdentity selectedDevice, CancellationToken cancellationToken) =>
        InspectCoreAsync(expectedManifest.Plan, selectedDevice, expectedManifest.Digest, expectedOrigin, cancellationToken);

    private async ValueTask<ReadOnlyReconciliationReport> InspectCoreAsync(TransferPlan expectedPlan, DeviceIdentity selectedDevice,
        string? expectedManifestDigest, SavedManifestOrigin? expectedOrigin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expectedPlan); ArgumentNullException.ThrowIfNull(selectedDevice);
        cancellationToken.ThrowIfCancellationRequested();
        DeviceIdentity? boundDevice = expectedPlan.Source.Device ?? expectedPlan.Destination.Device;
        if (selectedDevice != boundDevice) throw new DomainException("Reconciliation requires the exact approved device/session identity.");
        DateTimeOffset started = DateTimeOffset.UtcNow;
        ReconciliationSnapshot before = await ReadBoundSnapshotAsync(expectedPlan, expectedManifestDigest, expectedOrigin, cancellationToken).ConfigureAwait(false);
        if (before.Manifest is not { } manifest) return new(before, null, [], started, null, null, null);
        NativeProbeArtifactInspection? nativeArtifacts = await ObserveNativeProbeArtifactsAsync(before, manifest, cancellationToken).ConfigureAwait(false);
        SourceScopeInspection scopeBefore = await ObserveScopeAsync(manifest, cancellationToken).ConfigureAwait(false);
        Dictionary<int, ReconciliationFileLedger> files = before.Files.ToDictionary(static file => file.EntryIndex);
        List<ReconciledEntry> entries = [];
        for (int index = 0; index < manifest.Plan.Entries.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            files.TryGetValue(index, out ReconciliationFileLedger? ledger);
            ReconciledObject source = await ObserveAsync(ReconciliationTarget.Create(manifest, index, ReconciliationRole.Source), cancellationToken).ConfigureAwait(false);
            ReconciledObject final = await ObserveAsync(ReconciliationTarget.Create(manifest, index, ReconciliationRole.Final), cancellationToken).ConfigureAwait(false);
            ReconciledObject? stage = ledger?.Creation is { } creation
                ? await ObserveAsync(ReconciliationTarget.Create(manifest, index, ReconciliationRole.Stage, creation), cancellationToken).ConfigureAwait(false) : null;
            bool finalFile = final.Observation.Kind == ReconciliationObjectKind.File;
            entries.Add(new(manifest.Plan.Entries[index].DestinationRelativePath.ComparisonKey, manifest.Plan.Entries[index].Kind, source, final, stage,
                ledger?.Checkpoint?.State, ledger?.PendingIntent is not null, ledger?.Creation?.State, ledger?.Publication?.Result?.Outcome,
                ledger?.Publication is not null && ledger.Publication.Result is null,
                ledger?.Publication is not null && ledger.Publication.Readback is null,
                stage?.Observation.Kind == ReconciliationObjectKind.File && finalFile,
                finalFile && ledger?.Publication?.Result?.Outcome != CommitOutcome.Published));
        }
        SourceScopeInspection scopeAfter = await ObserveScopeAsync(manifest, cancellationToken).ConfigureAwait(false);
        ReconciliationSnapshot after = await ReadBoundSnapshotAsync(expectedPlan, expectedManifestDigest, expectedOrigin, cancellationToken).ConfigureAwait(false);
        return new(before, after, entries, started, scopeBefore, scopeAfter, nativeArtifacts);
    }

    private async ValueTask<NativeProbeArtifactInspection?> ObserveNativeProbeArtifactsAsync(ReconciliationSnapshot snapshot,
        TransferManifest manifest, CancellationToken token)
    {
        JobActionObservation? action = snapshot.Actions?.Actions.SingleOrDefault(static row => row.Kind == JobActionKind.NamedProbePreflight);
        if (action is null) return null; // No invented names or absence/complete claim from a legacy aggregate action.
        NativeProbeArtifactTarget target = NativeProbeArtifactTarget.ForInspection(manifest, action);
        AuthorizationDecision decision = TransferAuthorityPolicy.Authorize(new(manifest.Plan.JobId, manifest.Plan.Direction,
            OperationMode.VerifyOnly, TransferOperation.ReadDestinationEvidence, EndpointKind.Android, false, true));
        if (!decision.Allowed) throw new DomainException("Native probe inspection is outside immutable read authority.");
        DateTimeOffset started = DateTimeOffset.UtcNow;
        NativeProbeArtifactInspection observed;
        try
        {
            observed = _probe is IReadOnlyNativeProbeArtifactInspector inspector
                ? await inspector.InspectAsync(target, token).ConfigureAwait(false)
                : NativeProbeArtifactInspection.Unavailable(target, NativeProbeInspectionIssue.CapabilityUnavailable, started);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DomainException or InvalidOperationException)
        { observed = NativeProbeArtifactInspection.Unavailable(target, NativeProbeInspectionIssue.ReadFailed, started); }
        if (observed.TargetDigest != target.Digest) throw new TransferJournalException("RECONCILIATION_NATIVE_PROBE_BINDING_MISMATCH");
        return observed;
    }

    private async ValueTask<SourceScopeInspection> ObserveScopeAsync(TransferManifest manifest, CancellationToken token)
    {
        SourceScopeInspection observation;
        try { observation = await _scopeInspector.InspectAsync(manifest, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DomainException or InvalidOperationException)
        { observation = SourceScopeInspection.Capture(manifest, [], false, SourceScopeIssue.ReadFailed); }
        if (observation.ManifestDigest != manifest.Digest || observation.ExpectedScopeDigest != new JobAuditDefinition(manifest).ExpectedScopeDigest)
            throw new TransferJournalException("RECONCILIATION_SCOPE_BINDING_MISMATCH");
        return observation;
    }

    private async ValueTask<ReconciliationSnapshot> ReadBoundSnapshotAsync(TransferPlan expected, string? expectedManifestDigest,
        SavedManifestOrigin? expectedOrigin, CancellationToken token)
    {
        ReconciliationSnapshot snapshot = await _journal.ReadReconciliationSnapshotAsync(expected, token).ConfigureAwait(false);
        if (snapshot.Plan.JobId != expected.JobId || snapshot.Plan.Digest != expected.Digest
            || snapshot.Plan.Source != expected.Source || snapshot.Plan.Destination != expected.Destination
            || snapshot.Plan.Direction != expected.Direction || snapshot.Plan.Mode != expected.Mode
            || snapshot.Plan.VerificationPolicy != expected.VerificationPolicy || snapshot.Plan.Capabilities != expected.Capabilities
            || snapshot.Plan.AndroidPublicationPolicy != expected.AndroidPublicationPolicy
            || expectedManifestDigest is not null && snapshot.Manifest?.Digest != expectedManifestDigest)
            throw new TransferJournalException("RECONCILIATION_SNAPSHOT_BINDING_MISMATCH");
        if (expectedOrigin.HasValue && snapshot.ManifestOrigin != expectedOrigin.Value)
            throw new TransferJournalException("RECONCILIATION_MANIFEST_ORIGIN_CHANGED");
        return snapshot;
    }

    private async ValueTask<ReconciledObject> ObserveAsync(ReconciliationTarget target, CancellationToken token)
    {
        TransferOperation operation = target.Role == ReconciliationRole.Source ? TransferOperation.ReadSource : TransferOperation.ReadDestinationEvidence;
        AuthorizationDecision decision = TransferAuthorityPolicy.Authorize(new(target.Manifest.Plan.JobId, target.Manifest.Plan.Direction,
            OperationMode.VerifyOnly, operation, target.Endpoint.Kind, false, true));
        if (!decision.Allowed) throw new DomainException("Reconciliation read is outside the immutable authority.");
        ReconciliationObservation observation;
        try { observation = await _probe.InspectAsync(target, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DomainException or InvalidOperationException)
        { observation = ReconciliationObservation.Capture(target, ReconciliationObjectKind.Unreadable); }
        if (observation.TargetDigest != target.Digest) throw new TransferJournalException("RECONCILIATION_OBJECT_BINDING_MISMATCH");
        ReconciledContentState state = observation.Kind switch
        {
            ReconciliationObjectKind.Missing => ReconciledContentState.Missing,
            ReconciliationObjectKind.Unsupported => ReconciledContentState.Unsupported,
            ReconciliationObjectKind.Unreadable => ReconciledContentState.Unreadable,
            ReconciliationObjectKind.Directory => target.ExpectedKind == TransferEntryKind.Directory ? ReconciledContentState.DirectoryPresent : ReconciledContentState.WrongType,
            ReconciliationObjectKind.File => target.ExpectedKind != TransferEntryKind.File ? ReconciledContentState.WrongType
                : PublicationEvidence.Matches(target.Manifest.SourceEvidence[target.Manifest.Plan.Entries[target.EntryIndex].SourcePath], observation.File!)
                    ? ReconciledContentState.MatchesAnchor : ReconciledContentState.DiffersFromAnchor,
            _ => throw new DomainException("Unknown reconciliation object kind."),
        };
        return new(target.Path, target.Role, observation, state);
    }
}

public sealed class ReconciliationProbeRouter(IReadOnlyReconciliationProbe windows, IReadOnlyReconciliationProbe android) : IReadOnlyReconciliationProbe, IReadOnlyNativeProbeArtifactInspector
{
    private readonly IReadOnlyReconciliationProbe _windows = windows ?? throw new ArgumentNullException(nameof(windows));
    private readonly IReadOnlyReconciliationProbe _android = android ?? throw new ArgumentNullException(nameof(android));
    public ValueTask<ReconciliationObservation> InspectAsync(ReconciliationTarget target, CancellationToken cancellationToken) => target.Endpoint.Kind switch
    {
        EndpointKind.Windows => _windows.InspectAsync(target, cancellationToken),
        EndpointKind.Android => _android.InspectAsync(target, cancellationToken),
        _ => throw new DomainException("Unknown reconciliation endpoint."),
    };
    public ValueTask<NativeProbeArtifactInspection> InspectAsync(NativeProbeArtifactTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target); cancellationToken.ThrowIfCancellationRequested();
        return _android is IReadOnlyNativeProbeArtifactInspector inspector ? inspector.InspectAsync(target, cancellationToken)
            : ValueTask.FromResult(NativeProbeArtifactInspection.Unavailable(target, NativeProbeInspectionIssue.CapabilityUnavailable, DateTimeOffset.UtcNow));
    }
}
