using System.Collections;
using Avalonia.Interactivity;
using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed record PendingRecordDeletion(ConnectionSessionInfo Session, string Table, TableRecordKey Key,
        string KeyLabel, ISqlEditorTransaction Transaction);

    private enum RecordDeletionOutcome { Cancelled, Stale, Staged }

    private PendingRecordDeletion? _pendingRecordDeletion;
    private bool _stagingRecordDeletion;
    private bool _finishingRecordDeletion;
    private DatabaseOperationCoordinator.Work? _destructiveAdmission;

    private bool CanStageDeletion()
    {
        UpdatePendingRecordDeletionBanner();
        if (!_sqlQueueClosed && _pendingRecordDeletion is null && _pendingColumnDrop is null && !_stagingRecordDeletion && !_finishingRecordDeletion)
            return true;

        ShowFooterNotification(T("TableResolvePendingDeletion"), "warning");
        return false;
    }

    private bool TryAdmitDestructiveOperation(ConnectionSessionInfo session)
    {
        if (!CanStageDeletion())
            return false;
        _destructiveAdmission = _sessionManager.TryTrackSessionWork(session, DatabaseWorkKind.StagedDestruction);
        if (_destructiveAdmission is not null)
            return true;
        ShowFooterNotification(T("AdministrativeDatabaseReserved"), "warning");
        return false;
    }

    private async Task<RecordDeletionOutcome> ConfirmAndStageRecordDeletionAsync(
        ConnectionSessionInfo session, string table, TableRecord record)
    {
        if (!TryAdmitDestructiveOperation(session))
            return RecordDeletionOutcome.Cancelled;

        var key = string.Join(" · ", record.Key.Columns.Zip(record.Key.Values, (column, value) => $"{column} = {value}"));
        var outcome = RecordDeletionOutcome.Cancelled;
        _stagingRecordDeletion = true;
        try
        {
            var dialog = new StageRecordDeletionWindow(table, session.ProfileName, key, async () =>
            {
                var transaction = await Task.Run(() =>
                    _sessionManager.OpenEditorTransactionAsync(session, CancellationToken.None));
                bool staged;
                try
                {
                    staged = await Task.Run(() => transaction.StageTableRecordDeletionAsync(table, record, CancellationToken.None));
                }
                catch (Exception error)
                {
                    var failure = await RollbackFailedDeletionAsync(transaction, error);
                    if (ReferenceEquals(failure, error))
                        throw;
                    throw failure;
                }

                if (!staged)
                {
                    await Task.Run(async () => await transaction.DisposeAsync());
                    outcome = RecordDeletionOutcome.Stale;
                    return false;
                }

                _pendingRecordDeletion = new(session, table, record.Key, key, transaction);
                outcome = RecordDeletionOutcome.Staged;
                UpdatePendingRecordDeletionBanner();
                return true;
            }, reportFailure: error => ReportError(T("TableStageDeletion"), error, expandDetails: true));

            await dialog.ShowDialog(this);
            return outcome;
        }
        finally
        {
            _stagingRecordDeletion = false;
            UpdatePendingRecordDeletionBanner();
        }
    }

    private void UpdatePendingRecordDeletionBanner()
    {
        if (_pendingRecordDeletion is { Transaction.IsOpen: false } && !_finishingRecordDeletion)
            _pendingRecordDeletion = null;

        if (_pendingColumnDrop is { } columnDrop && !_finishingRecordDeletion &&
            !_sessionManager.GetActiveSessions().Contains(columnDrop.Session))
            _pendingColumnDrop = null;

        if (_pendingRecordDeletion is null && _pendingColumnDrop is null && !_stagingRecordDeletion && !_finishingRecordDeletion)
        {
            _destructiveAdmission?.Dispose();
            _destructiveAdmission = null;
        }

        PendingDeletionBanner.IsVisible = _pendingRecordDeletion is not null || _pendingColumnDrop is not null;
        var canFinish = !_finishingRecordDeletion &&
            (_pendingRecordDeletion?.Transaction.IsOpen == true || _pendingColumnDrop is not null);
        CommitPendingDeletionButton.IsEnabled = RollbackPendingDeletionButton.IsEnabled = canFinish;
        if (_pendingColumnDrop is { } columns)
        {
            PendingDeletionHeading.Text = T("TableDropPendingApproval");
            PendingDeletionDetails.Text = T("TableDropBannerDetails", columns.Session.ProfileName,
                columns.Table.Name, string.Join(", ", columns.Columns));
            CommitPendingDeletionButton.Content = T("TableApplySchemaChange");
            RollbackPendingDeletionButton.Content = T("TableDropDiscard");
        }
        else
        {
            PendingDeletionHeading.Text = T("TableDeletePendingApproval");
            PendingDeletionDetails.Text = _pendingRecordDeletion is { } pending
                ? T("TableDeleteBannerDetails", pending.Session.ProfileName, pending.Table, pending.KeyLabel) : string.Empty;
            CommitPendingDeletionButton.Content = T("TableCommitDeletion");
            RollbackPendingDeletionButton.Content = T("RollbackTransaction");
        }
    }

    private bool IsRowPendingDeletion(ConnectionSessionInfo session, string table, TableRecordKey key)
    {
        if (_pendingRecordDeletion is not { Transaction.IsOpen: true } pending || pending.Session != session ||
            pending.Table != table || !pending.Key.Columns.SequenceEqual(key.Columns) ||
            !StructuralComparisons.StructuralEqualityComparer.Equals(pending.Key.Values.ToArray(), key.Values.ToArray()))
            return false;

        ShowFooterNotification(T("TableDeleteResolvePending"), "warning");
        return true;
    }

    private async void OnCommitPendingDeletion(object? sender, RoutedEventArgs e) =>
        await FinishPendingRecordDeletionAsync(commit: true);

    private async void OnRollbackPendingDeletion(object? sender, RoutedEventArgs e) =>
        await FinishPendingRecordDeletionAsync(commit: false);

    private async Task FinishPendingRecordDeletionAsync(bool commit)
    {
        if (_finishingRecordDeletion)
            return;

        if (_pendingColumnDrop is { } columnDrop)
        {
            await FinishPendingColumnDropAsync(columnDrop, apply: commit);
            return;
        }

        if (_pendingRecordDeletion is not { Transaction.IsOpen: true } pending)
        {
            UpdatePendingRecordDeletionBanner();
            return;
        }

        _finishingRecordDeletion = true;
        UpdatePendingRecordDeletionBanner();
        try
        {
            try
            {
                await Task.Run(() => pending.Transaction.FinishAsync(commit));
            }
            catch (Exception error)
            {
                var failure = await RollbackFailedDeletionAsync(pending.Transaction, error);
                _pendingRecordDeletion = null;
                ReportError(T(commit ? "TableCommitDeletion" : "RollbackTransaction"), failure, expandDetails: true);
                return;
            }

            _pendingRecordDeletion = null;
            UpdatePendingRecordDeletionBanner();
            await Task.Run(async () => await pending.Transaction.DisposeAsync());

            if (commit)
            {
                await RefreshAfterRecordDeletionAsync(pending);
                ShowFooterNotification(T("TableRecordDeleted"), "success");
            }
            else
                ShowFooterNotification(T("TableDeleteRolledBack"), "information");
        }
        catch (Exception error)
        {
            ReportError(T(commit ? "TableCommitDeletion" : "RollbackTransaction"), error, expandDetails: true);
        }
        finally
        {
            _finishingRecordDeletion = false;
            UpdatePendingRecordDeletionBanner();
        }
    }

    private static async Task<Exception> RollbackFailedDeletionAsync(ISqlEditorTransaction transaction, Exception error)
    {
        try
        {
            await Task.Run(async () => await transaction.DisposeAsync());
            return error;
        }
        catch (Exception rollbackError)
        {
            return new AggregateException(T("TableDeleteRollbackFailed"), error, rollbackError);
        }
    }

    private async Task RefreshAfterRecordDeletionAsync(PendingRecordDeletion pending)
    {
        await InvalidateResultsForChangedTableAsync(pending.Session, pending.Table, T("SqlResultRecordDeleted"));

        foreach (var inspector in _tableInspectors.Values.ToArray())
        {
            if (inspector.Profile.Id == pending.Session.ProfileId && inspector.TableName == pending.Table &&
                inspector.PendingPageLifetime is null && !inspector.IsEditingRow && _tableInspectors.ContainsValue(inspector))
                await ReloadEditedTablePageAsync(inspector);
        }
    }
    private async Task InvalidateResultsForChangedTableAsync(ConnectionSessionInfo session, string table, string message)
    {
        foreach (var editor in _sqlEditors.ToArray())
        {
            if (editor.IsClosing || editor.Running is not null || editor.Output is not { } output ||
                output.ResultSession != session || !output.Results.ContainsRecordTable(table))
                continue;

            await CloseSqlResultPagesAsync(editor);
            if (editor.Running is null && !editor.IsClosing)
                output.Results.ShowRecordChanged(message);
        }
    }
}
