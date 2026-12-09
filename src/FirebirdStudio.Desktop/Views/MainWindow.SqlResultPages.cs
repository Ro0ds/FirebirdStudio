using System.Threading.Channels;
using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed class SqlResultPageHistory
    {
        private const int MaximumPages = 5;
        private readonly List<(SqlExecutionResult Result, long First, long Last)> _pages = [];
        private int _index;
        private long _rowsRead;

        public bool HasCurrent => _pages.Count > 0;
        public bool HasPrevious => _index > 0;
        public bool HasNext => _index < _pages.Count - 1;
        public long? TotalRows { get; private set; }
        public (SqlExecutionResult Result, long First, long Last) Current => _pages[_index];

        public void Add(SqlExecutionResult result)
        {
            var first = result.Rows.Count == 0 ? 0 : _rowsRead + 1;
            _rowsRead += result.Rows.Count;
            if (_pages.Count == MaximumPages)
                _pages.RemoveAt(0);
            _pages.Add((result, first, _rowsRead));
            _index = _pages.Count - 1;
            if (!result.HasMoreRows)
                TotalRows = _rowsRead;
        }

        public void Move(int direction) => _index += direction;
    }

    private sealed class SqlResultPages
    {
        private readonly Channel<SqlExecutionResult> _pages = Channel.CreateBounded<SqlExecutionResult>(1);
        private readonly Channel<bool> _navigation = Channel.CreateBounded<bool>(1);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _worker;

        public SqlResultPages(IFirebirdSessionManager manager, QueuedSqlExecution request, string sql, int pageSize,
            ISqlEditorTransaction? transaction = null)
        {
            ProfileId = request.Session.ProfileId;
            _worker = Task.Run(async () =>
            {
                try
                {
                    var last = transaction is null
                        ? await manager.ReadSqlPagesAsync(request.Session, sql, request.Parameters,
                            pageSize, PublishPageAsync, _lifetime.Token)
                        : await transaction.ReadPagesAsync(sql, request.Parameters,
                            pageSize, PublishPageAsync, _lifetime.Token);
                    if (!PublishedFinalPage)
                        await _pages.Writer.WriteAsync(last, _lifetime.Token);
                    _pages.Writer.TryComplete();
                }
                catch (Exception exception)
                {
                    _pages.Writer.TryComplete(exception);
                }
            });
        }

        public Guid ProfileId { get; }
        public bool PublishedFinalPage { get; private set; }
        public bool IsLoading { get; set; } = true;

        public ValueTask<SqlExecutionResult> ReadAsync(CancellationToken cancellationToken = default) =>
            _pages.Reader.ReadAsync(cancellationToken);

        public void Advance() => _navigation.Writer.TryWrite(true);

        private async Task<bool> PublishPageAsync(SqlExecutionResult page, CancellationToken cancellationToken)
        {
            PublishedFinalPage = !page.HasMoreRows;
            await _pages.Writer.WriteAsync(page, cancellationToken);
            return await _navigation.Reader.ReadAsync(cancellationToken);
        }

        public async Task CloseAsync()
        {
            try
            {
                if (IsLoading)
                    await _lifetime.CancelAsync();
                else
                    _navigation.Writer.TryWrite(false);
            }
            finally
            {
                await _worker;
                _lifetime.Dispose();
            }
        }
    }

    private async Task CloseSqlResultPagesAsync(SqlEditorState editor, bool keepHistory = false)
    {
        var pages = editor.Pages;
        editor.Pages = null;
        if (!keepHistory)
            editor.PageHistory = null;
        if (keepHistory && editor.PageHistory is { HasCurrent: true })
            UpdateCachedSqlResultNavigation(editor);
        else if (editor.Output is { } output)
            output.Results.SetPageNavigation(false, false, false);
        if (pages is null)
            return;
        try
        {
            await pages.CloseAsync();
        }
        catch (Exception exception)
        {
            ReportError(T("SqlExecution"), exception, editor: editor);
        }
    }

    private async Task ShowSqlResultPageAsync(SqlEditorState editor, SqlResultPages pages, SqlExecutionResult result)
    {
        editor.PageHistory!.Add(result);
        pages.IsLoading = false;
        DisplayCachedSqlResultPage(editor);
        if (!result.HasMoreRows && !pages.PublishedFinalPage)
            await CloseSqlResultPagesAsync(editor, keepHistory: true);
    }

    private void DisplayCachedSqlResultPage(SqlEditorState editor)
    {
        var (result, first, _) = editor.PageHistory!.Current;
        GetSqlOutput(editor).Results.ShowResult(result, first);
        UpdateCachedSqlResultNavigation(editor);
    }

    private void UpdateCachedSqlResultNavigation(SqlEditorState editor)
    {
        var history = editor.PageHistory!;
        var (result, first, last) = history.Current;
        var hasCursor = editor.Pages is not null && history.TotalRows is null;
        var canAdvance = history.HasNext || hasCursor;
        var view = GetSqlOutput(editor).Results;
        if (first > 0 && (first > 1 || result.HasMoreRows))
            view.UpdateResultPageSummary(first, last, history.TotalRows, canAdvance);
        view.SetPageNavigation(history.HasPrevious, canAdvance, editor.Pages is not null);
    }

    private void ShowPreviousSqlResultPage(SqlEditorState editor)
    {
        if (editor.IsClosing || editor.Running is not null || editor.Pages is { IsLoading: true } ||
            editor.PageHistory is not { HasPrevious: true } history)
            return;
        history.Move(-1);
        DisplayCachedSqlResultPage(editor);
    }

    private async Task ReadNextSqlResultPageAsync(SqlEditorState editor)
    {
        if (editor.IsClosing || editor.Running is not null || editor.Pages is { IsLoading: true })
            return;
        if (editor.PageHistory is { HasNext: true } history)
        {
            history.Move(1);
            DisplayCachedSqlResultPage(editor);
            return;
        }
        if (editor.Pages is not { } pages)
            return;

        var output = GetSqlOutput(editor);
        pages.IsLoading = true;
        output.Results.SetPageNavigation(false, false, true, loading: true);
        using var measurement = Services.PerformanceMeasurement.Start();
        try
        {
            measurement?.StartDataRead();
            pages.Advance();
            var result = await pages.ReadAsync();
            measurement?.FinishDataRead();
            if (!ReferenceEquals(editor.Pages, pages))
                return;

            await ShowSqlResultPageAsync(editor, pages, result);
            if (measurement is not null)
                await ReportPerformanceAsync(measurement,
                    T("PerformanceSqlResults", result.Rows.Count, result.Columns.Count), editor);
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(editor.Pages, pages))
            {
                await CloseSqlResultPagesAsync(editor, keepHistory: true);
                ReportError(T("SqlExecution"), exception, editor: editor);
            }
        }
    }
}
