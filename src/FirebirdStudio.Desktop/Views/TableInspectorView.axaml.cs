using Avalonia.Controls;
using AvaloniaEdit;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using FirebirdStudio.Core.Connections;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class TableInspectorView : UserControl
{
    public TableInspectorView()
    {
        InitializeComponent();
        Export.Flyout = ResultExportDialog.CreateMenu(this, () => Page is { } page
            ? (page.Columns, page.Rows, ExperimentalGrid?.DisplayedRowOrder, page.Blobs, false)
            : null);
    }

    public required ConnectionProfile Profile { get; init; }
    public required string TableName { get; init; }
    public int Revision { get; set; }
    public int Offset { get; set; }
    public DatabaseTableDataPage? Page { get; set; }
    public CancellationTokenSource? PageLifetime { get; set; }
    public CancellationTokenSource? PendingPageLifetime { get; set; }

    public GridFilter Filter { get; set; } = GridFilter.Empty;
    public TextBox FilterSearch => TableFilterSearchBox;
    public Button ApplyFilter => ApplyTableFilterButton;
    public Button AdvancedFilter => AdvancedTableFilterButton;
    public Button ClearFilter => ClearTableFilterButton;
    public Button EditDefinition => EditTableDefinitionButton;
    public Button EditRow => EditTableRowButton;
    public bool IsEditingRow { get; set; }

    public void ReleasePage()
    {
        PendingPageLifetime?.Cancel();
        PendingPageLifetime?.Dispose();
        PendingPageLifetime = null;
        PageLifetime?.Cancel();
        PageLifetime?.Dispose();
        PageLifetime = null;
    }
    public ExperimentalResultsGrid? ExperimentalGrid { get; set; }
    public TextBlock Title => this.FindControl<TextBlock>("TableDetailsTitle")!;
    public TableView Fields => this.FindControl<TableView>("TableFieldsGrid")!;
    public TableView Data => this.FindControl<TableView>("TableDataGrid")!;
    public Grid DataHost => this.FindControl<Grid>("TableDataGridHost")!;
    public Button Previous => this.FindControl<Button>("PreviousTableDataPageButton")!;
    public Button Next => this.FindControl<Button>("NextTableDataPageButton")!;
    public Button Export => this.FindControl<Button>("ExportTablePageButton")!;
    public TextBlock PageStatus => this.FindControl<TextBlock>("TableDataPageStatus")!;
    public ListBox Constraints => this.FindControl<ListBox>("TableConstraintsList")!;
    public TextEditor Ddl => this.FindControl<TextEditor>("TableDdlText")!;
}
