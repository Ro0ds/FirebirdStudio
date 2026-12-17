using FirebirdStudio.Application.Sql;
using FirebirdStudio.Core.Database;
using FirebirdStudio.Application.Connections;

namespace FirebirdStudio.Infrastructure.Connections.Provider;

internal interface IFirebirdProviderConnection : IAsyncDisposable
{
    Task<DatabaseSchemaSnapshot> ReadSchemaSnapshotAsync(CancellationToken cancellationToken);
    Task<DatabaseAvailabilityMode> ReadAvailabilityModeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<GeneratorSyncPreview> PreviewGeneratorSyncAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<GeneratorSyncResult> ApplyGeneratorSyncAsync(GeneratorSyncEntry preview, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    Task OpenAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<DatabaseMetadataObject>> ReadMetadataAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<DatabaseMetadataObject>> ReadMetadataCategoryAsync(string category, CancellationToken cancellationToken);
    Task<IReadOnlyList<DatabaseMetadataObject>> ReadMetadataPageAsync(
        string category, int offset, int pageSize, CancellationToken cancellationToken);
    Task<IReadOnlyList<DatabaseMetadataObject>> SearchMetadataAsync(
        string searchTerm, string? kindFilter, CancellationToken cancellationToken);
    Task<IReadOnlyList<DatabaseMetadataObject>> ReadMetadataObjectDetailsAsync(
        string kind, string name, CancellationToken cancellationToken);
    Task<IReadOnlyList<DatabaseMetadataObject>> ReadSqlCompletionMetadataAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<DatabaseMetadataObject>> ReadSqlCompletionDomainsAsync(CancellationToken cancellationToken);
    Task<DatabaseTableDataPage> ReadTableDataPageAsync(
        string tableName, int offset, int pageSize, IReadOnlyList<object?>? cursorValues,
        bool previous, CancellationToken cancellationToken);
    Task<SqlExecutionResult> ExecuteSqlAsync(string sql, IReadOnlyDictionary<string, object?>? parameters, CancellationToken cancellationToken);
    Task<DatabaseTableDataPage> BrowseTablePageAsync(string tableName, int offset, int pageSize,
        IReadOnlyList<object?>? cursorValues, bool previous,
        Func<DatabaseTableDataPage, CancellationToken, Task> showPage, CancellationToken cancellationToken, GridFilter? filter = null) =>
        throw new NotSupportedException();
    Task<TableRecord?> ReadTableRecordAsync(string tableName, TableRecordKey key,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<bool> UpdateTableRecordAsync(string tableName, TableRecord original, IReadOnlyDictionary<string, string?> changes,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<SqlExecutionResult> ReadSqlPagesAsync(string sql, IReadOnlyDictionary<string, object?>? parameters,
        int pageSize, Func<SqlExecutionResult, CancellationToken, Task<bool>> continueAfterPage,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    ISqlEditorTransaction BeginEditorTransaction() => throw new NotSupportedException();
    string ServerVersion { get; }
}

internal interface IFirebirdProviderConnectionFactory
{
    IFirebirdProviderConnection Create(string connectionString);
}
