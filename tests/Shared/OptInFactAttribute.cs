using Xunit;

namespace FamilySafeTransfer.Testing;

public static class AcceptanceSwitches
{
    public const string LocalAdb = "FST_RUN_ADB_INTEGRATION";
    public const string DeviceWrites = "FST_RUN_DEVICE_WRITES";
    public const string AtomicPublication = "FST_RUN_ATOMIC_PUBLICATION_TESTS";
    public const string Scale = "FST_RUN_SCALE_TESTS";
}

/// <summary>Reports missing prerequisites as a real skipped test, never a passing early return.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class OptInFactAttribute : FactAttribute
{
    public OptInFactAttribute(string requiredSwitch, bool requiresWindows = true, string? additionalSwitch = null)
    {
        Skip = AcceptancePrerequisites.GetSkipReason(requiredSwitch, requiresWindows,
            OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable, additionalSwitch);
    }
}

internal static class AcceptancePrerequisites
{
    internal static string? GetSkipReason(string requiredSwitch, bool requiresWindows, bool isWindows,
        Func<string, string?> readEnvironment, string? additionalSwitch = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requiredSwitch);
        ArgumentNullException.ThrowIfNull(readEnvironment);
        if (additionalSwitch is not null) ArgumentException.ThrowIfNullOrWhiteSpace(additionalSwitch);

        if (requiresWindows && !isWindows) return "NOT_RUN: this acceptance test requires Windows.";
        if (!string.Equals(readEnvironment(requiredSwitch), "1", StringComparison.Ordinal))
            return $"NOT_RUN: explicit opt-in required; set {requiredSwitch}=1.";
        if (additionalSwitch is not null &&
            !string.Equals(readEnvironment(additionalSwitch), "1", StringComparison.Ordinal))
            return $"NOT_RUN: separate capability opt-in required; set {additionalSwitch}=1.";
        return null;
    }
}
