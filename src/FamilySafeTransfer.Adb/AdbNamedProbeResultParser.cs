using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

/// <summary>Fixed compound probe receipt, not proof of future durability, a writer lock or cleanup authority.</summary>
public static class AdbNamedProbeResultParser
{
    public static int Parse(string output, JobActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(output); ArgumentNullException.ThrowIfNull(request);
        if (request.Kind != JobActionKind.NamedProbePreflight || output.Length > 1024)
            throw new InvalidDataException("Named Android probe has invalid scope or framing.");
        const string heartbeat = "FSTH1\0";
        int offset = 0;
        while (output.AsSpan(offset).StartsWith(heartbeat, StringComparison.Ordinal)) offset += heartbeat.Length;
        ReadOnlySpan<char> frame = output.AsSpan(offset);
        string mode = request.Manifest.Plan.AndroidPublicationPolicy == AndroidPublicationPolicy.ExplicitExclusiveCreate ? "exclusive" : "atomic";
        string expected = $"FSTP1\0{request.OwnershipToken}\0{mode}\0COLLISION_PRESERVED\0PUBLISHED_READBACK\0ARTIFACTS_ABSENT\0FSTC1\0" + "0\0";
        if (frame.SequenceEqual(expected.AsSpan())) return 0;
        // A failure may have no completion receipt. Exit zero alone can never confirm the named probe.
        int status = AdbNativeResultParser.Parse(frame.ToString());
        if (status == 0) throw new InvalidDataException("Named Android probe completion receipt is missing.");
        return status;
    }
}
