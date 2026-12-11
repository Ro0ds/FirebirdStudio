using Avalonia.Controls;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class StageRecordDeletionWindow : Window
{
    public StageRecordDeletionWindow(string table, string connection, string target, Func<Task<bool>> stage, string? schemaSql = null,
        Action<Exception>? reportFailure = null)
    {
        InitializeComponent();
        TargetTable.Text = table;
        TargetConnection.Text = connection;
        TargetKey.Text = T(schemaSql is null ? "TableDeleteRecordKey" : "TableDropColumnsTarget", target);
        if (schemaSql is not null)
        {
            Title = T("TableDropColumnContext");
            StageHeading.Text = T("TableStageColumnDrop");
            StageInstructions.Text = T("TableDropColumnReview");
            StageButton.Content = T("TableStageColumnDrop");
            SchemaSqlPreview.Text = schemaSql;
            SchemaSqlPreview.IsVisible = true;
        }
        var busy = false;
        CancelButton.Click += (_, _) => Close();
        Closing += (_, args) => args.Cancel = busy;
        StageButton.Click += async (_, _) =>
        {
            if (busy)
                return;
            busy = true;
            StageButton.IsEnabled = CancelButton.IsEnabled = false;
            StageError.IsVisible = false;
            var close = false;
            try
            {
                close = await stage();
                if (!close)
                    ShowError(T("TableRecordChanged"));
            }
            catch (Exception error)
            {
                if (reportFailure is null)
                    ShowError(error.Message);
                else
                {
                    reportFailure(error);
                    close = true;
                }
            }
            finally
            {
                busy = false;
                CancelButton.IsEnabled = true;
            }

            if (close)
                Close();
        };
    }

    private void ShowError(string message)
    {
        StageError.Text = message;
        StageError.IsVisible = true;
    }
}
