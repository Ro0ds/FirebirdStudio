using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class TableRecordEditorWindow : Window
{
    private sealed record FieldEditor(TableRecordField Field, TextBox Input, CheckBox Null, Border Row)
    {
        public string? Read() => Null.IsChecked == true ? null : Input.Text ?? string.Empty;
    }

    public TableRecordEditorWindow(string tableName, TableRecord record,
        Func<IReadOnlyDictionary<string, string?>, Task<bool>> save)
    {
        InitializeComponent();
        Title = T("TableEditRowTitle", tableName);
        RecordHeading.Text = T("TableEditRowTitle", tableName);
        RecordKey.Text = string.Join(" · ", record.Key.Columns.Zip(record.Key.Values, (name, value) => $"{name} = {value}"));
        var fieldEditors = record.Fields.Select(AddField).ToArray();

        var saving = false;
        var stale = false;
        foreach (var editor in fieldEditors)
        {
            editor.Input.TextChanged += (_, _) => UpdateSave();
            editor.Null.IsCheckedChanged += (_, _) =>
            {
                editor.Input.IsEnabled = editor.Null.IsChecked != true;
                UpdateSave();
            };
        }
        SearchFieldsBox.TextChanged += (_, _) =>
        {
            var search = SearchFieldsBox.Text?.Trim() ?? string.Empty;
            foreach (var editor in fieldEditors)
                editor.Row.IsVisible = editor.Field.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    editor.Field.DataType.Contains(search, StringComparison.OrdinalIgnoreCase);
            NoMatchingFieldsText.IsVisible = fieldEditors.All(editor => !editor.Row.IsVisible);
        };
        RevertButton.Click += (_, _) =>
        {
            foreach (var editor in fieldEditors)
            {
                editor.Input.Text = editor.Field.Value;
                editor.Null.IsChecked = editor.Field.Value is null;
            }
            SaveError.IsVisible = stale;
            UpdateSave();
        };
        CancelButton.Click += (_, _) => Close(false);
        Closing += (_, args) => args.Cancel = saving;
        SaveButton.Click += async (_, _) =>
        {
            if (!SaveButton.IsEnabled)
                return;

            var changes = fieldEditors.Where(editor => editor.Read() != editor.Field.Value)
                .ToDictionary(editor => editor.Field.Name, editor => editor.Read(), StringComparer.Ordinal);
            saving = true;
            FieldsPanel.IsEnabled = CancelButton.IsEnabled = false;
            SaveError.IsVisible = false;
            UpdateSave();
            var updated = false;
            try
            {
                updated = await save(changes);
                if (!updated)
                {
                    stale = true;
                    ShowError(T("TableRecordChanged"));
                }
            }
            catch (Exception exception)
            {
                ShowError(exception.Message);
            }
            finally
            {
                saving = false;
                FieldsPanel.IsEnabled = CancelButton.IsEnabled = true;
                UpdateSave();
            }
            if (updated)
                Close(true);
        };

        UpdateSave();

        void UpdateSave()
        {
            var changes = 0;
            foreach (var editor in fieldEditors)
            {
                var changed = editor.Read() != editor.Field.Value;
                editor.Row.Classes.Set("changed", changed);
                if (changed)
                    changes++;
            }
            ChangesCountText.Text = T(changes == 1 ? "TableRecordOneChange" : "TableRecordChanges", changes);
            SaveButton.IsEnabled = !saving && !stale && changes > 0;
            RevertButton.IsEnabled = !saving && changes > 0;
        }

        void ShowError(string message)
        {
            SaveError.Text = message;
            SaveError.IsVisible = true;
        }

        FieldEditor AddField(TableRecordField field)
        {
            var label = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = field.Name, TextWrapping = TextWrapping.Wrap, Classes = { "panel-title" } },
                    new TextBlock { Text = field.DataType == "BLOB" ? T("TableRecordBinaryBlob") : field.DataType, Classes = { "secondary" } }
                }
            };
            var input = new TextBox
            {
                Text = field.Value, IsEnabled = field.Value is not null, TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = field.DataType is "CHAR" or "VARCHAR" or "BLOB" or "BLOB SUB_TYPE TEXT", MaxHeight = 100,
                Watermark = field.DataType switch
                {
                    "DATE" => "YYYY-MM-DD",
                    "TIME" => "HH:mm:ss",
                    "TIMESTAMP" => "YYYY-MM-DD HH:mm:ss",
                    "BOOLEAN" => "TRUE / FALSE",
                    "BLOB" => T("TableRecordHex"),
                    _ => null
                }
            };
            var setNull = new CheckBox
            {
                IsChecked = field.Value is null, IsEnabled = field.Nullable,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            AutomationProperties.SetName(input, field.Name);
            AutomationProperties.SetName(setNull, T("TableRecordSetNull", field.Name));
            ToolTip.SetTip(setNull, T("TableRecordSetNull", field.Name));
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("170,*,70"), ColumnSpacing = 12 };
            Grid.SetColumn(input, 1);
            Grid.SetColumn(setNull, 2);
            row.Children.AddRange([label, input, setNull]);
            var container = new Border { Child = row, Classes = { "record-field" } };
            FieldsPanel.Children.Add(container);
            return new(field, input, setNull, container);
        }
    }
}
