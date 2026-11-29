#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

/// <summary>Point-in-time metadata, not file-content verification or Android write permission.</summary>
internal sealed record WindowsFastUploadStamp(WindowsFileObjectId Identity, long Length, long LastWriteUtcTicks,
    IReadOnlyList<WindowsDirectoryAnchor> Parents)
{
    internal bool Matches(WindowsFastUploadStamp other) => Identity == other.Identity && Length == other.Length
        && LastWriteUtcTicks == other.LastWriteUtcTicks && Parents.SequenceEqual(other.Parents);
}

/// <summary>Non-executable Windows-to-Android draft. A fresh inspection can only observe the exact mapped Windows file.</summary>
internal sealed class WindowsFastUploadPlanLab
{
    private const int MaximumExplicitFiles = 4096;
    private readonly IReadOnlyDictionary<string, WindowsFastUploadStamp> _stamps;
    private int _executed;
    private static readonly CapabilityProfile SourceOnly = new(true, false, false, false, false, "fast-upload-windows-source-only-lab-v1");

    private WindowsFastUploadPlanLab(TransferPlan plan, Dictionary<string, WindowsFastUploadStamp> stamps)
    { Plan = plan; _stamps = new System.Collections.ObjectModel.ReadOnlyDictionary<string, WindowsFastUploadStamp>(stamps); }

    internal TransferPlan Plan { get; }

    internal static WindowsFastUploadPlanLab Prepare(string windowsRoot, CanonicalAndroidPath androidRoot, DeviceIdentity device,
        IReadOnlyList<string> explicitRelativeFiles, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(androidRoot);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(explicitRelativeFiles);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Fast upload planning requires Windows NTFS.");
        if (explicitRelativeFiles.Count is 0 or > MaximumExplicitFiles) throw new DomainException("FAST_UPLOAD_SELECTION_LIMIT");
        if (!Path.IsPathFullyQualified(windowsRoot) || windowsRoot.StartsWith("\\\\", StringComparison.Ordinal))
            throw new DomainException("FAST_UPLOAD_LOCAL_ROOT_REQUIRED");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(windowsRoot));
        string volume = Path.GetPathRoot(root)!;
        if (root == volume || volume.Length != 3) throw new DomainException("FAST_UPLOAD_DEDICATED_ROOT_REQUIRED");
        _ = WindowsPathPolicy.ValidateRelativePath(root[volume.Length..]);
        DriveInfo drive = new(volume);
        if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new DomainException("FAST_UPLOAD_FIXED_NTFS_REQUIRED");

        List<TransferEntry> entries = [];
        Dictionary<string, WindowsFastUploadStamp> stamps = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> names = new(StringComparer.Ordinal);
        using SafeFileHandle rootHandle = WindowsReadPathNative.OpenExisting(root, directory: true);
        WindowsFileObjectId rootId = WindowsFastDownloadNativeLab.RequireIdentity(rootHandle, root, directory: true);
        foreach (string name in explicitRelativeFiles)
        {
            token.ThrowIfCancellationRequested();
            ValidatedRelativePath relative = WindowsPathPolicy.ValidateRelativePath(name);
            if (!names.Add(relative.ComparisonKey)) throw new DomainException("FAST_UPLOAD_DUPLICATE_MAPPING");
            string file = WindowsCommitPathPolicy.ValidateFinalPath(Path.Combine(root, relative.Value));
            if (!file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new DomainException("FAST_UPLOAD_SOURCE_ESCAPED_ROOT");
            CanonicalAndroidPath final = CanonicalAndroidPath.Parse(androidRoot.Canonical.TrimEnd('/') + "/" + relative.Value.Replace('\\', '/'));
            if (final.Canonical == androidRoot.Canonical || !androidRoot.Contains(final)) throw new DomainException("FAST_UPLOAD_ANDROID_MAPPING_OUTSIDE_ROOT");

            using var held = ExactFileLease.Open(file);
            WindowsFastUploadStamp stamp = held.Observe(token);
            if (!stamp.Parents.Any(anchor => string.Equals(anchor.Path, root, StringComparison.OrdinalIgnoreCase)
                && anchor.FileId == rootId.FileIdHex && anchor.VolumeId == rootId.VolumeHex))
                throw new IOException("FAST_UPLOAD_ROOT_NOT_BOUND");
            stamps.Add(file, stamp);
            entries.Add(new(file, relative, TransferEntryKind.File, stamp.Length));
        }
        token.ThrowIfCancellationRequested();
        var plan = TransferPlan.Create(JobId.New(), TransferDirection.WindowsToAndroid, OperationMode.Copy, VerificationPolicy.ExplicitSizeOnlyUnverified,
            Endpoint.ForWindows(root), Endpoint.ForAndroid(androidRoot, device), SourceOnly, entries, AndroidPublicationPolicy.AtomicNoReplace);
        return new(plan, stamps);
    }

