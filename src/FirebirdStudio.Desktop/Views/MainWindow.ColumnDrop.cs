using Avalonia.Controls;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using FirebirdStudio.Core.Database;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed record PendingColumnDrop(ConnectionSessionInfo Session, DatabaseMetadataObject Table,
        IReadOnlyList<string> Columns, string Sql, IReadOnlyList<(string Name, string Details)> Baseline);

    private PendingColumnDrop? _pendingColumnDrop;

    private async Task DropTableColumnAsync(TableInspectorView inspector, DatabaseMetadataObject table, string column)
    {
        if (inspector.PendingPageLifetime is not null || inspector.IsEditingRow ||
            _sessionManager.GetActiveSessions().FirstOrDefault(session => session.ProfileId == inspector.Profile.Id) is not { } session)
            return;

        var sql = $"ALTER TABLE {FirebirdDdlPreview.QuoteIdentifier(table.Name)} DROP {FirebirdDdlPreview.QuoteIdentifier(column)};";
        await ConfirmAndStageColumnDropAsync(this, session, table, [column], sql);
    }

    private async Task<bool> ConfirmAndStageColumnDropAsync(Window owner, ConnectionSessionInfo session,
        DatabaseMetadataObject table, IReadOnlyList<string> columns, string sql)
    {
        if (!TryAdmitDestructiveOperation(session))
            return false;

        var staged = false;
        _stagingRecordDeletion = true;
        try
        {
            var dialog = new StageRecordDeletionWindow(table.Name, session.ProfileName, string.Join(", ", columns), async () =>
            {
                if (!_sessionManager.GetActiveSessions().Contains(session))
                    throw new InvalidOperationException(T("TableDropConnectionChanged"));

                var baseline = await ReadColumnDropBaselineAsync(session, table);
                if (baseline.Count == 0)
                    throw new InvalidOperationException(T("TableDropDefinitionChanged"));
                _pendingColumnDrop = new(session, table, columns, sql, baseline);
                staged = true;
                UpdatePendingRecordDeletionBanner();
                return true;
            }, schemaSql: sql);
            await dialog.ShowDialog(owner);
            return staged;
        }
        finally
        {
            _stagingRecordDeletion = false;
            UpdatePendingRecordDeletionBanner();
        }
    }

    private async Task FinishPendingColumnDropAsync(PendingColumnDrop pending, bool apply)
    {
        if (!apply)
        {
            _pendingColumnDrop = null;
            UpdatePendingRecordDeletionBanner();
            ShowFooterNotification(T("TableDropDiscarded"), "information");
            return;
        }

        var session = pending.Session;
        var inspectors = _tableInspectors.Values
            .Where(inspector => inspector.Profile.Id == session.ProfileId && inspector.TableName == pending.Table.Name)
            .ToArray();
        if (inspectors.Any(inspector => inspector.PendingPageLifetime is not null || inspector.IsEditingRow))
        {
            ShowFooterNotification(T("TableDropWaitForData"), "warning");
            return;
        }

        _finishingRecordDeletion = true;
        UpdatePendingRecordDeletionBanner();
        var released = new List<(TableInspectorView Inspector, int Revision)>();
        Exception? failure = null;
        try
        {
            foreach (var inspector in inspectors)
            {
                inspector.ReleasePage();
                released.Add((inspector, inspector.Revision));
            }

            foreach (var editor in _sqlEditors.ToArray())
                if (editor.Output is { } output && output.ResultSession == session &&
                    output.Results.ContainsRecordTable(pending.Table.Name))
                    await CloseSqlResultPagesAsync(editor, keepHistory: true);

            var current = await ReadColumnDropBaselineAsync(session, pending.Table);
            if (!current.SequenceEqual(pending.Baseline))
                throw new InvalidOperationException(T("TableDropDefinitionChanged"));

            await Task.Run(() => FirebirdSchemaComparison.ApplyAsync(_sessionManager, session, pending.Sql, CancellationToken.None));
            _pendingColumnDrop = null;
            UpdatePendingRecordDeletionBanner();
            _completionMetadataCache.Remove(session.ProfileId);
            _completionDomainCache.Remove(session.ProfileId);
            await InvalidateResultsForChangedTableAsync(session, pending.Table.Name, T("TableDropResultsRefresh"));
            ShowFooterNotification(T("TableDefinitionSaved"), "success");
        }
        catch (Exception error)
        {
            // The schema script runner rolls back the open transaction on failure.
            _pendingColumnDrop = null;
            failure = error;
        }
        finally
        {
            try
            {
                foreach (var (inspector, revision) in released)
                    if (_tableInspectors.ContainsValue(inspector) && inspector.Revision == revision)
                        await LoadTableInspectorDetailsAsync(inspector, pending.Table);
            }
            finally
            {
                _finishingRecordDeletion = false;
                UpdatePendingRecordDeletionBanner();
                if (failure is SchemaMigrationException migrationError)
                    ReportError(T("TableApplySchemaChange"), migrationError, expandDetails: true,
                        detailsPrefix: T("TableDropFailedStatement", migrationError.Command.Line, migrationError.Command.Sql) +
                        Environment.NewLine + Environment.NewLine);
                else if (failure is not null)
                    ReportError(T("TableApplySchemaChange"), failure, expandDetails: true);
            }
        }
    }
    private async Task<IReadOnlyList<(string Name, string Details)>> ReadColumnDropBaselineAsync(
        ConnectionSessionInfo session, DatabaseMetadataObject table)
    {
        var details = await Task.Run(() =>
            _sessionManager.GetMetadataObjectDetailsAsync(session.ProfileId, table.Kind, table.Name));
        if (!_sessionManager.GetActiveSessions().Contains(session))
            throw new InvalidOperationException(T("TableDropConnectionChanged"));

        return details.Where(item => item.Kind == "Column")
            .Concat(details.FirstOrDefault(item => item.Kind == "Constraint group")?.Children ?? [])
            .OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Name, StringComparer.Ordinal)
            .Select(item => (item.Name, item.Details)).ToArray();
    }
}
