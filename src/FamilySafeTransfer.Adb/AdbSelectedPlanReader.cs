using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Pre-install read-only handle. Children are admitted only by a bounded direct listing of their selected ancestor.</summary>
internal sealed class AdbSelectedPlanReader : IFastSelectedPlanReader
{
    internal const string DirectoryCommand = "smartphone-selected-plan-directory";
    internal const string DirectoryScript =
        "tb=/system/bin/toybox; p=$(printf '%s' \"$1\" | \"$tb\" base64 -d) || exit 81; " +
        "[ ! -L \"$p\" ] && [ \"$(\"$tb\" realpath \"$p\")\" = \"$p\" ] && cd -P \"$p\" && [ \"$(pwd -P)\" = \"$p\" ] || exit 82; " +
        "f='%d:%i:%f:%Y:%Z'; b=$(\"$tb\" stat -c \"$f\" .) && [ \"$(\"$tb\" stat -c \"$f\" \"$p\")\" = \"$b\" ] || exit 83; " +
        "printf 'FSTL1\\0A\\0'; \"$tb\" find . -mindepth 1 -maxdepth 1 -print0 || exit 84; " +
        "printf 'D\\0'; \"$tb\" find . -mindepth 1 -maxdepth 1 -type d -print0 || exit 85; " +
        "printf 'F\\0'; \"$tb\" find . -mindepth 1 -maxdepth 1 -type f -print0 || exit 86; " +
        "[ \"$(pwd -P)\" = \"$p\" ] && [ ! -L \"$p\" ] && [ \"$(\"$tb\" realpath \"$p\")\" = \"$p\" ] " +
        "&& [ \"$(\"$tb\" stat -c \"$f\" .)\" = \"$b\" ] && [ \"$(\"$tb\" stat -c \"$f\" \"$p\")\" = \"$b\" ] || exit 87; printf 'END\\0'";

    private readonly FastDownloadAdmission _admission;
    private readonly AdbFastUsbLeaseObserver _usb;
    private readonly Func<AdbInvocation, CancellationToken, ValueTask<AdbExecutionResult>> _run;
    private readonly Dictionary<string, AndroidDirectoryEntryKind> _admitted;
    private readonly HashSet<string> _observed = new(StringComparer.Ordinal);
    private JobId? _job;

    internal AdbSelectedPlanReader(FastDownloadAdmission admission, AdbFastUsbLeaseObserver usb,
        Func<AdbInvocation, CancellationToken, ValueTask<AdbExecutionResult>> run)
    {
        _admission = admission; _usb = usb; _run = run;
        _usb.RequireAdmission(admission);
        if (admission.Selected.Count > FastCopyNameReview.MaximumEntries)
            throw new AdbTransportException("FAST_SELECTED_PLAN_ENTRY_LIMIT");
        FastSelectedReaderScope.RequirePlanningPath(admission.SourceRoot, directory: true);
        _admitted = admission.Selected.ToDictionary(row => row.Path.Canonical, row => row.Kind, StringComparer.Ordinal);
    }

    public async ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath directory, CancellationToken token)
    {
        Require(job, device, directory, AndroidDirectoryEntryKind.Directory, token);
        var result = await RunAsync(AdbInvocation.ListOwnedFastPlanDirectory(device, directory), token).ConfigureAwait(false);
        var rows = AdbDirectoryListParser.ParseOwnedRelative(directory, result.StandardOutput);
        if (rows.Count > FastCopyNameReview.MaximumEntries - _admitted.Count)
            throw new AdbTransportException("FAST_SELECTED_PLAN_ENTRY_LIMIT");
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.Kind is not (AndroidDirectoryEntryKind.Directory or AndroidDirectoryEntryKind.File)
                || !_admitted.TryAdd(row.Path.Canonical, row.Kind))
                throw new AdbTransportException("FAST_SELECTED_PLAN_CHILD_NOT_ADMITTED");
            FastSelectedReaderScope.RequirePlanningPath(row.Path, row.Kind == AndroidDirectoryEntryKind.Directory);
        }
        return rows;
    }

    public async ValueTask<AndroidFileStamp> ReadSourceStampAsync(JobId job, DeviceIdentity device,
        CanonicalAndroidPath root, CanonicalAndroidPath file, CancellationToken token)
    {
        if (root.Canonical != _admission.SourceRoot.Canonical) throw new AdbTransportException("FAST_SELECTED_PLAN_ROOT_NOT_BOUND");
        Require(job, device, file, AndroidDirectoryEntryKind.File, token);
        var result = await RunAsync(AdbInvocation.ReadOwnedFastSourceStamp(new(job, device, root, file, 0)), token).ConfigureAwait(false);
        return AdbFastSourceStamp.Parse(result.StandardOutput);
    }

    private void Require(JobId job, DeviceIdentity device, CanonicalAndroidPath path, AndroidDirectoryEntryKind kind, CancellationToken token)
    {
        _usb.RequireCurrent(token);
        if (job.Value == Guid.Empty || device != _admission.Device || _job is JobId bound && job != bound
            || !_admitted.TryGetValue(path.Canonical, out var expected) || expected != kind || !_observed.Add(path.Canonical))
            throw new AdbTransportException("FAST_SELECTED_PLAN_ENTRY_NOT_BOUND");
        FastSelectedReaderScope.RequirePlanningPath(path, kind == AndroidDirectoryEntryKind.Directory);
        _job = job;
    }

    private async ValueTask<AdbExecutionResult> RunAsync(AdbInvocation invocation, CancellationToken token)
    {
        _usb.RequireCurrent(token);
        var result = await _run(invocation, token).ConfigureAwait(false);
        _usb.RequireCurrent(token);
        if (result.CommandKind != invocation.Kind || !result.IsSuccess || result.StandardError.Length != 0)
            throw new AdbTransportException("FAST_SELECTED_PLAN_OBSERVATION_REFUSED");
        return result;
    }
}
