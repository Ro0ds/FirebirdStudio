using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using FirebirdStudio.Application.Sql;
using FirebirdStudio.Core.Database;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task EditTableDefinitionAsync(TableInspectorView inspector, DatabaseMetadataObject table, string? selectedColumn = null)
    {
        if (inspector.PendingPageLifetime is not null || inspector.IsEditingRow ||
            _sessionManager.GetActiveSessions().FirstOrDefault(session => session.ProfileId == inspector.Profile.Id) is not { } session)
            return;

        var prefix = "ALTER TABLE " + FirebirdDdlPreview.QuoteIdentifier(table.Name);
        var editor = new TextEditor { Text = prefix + " ", ShowLineNumbers = true, WordWrap = false };
        ApplySqlSyntaxHighlighting(editor);
        var hint = new TextBlock { Text = T("EditTableDefinitionHint", session.ProfileName, table.Name), TextWrapping = TextWrapping.Wrap };
        var templates = new (string Label, string Clause)[]
        {
            (T("TableDefinitionAddColumn"), "ADD <column> <data_type>"),
            (T("TableDefinitionRenameColumn"), "ALTER COLUMN <old_name> TO <new_name>"),
            (T("TableDefinitionChangeType"), "ALTER COLUMN <column> TYPE <data_type>"),
            (T("TableDefinitionSetDefault"), "ALTER COLUMN <column> SET DEFAULT <expression>"),
            (T("TableDefinitionDropDefault"), "ALTER COLUMN <column> DROP DEFAULT"),
            (T("TableDefinitionSetNotNull"), "ALTER COLUMN <column> SET NOT NULL"),
            (T("TableDefinitionDropNotNull"), "ALTER COLUMN <column> DROP NOT NULL"),
            (T("TableDefinitionDropColumn"), "DROP <column>"),
            (T("TableDefinitionAddConstraint"), "ADD CONSTRAINT <name> <constraint_definition>"),
            (T("TableDefinitionDropConstraint"), "DROP CONSTRAINT <name>")
        };
        var templateBox = new ComboBox
        {
            ItemsSource = templates.Select(template => template.Label).ToArray(),
            PlaceholderText = T("TableDefinitionChooseTemplate")
        };
        AutomationProperties.SetName(templateBox, T("TableDefinitionChooseTemplate"));
        templateBox.SelectionChanged += (_, _) =>
        {
            if (templateBox.SelectedIndex < 0)
                return;
            var statement = prefix + " " + templates[templateBox.SelectedIndex].Clause + ";";
            var current = editor.Text.TrimEnd();
            var first = statement.IndexOf('<');
            var count = statement.IndexOf('>', first) - first + 1;
            var offset = 0;
            if (!string.IsNullOrWhiteSpace(current) && current != prefix)
            {
                if (!current.EndsWith(';'))
                    current += ";";
                current += Environment.NewLine + Environment.NewLine;
                offset = current.Length;
                statement = current + statement;
            }
            editor.Text = statement;
            editor.Select(offset + first, count);
            templateBox.SelectedIndex = -1;
            editor.Focus();
        };
        var fields = (inspector.Fields.ItemsSource as IEnumerable<TableFieldDisplay>)?.Select(field => field.Name).ToArray() ?? [];
        var constraints = (inspector.Constraints.ItemsSource as IEnumerable<DatabaseMetadataObject>)?
            .Select(constraint => constraint.Name).ToArray() ?? [];
        var visual = new TableDefinitionDesigner(prefix, fields, constraints, selectedColumn) { Margin = new Thickness(0, 12, 0, 0) };
        var manual = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetRow(editor, 1);
        manual.Children.AddRange([new StackPanel { Spacing = 8, Children = { hint, templateBox } }, editor]);
        var tabs = new TabControl
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            Items =
            {
                new TabItem { Header = T("TableDefinitionVisual"), Content = visual },
                new TabItem { Header = T("TableDefinitionManual"), Content = manual }
            }
        };
        visual.ChangeQueued += statement =>
        {
            var current = editor.Text.TrimEnd();
            if (current == prefix || current.Length == 0)
                editor.Document.Replace(0, editor.Document.TextLength, statement);
            else
            {
                var separator = current.EndsWith(';') ? string.Empty : ";";
                editor.Document.Replace(current.Length, editor.Document.TextLength - current.Length,
                    separator + Environment.NewLine + Environment.NewLine + statement);
            }
        };
        editor.TextChanged += (_, _) =>
            visual.QueuedSql.Text = editor.Text.TrimEnd() == prefix ? string.Empty : editor.Text;

        var status = new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var apply = new Button { Content = T("GridFilterApply"), IsEnabled = false, Classes = { "action", "accent" } };
        editor.TextChanged += (_, _) => apply.IsEnabled = !string.IsNullOrWhiteSpace(visual.QueuedSql.Text);
        var cancel = new Button { Content = T("Cancel"), Classes = { "action" }, IsCancel = true };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, apply }
        };
        var content = new Grid { Margin = new Thickness(16), RowSpacing = 10, RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto") };
        Grid.SetRow(tabs, 1);
        Grid.SetRow(status, 2);
        Grid.SetRow(actions, 3);
        var target = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = table.Name, Classes = { "section-title" }, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = session.ProfileName, Classes = { "secondary" }, TextWrapping = TextWrapping.Wrap }
            }
        };
        content.Children.AddRange([target, tabs, status, actions]);
        var dialog = new Window
        {
            Title = T("EditTableDefinition"), Width = 840, Height = 550, MinWidth = 560, MinHeight = 390,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content
        };
        var applied = false;
        var releasedPage = false;
        var applying = false;
        var revision = inspector.Revision;
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closing += (_, args) => args.Cancel = applying;
        editor.CaretOffset = editor.Document.TextLength;
        apply.Click += async (_, _) =>
        {
            var sql = editor.Text;
            bool confirmed;
            try
            {
                var commands = FirebirdSqlScriptParser.Parse(sql, nestedBlockComments: false);
                if (commands.Count == 0 || commands.Any(command => !FirebirdDdlPreview.IsAlterForTable(command.Sql, table.Name)))
                {
                    ShowError(T("EditTableDefinitionInvalid", table.Name));
                    return;
                }
                var drops = commands.SelectMany(command => FirebirdDdlPreview.GetDroppedColumns(command.Sql, table.Name))
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (drops.Length > 0)
                {
                    if (await ConfirmAndStageColumnDropAsync(dialog, session, table, drops, sql))
                        dialog.Close();
                    return;
                }

                confirmed = await ConfirmConnectionActionAsync(dialog, T("EditTableDefinition"),
                    T("EditTableDefinitionConfirm", commands.Count, table.Name, session.ProfileName), T("GridFilterApply"));
            }
            catch (FirebirdSqlScriptParseException error)
            {
                ShowError(T("SqlScriptParseError", error.Line, error.Message));
                return;
            }
            if (!confirmed || inspector.Revision != revision)
                return;

            applying = true;
            editor.IsReadOnly = true;
            apply.IsEnabled = cancel.IsEnabled = tabs.IsEnabled = false;
            status.IsVisible = false;
            try
            {
                inspector.ReleasePage();
                releasedPage = true;
                await Task.Run(() => FirebirdSchemaComparison.ApplyAsync(_sessionManager, session, sql, CancellationToken.None));
                applied = true;
            }
            catch (Exception error)
            {
                ShowError(error.Message);
            }
            finally
            {
                applying = false;
                editor.IsReadOnly = false;
                apply.IsEnabled = cancel.IsEnabled = tabs.IsEnabled = true;
            }
            if (applied)
                dialog.Close();
        };

        await dialog.ShowDialog(this);
        if (!releasedPage || inspector.Revision != revision)
            return;
        if (applied)
        {
            _completionMetadataCache.Remove(session.ProfileId);
            _completionDomainCache.Remove(session.ProfileId);
            ShowFooterNotification(T("TableDefinitionSaved"), "success");
        }
        await LoadTableInspectorDetailsAsync(inspector, table);

        void ShowError(string text)
        {
            status.Text = text;
            status.IsVisible = true;
        }
    }
}
