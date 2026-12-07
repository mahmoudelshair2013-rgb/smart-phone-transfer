using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Win32.SafeHandles;

namespace FamilySafeTransfer.Storage;

/// <summary>Holds only the admitted destination directories. A name is never permission to
/// reuse a different directory, and a missing directory only permits relative create-new.</summary>
internal sealed class WindowsSelectedDestinationTree : IDisposable
{
    private const int MaximumNameCharacters = 512 * 1024;
    private static readonly EnumerationOptions ListOptions = new() { AttributesToSkip = 0, IgnoreInaccessible = false };
    private readonly TransferPlan _plan;
    private readonly WindowsAncestorReadLease _destination;
    private readonly WindowsHandleInformationReader _information = new();
    private readonly WindowsFileObjectId _rootIdentity;
    private readonly Dictionary<int, HeldDirectory> _held = [];
    private readonly Dictionary<int, WindowsFileObjectId> _reused = [];
    private readonly ILookup<string, int> _children;
    private readonly Dictionary<string, int> _directoryIndices;

    internal WindowsSelectedDestinationTree(TransferPlan plan, WindowsAncestorReadLease destination)
    {
        _plan = plan;
        _destination = destination;
        _rootIdentity = RequireDirectory(destination.ParentHandle, plan.Destination.Root);
        var indices = Enumerable.Range(0, plan.Entries.Count);
        DirectoryIndices = indices.Where(index => plan.Entries[index].Kind == TransferEntryKind.Directory)
            .OrderBy(index => Relative(index).Length).ToArray();
        _directoryIndices = DirectoryIndices.ToDictionary(Relative, StringComparer.Ordinal);
        _children = indices.ToLookup(index => Parent(Relative(index)), StringComparer.Ordinal);
    }

    internal IReadOnlyList<int> DirectoryIndices { get; }
    internal IReadOnlyDictionary<int, WindowsFileObjectId> Reused => _reused;
    internal sealed record NameObservation(HashSet<string> OccupiedKeys, Dictionary<int, string> OriginalOccupants);
    private sealed record HeldDirectory(SafeFileHandle Handle, WindowsFileObjectId Identity);

    internal NameObservation ObserveNames(bool captureDirectories, CancellationToken token)
    {
        int namesLeft = FastCopyNameReview.MaximumObservedNames, charactersLeft = MaximumNameCharacters;
        HashSet<string> keys = new(StringComparer.Ordinal);
        Dictionary<int, string> occupants = [];
        foreach (int parent in DirectoryIndices.Prepend(-1))
        {
            token.ThrowIfCancellationRequested();
            if (parent >= 0 && !_reused.ContainsKey(parent)) continue;
            var actual = ReadNames(parent, ref namesLeft, ref charactersLeft, token);
            foreach (string child in actual.Values)
                keys.Add(Key(Path.Combine(Relative(parent), child)));
            foreach (int index in _children[Relative(parent)])
            {
                string leaf = Path.GetFileName(Relative(index));
                bool present = actual.TryGetValue(Key(leaf), out string? exact);
                if (_plan.Entries[index].Kind == TransferEntryKind.File)
                {
                    if (present) occupants.Add(index, exact!);
                    continue;
                }
                if (present && exact != leaf) throw new IOException("FAST_SELECTED_WINDOWS_DIRECTORY_ALIAS_REFUSED");
                if (!captureDirectories)
                {
                    if (present != _reused.ContainsKey(index)) throw new IOException("FAST_SELECTED_WINDOWS_DIRECTORY_NAMES_CHANGED");
                    continue;
                }
                if (!present) continue;
                SafeFileHandle handle = WindowsNativePublication.HoldExistingTreeDirectory(GetHandle(parent), leaf);
                _reused.Add(index, Hold(index, handle));
            }
        }
        return new(keys, occupants);
    }

    internal WindowsFileObjectId RetainOrCreate(int index)
    {
        if (_reused.TryGetValue(index, out var existing))
        {
            RequireBoundIdentity(index);
            return existing;
        }
        string relative = Relative(index);
        string parent = Parent(relative);
        int owner = parent.Length == 0 ? -1 : _directoryIndices[parent];
        RequireBoundIdentity(owner);
        return Hold(index, WindowsNativePublication.CreateTreeDirectory(GetHandle(owner), Path.GetFileName(relative)));
    }

