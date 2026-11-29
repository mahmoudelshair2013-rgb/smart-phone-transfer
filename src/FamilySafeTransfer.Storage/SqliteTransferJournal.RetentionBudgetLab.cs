#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Application;
using Microsoft.Data.Sqlite;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    private static readonly AsyncLocal<RetainedWalLabBudget?> PipelineBudget = new();

    /// <summary>Only used by an isolated, non-distributable lab. A per-admission bound, not a quota.</summary>
    public static RetainedWalLabBudget? G4PipelineLabBudget
    {
        get => PipelineBudget.Value;
        set => PipelineBudget.Value = value;
    }

    public sealed class RetainedWalLabBudget
    {
        private const long MaximumFixtureExtent = 8L * 1024 * 1024;
        private readonly string _databasePath;
        private readonly Func<long>? _availableBytesCeiling;

        public RetainedWalLabBudget(string databasePath, long extentCeilingBytes, long allowancePerWriteBytes,
            long minimumFreeBytes, Func<long>? availableBytesCeiling = null)
        {
            if (!Path.IsPathFullyQualified(databasePath) || databasePath.StartsWith("\\\\", StringComparison.Ordinal)
                || Path.GetFullPath(databasePath) != databasePath || Path.GetFileName(databasePath) != DatabaseFileName)
                throw new ArgumentException("The lab needs the exact test journal path.", nameof(databasePath));
            if (extentCeilingBytes <= 0 || extentCeilingBytes > MaximumFixtureExtent || allowancePerWriteBytes <= 0
                || allowancePerWriteBytes >= extentCeilingBytes || minimumFreeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(extentCeilingBytes), "Invalid bounded lab budget.");
            _databasePath = databasePath;
            ExtentCeilingBytes = extentCeilingBytes;
            AllowancePerWriteBytes = allowancePerWriteBytes;
            MinimumFreeBytes = minimumFreeBytes;
            _availableBytesCeiling = availableBytesCeiling;
        }

        public long ExtentCeilingBytes { get; }
        public long AllowancePerWriteBytes { get; }
        public long MinimumFreeBytes { get; }

        internal void RequireAdmission(SqliteConnection connection, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!string.Equals(connection.DataSource, _databasePath, StringComparison.OrdinalIgnoreCase))
                throw new TransferJournalException("G4_WAL_LAB_SCOPE_MISMATCH");

            long available;
            long extent;
            try
            {
                DriveInfo drive = new(Path.GetPathRoot(_databasePath)!);
                if (drive.DriveType != DriveType.Fixed) throw new IOException("G4_WAL_LAB_NOT_FIXED_STORAGE");
                available = drive.AvailableFreeSpace;
                // An injected shortage cannot give the test more space than the real volume has.
                if (_availableBytesCeiling is not null) available = Math.Min(available, _availableBytesCeiling());
                // Observe the actual SQLite Windows file handles while the same write transaction is live.
                extent = SqliteWindowsWalBindingLab.Measure(connection, _databasePath);
                G4CheckpointLabObserver?.Invoke("pipelineWalEngineBound", 0);
            }
            catch (TransferJournalException) { throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { throw new TransferJournalException("G4_WAL_LAB_SAMPLE_UNAVAILABLE", exception); }

            token.ThrowIfCancellationRequested();
            if (available < MinimumFreeBytes || available - MinimumFreeBytes < AllowancePerWriteBytes)
                throw new TransferJournalException("G4_WAL_LAB_FREE_HEADROOM_REFUSED");
            if (extent > ExtentCeilingBytes - AllowancePerWriteBytes)
                throw new TransferJournalException("G4_WAL_LAB_RETAINED_EXTENT_REFUSED");
        }

    }
}
#endif
