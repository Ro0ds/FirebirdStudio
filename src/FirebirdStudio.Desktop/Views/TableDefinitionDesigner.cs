using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using static FirebirdStudio.Application.Sql.FirebirdDdlPreview;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed class TableDefinitionDesigner : Grid
{
    private enum Change { Add, Rename, Type, Default, DropDefault, Required, Nullable, Drop, AddConstraint, DropConstraint }
    private enum Constraint { Primary, Unique, Foreign, Check }

    private readonly StackPanel _form = new() { Spacing = 10 };
    private readonly TextBlock _draft = new() { FontFamily = FontFamily.Parse("monospace"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Button _add = new() { Classes = { "action" }, Content = T("TableDefinitionQueueChange") };
    private readonly ComboBox _actions;
    private readonly IReadOnlyList<string> _columns;
    private readonly IReadOnlyList<string> _constraints;
    private readonly string _prefix;
    private readonly string? _selectedColumn;
    private Func<string?>? _build;

    public TableDefinitionDesigner(string prefix, IReadOnlyList<string> columns, IReadOnlyList<string> constraints, string? selectedColumn = null)
    {
        _prefix = prefix;
        _columns = columns;
        _constraints = constraints;
        _selectedColumn = selectedColumn;
        _actions = Choice(T("TableDefinitionAction"),
        [
            T("TableDefinitionAddColumn"), T("TableDefinitionRenameColumn"), T("TableDefinitionChangeType"),
            T("TableDefinitionSetDefault"), T("TableDefinitionDropDefault"), T("TableDefinitionSetNotNull"),
            T("TableDefinitionDropNotNull"), T("TableDefinitionDropColumn"),
            T("TableDefinitionAddConstraint"), T("TableDefinitionDropConstraint")
        ]);
        _actions.SelectedIndex = selectedColumn is null ? (int)Change.Add : (int)Change.Rename;
        _actions.SelectionChanged += (_, _) => BuildForm();

        var form = new StackPanel { Spacing = 10, Children = { Label(T("TableDefinitionAction")), _actions, _form, _add } };
        var scroll = new ScrollViewer { Content = form, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var previewHeader = Label(T("TableDefinitionPendingSql"));
        var preview = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 8 };
        SetRow(QueuedSql, 1);
        preview.Children.AddRange([previewHeader, QueuedSql]);
        ScrollViewer.SetVerticalScrollBarVisibility(QueuedSql, ScrollBarVisibility.Auto);
        ColumnDefinitions = new ColumnDefinitions("*,1.12*");
        ColumnSpacing = 18;
        RowDefinitions = new RowDefinitions("*,Auto");
        SetColumn(preview, 1);
        SetRow(_draft, 1);
        SetColumnSpan(_draft, 2);
        Children.AddRange([scroll, preview, _draft]);

        _add.Click += (_, _) =>
        {
            if (_build?.Invoke() is not { } clause)
                return;
            ChangeQueued?.Invoke($"{_prefix} {clause};");
        };
        BuildForm();
    }

    internal TextBox QueuedSql { get; } = new()
    {
        IsReadOnly = true, AcceptsReturn = true, MinHeight = 60,
        FontFamily = FontFamily.Parse("monospace"), TextWrapping = TextWrapping.Wrap,
        Watermark = T("TableDefinitionNoChanges")
    };

    internal event Action<string>? ChangeQueued;

    private void BuildForm()
    {
        _build = null;
        _form.Children.Clear();
        var action = (Change)_actions.SelectedIndex;
        switch (action)
        {
            case Change.Add:
            {
                var name = TextField(T("TableDefinitionColumnName"));
                var type = AddTypeControls();
                _build = () => Name(name) is { } column && type() is { } sqlType ? $"ADD {column} {sqlType}" : null;
                break;
            }
            case Change.Rename:
            {
                var column = ColumnField();
                var name = TextField(T("TableDefinitionNewName"));
                _build = () => SelectedName(column) is { } existing && Name(name) is { } replacement
                    ? $"ALTER COLUMN {existing} TO {replacement}" : null;
                break;
            }
            case Change.Type:
            {
                var column = ColumnField();
                var type = AddTypeControls();
                _build = () => SelectedName(column) is { } existing && type() is { } sqlType
                    ? $"ALTER COLUMN {existing} TYPE {sqlType}" : null;
                break;
            }
            case Change.Default:
            {
                var column = ColumnField();
                var value = TextField(T("TableDefinitionDefaultExpression"));
                _build = () => SelectedName(column) is { } existing && Text(value) is { } expression
                    ? $"ALTER COLUMN {existing} SET DEFAULT {expression}" : null;
                break;
            }
            case Change.AddConstraint:
                AddConstraintControls();
                break;
            case Change.DropConstraint:
            {
                var constraint = Choice(T("Constraints"), _constraints);
                AddControl(T("Constraints"), constraint);
                _build = () => SelectedName(constraint) is { } name ? $"DROP CONSTRAINT {name}" : null;
                break;
            }
            default:
            {
                var column = ColumnField();
                _build = () => SelectedName(column) is { } existing ? action switch
                {
                    Change.Drop => $"DROP {existing}",
                    Change.DropDefault => $"ALTER COLUMN {existing} DROP DEFAULT",
                    Change.Required => $"ALTER COLUMN {existing} SET NOT NULL",
                    Change.Nullable => $"ALTER COLUMN {existing} DROP NOT NULL",
                    _ => null
                } : null;
                break;
            }
        }
        UpdateDraft();
    }

    private void AddConstraintControls()
    {
        var name = TextField(T("TableDefinitionConstraintName"));
        var type = Choice(T("TableDefinitionConstraintType"), ["PRIMARY KEY", "UNIQUE", "FOREIGN KEY", "CHECK"]);
        AddControl(T("TableDefinitionConstraintType"), type);
        var selections = new ListBox { ItemsSource = _columns, SelectionMode = SelectionMode.Multiple, Height = 100 };
        selections.SelectionChanged += (_, _) => UpdateDraft();
        AutomationProperties.SetName(selections, T("Columns"));
        var localFields = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                Label(T("Columns")), selections,
                new TextBlock { Text = T("TableDefinitionColumnOrder"), Classes = { "secondary" }, TextWrapping = TextWrapping.Wrap }
            }
        };
        _form.Children.Add(localFields);
        var reference = new StackPanel { Spacing = 4 };
        var remoteTable = TextField(T("TableDefinitionReferenceTable"), reference);
        var remoteColumns = TextField(T("TableDefinitionReferenceColumns"), reference);
        _form.Children.Add(reference);
        var check = TextField(T("TableDefinitionCheckExpression"), _form);
        var checkRow = (StackPanel)_form.Children[^1];

        void UpdateType()
        {
            var kind = (Constraint)type.SelectedIndex;
            reference.IsVisible = kind == Constraint.Foreign;
            localFields.IsVisible = kind != Constraint.Check;
            checkRow.IsVisible = kind == Constraint.Check;
            UpdateDraft();
        }

        type.SelectionChanged += (_, _) => UpdateType();
        _build = () =>
        {
            if (Name(name) is not { } constraintName)
                return null;
            var kind = (Constraint)type.SelectedIndex;
            if (kind == Constraint.Check)
                return Text(check) is { } expression ? $"ADD CONSTRAINT {constraintName} CHECK ({expression})" : null;

            var selection = _columns.Where(column => selections.SelectedItems?.Contains(column) == true)
                .Select(QuoteIdentifier).ToArray();
            if (selection.Length == 0)
                return null;
            var local = string.Join(", ", selection);
            if (kind == Constraint.Primary || kind == Constraint.Unique)
                return $"ADD CONSTRAINT {constraintName} {(kind == Constraint.Primary ? "PRIMARY KEY" : "UNIQUE")} ({local})";

            var remote = Text(remoteColumns)?.Split(',', StringSplitOptions.TrimEntries);
            if (Name(remoteTable) is not { } table || remote is null || remote.Length != selection.Length ||
                remote.Any(string.IsNullOrWhiteSpace))
                return null;
            return $"ADD CONSTRAINT {constraintName} FOREIGN KEY ({local}) REFERENCES {table} ({string.Join(", ", remote.Select(QuoteIdentifier))})";
        };
        UpdateType();
    }

    private Func<string?> AddTypeControls()
    {
        var type = Choice(T("TableDefinitionDataType"),
            ["VARCHAR", "CHAR", "SMALLINT", "INTEGER", "BIGINT", "NUMERIC", "DECIMAL",
             "FLOAT", "DOUBLE PRECISION", "DATE", "TIME", "TIMESTAMP", "BOOLEAN", "BLOB", "BLOB SUB_TYPE TEXT"]);
        AddControl(T("TableDefinitionDataType"), type);
        var size = new NumericUpDown { Minimum = 1, Maximum = 32765, Value = 100, FormatString = "0" };
        var precision = new NumericUpDown { Minimum = 1, Maximum = 38, Value = 12, FormatString = "0" };
        var scale = new NumericUpDown { Minimum = 0, Maximum = 38, Value = 2, FormatString = "0" };
        var sizeRow = AddControl(T("TableDefinitionLength"), size);
        var precisionRow = AddControl(T("TableDefinitionPrecision"), precision);
        var scaleRow = AddControl(T("TableDefinitionScale"), scale);
        void UpdateType()
        {
            sizeRow.IsVisible = type.SelectedItem is "CHAR" or "VARCHAR";
            precisionRow.IsVisible = scaleRow.IsVisible = type.SelectedItem is "NUMERIC" or "DECIMAL";
            UpdateDraft();
        }
        type.SelectionChanged += (_, _) => UpdateType();
        size.ValueChanged += (_, _) => UpdateDraft();
        precision.ValueChanged += (_, _) => UpdateDraft();
        scale.ValueChanged += (_, _) => UpdateDraft();
        UpdateType();

        return () => type.SelectedItem switch
        {
            "CHAR" or "VARCHAR" => size.Value is { } length ? FormattableString.Invariant($"{type.SelectedItem}({length:0})") : null,
            "NUMERIC" or "DECIMAL" => precision.Value is { } digits && scale.Value is { } places && places <= digits
                ? FormattableString.Invariant($"{type.SelectedItem}({digits:0}, {places:0})") : null,
            string name => name,
            _ => null
        };
    }

    private ComboBox ColumnField()
    {
        var column = Choice(T("Field"), _columns);
        if (_selectedColumn is not null && _columns.Contains(_selectedColumn, StringComparer.Ordinal))
            column.SelectedItem = _selectedColumn;
        AddControl(T("Field"), column);
        return column;
    }

    private void UpdateDraft()
    {
        var clause = _build?.Invoke();
        _add.IsEnabled = clause is not null;
        _draft.Text = clause is null ? null : $"{_prefix} {clause};";
    }

    private TextBox TextField(string label, StackPanel? parent = null)
    {
        var field = new TextBox();
        field.TextChanged += (_, _) => UpdateDraft();
        AddControl(label, field, parent);
        return field;
    }

    private ComboBox Choice(string label, IReadOnlyList<string> values)
    {
        var box = new ComboBox { ItemsSource = values, SelectedIndex = values.Count == 0 ? -1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(box, label);
        box.SelectionChanged += (_, _) => UpdateDraft();
        return box;
    }

    private StackPanel AddControl(string label, Control control, StackPanel? parent = null)
    {
        AutomationProperties.SetName(control, label);
        var row = new StackPanel { Spacing = 4, Children = { Label(label), control } };
        (parent ?? _form).Children.Add(row);
        return row;
    }

    private static TextBlock Label(string text) => new() { Text = text, Classes = { "panel-title" } };
    private static string? Text(TextBox input) => string.IsNullOrWhiteSpace(input.Text) ? null : input.Text.Trim();
    private static string? Name(TextBox input) => Text(input) is { } name ? QuoteIdentifier(name) : null;
    private static string? SelectedName(ComboBox input) => input.SelectedItem is string name ? QuoteIdentifier(name) : null;
}