    internal void RequireHeldDirectories()
    {
        RequireBoundIdentity(-1);
        foreach (int index in _held.Keys) RequireBoundIdentity(index);
    }

    internal void RequireFinalNames(FastCopyNameApproval approval, IReadOnlyDictionary<int, string> originals, CancellationToken token)
    {
        int namesLeft = FastCopyNameReview.MaximumObservedNames + _plan.Entries.Count, charactersLeft = MaximumNameCharacters;
        foreach (int parent in DirectoryIndices.Prepend(-1))
        {
            token.ThrowIfCancellationRequested();
            var current = ReadNames(parent, ref namesLeft, ref charactersLeft, token);
            HashSet<string> expected = new(StringComparer.Ordinal);
            foreach (int index in _children[Relative(parent)])
            {
                if (approval.Decisions[index].FinalRelativePath is { } final) expected.Add(Path.GetFileName(final));
                if (originals.TryGetValue(index, out string? original)) expected.Add(original);
            }
            if (expected.Any(name => !current.TryGetValue(Key(name), out var exact) || exact != name)
                || parent >= 0 && !_reused.ContainsKey(parent) && current.Count != expected.Count)
                throw new IOException("FAST_SELECTED_WINDOWS_FINAL_NAMES_CHANGED");
        }
    }

    private Dictionary<string, string> ReadNames(int parent, ref int namesLeft, ref int charactersLeft, CancellationToken token)
    {
        RequireBoundIdentity(parent);
        Dictionary<string, string> names = new(StringComparer.Ordinal);
        string relative = Relative(parent);
        foreach (string path in Directory.EnumerateFileSystemEntries(ExactPath(parent), "*", ListOptions))
        {
            token.ThrowIfCancellationRequested();
            string leaf = Path.GetFileName(path);
            charactersLeft -= leaf.Length + relative.Length;
            if (--namesLeft < 0 || charactersLeft < 0) throw new IOException("FAST_SELECTED_WINDOWS_NAMES_LIMIT");
            if (!names.TryAdd(Key(leaf), leaf)) throw new IOException("FAST_SELECTED_WINDOWS_NAMES_AMBIGUOUS");
        }
        RequireBoundIdentity(parent);
        return names;
    }

    private WindowsFileObjectId Hold(int index, SafeFileHandle handle)
    {
        try
        {
            var identity = RequireDirectory(handle, ExactPath(index));
            if (identity.VolumeSerial != _rootIdentity.VolumeSerial || identity == _rootIdentity
                || _held.Values.Any(row => row.Identity == identity))
                throw new IOException("FAST_SELECTED_WINDOWS_DIRECTORY_OBJECT_REFUSED");
            _held.Add(index, new(handle, identity));
            return identity;
        }
        catch { handle.Dispose(); throw; }
    }

    private SafeFileHandle GetHandle(int index) => index < 0 ? _destination.ParentHandle : _held[index].Handle;

    private void RequireBoundIdentity(int index)
    {
        if (RequireDirectory(GetHandle(index), ExactPath(index)) != (index < 0 ? _rootIdentity : _held[index].Identity))
            throw new IOException("FAST_SELECTED_WINDOWS_DIRECTORY_OBJECT_CHANGED");
    }

    private WindowsFileObjectId RequireDirectory(SafeFileHandle handle, string exact)
    {
        var info = _information.Read(handle);
        const FileAttributes forbidden = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
        if (!info.Attributes.HasFlag(FileAttributes.Directory) || (info.Attributes & forbidden) != 0 || info.Identity is null)
            throw new IOException("FAST_SELECTED_WINDOWS_DIRECTORY_OBJECT_REFUSED");
        _destination.RequirePath(handle, exact);
        return info.Identity;
    }

    private string ExactPath(int index) => index < 0 ? _plan.Destination.Root : Path.Combine(_plan.Destination.Root, Relative(index));
    private string Relative(int index) => index < 0 ? "" : _plan.Entries[index].DestinationRelativePath.Value;
    private static string Parent(string relative) => Path.GetDirectoryName(relative) ?? "";
    internal static string Key(string name) => WindowsPathPolicy.ValidateRelativePath(name).ComparisonKey;

    public void Dispose()
    {
        foreach (var row in _held.Values.Reverse()) row.Handle.Dispose();
    }
}
