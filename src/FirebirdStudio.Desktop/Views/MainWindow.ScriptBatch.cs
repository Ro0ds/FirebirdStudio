using Avalonia.Platform.Storage;
using FirebirdStudio.Application.Connections;
using FirebirdStudio.Application.Sql;
using FirebirdStudio.Desktop.Sql;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private async Task QueueScriptBatchAsync()
    {
        var editor = GetActiveSqlEditorTab();
        if (_openingSqlScript || _sqlQueueClosed || editor.IsClosing || editor.FinishingTransaction ||
            SelectedConnection is not { } profile || _pendingConnectionChanges.Contains(profile.Id) ||
            _sessionManager.GetActiveSessions().FirstOrDefault(item => item.ProfileId == profile.Id) is not { } session)
            return;

        _openingSqlScript = true;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = T("ExecuteScriptBatch"), AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType(T("SqlScript")) { Patterns = ["*.sql", "*.ddl", "*.dml"] }]
            });
            if (files.Count == 0 || _sqlQueueClosed)
                return;
            var plan = await new ScriptBatchWindow(files).ShowDialog<ScriptBatchWindow.Entry[]?>(this);
            if (plan is null)
                return;

            var manual = editor.ManualTransactions;
            var scripts = new Dictionary<ScriptBatchWindow.Entry, QueuedSqlExecution>();
            foreach (var entry in plan)
            {
                if (_sqlQueueClosed || editor.IsClosing)
                    return;
                try
                {
                    await using var stream = await entry.File.OpenReadAsync();
                    using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
                    var source = await reader.ReadToEndAsync();
                    var statements = FirebirdSqlScriptParser.Parse(source);
                    if (statements.Count == 0)
                        throw new FirebirdSqlScriptParseException(1, T("NoSqlToExecute"));
                    if (manual && statements.FirstOrDefault(statement => statement.Control != SqlScriptTransactionControl.None) is { } boundary)
                        throw new FirebirdSqlScriptParseException(boundary.Line, T("UseEditorTransactionButtons"));

                    var names = statements.SelectMany(FindScriptParameterNames).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    IReadOnlyDictionary<string, object?>? parameters = null;
                    if (names.Length > 0)
                    {
                        parameters = await ShowSqlParametersDialogAsync(names, entry.File.Name);
                        if (parameters is null)
                            return;
                    }
                    scripts.Add(entry, new QueuedSqlExecution(session, source, parameters)
                    {
                        Script = BindScriptCommands(statements, parameters),
                        BatchFileName = entry.File.Name,
                        Prerequisites = entry.Prerequisites.Select(dependency => scripts[dependency]).ToArray()
                    });
                }
                catch (FirebirdSqlScriptParseException exception)
                {
                    ReportError(entry.File.Name, T("SqlScriptParseError", exception.Line, exception.Message), editor);
                    return;
                }
                catch (Exception exception)
                {
                    ReportError(entry.File.Name, exception, editor: editor);
                    return;
                }
            }

            if (_sqlQueueClosed || editor.IsClosing || editor.FinishingTransaction || !_sqlEditors.Contains(editor) ||
                _pendingConnectionChanges.Contains(profile.Id) || !_sessionManager.GetActiveSessions().Contains(session))
                return;
            if (editor.ManualTransactions != manual)
            {
                ReportError(T("ExecuteScriptBatch"), T("ScriptBatchModeChanged"), editor);
                return;
            }

            if (!TryQueueSql(editor, plan.Select(entry => scripts[entry]).ToArray()))
                return;
            SelectSqlOutputTab(editor, showMessages: true);
        }
        catch (Exception exception)
        {
            ReportError(T("ExecuteScriptBatch"), exception, editor: editor);
            return;
        }
        finally { _openingSqlScript = false; }
        await StartSqlQueueAsync(editor);
    }

    private static IReadOnlyList<SqlScriptCommand> BindScriptCommands(
        IReadOnlyList<FirebirdSqlScriptStatement> statements, IReadOnlyDictionary<string, object?>? parameterValues) =>
        statements.Select(statement =>
        {
            var names = FindScriptParameterNames(statement);
            return new SqlScriptCommand(names.Count > 0 ? FirebirdSqlParameterParser.NormalizePlaceholders(statement.Sql) : statement.Sql,
                statement.Line, names.Count > 0 ? names.ToDictionary(name => name, name => parameterValues![name],
                    StringComparer.OrdinalIgnoreCase) : null, statement.Control);
        }).ToArray();
}
