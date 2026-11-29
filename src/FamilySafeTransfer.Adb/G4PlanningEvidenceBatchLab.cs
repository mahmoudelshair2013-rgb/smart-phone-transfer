#if FST_G4_JOURNAL_LAB
using System.Globalization;
using System.Text;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

// Present only in the non-distributable lab. A planning sample is not a transfer plan or a job result.
internal sealed class G4PlanningEvidenceBatchLab
{
    internal const string OfflineOptIn = "FST_RUN_G4_PLANNING_BATCH_LAB";
    internal const string SyntheticSerial = "FST_G4_PLANNING_FIXTURE";
    internal const string FixtureRootPrefix = "/storage/emulated/0/SmartPhoneTransfer-batch-test-";
    internal const string ApprovedUsbFixtureId = "361bdf106e354024bd2e0de09a1f8cb3";
    internal const string ApprovedUsbRoot = FixtureRootPrefix + ApprovedUsbFixtureId;
    internal const string UsbScriptArgument = "fst-g4-planning-reads";
    internal const int MaximumUsbFiles = 9;
    internal const int MaximumUsbWireCommandBytes = 3072;
    internal const int MaximumFiles = 32;
    internal const int MaximumTokenCharacters = 8192;
    internal const int MaximumResponseCharacters = 16 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // Each item runs the existing observation verbatim, with its own argument and exit status.
    // The inner exit must stop the outer loop too. Its preceding output alone cannot prove a receipt.
    internal const string FixedScript =
        "q=$1; shift; [ \"$#\" -ge 1 ] && [ \"$#\" -le 32 ] || exit 78; "
        + "printf 'FSTB1\\0%s\\0' \"$q\" || exit 78; "
        + "for t in \"$@\"; do printf 'ITEM\\0%s\\0' \"$t\" || exit 78; "
        + "( set -- \"$t\"; " + AdbFixedScripts.StableFileEvidence + " ) || exit $?; done; "
        + "printf 'END\\0%s\\0%s\\0' \"$q\" \"$#\"";

    internal const string FixedUsbScript = "[ -d '" + ApprovedUsbRoot + "' ] && [ ! -L '" + ApprovedUsbRoot
        + "' ] || exit 79; " + FixedScript;

    private static readonly HashSet<string> ApprovedUsbPaths = new(
        Enumerable.Range(0, 8).Select(i => ApprovedUsbRoot + "/fixture-small-" + i.ToString("D2", CultureInfo.InvariantCulture) + ".bin")
            .Append(ApprovedUsbRoot + "/fixture-large.bin"), StringComparer.Ordinal);
    private static readonly HashSet<string> ApprovedUsbTokens = new(
        ApprovedUsbPaths.Select(path => Convert.ToBase64String(StrictUtf8.GetBytes(path))), StringComparer.Ordinal);
    private readonly RequestItem[] _positions;
    private int _consumed;

    private G4PlanningEvidenceBatchLab(JobId job, DeviceIdentity device, CanonicalAndroidPath root, RequestItem[] positions, bool forUsb)
    {
        Job = job;
        Device = device;
        Root = root;
        _positions = positions;
        IsUsb = forUsb;
        Challenge = Guid.NewGuid().ToString("N");
        Paths = Array.AsReadOnly(positions.Select(item => item.Path).ToArray());
        EncodedPaths = Array.AsReadOnly(positions.Select(item => item.Token).ToArray());
    }

    internal JobId Job { get; }
    internal DeviceIdentity Device { get; }
    internal CanonicalAndroidPath Root { get; }
    internal string Challenge { get; }
    internal bool IsUsb { get; }
    internal IReadOnlyList<CanonicalAndroidPath> Paths { get; }
    internal IReadOnlyList<string> EncodedPaths { get; }

    internal static G4PlanningEvidenceBatchLab Create(JobId job, DeviceIdentity device, CanonicalAndroidPath root,
        IReadOnlyList<CanonicalAndroidPath> selected) => CreateCore(job, device, root, selected, forUsb: false);

    internal static G4PlanningEvidenceBatchLab CreateUsb(JobId job, DeviceIdentity device, CanonicalAndroidPath root,
        IReadOnlyList<CanonicalAndroidPath> selected) => CreateCore(job, device, root, selected, forUsb: true);

    private static G4PlanningEvidenceBatchLab CreateCore(JobId job, DeviceIdentity device, CanonicalAndroidPath root,
        IReadOnlyList<CanonicalAndroidPath> selected, bool forUsb)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(selected);
        bool allowedScope = forUsb
            ? device.Serial != SyntheticSerial && root.Original == ApprovedUsbRoot
            : device.Serial == SyntheticSerial && IsExactGeneratedRoot(root);
        if (job.Value == Guid.Empty || !allowedScope || !IsExactTransport(device.TransportId))
            throw new DomainException("G4_PLANNING_BATCH_SYNTHETIC_SCOPE_REQUIRED");
        int rows = selected.Count;
        if (rows < 1 || rows > (forUsb ? MaximumUsbFiles : MaximumFiles))
            throw new DomainException("G4_PLANNING_BATCH_COUNT_OUTSIDE_LIMIT");

