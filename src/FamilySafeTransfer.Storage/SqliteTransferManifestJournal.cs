using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    public async ValueTask StorePlanAsync(TransferPlan plan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ThrowIfDisposed();
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using JournalWriteConnection writer = await OpenWriterAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection connection = writer.Connection;
        using SqliteTransaction transaction = await BeginAdmittedWriteAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureManifestTablesAsync(connection, cancellationToken, transaction).ConfigureAwait(false);
        string json = SerializePlan(plan);

        await using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT OR IGNORE INTO transfer_plans(job_id, digest, plan_json) VALUES($job, $digest, $json);";
        insert.Parameters.AddWithValue("$job", plan.JobId.ToString());
        insert.Parameters.AddWithValue("$digest", plan.Digest);
        insert.Parameters.AddWithValue("$json", json);
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT digest FROM transfer_plans WHERE job_id=$job;";
        read.Parameters.AddWithValue("$job", plan.JobId.ToString());
        string? recordedDigest = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (!string.Equals(recordedDigest, plan.Digest, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Journal plan identity changed for an existing job.");
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string SerializePlan(TransferPlan plan) => JsonSerializer.Serialize(new
        {
            plan.SchemaVersion,
            plan.JobId,
            plan.Digest,
            plan.Direction,
            plan.Mode,
            plan.VerificationPolicy,
            plan.AndroidPublicationPolicy,
            plan.Source,
            plan.Destination,
            plan.Capabilities,
            Entries = plan.Entries.OrderBy(static entry => entry.DestinationRelativePath.ComparisonKey, StringComparer.Ordinal).Select(static entry => new
            {
                entry.SourcePath,
                RelativePath = entry.DestinationRelativePath.Value,
                entry.Kind,
                entry.Length,
            }),
        });

    public async ValueTask StoreStageAsync(JobId jobId, string itemId, StageHandle stage, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(stage);
        if (stage.JobId != jobId || string.IsNullOrWhiteSpace(stage.OwnershipToken))
        {
            throw new DomainException("Journal stage is not bound to its job.");
        }

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        await using JournalWriteConnection writer = await OpenWriterAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection connection = writer.Connection;
        using SqliteTransaction transaction = await BeginAdmittedWriteAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureManifestTablesAsync(connection, cancellationToken, transaction).ConfigureAwait(false);
        await using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO transfer_stages(job_id, item_id, endpoint, stage_path, ownership_token)
            VALUES($job, $item, $endpoint, $path, $token);
            """;
        insert.Parameters.AddWithValue("$job", jobId.ToString());
        insert.Parameters.AddWithValue("$item", NormalizeItemId(itemId));
        insert.Parameters.AddWithValue("$endpoint", (int)stage.Endpoint);
        insert.Parameters.AddWithValue("$path", stage.OpaquePath);
        insert.Parameters.AddWithValue("$token", stage.OwnershipToken);
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask EnsureManifestTablesAsync(SqliteConnection connection, CancellationToken token,
        SqliteTransaction transaction)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS transfer_plans (
                job_id TEXT PRIMARY KEY NOT NULL,
                digest TEXT NOT NULL,
                plan_json TEXT NOT NULL
            ) STRICT;
            CREATE TABLE IF NOT EXISTS transfer_stages (
                job_id TEXT NOT NULL REFERENCES transfer_plans(job_id),
                item_id TEXT NOT NULL,
                endpoint INTEGER NOT NULL,
                stage_path TEXT NOT NULL,
                ownership_token TEXT NOT NULL,
                PRIMARY KEY(job_id,item_id)
            ) STRICT;
            """;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
