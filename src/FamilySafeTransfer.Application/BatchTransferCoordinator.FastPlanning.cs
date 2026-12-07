using System.Collections.ObjectModel;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>Point observation only. Matching metadata is never byte-equivalence, a retained handle, or replay authority.</summary>
public sealed record AndroidFileStamp
{
    public AndroidFileStamp(ulong device, ulong inode, long length, long modifiedUnixSeconds, long changedUnixSeconds)
    {
        if (device == 0 || inode == 0 || length < 0) throw new DomainException("Invalid Android file metadata.");
        Device = device;
        Inode = inode;
        Length = length;
        ModifiedUnixSeconds = modifiedUnixSeconds;
        ChangedUnixSeconds = changedUnixSeconds;
    }

    public ulong Device { get; }
    public ulong Inode { get; }
    public long Length { get; }
    public long ModifiedUnixSeconds { get; }
    public long ChangedUnixSeconds { get; }
}

public interface IAndroidSourceStampReader
{
    public ValueTask<AndroidFileStamp> ReadSourceStampAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath root, CanonicalAndroidPath file, CancellationToken cancellationToken);
}

/// <summary>Read-only size planning candidate; cannot be submitted to the strict coordinator or audit.</summary>
public sealed class FastDownloadPlanningSnapshot
{
    internal FastDownloadPlanningSnapshot(TransferPlan plan, Dictionary<string, AndroidFileStamp> stamps)
    { Plan = plan; SourceStamps = new ReadOnlyDictionary<string, AndroidFileStamp>(stamps); }

    public TransferPlan Plan { get; }
    public IReadOnlyDictionary<string, AndroidFileStamp> SourceStamps { get; }

#if FST_G4_JOURNAL_LAB
    private IAndroidTransport? _labSource;
    private int _used;

    internal void BindLabSource(IAndroidTransport source) => _labSource = source;

    public void ConsumeForExecutionLab(IFastDownloadExecutionSource source)
    {
        if (!ReferenceEquals(_labSource, source)) throw new DomainException("FAST_LAB_SOURCE_INSTANCE_CHANGED");
        if (Interlocked.Exchange(ref _used, 1) != 0) throw new DomainException("FAST_LAB_PLAN_ALREADY_CONSUMED");
    }

    internal FastDownloadPlanningSnapshot ReplaceBeforeExecutionLab(TransferPlan plan)
    {
        if (plan.JobId != Plan.JobId || _labSource is null)
            throw new DomainException("FAST_LAB_REMAPPING_NOT_BOUND");
        FastDownloadPlanningSnapshot replacement = new(plan, new(SourceStamps, StringComparer.Ordinal));
        replacement.BindLabSource(_labSource);
        // Only one mapping can execute. The pending job ID already binds source observations;
        // the replacement digest is approved in memory before the executor creates any ledger.
        if (Interlocked.Exchange(ref _used, 1) != 0) throw new DomainException("FAST_LAB_PLAN_ALREADY_CONSUMED");
        return replacement;
    }
#endif
}

public sealed partial class BatchTransferCoordinator
{
    private static readonly CapabilityProfile FastPlanningCapabilities = new(true, false, false, false, false,
        "size-only-download-planning-v1-no-execution");

    public async ValueTask<FastDownloadPlanningSnapshot> ObserveFastDownloadPlanAsync(DeviceIdentity device,
        CanonicalAndroidPath androidRoot, string windowsRoot, IReadOnlyList<AndroidDirectoryEntry> selection,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(androidRoot);
        ArgumentNullException.ThrowIfNull(selection);
        if (_transport is not IAndroidSourceStampReader reader) throw new DomainException("FAST_SOURCE_METADATA_UNAVAILABLE");
        var snapshot = await ObserveFastPlanCoreAsync(device, androidRoot, windowsRoot, selection, reader,
            _transport.InventoryAsync, MaximumEntries, token).ConfigureAwait(false);
#if FST_G4_JOURNAL_LAB
        snapshot.BindLabSource(_transport);
#endif
        return snapshot;
    }

