using FamilySafeTransfer.Application;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

/// <summary>The SQLite connection closes before its retained main-file/ancestor protection is released.</summary>
internal sealed class GuardedJournalReadConnection(SqliteConnection connection, WindowsJournalReadLease protection) : IAsyncDisposable
{
    private int _disposeStarted;
    internal SqliteConnection Connection { get; } = connection;
    internal WindowsJournalReadLease PathLease => protection;

    internal static async ValueTask<GuardedJournalReadConnection?> OpenAsync(string configuredConnectionString,
        IWindowsHandleInformationReader information, IWindowsOpenedPathReader paths, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SqliteConnectionStringBuilder builder = new(configuredConnectionString)
        { Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false };
        string directory = Path.GetDirectoryName(builder.DataSource) ?? throw new TransferJournalException("JOURNAL_READ_PATH_UNSUPPORTED");
        // Preserve the established read-only API rejection (including the extended namespace), before filesystem inspection.
        if (!Path.IsPathFullyQualified(directory) || directory.StartsWith("\\\\", StringComparison.Ordinal))
            throw new TransferJournalException("RECONCILIATION_JOURNAL_PATH_UNSUPPORTED");
        WindowsJournalReadLease? protection = WindowsJournalReadLease.OpenExistingDatabase(directory, information, paths, token);
        if (protection is null) return null;
        SqliteConnection connection = new(builder.ToString());
        try
        {
            if (!string.Equals(builder.DataSource, protection.DatabasePath, StringComparison.OrdinalIgnoreCase))
                throw new TransferJournalException("JOURNAL_READ_PATH_BINDING_CHANGED");
            await connection.OpenAsync(token).ConfigureAwait(false); protection.Validate();
            await using SqliteCommand settings = connection.CreateCommand();
            settings.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF; PRAGMA busy_timeout=5000;";
            await settings.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            protection.Validate(); token.ThrowIfCancellationRequested();
            return new(connection, protection);
        }
        catch
        {
            try { await connection.DisposeAsync().ConfigureAwait(false); }
            finally { protection.Dispose(); }
            throw;
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        try { protection.Validate(); }
        finally
        {
            try { await Connection.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                try { protection.Validate(); }
                finally { protection.Dispose(); }
            }
        }
    }
}
