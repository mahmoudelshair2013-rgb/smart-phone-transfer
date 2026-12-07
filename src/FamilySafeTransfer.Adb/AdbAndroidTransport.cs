using System.Globalization;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

public sealed class AdbTransportException : IOException, ITransferFailureEvidence
{
    public AdbTransportException(string evidenceCode)
        : base($"ADB transport operation failed: {evidenceCode}.")
    {
        EvidenceCode = evidenceCode;
    }

    public string EvidenceCode { get; }
}

public sealed partial class AdbAndroidTransport : IAndroidTransport, IReservedAndroidDestination
{
    private readonly AdbProcessRunner _runner;

    public AdbAndroidTransport(AdbProcessRunner runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    public async ValueTask<IReadOnlyList<AndroidDirectoryEntry>> InventoryAsync(
        JobId jobId,
        DeviceIdentity device,
        CanonicalAndroidPath root,
        CancellationToken cancellationToken)
    {
        AdbExecutionResult result = await _runner.ExecuteAsync(
            AdbInvocation.ListDirectory(device, root),
            cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result);
        return AdbDirectoryListParser.Parse(root, result.StandardOutput);
    }

    public async ValueTask PullToOwnedStageAsync(
        JobId jobId,
        DeviceIdentity device,
        CanonicalAndroidPath source,
        StageHandle localStage,
        CancellationToken cancellationToken)
    {
        AdbExecutionResult result = await _runner.ExecuteAsync(
            AdbInvocation.PullFileToOwnedStage(jobId, device, source, localStage),
            cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result);
    }

    public async ValueTask PushToOwnedStageAsync(
        JobId jobId,
        DeviceIdentity device,
        string localSource,
        StageHandle androidStage,
        CancellationToken cancellationToken)
    {
        if (!_ownedAndroidStages.TryGetValue(androidStage.OpaquePath, out StageHandle? owned)
            || owned != androidStage || owned.JobId != jobId)
        {
            _runner.StopForUnconfirmedDestination();
            throw new DomainException("ADB push requires an exclusively allocated runtime-owned Android stage.");
        }
        EnsurePreflightedDestination(jobId, device, CanonicalAndroidPath.Parse(androidStage.OpaquePath));

        AdbExecutionResult result = await _runner.ExecuteAsync(
            AdbInvocation.PushFileToOwnedStage(jobId, device, localSource, androidStage),
            cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result);
    }

    public async ValueTask<FileEvidence> ReadEvidenceAsync(
        JobId jobId,
        DeviceIdentity device,
        CanonicalAndroidPath path,
        CancellationToken cancellationToken)
    {
        AdbExecutionResult result = await _runner.ExecuteAsync(
            AdbInvocation.ReadFileEvidence(device, path),
            cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result);
        return AdbFileEvidenceParser.Parse(result.StandardOutput);
    }

    private static void EnsureSuccess(AdbExecutionResult result)
    {
        if (!result.IsSuccess)
        {
            throw new AdbTransportException(result.EvidenceCode);
        }
    }
}

public static class AdbDirectoryListParser
{
    private const int MaximumEntries = 100_000;
    private const int MaximumPathCharacters = 4096;

    public static IReadOnlyList<AndroidDirectoryEntry> Parse(
        CanonicalAndroidPath root,
        string output) => ParseCore(root, output, relative: false);

    internal static IReadOnlyList<AndroidDirectoryEntry> ParseOwnedRelative(CanonicalAndroidPath root, string output) =>
        ParseCore(root, output, relative: true);

    private static IReadOnlyList<AndroidDirectoryEntry> ParseCore(CanonicalAndroidPath root, string output, bool relative)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(output);
        if (output.Length == 0)
        {
            throw new InvalidDataException("Android directory inventory is missing its protocol header.");
        }

        if (output[^1] != '\0')
        {
            throw new InvalidDataException("Android directory inventory is missing its final frame terminator.");
        }

        string[] records = output.Split('\0', StringSplitOptions.None);
        if (records.Length < 6
            || records[^1].Length != 0
            || records[0] != "FSTL1"
            || records[1] != "A")
        {
            throw new InvalidDataException("Android directory inventory has an invalid protocol header.");
        }

