using System.Text;

namespace FamilySafeTransfer.Adb;

internal static class AdbBoundedOutput
{
    internal static bool ReserveBulkOutput(AdbCommandKind kind) => kind == AdbCommandKind.ListDirectory;

    internal static async Task<string> ReadAsync(StreamReader reader, int maximumCharacters, CancellationToken token,
        bool reserveBulkOutput = false)
    {
        const int blockCharacters = 4096;
        // The extra character distinguishes an exact-limit response from overflow. No builder for an empty pipe.
        char[] buffer = new char[Math.Min(blockCharacters, maximumCharacters + 1)];
        // Retain the reviewed large-inventory allocation strategy; adapt short frames and diagnostics only.
        StringBuilder? output = reserveBulkOutput ? new(Math.Min(maximumCharacters, 16_384)) : null;
        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (read == 0) return output?.ToString() ?? string.Empty;
            if ((output?.Length ?? 0) > maximumCharacters - read) throw new LimitExceededException();

            output ??= new StringBuilder(read);
            output.Append(buffer, 0, read);
        }
    }

    internal static async ValueTask WaitForExitAndDrainAsync(Task exit, Task stdout, Task stderr, CancellationToken token)
    {
        if (!exit.IsCompletedSuccessfully || !stdout.IsCompletedSuccessfully || !stderr.IsCompletedSuccessfully)
        {
            // An overflowing pipe can stop draining while the child keeps writing. A join that waits for
            // all three tasks before surfacing the fault can deadlock until the command's long deadline.
            await foreach (Task completed in Task.WhenEach(exit, stdout, stderr).WithCancellation(token).ConfigureAwait(false))
                await completed.ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
    }

    internal static async Task ObserveAfterAbortAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { /* Observe the abandoned wait/pipe; the command's failure was already selected. */ }
    }

    internal sealed class LimitExceededException : Exception;
}