    internal WindowsFastUploadStamp RecheckSource(int entryIndex, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if ((uint)entryIndex >= (uint)Plan.Entries.Count) throw new DomainException("FAST_UPLOAD_UNAPPROVED_ENTRY");
        string path = Plan.Entries[entryIndex].SourcePath;
        using var held = ExactFileLease.Open(path);
        WindowsFastUploadStamp current = held.Observe(token);
        if (!_stamps[path].Matches(current)) throw new IOException("FAST_UPLOAD_SOURCE_METADATA_CHANGED");
        return current;
    }

    internal void ConsumeForSimulation()
    {
        if (Interlocked.Exchange(ref _executed, 1) != 0) throw new DomainException("FAST_UPLOAD_DRAFT_ALREADY_CONSUMED");
    }

    internal BoundSource OpenBoundSource(int entryIndex, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if ((uint)entryIndex >= (uint)Plan.Entries.Count) throw new DomainException("FAST_UPLOAD_UNAPPROVED_ENTRY");
        string path = Plan.Entries[entryIndex].SourcePath;
        ExactFileLease file = ExactFileLease.Open(path);
        try
        {
            var bound = new BoundSource(file, _stamps[path]);
            bound.ConfirmUnchanged(token);
            return bound;
        }
        catch { file.Dispose(); throw; }
    }

    internal sealed class BoundSource(ExactFileLease lease, WindowsFastUploadStamp expected) : IDisposable
    {
        internal ValueTask<int> ReadAsync(Memory<byte> buffer, long offset, CancellationToken token) => lease.ReadAsync(buffer, offset, token);
        internal void ConfirmUnchanged(CancellationToken token)
        {
            if (!expected.Matches(lease.Observe(token))) throw new IOException("FAST_UPLOAD_SOURCE_METADATA_CHANGED");
        }
        public void Dispose() => lease.Dispose();
    }

    internal sealed class ExactFileLease(string path, WindowsAncestorReadLease parents, SafeFileHandle file) : IDisposable
    {
        internal static ExactFileLease Open(string path)
        {
            var parents = WindowsAncestorReadLease.OpenExactUploadParentsLab(path);
            try { return new(path, parents, WindowsReadPathNative.OpenExisting(path, directory: false)); }
            catch { parents.Dispose(); throw; }
        }

        internal WindowsFastUploadStamp Observe(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<WindowsDirectoryAnchor> before = parents.ValidateAndCapture();
            WindowsFileObjectId id = WindowsFastDownloadNativeLab.RequireIdentity(file, path, directory: false);
            long length = RandomAccess.GetLength(file);
            long lastWrite = File.GetLastWriteTimeUtc(file).Ticks;
            if (WindowsFastDownloadNativeLab.RequireIdentity(file, path, directory: false) != id
                || RandomAccess.GetLength(file) != length || File.GetLastWriteTimeUtc(file).Ticks != lastWrite
                || !before.SequenceEqual(parents.ValidateAndCapture()))
                throw new IOException("FAST_UPLOAD_READ_WINDOW_CHANGED");
            token.ThrowIfCancellationRequested();
            return new(id, length, lastWrite, before);
        }

        internal ValueTask<int> ReadAsync(Memory<byte> buffer, long offset, CancellationToken token) => RandomAccess.ReadAsync(file, buffer, offset, token);

        public void Dispose() { try { file.Dispose(); } finally { parents.Dispose(); } }
    }
}
#endif