        HashSet<string> unique = new(StringComparer.Ordinal);
        RequestItem[] positions = new RequestItem[rows];
        int chars = 0;
        for (int i = 0; i < rows; i++)
        {
            CanonicalAndroidPath path = selected[i] ?? throw new DomainException("G4_PLANNING_BATCH_PATH_MISSING");
            if (!root.Contains(path) || root == path || path.Canonical.Length > MaximumTokenCharacters
                || path.Original != path.Canonical || !unique.Add(path.Canonical)
                || (forUsb && !ApprovedUsbPaths.Contains(path.Canonical)))
                throw new DomainException("G4_PLANNING_BATCH_PATH_OUTSIDE_SCOPE");
            string token;
            try { token = Convert.ToBase64String(StrictUtf8.GetBytes(path.Canonical)); }
            catch (EncoderFallbackException) { throw new DomainException("G4_PLANNING_BATCH_PATH_NOT_VALID_UTF8"); }
            chars += token.Length;
            if (chars > MaximumTokenCharacters)
                throw new DomainException("G4_PLANNING_BATCH_TOKEN_BUDGET_EXCEEDED");
            positions[i] = new(path, token);
        }
        return new(job, device, root, positions, forUsb);
    }

    internal void ConsumeForUsbSample(JobId job, DeviceIdentity device)
    {
        if (!IsUsb || Job != job || Device != device || Root.Canonical != ApprovedUsbRoot
            || Interlocked.Exchange(ref _consumed, 1) != 0)
            throw new InvalidOperationException("G4_PLANNING_USB_REQUEST_NOT_CURRENT");
    }

    internal static bool MatchesFixedUsbArguments(IReadOnlyList<string> args)
    {
        if (args.Count < 9 || args.Count > 8 + MaximumUsbFiles
            || args[0] != "-t" || !IsExactTransport(args[1]) || args[2] != "exec-out"
            || args[3] != "sh" || args[4] != "-c" || args[5] != FixedUsbScript
            || args[6] != UsbScriptArgument || !IsExactNonzeroToken(args[7]))
            return false;

        HashSet<string> unique = new(StringComparer.Ordinal);
        for (int i = 8; i < args.Count; i++)
            if (!ApprovedUsbTokens.Contains(args[i]) || !unique.Add(args[i])) return false;
        return UsbWireCommandUpperBound(args) <= MaximumUsbWireCommandBytes;
    }

    // All admitted arguments are ASCII. Include exec: prefix, separators, surrounding quotes and escaped apostrophes.
    internal static int UsbWireCommandUpperBound(IReadOnlyList<string> args)
    {
        int bytes = "exec:".Length;
        for (int i = 3; i < args.Count; i++)
            bytes = checked(bytes + 3 + args[i].Length + 3 * args[i].Count(static ch => ch == '\''));
        return bytes;
    }

    internal IReadOnlyList<G4PlanningObservation> RequireCompleteResponse(JobId currentJob, DeviceIdentity boundDevice,
        CanonicalAndroidPath sourceRoot, int exitCode, string stdout, string stderr)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        if (currentJob != Job || boundDevice != Device || sourceRoot != Root)
            throw new InvalidDataException("G4_PLANNING_BATCH_CONTEXT_CHANGED");
        if (exitCode != 0 || stderr != string.Empty || stdout.Length > MaximumResponseCharacters)
            throw new InvalidDataException("G4_PLANNING_BATCH_CAPTURE_REFUSED");

        ReadOnlySpan<char> pending = stdout.AsSpan();
        Expect(ref pending, "FSTB1");
        Expect(ref pending, Challenge);
        G4PlanningObservation[] complete = new G4PlanningObservation[_positions.Length];
        for (int i = 0; i < complete.Length; i++)
        {
            Expect(ref pending, "ITEM");
            Expect(ref pending, _positions[i].Token);
            Expect(ref pending, "FST1");
            ReadOnlySpan<char> stat = Take(ref pending);
            ReadOnlySpan<char> digest = Take(ref pending);
            if (stat.Length is < 3 or > 41 || digest.Length != 64)
                throw new InvalidDataException("G4_PLANNING_BATCH_BAD_FILE_RECEIPT");
            FileEvidence evidence = AdbFileEvidenceParser.Parse("FST1\0" + stat.ToString() + "\0" + digest.ToString() + "\0");
            complete[i] = new(_positions[i].Path, evidence);
        }
        Expect(ref pending, "END");
        Expect(ref pending, Challenge);
        Expect(ref pending, complete.Length.ToString(CultureInfo.InvariantCulture));
        if (!pending.IsEmpty) throw new InvalidDataException("G4_PLANNING_BATCH_TRAILING_DATA");
        return Array.AsReadOnly(complete);
    }

    private static bool IsExactGeneratedRoot(CanonicalAndroidPath root)
    {
        if (root.Original != root.Canonical || !root.Canonical.StartsWith(FixtureRootPrefix, StringComparison.Ordinal))
            return false;
        return IsExactNonzeroToken(root.Canonical[FixtureRootPrefix.Length..]);
    }

    private static bool IsExactNonzeroToken(string token) =>
        Guid.TryParseExact(token, "N", out Guid id) && id != Guid.Empty && token == id.ToString("N");

    private static bool IsExactTransport(string value) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong transport)
        && transport != 0 && value == transport.ToString(CultureInfo.InvariantCulture);

    private static void Expect(ref ReadOnlySpan<char> pending, ReadOnlySpan<char> expected)
    {
        if (!Take(ref pending).SequenceEqual(expected))
            throw new InvalidDataException("G4_PLANNING_BATCH_FRAME_OR_BINDING_MISMATCH");
    }

    private static ReadOnlySpan<char> Take(ref ReadOnlySpan<char> pending)
    {
        int delimiter = pending.IndexOf('\0');
        if (delimiter < 0) throw new InvalidDataException("G4_PLANNING_BATCH_TRUNCATED_FRAME");
        ReadOnlySpan<char> value = pending[..delimiter];
        pending = pending[(delimiter + 1)..];
        return value;
    }

    private sealed record RequestItem(CanonicalAndroidPath Path, string Token);
}

internal sealed record G4PlanningObservation(CanonicalAndroidPath Path, FileEvidence Evidence);
#endif
