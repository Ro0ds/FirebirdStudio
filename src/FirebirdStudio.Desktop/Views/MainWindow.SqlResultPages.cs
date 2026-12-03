using System.Threading.Channels;
using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private sealed class SqlResultPages
    {
        private readonly Channel<SqlExecutionResult> _pages = Channel.CreateBounded<SqlExecutionResult>(1);
        private readonly Channel<bool> _navigation = Channel.CreateBounded<bool>(1);
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _worker;

        public SqlResultPages(IFirebirdSessionManager manager, QueuedSqlExecution request, string sql, int pageSize)
        {
            ProfileId = request.Session.ProfileId;
            _worker = Task.Run(async () =>
            {
                try
                {
                    var last = await manager.ReadSqlPagesAsync(request.Session, sql, request.Parameters,
                        pageSize, PublishPageAsync, _lifetime.Token);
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
        public long RowsSeen { get; set; }
        public bool IsLoading { get; set; } = true;

        public ValueTask<SqlExecutionResult> ReadAsync(CancellationToken cancellationToken = default) =>
            _pages.Reader.ReadAsync(cancellationToken);

        public void Advance() => _navigation.Writer.TryWrite(true);

        private async Task<bool> PublishPageAsync(SqlExecutionResult page, CancellationToken cancellationToken)
        {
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

    private async Task CloseSqlResultPagesAsync(SqlEditorState editor)
    {
        if (editor.Pages is not { } pages)
            return;

        editor.Pages = null;
        GetSqlOutput(editor).Results.SetPageNavigation(false, false);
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
        var first = result.Rows.Count > 0 ? pages.RowsSeen + 1 : 0;
        pages.RowsSeen += result.Rows.Count;
        var view = GetSqlOutput(editor).Results;
        view.ShowResult(result, first, pages.RowsSeen);
        pages.IsLoading = false;
        view.SetPageNavigation(result.HasMoreRows, result.HasMoreRows);
        if (!result.HasMoreRows)
            await CloseSqlResultPagesAsync(editor);
    }

    private async Task ReadNextSqlResultPageAsync(SqlEditorState editor)
    {
        if (editor.IsClosing || editor.Running is not null || editor.Pages is not { IsLoading: false } pages)
            return;

        var output = GetSqlOutput(editor);
        pages.IsLoading = true;
        output.Results.SetPageNavigation(false, true, loading: true);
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
                await CloseSqlResultPagesAsync(editor);
                ReportError(T("SqlExecution"), exception, editor: editor);
            }
        }
        finally
        {
            pages.IsLoading = false;
        }
    }
}
