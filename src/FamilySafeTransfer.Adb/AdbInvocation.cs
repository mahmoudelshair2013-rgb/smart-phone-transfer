using System.Collections.ObjectModel;
using System.Text;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

public enum AdbCommandKind
{
    ListUsbDevices = 1,
    ReadDeviceState = 2,
    PullFileToOwnedStage = 3,
    PushFileToOwnedStage = 4,
    ReadFileEvidence = 5,
    ListDirectory = 6,
    PrepareNativeRuntime = 7,
    PushNativeHelper = 8,
    MakeNativeHelperExecutable = 9,
    ReadCpuAbi = 10,
    NativeDestinationOperation = 11,
    ReadNativeHelperEvidence = 12,
    ReadAvailableSpace = 13,
    ReadDescriptorEvidence = 14,
    ObserveDestinationFileLength = 15,
#if FST_G4_JOURNAL_LAB
    G4ReadPlanningBatch = 16,
    G4ReadFastSourceStamp = 17,
#endif
    ReadOwnedFastSourceStamp = 18,
    ListOwnedFastPlanDirectory = 19,
}

public sealed class AdbInvocation
{
    private AdbInvocation(AdbCommandKind kind, IEnumerable<string> arguments)
    {
        Kind = kind;
        string[] copiedArguments = arguments.ToArray();
        Arguments = new ReadOnlyCollection<string>(copiedArguments);
        AdbReleaseCommandPolicy.EnsureInvocationAllowed(this);
    }

    public AdbCommandKind Kind { get; }

    public IReadOnlyList<string> Arguments { get; }

    public static AdbInvocation ListUsbDevices() =>
        new(AdbCommandKind.ListUsbDevices, ["devices", "-l"]);

    public static AdbInvocation ReadDeviceState(DeviceIdentity device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return new AdbInvocation(
            AdbCommandKind.ReadDeviceState,
            ["-t", device.TransportId, "get-state"]);
    }

    public static AdbInvocation PullFileToOwnedStage(
        JobId jobId,
        DeviceIdentity device,
        CanonicalAndroidPath source,
        StageHandle localStage)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(source);
        ValidateStage(localStage, jobId, EndpointKind.Windows);
        string localPath = NormalizeFullyQualifiedWindowsPath(localStage.OpaquePath, "Local stage path");

        return new AdbInvocation(
            AdbCommandKind.PullFileToOwnedStage,
            ["-t", device.TransportId, "pull", source.Canonical, localPath]);
    }

    public static AdbInvocation PushFileToOwnedStage(
        JobId jobId,
        DeviceIdentity device,
        string localSource,
        StageHandle androidStage)
    {
        ArgumentNullException.ThrowIfNull(device);
        string normalizedSource = NormalizeFullyQualifiedWindowsPath(localSource, "Local source path");
        ValidateStage(androidStage, jobId, EndpointKind.Android);
        CanonicalAndroidPath remoteStage = CanonicalAndroidPath.Parse(androidStage.OpaquePath);

        return new AdbInvocation(
            AdbCommandKind.PushFileToOwnedStage,
            ["-t", device.TransportId, "push", normalizedSource, remoteStage.Canonical]);
    }

    public static AdbInvocation ReadFileEvidence(
        DeviceIdentity device,
        CanonicalAndroidPath path)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(path);
        string encodedPath = Convert.ToBase64String(Encoding.UTF8.GetBytes(path.Canonical));
        return new AdbInvocation(
            AdbCommandKind.ReadFileEvidence,
            [
                "-t",
                device.TransportId,
                "exec-out",
                "sh",
                "-c",
                AdbFixedScripts.StableFileEvidence,
                "familysafe-evidence",
                encodedPath,
            ]);
    }

    public static AdbInvocation ReadDescriptorEvidence(DeviceIdentity device, CanonicalAndroidPath path)
    {
        ArgumentNullException.ThrowIfNull(device); ArgumentNullException.ThrowIfNull(path);
        return new(AdbCommandKind.ReadDescriptorEvidence, ["-t", device.TransportId, "exec-out", "sh", "-c",
            AdbFixedScripts.DescriptorFileEvidence, "smartphone-descriptor-evidence", Convert.ToBase64String(Encoding.UTF8.GetBytes(path.Canonical))]);
    }

    internal static AdbInvocation ReadOwnedFastSourceStamp(AndroidDownloadPayloadRequest approved)
    {
        ArgumentNullException.ThrowIfNull(approved);
        if (approved.JobId.Value == Guid.Empty) throw new DomainException("FAST_OWNER_STAMP_JOB_REQUIRED");
        AdbReadOnlySyncPayload.ValidatePath(approved.Root, approved.File, approved.ExpectedLength);
        return new(AdbCommandKind.ReadOwnedFastSourceStamp, ["-t", approved.Device.TransportId, "exec-out", "sh", "-c",
            AdbFastSourceStamp.OwnedFixedScript, AdbFastSourceStamp.OwnedScriptArgument, Convert.ToBase64String(Encoding.UTF8.GetBytes(approved.File.Canonical))]);
    }

    internal static AdbInvocation ListOwnedFastPlanDirectory(DeviceIdentity device, CanonicalAndroidPath directory) =>
        new(AdbCommandKind.ListOwnedFastPlanDirectory, ["-t", device.TransportId, "exec-out", "sh", "-c",
            AdbSelectedPlanReader.DirectoryScript, AdbSelectedPlanReader.DirectoryCommand, Convert.ToBase64String(Encoding.UTF8.GetBytes(directory.Canonical))]);

