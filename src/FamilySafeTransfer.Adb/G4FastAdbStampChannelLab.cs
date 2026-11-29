#if FST_G4_JOURNAL_LAB
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace FamilySafeTransfer.Adb;

/// <summary>A single fixed, read-only metadata request. No negotiation to a weaker protocol and no retry.</summary>
internal static class G4FastAdbStampChannelLab
{
    private const int MaximumServiceBytes = 4096;
    private const int FrameHeaderBytes = 5;
    private const byte Stdout = 1;
    private const byte Exit = 3;

    internal static async ValueTask<AdbExecutionResult> ExecuteAsync(Func<CancellationToken, ValueTask<Stream>> connectOwned,
        AdbInvocation command, CancellationToken token, TimeSpan? testDeadline = null)
    {
        token.ThrowIfCancellationRequested();
        if (command.Kind != AdbCommandKind.G4ReadFastSourceStamp)
            throw new AdbTransportException("FAST_STAMP_COMMAND_REFUSED");
        AdbReleaseCommandPolicy.EnsureInvocationAllowed(command);
        IReadOnlyList<string> args = command.Arguments;
        string transport = args[1];
        if (!ulong.TryParse(transport, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id)
            || id == 0 || id.ToString(CultureInfo.InvariantCulture) != transport)
            throw new AdbTransportException("FAST_STAMP_TRANSPORT_INVALID");
        // The command policy pins the script and label and accepts only a canonical path token.
        // Quote the fixed script, then send the path as one base64 argument, never shell text.
        if (Convert.FromBase64String(args[7]).Length > G4FastAdbReceiveLab.MaximumRemotePathBytes)
            throw new AdbTransportException("FAST_STAMP_PATH_TOO_LONG");
        string service = "shell,v2,raw:sh -c " + Quote(args[5]) + " " + Quote(args[6]) + " " + Quote(args[7]);
        if (service.Length > MaximumServiceBytes)
            throw new AdbTransportException("FAST_STAMP_SERVICE_TOO_LONG");

        var start = Stopwatch.GetTimestamp();
        var header = new byte[FrameHeaderBytes];
        var stdout = new byte[G4FastDownloadSourceLab.MaximumFrameCharacters];
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(testDeadline ?? AdbExecutionLimits.For(command.Kind).Deadline);
        CancellationToken readToken = deadline.Token;
        try
        {
            await using Stream stream = await connectOwned(readToken).ConfigureAwait(false);
            await SendServiceAsync(stream, "host:transport-id:" + transport, header, readToken).ConfigureAwait(false);
            await SendServiceAsync(stream, service, header, readToken).ConfigureAwait(false);

            int used = 0;
            while (true)
            {
                await stream.ReadExactlyAsync(header.AsMemory(), readToken).ConfigureAwait(false);
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1));
                if (header[0] == Stdout && length > 0 && length <= (uint)(stdout.Length - used))
                {
                    await stream.ReadExactlyAsync(stdout.AsMemory(used, (int)length), readToken).ConfigureAwait(false);
                    used += (int)length;
                    continue;
                }

                if (header[0] != Exit || length != 1 || used == 0)
                    throw new AdbTransportException("FAST_STAMP_FRAME_REFUSED");
                await stream.ReadExactlyAsync(header.AsMemory(0, 1), readToken).ConfigureAwait(false);
                if (header[0] != 0)
                    throw new AdbTransportException("FAST_STAMP_REMOTE_EXIT_FAILED");
                if (await stream.ReadAsync(header.AsMemory(0, 1), readToken).ConfigureAwait(false) != 0)
                    throw new AdbTransportException("FAST_STAMP_TRAILING_DATA");
                for (int i = 0; i < used; i++)
                    if (stdout[i] > 0x7f) throw new AdbTransportException("FAST_STAMP_NON_ASCII");
                readToken.ThrowIfCancellationRequested();
                return new(command.Kind, AdbExecutionOutcome.Succeeded, 0, Encoding.ASCII.GetString(stdout, 0, used),
                    string.Empty, Stopwatch.GetElapsedTime(start), "FAST_STAMP_SHELL_V2_COMPLETE");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new AdbTransportException("FAST_STAMP_TIMEOUT");
        }
        catch (Exception ex) when ((ex is IOException && ex is not AdbTransportException) || ex is SocketException)
        {
            throw new AdbTransportException("FAST_STAMP_CONNECTION_OR_FRAME_LOST");
        }
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static async ValueTask SendServiceAsync(Stream stream, string service, byte[] header, CancellationToken token)
    {
        byte[] request = Encoding.ASCII.GetBytes(service.Length.ToString("X4", CultureInfo.InvariantCulture) + service);
        await stream.WriteAsync(request.AsMemory(), token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(header.AsMemory(0, 4), token).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual("OKAY"u8))
            throw new AdbTransportException("FAST_STAMP_SERVICE_REFUSED");
    }
}
#endif