    /// <summary>Inventory and metadata only, capped before dispatch to any selected child.</summary>
    public static async ValueTask<FastDownloadPlanningSnapshot> ObserveAdmittedFastDownloadPlanAsync(
        FastDownloadAdmission admission, IFastSelectedPlanReader reader, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(reader);
        var snapshot = await ObserveFastPlanCoreAsync(admission.Device, admission.SourceRoot, admission.WindowsRoot,
            admission.Selected, reader, reader.InventoryAsync, FastCopyNameReview.MaximumEntries, token).ConfigureAwait(false);
        admission.RequireObservedPlan(snapshot.Plan);
        return snapshot;
    }

    private static async ValueTask<FastDownloadPlanningSnapshot> ObserveFastPlanCoreAsync(DeviceIdentity device,
        CanonicalAndroidPath androidRoot, string windowsRoot, IReadOnlyList<AndroidDirectoryEntry> selection, IAndroidSourceStampReader reader,
        Func<JobId, DeviceIdentity, CanonicalAndroidPath, CancellationToken, ValueTask<IReadOnlyList<AndroidDirectoryEntry>>> inventory,
        int maximumEntries, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureLocalDirectory(windowsRoot, create: false);
        if (selection.Count > maximumEntries) throw new DomainException("FAST_SELECTION_LIMIT");

        JobId job = JobId.New();
        List<TransferEntry> entries = [];
        Dictionary<string, AndroidFileStamp> stamps = new(StringComparer.Ordinal);
        HashSet<string> sourcePaths = new(StringComparer.Ordinal);
        HashSet<string> destinationKeys = new(StringComparer.Ordinal);
        Queue<(AndroidDirectoryEntry Entry, string Relative)> pending = new();
        foreach (AndroidDirectoryEntry root in DeduplicateAndroid(selection))
        {
            token.ThrowIfCancellationRequested();
            if (root.Path.Canonical == androidRoot.Canonical || !androidRoot.Contains(root.Path))
                throw new DomainException("FAST_SOURCE_OUTSIDE_APPROVED_ROOT");
            pending.Enqueue((root, Basename(root.Path.Canonical)));
        }
        while (pending.TryDequeue(out var item))
        {
            token.ThrowIfCancellationRequested();
            if (entries.Count >= maximumEntries) throw new DomainException("FAST_INVENTORY_LIMIT");
            CanonicalAndroidPath path = item.Entry.Path;
            ValidatedRelativePath relative = WindowsPathPolicy.ValidateRelativePath(item.Relative);
            if (!sourcePaths.Add(path.Canonical) || !destinationKeys.Add(relative.ComparisonKey))
                throw new DomainException("FAST_INVENTORY_DUPLICATED_MAPPING");
            switch (item.Entry.Kind)
            {
                case AndroidDirectoryEntryKind.File:
                    AndroidFileStamp stamp = await reader.ReadSourceStampAsync(job, device, androidRoot, path, token).ConfigureAwait(false);
                    stamps.Add(path.Canonical, stamp);
                    entries.Add(new(path.Canonical, relative, TransferEntryKind.File, stamp.Length));
                    break;
                case AndroidDirectoryEntryKind.Directory:
                    entries.Add(new(path.Canonical, relative, TransferEntryKind.Directory, 0));
                    IReadOnlyList<AndroidDirectoryEntry> children = await inventory(job, device, path, token).ConfigureAwait(false);
                    if (children.Count > 100_000 || children.Count > maximumEntries - entries.Count - pending.Count)
                        throw new DomainException("FAST_INVENTORY_LIMIT");
                    foreach (AndroidDirectoryEntry child in children)
                    {
                        token.ThrowIfCancellationRequested();
                        string canonical = child.Path.Canonical;
                        if (canonical[..canonical.LastIndexOf('/')] != path.Canonical)
                            throw new InvalidDataException("FAST_INVENTORY_NON_CHILD");
                        pending.Enqueue((child, item.Relative + "/" + Basename(canonical)));
                    }
                    break;
                default: throw new DomainException("FAST_SOURCE_UNSUPPORTED_ENTRY");
            }
        }
        token.ThrowIfCancellationRequested();
        TransferPlan plan = TransferPlan.Create(job, TransferDirection.AndroidToWindows, OperationMode.Copy,
            VerificationPolicy.ExplicitSizeOnlyUnverified, Endpoint.ForAndroid(androidRoot, device), Endpoint.ForWindows(windowsRoot),
            FastPlanningCapabilities, entries);
        return new(plan, stamps);
    }
}