#if FST_G4_JOURNAL_LAB
    internal static AdbInvocation ReadG4FastSourceStamp(DeviceIdentity device, CanonicalAndroidPath root, CanonicalAndroidPath file)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(file);
        if (!root.Contains(file) || root.Canonical == file.Canonical)
            throw new DomainException("FAST_SOURCE_OUTSIDE_APPROVED_ROOT");
        return new(AdbCommandKind.G4ReadFastSourceStamp, ["-t", device.TransportId, "exec-out", "sh", "-c",
            G4FastDownloadSourceLab.FixedScript, "smartphone-fast-source-stamp", Convert.ToBase64String(Encoding.UTF8.GetBytes(file.Canonical))]);
    }

    internal static AdbInvocation ReadG4PlanningBatch(G4PlanningEvidenceBatchLab request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.IsUsb) throw new DomainException("G4_PLANNING_OFFLINE_BATCH_HAS_NO_USB_INVOCATION");
        return new(AdbCommandKind.G4ReadPlanningBatch,
            ["-t", request.Device.TransportId, "exec-out", "sh", "-c", G4PlanningEvidenceBatchLab.FixedUsbScript,
                G4PlanningEvidenceBatchLab.UsbScriptArgument, request.Challenge, ..request.EncodedPaths]);
    }
