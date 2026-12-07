namespace FamilySafeTransfer.Adb;

public static class AdbReleaseCommandPolicy
{
    public static void EnsureInvocationAllowed(AdbInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        IReadOnlyList<string> arguments = invocation.Arguments;

        bool valid = invocation.Kind switch
        {
            AdbCommandKind.ListUsbDevices =>
                arguments.Count == 2
                && arguments[0] == "devices"
                && arguments[1] == "-l",
            AdbCommandKind.ReadDeviceState =>
                HasBoundDevicePrefix(arguments, expectedCount: 3)
                && arguments[2] == "get-state",
            AdbCommandKind.PullFileToOwnedStage =>
                HasBoundDevicePrefix(arguments, expectedCount: 5)
                && arguments[2] == "pull",
            AdbCommandKind.PushFileToOwnedStage =>
                HasBoundDevicePrefix(arguments, expectedCount: 5)
                && arguments[2] == "push",
            AdbCommandKind.ReadFileEvidence =>
                HasBoundDevicePrefix(arguments, expectedCount: 8)
                && arguments[2] == "exec-out"
                && arguments[3] == "sh"
                && arguments[4] == "-c"
                && arguments[5] == AdbFixedScripts.StableFileEvidence
                && arguments[6] == "familysafe-evidence"
                && IsCanonicalPathToken(arguments[7]),
#if FST_G4_JOURNAL_LAB
            AdbCommandKind.G4ReadPlanningBatch => G4PlanningEvidenceBatchLab.MatchesFixedUsbArguments(arguments),
            AdbCommandKind.G4ReadFastSourceStamp =>
                HasBoundDevicePrefix(arguments, expectedCount: 8)
                && arguments[2] == "exec-out" && arguments[3] == "sh" && arguments[4] == "-c"
                && arguments[5] == G4FastDownloadSourceLab.FixedScript
                && arguments[6] == "smartphone-fast-source-stamp" && IsCanonicalPathToken(arguments[7]),
#endif
            AdbCommandKind.ReadDescriptorEvidence =>
                HasBoundDevicePrefix(arguments, expectedCount: 8)
                && arguments[2] == "exec-out" && arguments[3] == "sh" && arguments[4] == "-c"
                && arguments[5] == AdbFixedScripts.DescriptorFileEvidence
                && arguments[6] == "smartphone-descriptor-evidence" && IsCanonicalPathToken(arguments[7]),
            AdbCommandKind.ReadOwnedFastSourceStamp =>
                HasBoundDevicePrefix(arguments, expectedCount: 8) && arguments[1][0] != '0'
                && ulong.TryParse(arguments[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)
                && arguments[2] == "exec-out" && arguments[3] == "sh" && arguments[4] == "-c"
                && arguments[5] == AdbFastSourceStamp.OwnedFixedScript
                && arguments[6] == AdbFastSourceStamp.OwnedScriptArgument && AdbFastSourceStamp.IsCanonicalPathToken(arguments[7]),
            AdbCommandKind.ObserveDestinationFileLength =>
                HasBoundDevicePrefix(arguments, expectedCount: 8)
                && arguments[2] == "exec-out" && arguments[3] == "sh" && arguments[4] == "-c"
                && arguments[5] == AdbFixedScripts.DestinationLength
                && arguments[6] == "smartphone-destination-length" && IsCanonicalPathToken(arguments[7]),
            AdbCommandKind.ListOwnedFastPlanDirectory =>
                HasBoundDevicePrefix(arguments, expectedCount: 8) && arguments[1][0] != '0'
                && ulong.TryParse(arguments[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)
                && arguments[2] == "exec-out" && arguments[3] == "sh" && arguments[4] == "-c"
                && arguments[5] == AdbSelectedPlanReader.DirectoryScript && arguments[6] == AdbSelectedPlanReader.DirectoryCommand
                && AdbFastSourceStamp.IsCanonicalPathToken(arguments[7]),
            AdbCommandKind.ListDirectory =>
                HasBoundDevicePrefix(arguments, expectedCount: 8)
                && arguments[2] == "exec-out"
                && arguments[3] == "sh"
                && arguments[4] == "-c"
                && arguments[5] == AdbFixedScripts.ListDirectory
                && arguments[6] == "familysafe-list"
                && IsCanonicalPathToken(arguments[7]),
            AdbCommandKind.ReadCpuAbi =>
                HasBoundDevicePrefix(arguments, expectedCount: 5)
                && arguments[2] == "exec-out" && arguments[3] == "getprop" && arguments[4] == "ro.product.cpu.abi",
            AdbCommandKind.ReadAvailableSpace =>
                HasBoundDevicePrefix(arguments, expectedCount: 8)
                && arguments[2] == "exec-out" && arguments[3] == "sh" && arguments[4] == "-c"
                && arguments[5] == AdbFixedScripts.AvailableSpace
                && arguments[6] == "familysafe-space" && IsCanonicalPathToken(arguments[7]),
            AdbCommandKind.PrepareNativeRuntime =>
                HasBoundDevicePrefix(arguments, expectedCount: 8)
                && arguments[2] == "exec-out" && arguments[3] == "sh" && arguments[4] == "-c"
                && arguments[5] == AdbFixedScripts.PrepareNativeRuntime
                && arguments[6] == "familysafe-runtime" && IsNativePath(arguments[7], false),
            AdbCommandKind.PushNativeHelper =>
                HasBoundDevicePrefix(arguments, expectedCount: 5) && arguments[2] == "push"
                && System.IO.Path.IsPathFullyQualified(arguments[3]) && IsNativePath(arguments[4], true),
            AdbCommandKind.MakeNativeHelperExecutable =>
                HasBoundDevicePrefix(arguments, expectedCount: 8) && arguments[2] == "exec-out"
                && arguments[3] == "sh" && arguments[4] == "-c"
                && arguments[5] == AdbFixedScripts.MakeNativeHelperExecutable
                && arguments[6] == "familysafe-helper-mode" && IsNativePath(arguments[7], true),
            AdbCommandKind.ReadNativeHelperEvidence =>
                HasBoundDevicePrefix(arguments, expectedCount: 8)
                && arguments[2] == "exec-out" && arguments[3] == "sh" && arguments[4] == "-c"
                && arguments[5] == AdbFixedScripts.NativeHelperEvidence
                && arguments[6] == "familysafe-helper-evidence" && IsNativePath(arguments[7], true),
            AdbCommandKind.NativeDestinationOperation =>
                HasBoundDevicePrefix(arguments, arguments.Count) && arguments.Count is 10 or 11
                && arguments[2] == "exec-out" && arguments[3] == "sh" && arguments[4] == "-c"
                && arguments[5] == AdbFixedScripts.NativeDestinationResult && arguments[6] == "familysafe-native"
                && IsNativePath(arguments[7], true)
                && ((arguments[8] is "--mkdir" or "--stage" or "--probe" or "--probe-exclusive" or "--release-stage" && arguments.Count == 10)
                    || (arguments[8] is "--commit" or "--exclusive" or "--probe-named" or "--probe-exclusive-named" && arguments.Count == 11))
                && IsCanonicalPathToken(arguments[9])
                && (arguments.Count == 10 || (arguments[8] is "--probe-named" or "--probe-exclusive-named"
                    ? arguments[10].Length == 32 && arguments[10].All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
                    : IsCanonicalPathToken(arguments[10]))),
            _ => false,
        };

        if (!valid || arguments.Any(static argument => argument.Length == 0 || argument.Any(char.IsControl)))
        {
            throw new InvalidOperationException("ADB invocation violates the release-one typed command policy.");
        }
    }

    private static bool HasBoundDevicePrefix(IReadOnlyList<string> arguments, int expectedCount) =>
        arguments.Count == expectedCount
        && arguments[0] == "-t"
        && arguments[1].Length is > 0 and <= 20
        && arguments[1].All(char.IsAsciiDigit)
        && arguments[1].Any(static character => character != '0');

    private static bool IsNativePath(string path, bool executable)
    {
        try { AdbInvocation.EnsureNativeRuntimePath(path, executable); return true; }
        catch (Domain.DomainException) { return false; }
    }

    private static bool IsCanonicalPathToken(string token)
    {
        if (token.Length is 0 or > 8192 || token.Any(char.IsWhiteSpace))
        {
            return false;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(token);
            string path = System.Text.Encoding.UTF8.GetString(decoded);
            return System.Text.Encoding.UTF8.GetByteCount(path) == decoded.Length
                && Domain.CanonicalAndroidPath.Parse(path).Canonical == path;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (Domain.DomainException)
        {
            return false;
        }
    }
}
