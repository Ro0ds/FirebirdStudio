using FirebirdStudio.Core.Connections;
using FirebirdStudio.Core.Database;
using FirebirdStudio.Application.Sql;

namespace FirebirdStudio.Application.Connections;

public sealed record ConnectionSessionInfo(
    Guid ProfileId,
    string ProfileName,
    string ServerVersion,
    DateTimeOffset ConnectedAt);

public sealed record ConnectionSessionResult(
    bool Succeeded,
    ConnectionSessionInfo? Session,
    string Message,
    string? Diagnostics = null);

public sealed record SqlExecutionResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows,
    int RowsAffected,
    bool HasMoreRows,
    TimeSpan Elapsed)
{
    /// <summary>Comparable values for the materialized cells, with null for SQL NULL or unavailable values.</summary>
    public IReadOnlyList<IReadOnlyList<IComparable?>>? SortValues { get; init; }
    public string? ExecutionPlan { get; init; }
    public IReadOnlyDictionary<(int Row, int Column), BlobCell>? Blobs { get; init; }
    public string? RecordTable { get; init; }
    public IReadOnlySet<string>? RecordColumns { get; init; }
    public IReadOnlyList<TableRecordKey?>? RecordKeys { get; init; }
    public bool HasUnavailableBlobs { get; init; }
}

public sealed record SqlScriptCommand(string Sql, int Line, IReadOnlyDictionary<string, object?>? Parameters,
    SqlScriptTransactionControl Control = SqlScriptTransactionControl.None);

public interface ISqlEditorTransaction : IAsyncDisposable
{
    bool IsOpen { get; }
    Task<SqlExecutionResult> ExecuteAsync(string sql, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken);
    Task<SqlExecutionResult> ReadPagesAsync(string sql, IReadOnlyDictionary<string, object?>? parameters, int pageSize,
        Func<SqlExecutionResult, CancellationToken, Task<bool>> continueAfterPage, CancellationToken cancellationToken);
    Task<bool> StageTableRecordDeletionAsync(string tableName, TableRecord original, CancellationToken cancellationToken);
    Task FinishAsync(bool commit);
}

/// <summary>Owns long-lived Firebird sessions independently from connection testing.</summary>
public interface IFirebirdSessionManager
{
    Task<ConnectionSessionResult> ConnectAsync(
        ConnectionProfile profile,
        string password,
        CancellationToken cancellationToken = default);

    Task DisconnectAsync(Guid profileId, CancellationToken cancellationToken = default);

    IReadOnlyList<ConnectionSessionInfo> GetActiveSessions();
    DatabaseOperationCoordinator.Work? TryTrackSessionWork(ConnectionSessionInfo session, DatabaseWorkKind kind);
    Task<DatabaseAvailabilityObservation> ObserveAvailabilityAsync(ConnectionSessionInfo session, CancellationToken cancellationToken = default);
    Task<DatabaseAvailabilityObservation> ObserveAvailabilityAsync(ConnectionProfile profile, string password, CancellationToken cancellationToken = default);

    Task<DatabaseSchemaSnapshot> GetSchemaSnapshotAsync(ConnectionSessionInfo session, CancellationToken cancellationToken);
    Task<GeneratorSyncPreview> PreviewGeneratorSyncAsync(ConnectionSessionInfo session, CancellationToken cancellationToken);
    Task<GeneratorSyncResult> ApplyGeneratorSyncAsync(
        ConnectionSessionInfo session, GeneratorSyncEntry preview, CancellationToken cancellationToken);

    Task<IReadOnlyList<DatabaseMetadataObject>> GetMetadataAsync(
        Guid profileId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DatabaseMetadataObject>> GetMetadataCategoryAsync(
        Guid profileId, string category, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DatabaseMetadataObject>> GetMetadataPageAsync(
        Guid profileId,
        string category,
        int offset,
        int pageSize,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DatabaseMetadataObject>> SearchMetadataAsync(
        Guid profileId,
        string searchTerm,
        CancellationToken cancellationToken = default,
        string? kindFilter = null);

    Task<IReadOnlyList<DatabaseMetadataObject>> GetMetadataObjectDetailsAsync(
        Guid profileId,
        string kind,
        string name,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DatabaseMetadataObject>> GetSqlCompletionMetadataAsync(
        Guid profileId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DatabaseMetadataObject>> GetSqlCompletionDomainsAsync(
        Guid profileId,
        CancellationToken cancellationToken = default);

    Task<DatabaseTableDataPage> GetTableDataPageAsync(
        Guid profileId,
        string tableName,
        int offset,
        int pageSize,
        IReadOnlyList<object?>? cursorValues = null,
        bool previous = false,
        CancellationToken cancellationToken = default);

    Task<SqlExecutionResult> ExecuteSqlAsync(
        Guid profileId,
        string sql,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, object?>? parameters = null,
        ConnectionSessionInfo? expectedSession = null,
        bool allowParallel = false);

    Task BrowseTablePageAsync(Guid profileId, string tableName, int offset, int pageSize,
        IReadOnlyList<object?>? cursorValues, bool previous,
        Func<DatabaseTableDataPage, CancellationToken, Task> showPage, CancellationToken cancellationToken, GridFilter? filter = null);

    Task<TableRecord?> ReadTableRecordAsync(ConnectionSessionInfo session, string tableName, TableRecordKey key,
        CancellationToken cancellationToken);

    Task<bool> UpdateTableRecordAsync(ConnectionSessionInfo session, string tableName, TableRecord original,
        IReadOnlyDictionary<string, string?> changes, CancellationToken cancellationToken);

    Task<SqlExecutionResult> ReadSqlPagesAsync(
        ConnectionSessionInfo session, string sql, IReadOnlyDictionary<string, object?>? parameters,
        int pageSize, Func<SqlExecutionResult, CancellationToken, Task<bool>> continueAfterPage,
        CancellationToken cancellationToken);

    Task<SqlExecutionResult> ExecuteScriptAsync(
        ConnectionSessionInfo session, IReadOnlyList<SqlScriptCommand> commands,
        Func<int, SqlExecutionResult?, Task> reportProgress, CancellationToken cancellationToken,
        ISqlEditorTransaction? transaction = null);

    Task<ISqlEditorTransaction> OpenEditorTransactionAsync(ConnectionSessionInfo session, CancellationToken cancellationToken);
}
