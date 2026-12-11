using Avalonia.Controls;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Core.Database;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task ChangeSqlResultRecordAsync(SqlEditorState editor, SqlEditorOutput output, bool delete)
    {
        var results = output.Results;
        if (results.IsEditingRecord || editor.IsClosing || editor.FinishingTransaction ||
            editor.Running is not null || editor.Pending.Count > 0 ||
            editor.Transaction?.IsOpen == true || output.ResultSession is not { } session ||
            results.SelectedRecord is not { } selection ||
            (delete ? !CanStageDeletion() : IsRowPendingDeletion(session, selection.Table, selection.Key)))
            return;

        var action = T(delete ? "TableDeleteRow" : "TableEditRow");
        results.SetEditingRecord(true);
        try
        {
            var record = await Task.Run(() => _sessionManager.ReadTableRecordAsync(
                session, selection.Table, selection.Key, CancellationToken.None));
            if (editor.IsClosing || editor.Running is not null || !Equals(results.SelectedRecord, selection))
                return;
            if (record is null)
            {
                ReportInformation(action, T("TableRecordChanged"), editor);
                return;
            }

            if (delete)
            {
                var outcome = await ConfirmAndStageRecordDeletionAsync(session, selection.Table, record);
                if (outcome == RecordDeletionOutcome.Stale)
                    ReportInformation(action, T("TableRecordChanged"), editor);
                return;
            }
            else
            {
                record = record with { Fields = record.Fields.Where(field => selection.Columns.Contains(field.Name)).ToArray() };
                if (record.Fields.Count == 0)
                {
                    ReportInformation(action, T("TableRecordNoEditableFields"), editor);
                    return;
                }

                var dialog = new TableRecordEditorWindow(selection.Table, record, changes =>
                    Task.Run(() => _sessionManager.UpdateTableRecordAsync(session, selection.Table, record, changes, CancellationToken.None)));
                if (!await dialog.ShowDialog<bool>(this))
                    return;
            }

            if (!editor.IsClosing && editor.Running is null && Equals(results.SelectedRecord, selection))
            {
                await CloseSqlResultPagesAsync(editor);
                var message = T("SqlResultRecordSaved");
                results.ShowRecordChanged(message);
                ShowFooterNotification(message, "success");
            }
        }
        catch (Exception error)
        {
            ReportError(action, error, editor: editor);
        }
        finally
        {
            results.SetEditingRecord(false);
        }
    }

    private void ConfigureTableRecordMenus(TableInspectorView inspector, DatabaseMetadataObject table)
    {
        if (table.Kind == "Tables")
            inspector.Fields.ContainerPrepared += (_, args) =>
            {
                if (args.Container is not TableViewRow { ContextMenu: null } row)
                    return;

                var edit = new MenuItem { Header = T("TableEditField") };
                edit.Click += async (_, _) =>
                {
                    if (row.DataContext is TableFieldDisplay field)
                        await EditTableDefinitionAsync(inspector, table, field.Name);
                };
                var drop = new MenuItem { Header = T("TableDropColumnContext") };
                drop.Click += async (_, _) =>
                {
                    if (row.DataContext is TableFieldDisplay field)
                        await DropTableColumnAsync(inspector, table, field.Name);
                };
                row.ContextMenu = new ContextMenu { Items = { edit, drop } };
            };

        inspector.Data.ContainerPrepared += (_, args) =>
        {
            if (args.Container is not TableViewRow { ContextMenu: null } row)
                return;

            var menu = new ContextMenu();
            menu.Opening += (_, _) =>
            {
                inspector.Data.SelectedItem = row.DataContext as ResultTableRow;
            };
            AddDataRowMenuActions(menu, inspector);
            row.ContextMenu = menu;
        };
    }

    private void AddDataRowMenuActions(ContextMenu menu, TableInspectorView inspector)
    {
        var edit = new MenuItem { Header = T("TableEditRow") };
        var delete = new MenuItem { Header = T("TableDeleteRow") };
        menu.Items.Add(edit);
        menu.Items.Add(delete);
        TableRecordKey? openedKey = null;
        var openedRevision = -1;
        menu.Opening += (_, _) =>
        {
            UpdateEditTableRow(inspector);
            openedRevision = inspector.Revision;
            openedKey = inspector.EditRow.IsEnabled ? GetSelectedTableRecordKey(inspector) : null;
            edit.IsEnabled = delete.IsEnabled = openedKey is not null;
        };
        edit.Click += async (_, _) =>
        {
            if (IsSameRow())
                await EditTableRowAsync(inspector);
        };
        delete.Click += async (_, _) =>
        {
            if (IsSameRow())
                await DeleteTableRowAsync(inspector);
        };

        bool IsSameRow() => openedKey is not null && openedRevision == inspector.Revision &&
                            ReferenceEquals(openedKey, GetSelectedTableRecordKey(inspector));
    }

    private async Task DeleteTableRowAsync(TableInspectorView inspector)
    {
        if (!inspector.EditRow.IsEnabled || GetSelectedTableRecordKey(inspector) is not { } key ||
            _sessionManager.GetActiveSessions().FirstOrDefault(session => session.ProfileId == inspector.Profile.Id) is not { } session ||
            !CanStageDeletion())
            return;

        inspector.IsEditingRow = true;
        UpdateEditTableRow(inspector);
        var revision = inspector.Revision;
        try
        {
            var record = await Task.Run(() => _sessionManager.ReadTableRecordAsync(
                session, inspector.TableName, key, CancellationToken.None));
            if (inspector.Revision != revision)
                return;
            if (record is null)
            {
                ReportInformation(T("TableDeleteRow"), T("TableRecordChanged"));
                await ReloadEditedTablePageAsync(inspector);
                return;
            }

            var outcome = await ConfirmAndStageRecordDeletionAsync(session, inspector.TableName, record);
            if (inspector.Revision == revision && outcome == RecordDeletionOutcome.Stale)
            {
                ReportInformation(T("TableDeleteRow"), T("TableRecordChanged"));
                await ReloadEditedTablePageAsync(inspector);
            }
        }
        catch (Exception exception)
        {
            ReportError(T("TableDeleteRow"), exception);
        }
        finally
        {
            inspector.IsEditingRow = false;
            UpdateEditTableRow(inspector);
        }
    }

    private void UpdateEditTableRow(TableInspectorView inspector)
    {
        inspector.EditRow.IsEnabled = !inspector.IsEditingRow &&
            inspector.PendingPageLifetime is null && GetSelectedTableRecordKey(inspector) is not null;
    }

    private static TableRecordKey? GetSelectedTableRecordKey(TableInspectorView inspector)
    {
        var index = inspector.ExperimentalGrid is { } grid
            ? grid.SelectedIndex : (inspector.Data.SelectedItem as ResultTableRow)?.SourceIndex ?? -1;
        return inspector.Page?.RowKeys is { } keys && (uint)index < (uint)keys.Count ? keys[index] : null;
    }

    private async Task EditTableRowAsync(TableInspectorView inspector)
    {
        if (!inspector.EditRow.IsEnabled || GetSelectedTableRecordKey(inspector) is not { } key ||
            _sessionManager.GetActiveSessions().FirstOrDefault(session => session.ProfileId == inspector.Profile.Id) is not { } session ||
            IsRowPendingDeletion(session, inspector.TableName, key))
            return;

        inspector.IsEditingRow = true;
        UpdateEditTableRow(inspector);
        var revision = inspector.Revision;
        try
        {
            var record = await Task.Run(() => _sessionManager.ReadTableRecordAsync(
                session, inspector.TableName, key, CancellationToken.None));
            if (revision != inspector.Revision)
                return;
            if (record is null)
            {
                ReportInformation(T("TableEditRow"), T("TableRecordChanged"));
                await ReloadEditedTablePageAsync(inspector);
                return;
            }
            if (record.Fields.Count == 0)
            {
                ReportInformation(T("TableEditRow"), T("TableRecordNoEditableFields"));
                return;
            }

            var changedOutsideEditor = false;
            var dialog = new TableRecordEditorWindow(inspector.TableName, record, async changes =>
            {
                var updated = await Task.Run(() =>
                    _sessionManager.UpdateTableRecordAsync(session, inspector.TableName, record, changes, CancellationToken.None));
                changedOutsideEditor = !updated;
                return updated;
            });
            var saved = await dialog.ShowDialog<bool>(this);
            if (revision != inspector.Revision)
                return;
            if (saved || changedOutsideEditor)
                await ReloadEditedTablePageAsync(inspector);
            if (saved)
                ShowFooterNotification(T("TableRecordSaved"), "success");
        }
        catch (Exception exception)
        {
            ReportError(T("TableEditRow"), exception);
        }
        finally
        {
            inspector.IsEditingRow = false;
            UpdateEditTableRow(inspector);
        }

    }

    private async Task ReloadEditedTablePageAsync(TableInspectorView inspector)
    {
        var offset = inspector.Offset;
        await LoadTableDataPageAsync(inspector, offset, null, false);
        if (offset > 0 && inspector.Page is { Rows.Count: 0 } && inspector.Offset == offset && _tableInspectors.ContainsValue(inspector))
            await LoadTableDataPageAsync(inspector, 0, null, false);
    }
}