        string prefix = root.Canonical + '/';
        HashSet<string> all = new(StringComparer.Ordinal);
        HashSet<string> directories = new(StringComparer.Ordinal);
        HashSet<string> files = new(StringComparer.Ordinal);
        HashSet<string> current = all;
        bool sawDirectories = false;
        bool sawFiles = false;
        bool sawEnd = false;
        foreach (string record in records.AsSpan(2, records.Length - 3))
        {
            if (record == "D")
            {
                if (sawDirectories || sawFiles)
                {
                    throw new InvalidDataException("Android directory inventory contains duplicate section markers.");
                }

                sawDirectories = true;
                current = directories;
                continue;
            }

            if (record == "F")
            {
                if (!sawDirectories || sawFiles)
                {
                    throw new InvalidDataException("Android directory inventory contains out-of-order section markers.");
                }

                sawFiles = true;
                current = files;
                continue;
            }

            if (record == "END")
            {
                if (!sawFiles || sawEnd)
                {
                    throw new InvalidDataException("Android directory inventory contains an invalid end marker.");
                }

                sawEnd = true;
                continue;
            }

            if (sawEnd || relative && (!record.StartsWith("./", StringComparison.Ordinal) || record.Length < 3)
                || record.Length is 0 or > MaximumPathCharacters
                || all.Count >= MaximumEntries)
            {
                throw new InvalidDataException("Android directory inventory contains an invalid record length or count.");
            }

            CanonicalAndroidPath path;
            try
            {
                string raw = relative ? prefix + record[2..] : record;
                path = CanonicalAndroidPath.Parse(raw);
                if (relative && path.Canonical != raw) throw new DomainException("FAST_SELECTED_DIRECTORY_NONCANONICAL");
            }
            catch (DomainException exception)
            {
                throw new InvalidDataException("Android directory inventory contains an unsafe path.", exception);
            }

            if (!path.Canonical.StartsWith(prefix, StringComparison.Ordinal)
                || path.Canonical[prefix.Length..].Contains('/', StringComparison.Ordinal)
                || !current.Add(path.Canonical))
            {
                throw new InvalidDataException("Android directory inventory escaped its root or duplicated an entry.");
            }
        }

        if (!sawDirectories
            || !sawFiles
            || !sawEnd
            || !directories.IsSubsetOf(all)
            || !files.IsSubsetOf(all)
            || directories.Overlaps(files))
        {
            throw new InvalidDataException("Android directory inventory sections are inconsistent.");
        }

        List<AndroidDirectoryEntry> entries = all
            .Select(path => new AndroidDirectoryEntry(
                CanonicalAndroidPath.Parse(path),
                directories.Contains(path)
                    ? AndroidDirectoryEntryKind.Directory
                    : files.Contains(path)
                        ? AndroidDirectoryEntryKind.File
                        : AndroidDirectoryEntryKind.Unsupported))
            .ToList();
        entries.Sort(static (left, right) => string.CompareOrdinal(left.Path.Canonical, right.Path.Canonical));
        return entries;
    }
}

public static class AdbFileEvidenceParser
{
    public static FileEvidence Parse(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        string[] fields = output.Split('\0', StringSplitOptions.None);
        if (fields.Length != 4
            || fields[0] != "FST1"
            || fields[3].Length != 0)
        {
            throw new InvalidDataException("Android file evidence has invalid framing.");
        }

        string[] statFields = fields[1].Split(':', StringSplitOptions.None);
        if (statFields.Length != 2
            || !long.TryParse(statFields[0], NumberStyles.None, CultureInfo.InvariantCulture, out long length)
            || length < 0
            || !long.TryParse(statFields[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
        {
            throw new InvalidDataException("Android file evidence contains invalid stat data.");
        }

        Sha256Digest digest;
        try
        {
            digest = new Sha256Digest(fields[2]);
        }
        catch (DomainException exception)
        {
            throw new InvalidDataException("Android file evidence contains an invalid SHA-256 value.", exception);
        }

        return new FileEvidence(
            length,
            digest,
            DateTimeOffset.UtcNow,
            "AndroidToybox/StableStat/SHA-256");
    }
}
