using System.Text.Json;
using System.Text.Json.Serialization;
using FamilySafeTransfer.Application;

namespace FamilySafeTransfer.Storage;

/// <summary>Persists a private presentation snapshot, not an authoritative journal or recovery record.</summary>
public static class LocalBatchReportWriter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static async ValueTask<string> WriteNewAsync(string ownedJobDirectory, BatchTransferReport report,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownedJobDirectory);
        ArgumentNullException.ThrowIfNull(report);
        if (!Guid.TryParse(report.JobId, out Guid id) || id == Guid.Empty)
            throw new ArgumentException("The report must be bound to a job ID.", nameof(report));

        string final = WindowsCommitPathPolicy.ValidateFinalPath(Path.Combine(ownedJobDirectory, $"{report.JobId}.report.json"));
        string directory = Path.GetDirectoryName(final)!;
        WindowsCommitPathPolicy.EnsureExistingLocalDirectoryChain(directory);
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(final) || Directory.Exists(final))
            throw new IOException("BATCH_REPORT_NAME_ALREADY_OCCUPIED");

        string pending = Path.Combine(directory, $".{id:N}-{Guid.NewGuid():N}.pending.report.json");
        await using (FileStream output = new(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(output, report, Options, cancellationToken).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
        }
        cancellationToken.ThrowIfCancellationRequested();
        WindowsCommitPathPolicy.EnsureExistingLocalDirectoryChain(directory);
        // The final name becomes visible only after complete serialization; never replace an existing report.
        File.Move(pending, final, overwrite: false);
        return final;
    }
}
