using System.Globalization;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

public sealed partial class AdbAndroidTransport : IAndroidDescriptorEvidenceReader
{
    /// <summary>A metadata-only point sample for an exact Android upload stage or final. It grants no authority.</summary>
    public async ValueTask<long> ObserveDestinationFileLengthAsync(ReconciliationTarget target, CancellationToken cancellationToken)
    {
        AdbExecutionResult result = await _runner.ExecuteAsync(AdbInvocation.ObserveDestinationFileLength(target),
            cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result);
        cancellationToken.ThrowIfCancellationRequested();
        return AdbDestinationLengthParser.Parse(result.StandardOutput);
    }

    public async ValueTask<ReconciliationObservation> ReadDescriptorEvidenceAsync(ReconciliationTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Endpoint.Kind != EndpointKind.Android || target.Endpoint.Device is not { } device)
            throw new DomainException("Android descriptor observation requires an exact Android target.");
        DateTimeOffset started = DateTimeOffset.UtcNow;
        AdbExecutionResult result = await _runner.ExecuteAsync(AdbInvocation.ReadDescriptorEvidence(device,
            CanonicalAndroidPath.Parse(target.Path)), cancellationToken).ConfigureAwait(false);
        EnsureSuccess(result); cancellationToken.ThrowIfCancellationRequested();
        return AdbDescriptorEvidenceParser.Parse(target, result.StandardOutput, started, DateTimeOffset.UtcNow);
    }
}

internal static class AdbDestinationLengthParser
{
    internal const int MaximumFrameCharacters = 64;

    internal static long Parse(string output)
    {
        if (output.Length > MaximumFrameCharacters) throw new InvalidDataException("ANDROID_LENGTH_FRAME_INVALID");
        string[] fields = output.Split('\0');
        if (fields.Length != 3 || fields[0] != "FSTLEN1" || fields[2].Length != 0
            || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long length)
            || length < 0 || fields[1] != length.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException("ANDROID_LENGTH_FRAME_INVALID");
        return length;
    }
}

public static class AdbDescriptorEvidenceParser
{
    internal const int MaximumFrameCharacters = 1024;

    public static ReconciliationObservation Parse(ReconciliationTarget target, string output, DateTimeOffset started, DateTimeOffset completed)
    {
        ArgumentNullException.ThrowIfNull(target); ArgumentNullException.ThrowIfNull(output);
        if (target.Endpoint.Kind != EndpointKind.Android || output.Length > MaximumFrameCharacters) throw new InvalidDataException("ANDROID_DESCRIPTOR_FRAME_INVALID");
        string[] fields = output.Split('\0');
        if (fields.Length != 5 || fields[0] != "FSTD1" || fields[4].Length != 0 || fields[1] != fields[2])
            throw new InvalidDataException("ANDROID_DESCRIPTOR_FRAME_OR_STABILITY_INVALID");
        string[] stat = fields[1].Split(':');
        if (stat.Length != 6 || !ulong.TryParse(stat[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong device) || device == 0
            || !ulong.TryParse(stat[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong inode) || inode == 0
            || !long.TryParse(stat[2], NumberStyles.None, CultureInfo.InvariantCulture, out long length) || length < 0
            || stat[3].Length is 0 or > 8 || !uint.TryParse(stat[3], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint mode)
            || (mode & 0xf000) != 0x8000
            || !long.TryParse(stat[4], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)
            || !long.TryParse(stat[5], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            throw new InvalidDataException("ANDROID_DESCRIPTOR_STAT_INVALID");
        try
        {
            FileEvidence file = new(length, new Sha256Digest(fields[3]), completed, "AndroidDescriptor/FD3/SHA-256");
            FileObjectIdentityEvidence identity = FileObjectIdentityEvidence.AndroidRead(target, file,
                device.ToString("x16", CultureInfo.InvariantCulture), inode.ToString("x16", CultureInfo.InvariantCulture), started, completed);
            return ReconciliationObservation.Capture(target, ReconciliationObjectKind.File, file, identity);
        }
        catch (DomainException) { throw new InvalidDataException("ANDROID_DESCRIPTOR_CONTENT_OR_WINDOW_INVALID"); }
    }
}
