using Avalonia.Controls;
using Avalonia.Platform.Storage;
using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private bool _openingSqlScript;

    private void InitializeSqlEditorActions()
    {
        InitializeSqlLibraryActions();
        this.FindControl<Button>("OpenSqlScriptButton")!.Click += async (_, _) => await OpenSqlScriptAsync();
        this.FindControl<MenuItem>("OpenSqlScriptMenuItem")!.Click += async (_, _) => await OpenSqlScriptAsync();
        this.FindControl<MenuItem>("ExecuteScriptBatchMenuItem")!.Click += async (_, _) => await QueueScriptBatchAsync();
        ManualTransactionBox.Click += (_, _) =>
        {
            var editor = _displayedSqlEditor;
            editor.ManualTransactions = ManualTransactionBox.IsChecked == true;
            UpdateTransactionActions();
        };
        CommitTransactionButton.Click += async (_, _) => await FinishEditorTransactionAsync(_displayedSqlEditor, commit: true);
        RollbackTransactionButton.Click += async (_, _) => await FinishEditorTransactionAsync(_displayedSqlEditor, commit: false);
    }

    private async Task OpenSqlScriptAsync()
    {
        if (_openingSqlScript || _sqlQueueClosed)
            return;
        _openingSqlScript = true;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = T("OpenSqlScript"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(T("SqlScript")) { Patterns = ["*.sql", "*.ddl", "*.dml"] }, FilePickerFileTypes.All]
            });
            if (files.Count == 0 || _sqlQueueClosed)
                return;

            await using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            var sql = await reader.ReadToEndAsync();
            if (!_sqlQueueClosed)
                CreateSqlEditorTab(files[0].Name, sql, isScript: true);
        }
        catch (Exception exception)
        {
            ReportError(T("OpenSqlScript"), exception);
        }
        finally
        {
            _openingSqlScript = false;
        }
    }

    private void UpdateTransactionActions()
    {
        var editor = _displayedSqlEditor;
        var isOpen = editor.Transaction?.IsOpen == true;
        var busy = _sqlQueueClosed || editor.IsClosing || editor.FinishingTransaction ||
            editor.Running is not null || editor.Pending.Count > 0 || editor.QueueTask is { IsCompleted: false };
        var disconnecting = editor.TransactionSession is { } session &&
            _pendingConnectionChanges.Contains(session.ProfileId);
        ManualTransactionBox.IsChecked = editor.ManualTransactions;
        ManualTransactionBox.IsEnabled = !busy && !isOpen;
        CommitTransactionButton.IsEnabled = RollbackTransactionButton.IsEnabled = isOpen && !busy && !disconnecting;
    }

    private async Task<ISqlEditorTransaction?> GetEditorTransactionAsync(SqlEditorState editor,
        ConnectionSessionInfo session, CancellationToken cancellationToken)
    {
        if (!editor.ManualTransactions)
            return null;
        if (editor.Transaction is { IsOpen: true } active)
        {
            if (editor.TransactionSession != session)
                throw new InvalidOperationException(T("SqlTransactionDifferentConnection", editor.TransactionSession?.ProfileName));
            return active;
        }

        var transaction = await Task.Run(
            () => _sessionManager.OpenEditorTransactionAsync(session, cancellationToken), cancellationToken);
        editor.Transaction = transaction;
        editor.TransactionSession = session;
        editor.TransactionMayHaveWrites = false;
        return transaction;
    }

    private async Task<bool> FinishEditorTransactionAsync(SqlEditorState editor, bool commit, bool closingEditor = false)
    {
        if (editor.Transaction is not { IsOpen: true } transaction)
            return true;
        if (editor.FinishingTransaction || (!closingEditor &&
            (editor.IsClosing || editor.Running is not null || editor.Pending.Count > 0 ||
                editor.QueueTask is { IsCompleted: false })))
            return false;

        editor.FinishingTransaction = true;
        UpdateActionAvailability();
        try
        {
            await CloseSqlResultPagesAsync(editor, keepHistory: true);
            await Task.Run(() => transaction.FinishAsync(commit));
            editor.Transaction = null;
            editor.TransactionSession = null;
            var results = GetSqlOutput(editor).Results;
            results.SetRecordTransactionOpen(false, invalidateRows: !commit && editor.TransactionMayHaveWrites);
            editor.TransactionMayHaveWrites = false;
            var status = T(commit ? "SqlTransactionCommitted" : "SqlTransactionRolledBack");
            GetSqlOutput(editor).Messages.CurrentStatus.Text = status;
            ReportInformation(T("ManualTransaction"), status, editor);
            return true;
        }
        catch (Exception exception)
        {
            ReportError(T(commit ? "CommitTransaction" : "RollbackTransaction"), exception, editor: editor);
            return false;
        }
        finally
        {
            editor.FinishingTransaction = false;
            UpdateActionAvailability();
        }
    }
}
