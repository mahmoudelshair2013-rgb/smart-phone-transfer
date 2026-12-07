#if FST_FAST_COPY_UI_LAB
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Desktop;

/// <summary>Fixture-only, in-memory read port for the WinUI acceptance build.</summary>
internal sealed class SyntheticSelectedTree(CancellationToken revoked) : IFastDescriptorBatchSourceLab, IAndroidTransport,
    IAndroidSourceStampReader, IAndroidDestination
{
    internal static readonly DeviceIdentity Device = new("Synthetic-WinUI-Tree", "17", "Synthetic Tree");
    internal static ReadOnlySpan<byte> Bytes => [9, 65, 91];
    internal CanonicalAndroidPath Root { get; } = CanonicalAndroidPath.Parse("/storage/emulated/0/SmartPhoneTransfer-FastRead-" + Guid.NewGuid().ToString("N"));
    private FastDescriptorPlanningSnapshotLab? _bound;
    internal int Payloads { get; private set; }
    public CancellationToken Revoked => revoked;
    internal IReadOnlyList<AndroidDirectoryEntry> Selection => [Entry("Camera", AndroidDirectoryEntryKind.Directory), Entry("root.bin", AndroidDirectoryEntryKind.File)];

    internal void Bind(FastDescriptorPlanningSnapshotLab plan)
    {
        if (!Equals(plan.Admission.Device, Device) || plan.Admission.SourceRoot.Canonical != Root.Canonical
            || plan.Snapshot.Plan.Entries.Count != 5 || Interlocked.CompareExchange(ref _bound, plan, null) is not null)
            throw new DomainException("SYNTHETIC_TREE_UI_PLAN_REFUSED");
    }

    public ValueTask RequireCurrentAsync(FastDescriptorPlanningSnapshotLab approved, CancellationToken token)
    {
        Active(token);
        if (!ReferenceEquals(_bound, approved)) throw new DomainException("SYNTHETIC_TREE_UI_LEASE_REFUSED");
        return ValueTask.CompletedTask;
    }

    public ValueTask RequireLeaseAsync(FastDownloadAdmission admission, CancellationToken token)
    {
        Active(token);
        if (!ReferenceEquals(_bound?.Admission, admission)) throw new DomainException("SYNTHETIC_TREE_UI_LEASE_REFUSED");
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath directory, CancellationToken token)
    {
        RequireAddress(job, device, token);
        IReadOnlyList<AndroidDirectoryEntry> rows = directory.Canonical switch
        {
            var name when name == Root.Canonical => Selection,
            var name when name == PathFor("Camera") => [Entry("Camera/عينة", AndroidDirectoryEntryKind.Directory)],
            var name when name == PathFor("Camera/عينة") => [Entry("Camera/عينة/Empty", AndroidDirectoryEntryKind.Directory), Entry("Camera/عينة/clip.bin", AndroidDirectoryEntryKind.File)],
            var name when name == PathFor("Camera/عينة/Empty") => [],
            _ => throw new DomainException("SYNTHETIC_TREE_UI_DIRECTORY_REFUSED"),
        };
        return ValueTask.FromResult(rows);
    }

    public ValueTask<AndroidFileStamp> ReadSourceStampAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root, CanonicalAndroidPath file,
        CancellationToken token) => ReadStampAsync(job, device, root, file, token);

    public ValueTask<AndroidFileStamp> ReadStampAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath root, CanonicalAndroidPath file, CancellationToken token)
    {
        RequireAddress(job, device, token);
        var inode = file.Canonical == PathFor("root.bin") ? 7UL : file.Canonical == PathFor("Camera/عينة/clip.bin") ? 8UL : 0UL;
        if (inode == 0 || root.Canonical != Root.Canonical) throw new DomainException("SYNTHETIC_TREE_UI_FILE_REFUSED");
        return ValueTask.FromResult(new AndroidFileStamp(1, inode, Bytes.Length, 10, 11));
    }

    public async ValueTask<IFastDownloadPayload> OpenPayloadAsync(AndroidDownloadPayloadRequest request, CancellationToken token)
    {
        var bound = _bound ?? throw new DomainException("SYNTHETIC_TREE_UI_PLAN_REFUSED");
        var stamp = await ReadStampAsync(request.JobId, request.Device, request.Root, request.File, token);
        if (request.ExpectedLength != stamp.Length || !bound.Snapshot.SourceStamps.TryGetValue(request.File.Canonical, out var expected)
            || expected != stamp) throw new DomainException("SYNTHETIC_TREE_UI_PAYLOAD_NOT_BOUND");
        Payloads++;
        return new Payload();
    }

    private void RequireAddress(JobId job, DeviceIdentity device, CancellationToken token)
    {
        Active(token);
        if (job.Value == Guid.Empty || device != Device || _bound is { } scope && job != scope.Snapshot.Plan.JobId)
            throw new DomainException("SYNTHETIC_TREE_UI_SCOPE_REFUSED");
    }

    private void Active(CancellationToken token) { token.ThrowIfCancellationRequested(); revoked.ThrowIfCancellationRequested(); }
    private string PathFor(string relative) => Root.Canonical + "/" + relative;
    private AndroidDirectoryEntry Entry(string path, AndroidDirectoryEntryKind kind) => new(CanonicalAndroidPath.Parse(PathFor(path)), kind);
    public ValueTask<FileEvidence> ReadEvidenceAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) => throw ReadOnly();
    public ValueTask PullToOwnedStageAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, StageHandle stage, CancellationToken token) => throw ReadOnly();
    public ValueTask PushToOwnedStageAsync(JobId job, DeviceIdentity device, string path, StageHandle stage, CancellationToken token) => throw ReadOnly();
    public ValueTask PreflightAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, long size, AndroidPublicationPolicy policy, CancellationToken token) => throw ReadOnly();
    public ValueTask EnsureDirectoryAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) => throw ReadOnly();
    public ValueTask<StageHandle> CreateStageAsync(JobId job, DeviceIdentity device, CanonicalAndroidPath path, CancellationToken token) => throw ReadOnly();
    public ValueTask<CommitResult> PublishAsync(JobId job, DeviceIdentity device, StageHandle stage, CanonicalAndroidPath path, FileEvidence expected, CancellationToken token) => throw ReadOnly();

    private static InvalidOperationException ReadOnly() => new("SYNTHETIC_TREE_UI_IN_MEMORY_ONLY");
    private sealed class Payload : IFastDownloadPayload
    {
        public Stream Content { get; } = new MemoryStream(Bytes.ToArray(), writable: false);
        public ValueTask RequireCompleteAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; }
        public ValueTask DisposeAsync() => Content.DisposeAsync();
    }
}
#endif
