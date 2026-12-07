#if FST_G4_JOURNAL_LAB
using System.Buffers.Binary;
using System.Text;
using FamilySafeTransfer.Application;

namespace FamilySafeTransfer.Adb;

internal static class G4SourceReaderInstallWireLab
{
    private const int FixedReceiptBytes = 103;
    private const string VerifyOnly = "[ \"$#\" -eq 5 ] || exit 80; " + G4DescriptorSourceChannelLab.VerifyHelper
        + "printf 'FSTSI2\\0%s' \"$5\"";
    private static readonly Lazy<string> InstallScript = new(LoadFixedScript);

    internal static async ValueTask<string> InstallAsync(Stream wire, G4SourceReaderInstallIntent intent,
        ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (bytes.Length != intent.Bytes) throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_BYTES_REFUSED");
        Guid challenge = Guid.NewGuid();
        string service = Shell(InstallScript.Value, "fst-source-install")
            + FormattableString.Invariant($"{intent.Job} {intent.Instance:N} {intent.Bytes} {intent.Bytes + 1} {intent.Sha256} {challenge:N}");
        await BeginAsync(wire, intent, service, token).ConfigureAwait(false);
        var frame = new byte[5 + bytes.Length + 5]; // One small stdin packet followed by exactly one CloseStdin.
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(1), (uint)bytes.Length);
        bytes.CopyTo(frame.AsMemory(5));
        frame[5 + bytes.Length] = 4;
        await wire.WriteAsync(frame.AsMemory(), token).ConfigureAwait(false);
        byte[] observation = await AdbDescriptorReadWire.ReadFixedOutputAsync(wire,
            FixedReceiptBytes + G4SourceReaderInstallIntent.NameLength, token).ConfigureAwait(false);
        byte[] digest = Encoding.ASCII.GetBytes($"FSTSI1\0{challenge:N}{intent.Job}{intent.Instance:N}");
        string name = Encoding.ASCII.GetString(observation.AsSpan(FixedReceiptBytes));
        if (!observation.AsSpan(0, FixedReceiptBytes).SequenceEqual(digest) || !G4SourceReaderInstallIntent.IsExecutableName(name))
            throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_RECEIPT_UNCONFIRMED");
        return name;
    }

    internal static async ValueTask RequireReadbackAsync(Stream wire, G4SourceReaderInstallIntent intent, string name, CancellationToken token)
    {
        if (!G4SourceReaderInstallIntent.IsExecutableName(name))
            throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_NAME_UNCONFIRMED");
        Guid challenge = Guid.NewGuid();
        // Verification only: same descriptor/type/mode/digest checks used by the launch guard, no exec or write.
        string service = Shell(VerifyOnly, "fst-source-readback")
            + FormattableString.Invariant($"{intent.RemoteDirectory}/{name} {intent.Bytes} {intent.Bytes + 1} {intent.Sha256} {challenge:N}");
        await BeginAsync(wire, intent, service, token).ConfigureAwait(false);
        byte[] result = await AdbDescriptorReadWire.ReadFixedOutputAsync(wire, 39, token).ConfigureAwait(false);
        if (!result.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes($"FSTSI2\0{challenge:N}")))
            throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_READBACK_UNCONFIRMED");
    }

    private static async ValueTask BeginAsync(Stream wire, G4SourceReaderInstallIntent intent, string service, CancellationToken token)
    {
        if (!wire.CanRead || !wire.CanWrite || service.Length > 4096)
            throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_WIRE_REFUSED");
        await G4DescriptorSourceChannelLab.SendAsync(wire, "host:transport-id:" + intent.Device.TransportId, token).ConfigureAwait(false);
        await G4DescriptorSourceChannelLab.SendAsync(wire, service, token).ConfigureAwait(false);
    }

    private static string Shell(string script, string label) =>
        "shell,v2,raw:/system/bin/sh -c '" + script.Replace("'", "'\\''", StringComparison.Ordinal) + "' " + label + ' ';

    private static string LoadFixedScript()
    {
        using Stream stream = typeof(G4SourceReaderInstallWireLab).Assembly.GetManifestResourceStream(
            "FamilySafeTransfer.Adb.Native.install_source_reader_lab.sh")
            ?? throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_SCRIPT_MISSING");
        if (stream.Length is < 1 or > 3072) throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_SCRIPT_LENGTH");
        using StreamReader reader = new(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        string script = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
        if (script.Any(static c => c is '\r' or '\0' || c > 127))
            throw new AdbTransportException("FAST_DESCRIPTOR_INSTALL_SCRIPT_INVALID");
        return script;
    }
}
#endif