#endif

    internal static AdbInvocation ObserveDestinationFileLength(ReconciliationTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Manifest.Plan.Direction != TransferDirection.WindowsToAndroid || target.ExpectedKind != TransferEntryKind.File
            || target.Role is not (ReconciliationRole.Stage or ReconciliationRole.Final)
            || target.Endpoint.Kind != EndpointKind.Android || target.Endpoint.Device is not { } device)
            throw new DomainException("ANDROID_LENGTH_REQUIRES_MAPPED_UPLOAD_TARGET");
        string path = CanonicalAndroidPath.Parse(target.Path).Canonical;
        return new(AdbCommandKind.ObserveDestinationFileLength, ["-t", device.TransportId, "exec-out", "sh", "-c",
            AdbFixedScripts.DestinationLength, "smartphone-destination-length", Convert.ToBase64String(Encoding.UTF8.GetBytes(path))]);
    }

    public static AdbInvocation ListDirectory(
        DeviceIdentity device,
        CanonicalAndroidPath root)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(root);
        string encodedPath = Convert.ToBase64String(Encoding.UTF8.GetBytes(root.Canonical));
        return new AdbInvocation(
            AdbCommandKind.ListDirectory,
            [
                "-t",
                device.TransportId,
                "exec-out",
                "sh",
                "-c",
                AdbFixedScripts.ListDirectory,
                "familysafe-list",
                encodedPath,
            ]);
    }

    internal static AdbInvocation ReadCpuAbi(DeviceIdentity device) => new(
        AdbCommandKind.ReadCpuAbi, ["-t", device.TransportId, "exec-out", "getprop", "ro.product.cpu.abi"]);

    internal static AdbInvocation ReadAvailableSpace(DeviceIdentity device, CanonicalAndroidPath directory) => new(
        AdbCommandKind.ReadAvailableSpace,
        ["-t", device.TransportId, "exec-out", "sh", "-c", AdbFixedScripts.AvailableSpace,
            "familysafe-space", Convert.ToBase64String(Encoding.UTF8.GetBytes(directory.Canonical))]);

    internal static AdbInvocation PrepareNativeRuntime(DeviceIdentity device, string runtimeDirectory)
    {
        EnsureNativeRuntimePath(runtimeDirectory, executable: false);
        return new(AdbCommandKind.PrepareNativeRuntime,
            ["-t", device.TransportId, "exec-out", "sh", "-c", AdbFixedScripts.PrepareNativeRuntime,
                "familysafe-runtime", runtimeDirectory]);
    }

    internal static AdbInvocation PushNativeHelper(DeviceIdentity device, string localPath, string remotePath)
    {
        EnsureNativeRuntimePath(remotePath, executable: true);
        return new(AdbCommandKind.PushNativeHelper,
            ["-t", device.TransportId, "push", NormalizeFullyQualifiedWindowsPath(localPath, "Native helper"), remotePath]);
    }

    internal static AdbInvocation MakeNativeHelperExecutable(DeviceIdentity device, string remotePath)
    {
        EnsureNativeRuntimePath(remotePath, executable: true);
        return new(AdbCommandKind.MakeNativeHelperExecutable,
            ["-t", device.TransportId, "exec-out", "sh", "-c", AdbFixedScripts.MakeNativeHelperExecutable,
                "familysafe-helper-mode", remotePath]);
    }

    internal static AdbInvocation ReadNativeHelperEvidence(DeviceIdentity device, string remotePath)
    {
        EnsureNativeRuntimePath(remotePath, executable: true);
        return new(AdbCommandKind.ReadNativeHelperEvidence,
            ["-t", device.TransportId, "exec-out", "sh", "-c", AdbFixedScripts.NativeHelperEvidence,
                "familysafe-helper-evidence", remotePath]);
    }

    internal static AdbInvocation NativeDestinationOperation(DeviceIdentity device, string helperPath,
        string operation, CanonicalAndroidPath firstPath, CanonicalAndroidPath? secondPath = null)
    {
        EnsureNativeRuntimePath(helperPath, executable: true);
        if (operation is not ("--mkdir" or "--stage" or "--probe" or "--commit" or "--exclusive" or "--probe-exclusive" or "--release-stage"))
        {
            throw new DomainException("Unknown native destination operation.");
        }

        List<string> arguments = ["-t", device.TransportId, "exec-out", "sh", "-c",
            AdbFixedScripts.NativeDestinationResult, "familysafe-native", helperPath, operation,
            Convert.ToBase64String(Encoding.UTF8.GetBytes(firstPath.Canonical))];
        if (secondPath is not null)
        {
            arguments.Add(Convert.ToBase64String(Encoding.UTF8.GetBytes(secondPath.Canonical)));
        }
        return new(AdbCommandKind.NativeDestinationOperation, arguments);
    }

    internal static AdbInvocation NamedDestinationProbe(DeviceIdentity device, string helperPath, JobActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureNativeRuntimePath(helperPath, executable: true);
        if (request.Kind != JobActionKind.NamedProbePreflight || request.Manifest.Plan.Destination.Device != device)
            throw new DomainException("Named probe differs from its immutable destination device.");
        string operation = request.Manifest.Plan.AndroidPublicationPolicy == AndroidPublicationPolicy.ExplicitExclusiveCreate
            ? "--probe-exclusive-named" : "--probe-named";
        return new(AdbCommandKind.NativeDestinationOperation, ["-t", device.TransportId, "exec-out", "sh", "-c",
            AdbFixedScripts.NativeDestinationResult, "familysafe-native", helperPath, operation,
            Convert.ToBase64String(Encoding.UTF8.GetBytes(request.TargetPath)), request.OwnershipToken!]);
    }

    internal static void EnsureNativeRuntimePath(string path, bool executable)
    {
        const string prefix = "/data/local/tmp/fst-helper-";
        string expectedSuffix = executable ? "/commit" : string.Empty;
        if (!path.StartsWith(prefix, StringComparison.Ordinal)
            || !path.EndsWith(expectedSuffix, StringComparison.Ordinal)
            || path.Length != prefix.Length + 32 + expectedSuffix.Length
            || path.AsSpan(prefix.Length, 32).ContainsAnyExcept("0123456789abcdef"))
        {
            throw new DomainException("Native helper path is not an exclusively owned runtime namespace.");
        }
    }

    private static void ValidateStage(StageHandle stage, JobId jobId, EndpointKind expectedEndpoint)
    {
        ArgumentNullException.ThrowIfNull(stage);
        if (stage.JobId != jobId || stage.Endpoint != expectedEndpoint)
        {
            throw new DomainException("ADB staging object is not bound to the expected job and endpoint.");
        }

        if (string.IsNullOrWhiteSpace(stage.OwnershipToken)
            || stage.OwnershipToken.Length > 256
            || stage.OwnershipToken.Any(char.IsControl))
        {
            throw new DomainException("ADB staging object has invalid ownership evidence.");
        }
    }

    private static string NormalizeFullyQualifiedWindowsPath(string path, string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
        {
            throw new DomainException($"{description} must be fully qualified and text-safe.");
        }

        return Path.GetFullPath(path);
    }
}
