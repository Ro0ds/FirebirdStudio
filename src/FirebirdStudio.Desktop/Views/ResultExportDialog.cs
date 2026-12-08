using Avalonia.Controls;
using Avalonia.Platform.Storage;
using FirebirdStudio.Application.Sql;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal static class ResultExportDialog
{
    public static MenuFlyout CreateMenu(Control owner,
        Func<(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows)?> snapshot)
    {
        var menu = new MenuFlyout();
        AddFormat("CSV (.csv)", "csv", SqlResultExportFormat.Csv);
        AddFormat("Excel (.xlsx)", "xlsx", SqlResultExportFormat.Xlsx);
        AddFormat("Excel 97–2003 (.xls)", "xls", SqlResultExportFormat.Xls);
        AddFormat(T("ResultExportText"), "txt", SqlResultExportFormat.Text);
        return menu;

        void AddFormat(string label, string extension, SqlResultExportFormat format)
        {
            var item = new MenuItem { Header = label };
            item.Click += async (_, _) =>
            {
                if (snapshot() is not { } result || TopLevel.GetTopLevel(owner) is not Window window)
                    return;
                try
                {
                    var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                    {
                        Title = T("ResultExportPage"),
                        SuggestedFileName = T("ResultExportFileName"),
                        DefaultExtension = extension,
                        FileTypeChoices = [new FilePickerFileType(label) { Patterns = [$"*.{extension}"] }],
                        ShowOverwritePrompt = true
                    });
                    if (file is null) return;

                    using var data = new MemoryStream();
                    await Task.Run(() => SqlResultExport.Write(data, format, result.Columns, result.Rows));
                    data.Position = 0;
                    await using var output = await file.OpenWriteAsync();
                    if (output.CanSeek) output.SetLength(0);
                    await data.CopyToAsync(output);
                }
                catch (Exception error)
                {
                    await MainWindow.ConfirmConnectionActionAsync(window, T("ResultExportFailed"),
                        error.Message, T("Close"));
                }
            };
            menu.Items.Add(item);
        }
    }
}
