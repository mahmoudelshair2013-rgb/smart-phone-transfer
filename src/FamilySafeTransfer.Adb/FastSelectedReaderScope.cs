using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Builds only opaque path arguments for the read-only candidate. Does not open a socket,
/// release a command, install a reader, or establish that a particular USB lease is authorized.</summary>
internal sealed class FastSelectedReaderScope
{
    internal const int MaximumPathBytes = 1024;
    private const int MaximumDirectoryDepth = 15;
    private const string SharedStorage = "/storage/emulated/0";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly FastDownloadAdmission _admission;
    private readonly FastDownloadPlanningSnapshot _initial;
    private readonly Func<Guid?> _currentGeneration;
    private readonly CancellationToken _revoked;
    private readonly string _rootHex;
    private readonly Dictionary<string, string> _dirs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileRow> _files = new(StringComparer.Ordinal);

    private FastSelectedReaderScope(FastDownloadAdmission admission, FastDownloadPlanningSnapshot initial,
        Func<Guid?> currentGeneration, CancellationToken revoked)
    {
        _admission = admission;
        _initial = initial;
        _currentGeneration = currentGeneration;
        _revoked = revoked;
        _rootHex = Encode(admission.SourceRoot.Canonical, directory: true);
        _dirs.Add(admission.SourceRoot.Canonical, _rootHex);
        for (int index = 0; index < initial.Plan.Entries.Count; index++)
        {
            var entry = initial.Plan.Entries[index];
            bool isDirectory = entry.Kind == TransferEntryKind.Directory;
            string encoded = Encode(entry.SourcePath, isDirectory);
            if (isDirectory) _dirs.Add(entry.SourcePath, encoded);
            else
            {
                if (!initial.SourceStamps.TryGetValue(entry.SourcePath, out AndroidFileStamp? stamp) || stamp.Length != entry.Length)
                    throw Refused("FAST_SELECTED_READER_STAMP_NOT_BOUND");
                _files.Add(entry.SourcePath, new(index, entry.Length, encoded));
            }
        }
        if (initial.SourceStamps.Count != _files.Count) throw Refused("FAST_SELECTED_READER_STAMP_NOT_BOUND");
    }

    internal static FastSelectedReaderScope Bind(FastDownloadAdmission admission, FastDownloadPlanningSnapshot initial,
        Func<Guid?> currentGeneration, CancellationToken revoked, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(initial);
        ArgumentNullException.ThrowIfNull(currentGeneration);
        token.ThrowIfCancellationRequested();
        revoked.ThrowIfCancellationRequested();
        admission.RequireObservedPlan(initial.Plan);
        if (initial.Plan.Entries.Count > FastCopyNameReview.MaximumEntries) throw Refused("FAST_SELECTED_READER_ENTRY_LIMIT");
        var scope = new FastSelectedReaderScope(admission, initial, currentGeneration, revoked);
        scope.RequireCurrent(initial.Plan.JobId, admission.Device, token);
        return scope;
    }

    internal FastSelectedReaderAddress Directory(JobId job, DeviceIdentity device, CanonicalAndroidPath directory, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(directory);
        RequireCurrent(job, device, token);
        if (!_dirs.TryGetValue(directory.Canonical, out string? encoded)) throw Refused("FAST_SELECTED_READER_DIRECTORY_NOT_BOUND");
        return new(_rootHex, encoded);
    }

    internal FastSelectedReaderAddress ObserveFile(AndroidDownloadPayloadRequest request, CancellationToken token) =>
        new(_rootHex, RequireFile(request, token).Encoded);

    internal FastSelectedReaderAddress ReadFile(AndroidDownloadPayloadRequest request, FastCopyNameApproval approval, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(approval);
        var file = RequireFile(request, token);
        if (!ReferenceEquals(approval.Review.Admission, _admission) || !ReferenceEquals(approval.Review.Plan, _initial.Plan)
            || approval.Decisions[file.Index] is not { Action: FastCopyNameAction.Copy or FastCopyNameAction.KeepBoth, FinalRelativePath: not null })
            throw Refused("FAST_SELECTED_READER_PAYLOAD_NOT_APPROVED");
        return new(_rootHex, file.Encoded);
    }

    private FileRow RequireFile(AndroidDownloadPayloadRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireCurrent(request.JobId, request.Device, token);
        if (request.Root.Canonical != _admission.SourceRoot.Canonical || !_files.TryGetValue(request.File.Canonical, out var file)
            || file.Length != request.ExpectedLength)
            throw Refused("FAST_SELECTED_READER_FILE_NOT_BOUND");
        return file;
    }

    private void RequireCurrent(JobId job, DeviceIdentity device, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _revoked.ThrowIfCancellationRequested();
        if (job != _initial.Plan.JobId || device != _admission.Device || _currentGeneration() != _admission.LeaseGeneration)
            throw Refused("FAST_SELECTED_READER_LEASE_NOT_BOUND");
        _revoked.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
    }

    private static string Encode(string path, bool directory)
    {
        int depth = path.AsSpan(SharedStorage.Length).Count('/');
        if (depth > MaximumDirectoryDepth + (directory ? 0 : 1))
            throw Refused("FAST_SELECTED_READER_PATH_LIMIT");
        try
        {
            if (Utf8.GetByteCount(path) > MaximumPathBytes) throw Refused("FAST_SELECTED_READER_PATH_LIMIT");
            return Convert.ToHexStringLower(Utf8.GetBytes(path));
        }
        catch (EncoderFallbackException) { throw Refused("FAST_SELECTED_READER_PATH_UTF8_REQUIRED"); }
    }

    internal static void RequirePlanningPath(CanonicalAndroidPath path, bool directory) =>
        _ = Encode(path.Canonical, directory);

    private static AdbTransportException Refused(string code) => new(code);
    private readonly record struct FileRow(int Index, long Length, string Encoded);
}

internal readonly record struct FastSelectedReaderAddress(string RootHex, string TargetHex);
