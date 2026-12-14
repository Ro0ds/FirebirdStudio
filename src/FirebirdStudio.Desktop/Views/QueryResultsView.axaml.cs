using System.ComponentModel;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed record ScriptQueryResult(int StatementNumber, int Line, SqlExecutionResult Result)
{
    public override string ToString() => T("SqlScriptResultSetLabel", StatementNumber, Line);
}

public sealed partial class QueryResultsView : UserControl
{
    private enum Status { Ready, Running, Completed, Cancelled, Failed }
    private sealed class SortHeader(int columnIndex, string title) : INotifyPropertyChanged
    {
        public int ColumnIndex { get; } = columnIndex;
        public string Title { get; } = title;
        public string? Indicator { get; private set; }
        public bool IsSorted => Indicator is not null;
        public string Description { get; private set; } = T("ColumnSortAction", title, T("SortAscending"));

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(bool? descending)
        {
            Indicator = descending switch { true => "↓", false => "↑", _ => null };
            var sortAction = T(descending == false ? "SortDescending" : "SortAscending");
            Description = T(descending switch
            {
                true => "ColumnSortedDescending",
                false => "ColumnSortedAscending",
                null => "ColumnSortAction"
            }, Title, sortAction);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    internal static readonly IComparer<IComparable?> SortValueComparer = Comparer<IComparable?>.Create(CompareSortValues);
    private ResultTableRow[] _resultRows = [];
    private SqlExecutionResult? _currentResult;
    private SqlExecutionResult? _unfilteredResult;
    private GridFilter _filter = GridFilter.Empty;
    private string? _executionPlan;
    private ExperimentalResultsGrid? _experimentalGrid;
    private bool _experimentalGridEnabled;
    private SortHeader? _activeSortHeader;
    private bool _sortDescending;

    internal event EventHandler? ClearRequested;
    internal event EventHandler? EditRecordRequested;
    internal event EventHandler? DeleteRecordRequested;
    internal bool IsEditingRecord { get; private set; }
    private bool _recordTransactionOpen;
    private bool _recordRowsNeedRefresh;
    private bool CanChangeRecords => !IsEditingRecord && !_recordTransactionOpen && !_recordRowsNeedRefresh;

    internal (string Table, TableRecordKey Key, IReadOnlySet<string> Columns)? SelectedRecord
    {
        get
        {
            if (_currentResult is not { RecordTable: { } table, RecordKeys: { } keys, RecordColumns: { } columns })
                return null;

            var index = _experimentalGrid is { } grid
                ? grid.SelectedIndex : (QueryResultsGrid.SelectedItem as ResultTableRow)?.SourceIndex ?? -1;
            if (_experimentalGrid?.DisplayedRowOrder is { } order && (uint)index < (uint)order.Count)
                index = order[index];
            return (uint)index < (uint)keys.Count && keys[index] is { } key ? (table, key, columns) : null;
        }
    }

    internal event EventHandler? NextPageRequested;
    internal event EventHandler? PreviousPageRequested;
    internal event EventHandler? StopPagingRequested;
    internal event Action<string>? CopyRowRequested;
    internal event Action<string>? CopyExecutionPlanRequested;

    public QueryResultsView()
    {
        InitializeComponent();
        ExportResultsButton.Flyout = ResultExportDialog.CreateMenu(this, () => _currentResult is { } result
            ? (result.Columns, result.Rows, _experimentalGridEnabled && _experimentalGrid is { } grid
                ? grid.DisplayedRowOrder
                : QueryResultsGrid.ItemsSource is IEnumerable<ResultTableRow> displayed
                    ? displayed.Select(row => row.SourceIndex).ToArray()
                    : null, result.Blobs, result.HasUnavailableBlobs)
            : null);
        ClearResultsButton.Click += (_, _) => ClearRequested?.Invoke(this, EventArgs.Empty);
        EditResultRecordButton.Click += (_, _) => EditRecordRequested?.Invoke(this, EventArgs.Empty);
        NextResultPageButton.Click += (_, _) => NextPageRequested?.Invoke(this, EventArgs.Empty);
        PreviousResultPageButton.Click += (_, _) => PreviousPageRequested?.Invoke(this, EventArgs.Empty);
        StopResultPagingButton.Click += (_, _) => StopPagingRequested?.Invoke(this, EventArgs.Empty);
        FirstResultRowButton.Click += (_, _) => NavigateToRow(0);
        LastResultRowButton.Click += (_, _) => NavigateToRow(RowCount - 1);
        CopyResultRowButton.Click += (_, _) => CopySelectedRow();
        ExecutionPlanButton.Click += async (_, _) =>
        {
            if (_executionPlan is { } plan && TopLevel.GetTopLevel(this) is Window owner)
                await new ExecutionPlanWindow(plan, text => CopyExecutionPlanRequested?.Invoke(text)).ShowDialog(owner);
        };
        ScriptResultBox.SelectionChanged += (_, _) =>
        {
            if (ScriptResultBox.SelectedItem is ScriptQueryResult result)
            {
                _filter = _filter with { Rules = [] };
                ShowResult(result.Result);
            }
        };
        ResultFilterSearchBox.TextChanged += (_, _) => SetResultFilter(
            _filter with { Search = ResultFilterSearchBox.Text?.Trim() ?? string.Empty });
        ClearResultFilterButton.Click += (_, _) =>
        {
            ResultFilterSearchBox.Text = string.Empty;
            SetResultFilter(GridFilter.Empty);
        };
        AdvancedResultFilterButton.Click += async (_, _) =>
        {
            if (_unfilteredResult is not { } result || TopLevel.GetTopLevel(this) is not Window owner)
                return;
            var filter = await GridFilterDialog.ShowAsync(owner, result.Columns, _filter, T("ResultFilterScope"));
            if (filter is not null && ReferenceEquals(result, _unfilteredResult))
                SetResultFilter(filter);
        };
        QueryResultsGrid.SelectionChanged += (_, _) => UpdateCopyAvailability();
        QueryResultsGrid.ContainerPrepared += OnResultRowPrepared;
        QueryResultsGrid.KeyDown += OnGridKeyDown;
        Reset();
    }

    private int RowCount => _experimentalGrid?.RowCount ?? QueryResultsGrid.ItemCount;

    internal void SetExperimentalGridEnabled(bool enabled)
    {
        if (_experimentalGridEnabled == enabled)
            return;

        _experimentalGridEnabled = enabled;
        if (_experimentalGrid is { } existing)
        {
            ResultsGridHost.Children.Remove(existing);
            existing.Clear();
            _experimentalGrid = null;
        }
        if (_currentResult is { } result)
            DisplayResultGrid(result, nextPage: false);
        UpdateCopyAvailability();
    }

    private ExperimentalResultsGrid GetExperimentalGrid()
    {
        if (_experimentalGrid is { } current)
            return current;

        var grid = new ExperimentalResultsGrid(T("QueryResults"), sortable: true);
        AddRecordMenuActions(grid.RowMenu);
        grid.CopyRequested += CopyRow;
        grid.SelectionChanged += UpdateCopyAvailability;
        _experimentalGrid = grid;
        ResultsGridHost.Children.Insert(1, grid);
        return grid;
    }

    internal void Reset() => ShowStatus(Status.Ready, T("Ready"));

    internal void ShowRunning()
    {
        _recordRowsNeedRefresh = false;
        ShowStatus(Status.Running, T("RunningQuery"));
    }

    internal void ShowCancelling() => ShowStatus(Status.Running, T("CancellingQuery"));

    internal void ShowCancelled() => ShowStatus(Status.Cancelled, T("ExecutionCancelled"));

    internal void ShowFailed() => ShowStatus(Status.Failed, T("ExecutionFailed"));

    internal void SetPageNavigation(bool canGoBack, bool canAdvance, bool isOpen, bool loading = false)
    {
        ResultPageActions.IsVisible = canGoBack || canAdvance || isOpen;
        PreviousResultPageButton.IsEnabled = canGoBack;
        NextResultPageButton.IsEnabled = canAdvance;
        NextResultPageButton.Content = T(loading ? "Loading" : "Next");
        StopResultPagingButton.IsVisible = isOpen;
    }

    internal void UpdateResultPageSummary(long first, long last, long? totalRows, bool canAdvance)
    {
        ResultsSummary.Text = totalRows is { } total ? T("SqlResultFinalRowRange", first, last, total) :
            T(canAdvance ? "SqlResultRowRange" : "SqlResultCachedRowRange", first, last);
    }

    internal void ShowScriptResults(IReadOnlyList<ScriptQueryResult> results)
    {
        if (results.Count == 1)
        {
            ShowResult(results[0].Result);
            return;
        }

        ScriptResultBox.ItemsSource = results;
        ScriptResultSelector.IsVisible = true;
        ScriptResultBox.SelectedIndex = 0;
    }

    internal void ShowResult(SqlExecutionResult result, long first = 0)
    {
        _unfilteredResult = result.Columns.Count > 0 ? result : null;
        ResultFilterBar.IsVisible = _unfilteredResult is not null;
        _executionPlan = string.IsNullOrWhiteSpace(result.ExecutionPlan) ? null : result.ExecutionPlan;
        var summary = T("StatementCompleted");
        if (result.Columns.Count > 0)
        {
            var changingPage = first > 0 && _currentResult is not null;
            _currentResult = _filter.ApplyToPage(result);
            DisplayResultGrid(_currentResult, changingPage);
            UpdateFilterStatus();
            var count = result.Rows.Count;
            summary = result.HasMoreRows
                ? T(count == 1 ? "OneRowShown" : "RowsShown", count)
                : T(count == 1 ? "OneRowReturned" : "RowsReturned", count);
        }
        else if (result.RowsAffected >= 0)
        {
            summary = T(result.RowsAffected == 1 ? "OneRowAffected" : "RowsAffected", result.RowsAffected);
        }
        if (result.Columns.Count == 0)
            _currentResult = null;

        ShowStatus(Status.Completed, summary, result.Elapsed, result.HasMoreRows);
    }

    private void SetResultFilter(GridFilter filter)
    {
        _filter = filter;
        if (_unfilteredResult is { } result)
            ShowResult(result);
    }

    private void UpdateFilterStatus()
    {
        ClearResultFilterButton.IsEnabled = _filter.IsActive;
        ResultFilterStatus.Text = _filter.IsActive && _currentResult is { } filtered && _unfilteredResult is { } original
            ? T("ResultFilterMatches", filtered.Rows.Count, original.Rows.Count) : null;
    }

    private void DisplayResultGrid(SqlExecutionResult result, bool nextPage)
    {
        if (_experimentalGridEnabled)
        {
            if (QueryResultsGrid.Columns.Count > 0)
                ClearLegacyGrid();
            QueryResultsGrid.IsVisible = false;
            var grid = GetExperimentalGrid();
            grid.IsVisible = true;
            grid.ShowRows(result.Columns, result.Rows, result.SortValues, selectFirst: nextPage, blobs: result.Blobs);
        }
        else
        {
            if (nextPage && result.Blobs is null && QueryResultsGrid.Columns.Count > 0 &&
                QueryResultsGrid.Columns.All(column => column.CellTemplate is null))
            {
                _activeSortHeader?.Update(null);
                _activeSortHeader = null;
                _resultRows = ResultTable.ReplaceRows(QueryResultsGrid, result.Rows, result.SortValues);
                NavigateToRow(0);
            }
            else
            {
                _resultRows = ResultTable.Populate(QueryResultsGrid, result.Columns, result.Rows, result.SortValues, blobs: result.Blobs);
                if (_resultRows.Length > 0)
                    ConfigureSortHeaders(result.Columns);
                if (nextPage) NavigateToRow(0);
            }
            QueryResultsGrid.IsVisible = true;
        }
    }

    private void ClearLegacyGrid()
    {
        _resultRows = [];
        _activeSortHeader = null;
        QueryResultsGrid.ItemsSource = null;
        QueryResultsGrid.Columns.Clear();
    }

    private void ShowStatus(Status status, string summary, TimeSpan? elapsed = null, bool isPartial = false)
    {
        if (status != Status.Completed)
        {
            _executionPlan = null;
            _unfilteredResult = null;
            _filter = GridFilter.Empty;
            ResultFilterBar.IsVisible = false;
            ResultFilterSearchBox.Text = string.Empty;
            ScriptResultSelector.IsVisible = false;
            ScriptResultBox.ItemsSource = null;
        }
        ExecutionPlanButton.IsVisible = _executionPlan is not null;
        var showGrid = status == Status.Completed && _currentResult is not null;
        ExportResultsButton.IsVisible = showGrid;
        if (!showGrid)
        {
            _currentResult = null;
            ClearLegacyGrid();
            _experimentalGrid?.Clear();
        }

        QueryResultsGrid.IsVisible = showGrid && !_experimentalGridEnabled;
        if (_experimentalGrid is { } grid)
            grid.IsVisible = showGrid && _experimentalGridEnabled;
        ResultsSummary.Text = summary;
        ResultsSummary.Classes.Set("error", status == Status.Failed);
        ResultsSummary.Classes.Set("information", status == Status.Cancelled);
        ResultsSummary.Classes.Set("success", status == Status.Completed);
        ResultsElapsed.Text = elapsed is { } time ? T("Ms", time.TotalMilliseconds) : null;
        ResultsElapsed.IsVisible = elapsed.HasValue;
        PartialResults.IsVisible = isPartial;
        ResultsHint.IsVisible = status == Status.Ready;
        var hasRows = showGrid && RowCount > 0;
        FirstResultRowButton.IsEnabled = hasRows;
        LastResultRowButton.IsEnabled = hasRows;
        ClearResultsButton.IsEnabled = status is Status.Completed or Status.Cancelled or Status.Failed;
        UpdateCopyAvailability();
    }

    private void NavigateToRow(int index)
    {
        if (index < 0 || index >= RowCount)
            return;

        if (_experimentalGrid is { } grid)
        {
            grid.NavigateToRow(index);
            return;
        }
        QueryResultsGrid.SelectedIndex = index;
        QueryResultsGrid.ScrollIntoView(index);
    }

    private void ConfigureSortHeaders(IReadOnlyList<string> titles)
    {
        _activeSortHeader = null;
        for (var index = 0; index < titles.Count; index++)
        {
            var column = QueryResultsGrid.Columns[index];
            column.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            column.Header = new SortHeader(index, titles[index]);
            column.HeaderTemplate = new FuncDataTemplate<SortHeader>((header, _) => CreateSortButton(header!));
        }
    }

    private Button CreateSortButton(SortHeader header)
    {
        var title = new TextBlock
        {
            Text = header.Title,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "panel-title" }
        };
        var indicator = new TextBlock
        {
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Classes = { "secondary" }
        };
        indicator.Bind(TextBlock.TextProperty, new Binding(nameof(SortHeader.Indicator)) { Source = header });
        indicator.Bind(IsVisibleProperty, new Binding(nameof(SortHeader.IsSorted)) { Source = header });
        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { title, indicator }
        };
        Grid.SetColumn(indicator, 1);
        var button = new Button { Content = content, Classes = { "result-column-sort" } };
        button.Bind(AutomationProperties.NameProperty, new Binding(nameof(SortHeader.Description)) { Source = header });
        button.Bind(ToolTip.TipProperty, new Binding(nameof(SortHeader.Description)) { Source = header });
        button.Click += (_, _) => SortByColumn(header);
        return button;
    }

