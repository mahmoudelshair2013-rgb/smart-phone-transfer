using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    private static async ValueTask<(IReadOnlyList<JobAuditPipelineItem> Items, JobAuditPipelineCounts Counts)> ReadAuditPipelineAsync(
        SqliteConnection connection, SqliteTransaction transaction, JobAuditReport report, CancellationToken token)
    {
        List<JobAuditPipelineItem> items = [];
        TransferManifest manifest = report.Definition.Manifest;
        for (int index = 0; index < manifest.Plan.Entries.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            TransferEntry entry = manifest.Plan.Entries[index];
            if (entry.Kind != TransferEntryKind.File) continue;
            CheckpointRow? checkpoint = await ReadCheckpointRowAsync(connection, transaction, manifest.Plan.JobId,
                StageCreationRequest.ItemIdFor(manifest, index), token).ConfigureAwait(false);
            PublicationObservation? publication = checkpoint?.State == TransferItemState.Verified
                ? await ReadPublicationCoreAsync(connection, transaction, manifest, index, token).ConfigureAwait(false) : null;
            bool qualified = publication is not null && publication.Result?.Outcome == CommitOutcome.Published && publication.Readback?.MatchesExpected == true;
            items.Add(new(entry.DestinationRelativePath.ComparisonKey, checkpoint?.State, checkpoint?.Version ?? 0,
                checkpoint?.ActiveIntentId, checkpoint?.UpdatedUtc, publication?.IntentDigest, publication?.Readback?.Digest, qualified));
        }
        await using SqliteCommand counts = connection.CreateCommand();
        counts.Transaction = transaction;
        counts.CommandText = """
            SELECT (SELECT count(*) FROM transfer_checkpoints WHERE job_id=$job),
                (SELECT count(*) FROM journal_intents i LEFT JOIN journal_outcomes o ON i.intent_id=o.intent_id WHERE i.job_id=$job AND o.intent_id IS NULL),
                (SELECT count(*) FROM transfer_stages WHERE job_id=$job),
                (SELECT count(*) FROM transfer_stage_creations_v1 WHERE job_id=$job),
                (SELECT count(*) FROM transfer_publications_v1 WHERE job_id=$job),
                (SELECT count(*) FROM transfer_publication_results_v1 WHERE job_id=$job),
                (SELECT count(*) FROM transfer_publication_readbacks_v1 WHERE job_id=$job);
            """;
        counts.Parameters.AddWithValue("$job", manifest.Plan.JobId.ToString());
        await using SqliteDataReader read = await counts.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await read.ReadAsync(token).ConfigureAwait(false)) throw new TransferJournalException("JOB_AUDIT_PIPELINE_COUNTS_UNAVAILABLE");
        return (items, new(read.GetInt64(0), read.GetInt64(1), read.GetInt64(2), read.GetInt64(3),
            read.GetInt64(4), read.GetInt64(5), read.GetInt64(6)));
    }
}
