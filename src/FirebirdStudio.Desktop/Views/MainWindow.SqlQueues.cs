using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Desktop.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed class SqlEditorState(TabItem tab, AvaloniaEdit.TextEditor editor)
    {
        public TabItem Tab { get; } = tab;
        public AvaloniaEdit.TextEditor Editor { get; } = editor;
        public Guid HistoryId { get; set; } = Guid.NewGuid();
        public SqlEditorOutput? Output { get; set; }
        public SqlResultPages? Pages { get; set; }
        public SqlResultPageHistory? PageHistory { get; set; }
        public LinkedList<QueuedSqlExecution> Pending { get; } = new();
        public QueuedSqlExecution? Running { get; set; }
        public Task? QueueTask { get; set; }
        public bool IsClosing { get; set; }
        public bool IsScript { get; set; }
        public bool ManualTransactions { get; set; }
        public bool FinishingTransaction { get; set; }
        public bool TransactionMayHaveWrites { get; set; }
        public ISqlEditorTransaction? Transaction { get; set; }
        public ConnectionSessionInfo? TransactionSession { get; set; }
    }

    private sealed class SqlEditorOutput
    {
        public QueryResultsView Results { get; } = new();
        public MessagesView Messages { get; } = new();
        public ObservableCollection<StudioMessageEntry> Entries { get; } = [];
        public bool ShowsMessages { get; set; }
        public ConnectionSessionInfo? ResultSession { get; set; }
    }

    private sealed class QueuedSqlExecution(ConnectionSessionInfo session, string sql,
        IReadOnlyDictionary<string, object?>? parameters)
    {
        public ConnectionSessionInfo Session { get; } = session;
        public string Sql { get; } = sql;
        public IReadOnlyDictionary<string, object?>? Parameters { get; } = parameters;
        public IReadOnlyList<SqlScriptCommand>? Script { get; init; }
        public string? BatchFileName { get; init; }
        public IReadOnlyList<QueuedSqlExecution> Prerequisites { get; init; } = [];
        public bool Succeeded { get; set; }
        public CancellationTokenSource? Cancellation { get; set; }
        public Task CancellationRequest { get; set; } = Task.CompletedTask;
        public DateTimeOffset StartedAt { get; set; }
        public long StartTimestamp { get; set; }
        public DatabaseOperationCoordinator.Work? Admission { get; set; }
    }

    private SqlEditorState _displayedSqlEditor = null!;
    private readonly Grid _sqlResultsHost;
    private readonly Grid _sqlMessagesHost;
    private IDisposable? _workspaceStatusBinding;
    private QueryQueueWindow? _queryQueueWindow;
    private (DateTimeOffset StartedAt, long Seconds, bool Cancelling, string? Title) _lastQueryProgress;
    private readonly DispatcherTimer _queryProgressTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(50)
    };
    private bool HasSqlWork => _sqlEditors.Any(editor => editor.QueueTask is { IsCompleted: false } ||
        editor.Running is not null || editor.Pending.Count > 0);

    private SqlEditorOutput GetSqlOutput(SqlEditorState editor)
    {
        if (editor.Output is { } previous)
            return previous;

        var output = new SqlEditorOutput();
        output.Results.SetExperimentalGridEnabled(_preferences.EnableExperimentalFeatures);
        output.Messages.BindEntries(output.Entries);
        output.Messages.ClearRequested += (_, _) => ClearMessages();
        output.Messages.CopyDetailsRequested += async details =>
            await CopyToClipboardAsync(details, T("CopyingMessageDetails"), T("MessageDetailsCopied"));
        output.Results.ClearRequested += async (_, _) => await ClearResultsAsync(editor);
        output.Results.EditRecordRequested += async (_, _) => await ChangeSqlResultRecordAsync(editor, output, delete: false);
        output.Results.DeleteRecordRequested += async (_, _) => await ChangeSqlResultRecordAsync(editor, output, delete: true);
        output.Results.NextPageRequested += async (_, _) => await ReadNextSqlResultPageAsync(editor);
        output.Results.PreviousPageRequested += (_, _) => ShowPreviousSqlResultPage(editor);
        output.Results.StopPagingRequested += async (_, _) => await CloseSqlResultPagesAsync(editor, keepHistory: true);
        output.Results.CopyRowRequested += async row =>
            await CopyToClipboardAsync(row, T("CopyingResultRow"), T("ResultRowCopied"));
        output.Results.CopyExecutionPlanRequested += async plan =>
            await CopyToClipboardAsync(plan, T("ExecutionPlan"), T("ExecutionPlanCopied"));
        return editor.Output = output;
    }

    private void ShowSqlOutput(SqlEditorState editor)
    {
        if (ReferenceEquals(_displayedSqlEditor, editor))
            return;

        if (_displayedSqlEditor?.Output is { } previous)
        {
            previous.ShowsMessages = ReferenceEquals(_resultsMessagesTabs.SelectedItem, _messagesTab);
            previous.Results.IsVisible = false;
            previous.Messages.IsVisible = false;
        }

        _displayedSqlEditor = editor;
        RefreshQueryHistory();
        var output = GetSqlOutput(editor);
        // Keep realized grids attached when moving between SQL editors.
        if (!_sqlResultsHost.Children.Contains(output.Results))
        {
            _sqlResultsHost.Children.Add(output.Results);
            _sqlMessagesHost.Children.Add(output.Messages);
        }
        output.Results.IsVisible = true;
        output.Messages.IsVisible = true;
        _workspaceStatusBinding?.Dispose();
        _workspaceStatusBinding = this.FindControl<TextBlock>("WorkspaceStatusText")!
            .Bind(TextBlock.TextProperty, output.Messages.CurrentStatus.GetObservable(TextBlock.TextProperty));
        SelectSqlOutputTab(editor, output.ShowsMessages);
    }

    private void SelectSqlOutputTab(SqlEditorState editor, bool showMessages)
    {
        GetSqlOutput(editor).ShowsMessages = showMessages;
        if (ReferenceEquals(_displayedSqlEditor, editor))
            _resultsMessagesTabs.SelectedItem = showMessages ? _messagesTab : _resultsTab;
    }

    private readonly DatabaseOperationCoordinator _databaseOperations = new();

    private bool TryQueueSql(SqlEditorState editor, IReadOnlyList<QueuedSqlExecution> requests)
    {
        foreach (var request in requests)
        {
            request.Admission = _sessionManager.TryTrackSessionWork(request.Session, DatabaseWorkKind.QueuedSql);
            if (request.Admission is null)
            {
                foreach (var acquired in requests)
                    acquired.Admission?.Dispose();
                ShowFooterNotification(T("AdministrativeDatabaseReserved"), "warning");
                return false;
            }
        }
        foreach (var request in requests)
            editor.Pending.AddLast(request);
        return true;
    }

    private async Task RunSqlQueueAsync(SqlEditorState editor)
    {
        while (editor.Pending.First is { } first)
        {
            var request = first.Value;
            using var admission = request.Admission;
            editor.Pending.RemoveFirst();
            var unmet = request.Prerequisites.Where(prerequisite => !prerequisite.Succeeded).ToArray();
            if (unmet.Length > 0)
            {
                AddMessage("Warning", request.BatchFileName!,
                    T("ScriptBatchSkipped", string.Join(", ", unmet.Select(item => item.BatchFileName))), editor);
                continue;
            }
            if (_pendingConnectionChanges.Contains(request.Session.ProfileId) ||
                !_sessionManager.GetActiveSessions().Contains(request.Session))
            {
                AddMessage("Warning", request.BatchFileName ?? T("SqlExecution"),
                    T("QueuedQueryConnectionClosed", request.Session.ProfileName), editor);
                continue;
            }

            admission?.MarkSqlRunning();
            await ExecuteQueuedSqlAsync(editor, request);
        }
    }

    private void UpdateSqlProgress()
    {
        var editor = _displayedSqlEditor.Running is not null ? _displayedSqlEditor :
            _sqlEditors.FirstOrDefault(item => item.Running is not null);
        if (editor?.Running is not { } request)
        {
            _queryExecutionStatusText.IsVisible = false;
            _lastQueryProgress = default;
            return;
        }

        var seconds = Stopwatch.GetElapsedTime(request.StartTimestamp).TotalSeconds;
        var sweep = seconds % 2;
        _queryActivityMotion.X = _queryActivityTravel * (sweep <= 1 ? sweep : 2 - sweep);
        var status = (request.StartedAt, (long)seconds, request.Cancellation?.IsCancellationRequested == true, EditorTitle(editor));
        if (_lastQueryProgress != status)
        {
            _lastQueryProgress = status;
            var state = T(_lastQueryProgress.Cancelling ? "CancellingQuery" : "RunningQuery");
            var elapsed = TimeSpan.FromSeconds(_lastQueryProgress.Seconds).ToString("c", CultureInfo.InvariantCulture);
            _queryExecutionStatusText.Text = T("TabQueryExecutionProgress", _lastQueryProgress.Title, state, request.StartedAt, elapsed);
        }
        _queryExecutionStatusText.IsVisible = true;
    }

    private static string EditorTitle(SqlEditorState editor) => editor.Tab.Header?.ToString() ?? T("SqlEditor");

    private void UpdateSqlQueue()
    {
        var active = _sqlEditors.Count(editor => editor.Running is not null);
        var pending = _sqlEditors.Sum(editor => editor.Pending.Count);
        _queryQueueButton.IsVisible = active + pending > 0;
        _queryQueueButton.Content = T("QueryQueueSummary", active, pending);
        _queryQueueMenuItem.IsEnabled = active + pending > 0;
        _cancelQueryButton.IsEnabled = _displayedSqlEditor.Running?.Cancellation is { IsCancellationRequested: false };
        if (active > 0 && !_queryProgressTimer.IsEnabled)
            _queryProgressTimer.Start();
        else if (active == 0)
            _queryProgressTimer.Stop();
        UpdateSqlProgress();
        RefreshQueryQueueWindow();
    }

    private async Task ShowQueryQueueAsync()
    {
        if (_queryQueueWindow is not null)
            return;

        var window = new QueryQueueWindow(StopAllQueries);
        _queryQueueWindow = window;
        RefreshQueryQueueWindow();
        try { await window.ShowDialog(this); }
        finally { _queryQueueWindow = null; }
    }

    private void RefreshQueryQueueWindow()
    {
        if (_queryQueueWindow is not { } window)
            return;

        var groups = new List<QueryQueueWindow.Group>();
        foreach (var editor in _sqlEditors)
        {
            var rows = new List<QueryQueueWindow.Row>();
            if (editor.Running is { } active)
                rows.Add(CreateQueueRow(editor, active));
            rows.AddRange(editor.Pending.Select(request => CreateQueueRow(editor, request)));
            if (rows.Count > 0)
                groups.Add(new QueryQueueWindow.Group(editor, EditorTitle(editor), rows, () => StopEditorQueries(editor)));
        }
        window.ShowGroups(groups);
    }

    private QueryQueueWindow.Row CreateQueueRow(SqlEditorState editor, QueuedSqlExecution request)
    {
        var isActive = ReferenceEquals(editor.Running, request);
        var cancelling = request.Cancellation?.IsCancellationRequested == true;
        const int previewLength = 140;
        var sql = request.Sql[..Math.Min(request.Sql.Length, previewLength)].Replace('\r', ' ').Replace('\n', ' ');
        if (request.Sql.Length > previewLength)
            sql += "…";
        return new QueryQueueWindow.Row(request, request.BatchFileName ?? sql, request.Session.ProfileName,
            isActive, cancelling, request.StartTimestamp, () =>
        {
            if (ReferenceEquals(editor.Running, request))
                RequestQueryCancellation(editor);
            else if (editor.Pending.Remove(request))
            {
                request.Admission?.Dispose();
                if (request.BatchFileName is { } fileName)
                    AddMessage("Information", fileName, T("QueryCancelledStatus"), editor);
            }
            UpdateSqlQueue();
        });
    }

    private void StopEditorQueries(SqlEditorState editor)
    {
        CancelPendingQueries(editor);
        RequestQueryCancellation(editor);
        UpdateSqlQueue();
    }

    private void StopAllQueries()
    {
        foreach (var editor in _sqlEditors)
        {
            CancelPendingQueries(editor);
            RequestQueryCancellation(editor);
        }
        UpdateSqlQueue();
    }

    private void CancelPendingQueries(SqlEditorState editor)
    {
        foreach (var request in editor.Pending)
        {
            request.Admission?.Dispose();
            if (request.BatchFileName is { } fileName)
                AddMessage("Information", fileName, T("QueryCancelledStatus"), editor);
        }
        editor.Pending.Clear();
    }

    private async Task FinishSqlQueuesAsync()
    {
        await Task.WhenAll(_sqlEditors.Select(editor => editor.QueueTask ?? Task.CompletedTask));
        await Task.WhenAll(_sqlEditors.Select(editor => CloseSqlResultPagesAsync(editor)));
    }
}