    private void SortByColumn(SortHeader header)
    {
        var descending = ReferenceEquals(_activeSortHeader, header) && !_sortDescending;
        var selectedRow = QueryResultsGrid.SelectedItem;
        var sorted = descending
            ? _resultRows.OrderByDescending(row => row.GetSortValue(header.ColumnIndex), SortValueComparer)
            : _resultRows.OrderBy(row => row.GetSortValue(header.ColumnIndex), SortValueComparer);
        QueryResultsGrid.ItemsSource = sorted.ToArray();
        QueryResultsGrid.SelectedItem = selectedRow;

        if (_activeSortHeader is { } previousHeader)
            previousHeader.Update(descending: null);
        _activeSortHeader = header;
        _sortDescending = descending;
        header.Update(descending);
    }

    private static int CompareSortValues(IComparable? left, IComparable? right)
    {
        if (left is null)
            return right is null ? 0 : -1;
        if (right is null)
            return 1;
        var leftType = left.GetType();
        var rightType = right.GetType();
        return leftType == rightType
            ? left.CompareTo(right)
            : string.CompareOrdinal(leftType.FullName, rightType.FullName);
    }

    private void OnResultRowPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not TableViewRow { ContextMenu: null } row)
            return;

        var copy = new MenuItem { Header = T("CopyRow") };
        copy.Click += (_, _) =>
        {
            if (row.DataContext is ResultTableRow result)
                CopyRow(result);
        };
        var menu = new ContextMenu { Items = { copy } };
        menu.Opening += (_, _) =>
        {
            QueryResultsGrid.SelectedItem = row.DataContext as ResultTableRow;
        };
        AddRecordMenuActions(menu);
        row.ContextMenu = menu;
    }

    private void AddRecordMenuActions(ContextMenu menu)
    {
        var edit = new MenuItem { Header = T("TableEditRow") };
        var delete = new MenuItem { Header = T("TableDeleteRow") };
        menu.Items.Add(edit);
        menu.Items.Add(delete);
        TableRecordKey? openedKey = null;
        SqlExecutionResult? openedResult = null;
        menu.Opening += (_, _) =>
        {
            openedResult = _currentResult;
            openedKey = CanChangeRecords ? SelectedRecord?.Key : null;
            edit.IsVisible = delete.IsVisible = openedResult?.RecordKeys is not null;
            edit.IsEnabled = delete.IsEnabled = openedKey is not null;
            ToolTip.SetTip(edit, RecordActionHint(T("SqlResultEditRowHint")));
            ToolTip.SetTip(delete, RecordActionHint(null));
        };
        edit.Click += (_, _) =>
        {
            if (IsSameRow())
                EditRecordRequested?.Invoke(this, EventArgs.Empty);
        };
        delete.Click += (_, _) =>
        {
            if (IsSameRow())
                DeleteRecordRequested?.Invoke(this, EventArgs.Empty);
        };

        bool IsSameRow() => CanChangeRecords && openedKey is not null &&
            ReferenceEquals(openedResult, _currentResult) && ReferenceEquals(openedKey, SelectedRecord?.Key);
    }

    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (TextBox.CopyGesture?.Matches(e) == true && QueryResultsGrid.SelectedItem is ResultTableRow)
        {
            e.Handled = true;
            CopySelectedRow();
        }
    }

    private void CopySelectedRow()
    {
        if (_experimentalGrid is { } grid)
            grid.CopySelectedRow();
        else if (QueryResultsGrid.SelectedItem is ResultTableRow row)
            CopyRow(row);
    }

    private void UpdateCopyAvailability()
    {
        CopyResultRowButton.IsEnabled = _experimentalGrid is { } grid
            ? grid.SelectedIndex >= 0 : QueryResultsGrid.SelectedItem is ResultTableRow;
        EditResultRecordButton.IsVisible = _currentResult?.RecordKeys is not null;
        EditResultRecordButton.IsEnabled = CanChangeRecords && SelectedRecord is not null;
        ToolTip.SetTip(EditResultRecordButton, RecordActionHint(T("SqlResultEditRowHint")));
    }

    internal void SetEditingRecord(bool editing)
    {
        IsEditingRecord = editing;
        UpdateCopyAvailability();
    }

    internal void SetRecordTransactionOpen(bool isOpen, bool invalidateRows = false)
    {
        _recordTransactionOpen = isOpen;
        _recordRowsNeedRefresh |= invalidateRows;
        UpdateCopyAvailability();
    }

    private string? RecordActionHint(string? normal) => _recordTransactionOpen
        ? T("SqlResultFinishTransactionToEdit")
        : _recordRowsNeedRefresh ? T("SqlResultRefreshAfterRollback") : normal;

    internal bool ContainsRecordTable(string table) =>
        _unfilteredResult?.RecordTable == table || (ScriptResultBox.ItemsSource is IEnumerable<ScriptQueryResult> results &&
            results.Any(result => result.Result.RecordTable == table));

    internal void ShowRecordChanged(string message) => ShowStatus(Status.Ready, message);

    private void CopyRow(ResultTableRow row) => CopyRow(row.Values);

    private void CopyRow(IReadOnlyList<string> values) =>
        CopyRowRequested?.Invoke(ResultTable.FormatClipboardRow(values));

}
