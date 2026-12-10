using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using FirebirdStudio.Application.Sql;
using FirebirdStudio.Desktop.Services;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private readonly SqlLibraryStore _sqlLibrary = new();
    private bool _sqlLibraryOpen;

    private CompletionWindow? _slashCompletionWindow;
    private bool _loadingSlashCompletion;

    private async void OnSlashCompletionTextEntered(object? sender, TextInputEventArgs args)
    {
        if (sender is not TextArea area || args.Text is not { Length: > 0 } text)
            return;
        if (text != "/")
        {
            if (_slashCompletionWindow is not null && !text.All(SqlCompletionCatalog.IsSlashKeywordCharacter))
                _slashCompletionWindow.Close();
            return;
        }
        var editor = GetActiveSqlEditorTab().Editor;
        if (ReferenceEquals(editor.TextArea, area))
            await TryShowSlashCompletionAsync(editor);
    }

    private async Task<bool> TryShowSlashCompletionAsync(TextEditor editor)
    {
        var slash = SqlCompletionCatalog.FindSlashCommand(editor.Document.Text, editor.CaretOffset);
        if (slash < 0)
            return false;
        if (_loadingSlashCompletion || _slashCompletionWindow is not null)
            return true;

        _completionWindow?.Close();
        _loadingSlashCompletion = true;
        try
        {
            var entries = await _sqlLibrary.LoadAsync();
            var caret = editor.CaretOffset;
            if (_sqlQueueClosed || !editor.TextArea.IsFocused || !ReferenceEquals(editor, GetActiveSqlEditorTab().Editor) ||
                SqlCompletionCatalog.FindSlashCommand(editor.Document.Text, caret) != slash)
                return true;

            var window = new CompletionWindow(editor.TextArea) { StartOffset = slash + 1, CloseWhenCaretAtBeginning = false };
            window.CompletionList.IsFiltering = true;
            _slashCompletionWindow = _completionWindow = window;
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_completionWindow, window))
                    _completionWindow = null;
                if (ReferenceEquals(_slashCompletionWindow, window))
                    _slashCompletionWindow = null;
            };
            foreach (var entry in entries.Concat(SqlLibraryWindow.GetBuiltInSnippets()).OrderBy(entry => entry.Keyword, StringComparer.OrdinalIgnoreCase))
                window.CompletionList.CompletionData.Add(new SlashCompletionData(this, entry));

            window.Show();
            window.CompletionList.SelectItem(editor.Document.GetText(slash + 1, caret - slash - 1));
        }
        catch (Exception error)
        {
            ReportError(T("SqlLibrary"), error);
        }
        finally
        {
            _loadingSlashCompletion = false;
        }
        return true;
    }

    private sealed class SlashCompletionData(MainWindow owner, SqlLibraryEntry entry) : ICompletionData
    {
        public IImage? Image => null;
        public string Text => entry.Keyword!;
        public object Content => $"/{Text}  ·  {entry.Name}";
        public object Description => T(entry.Kind == SqlLibraryKind.Bookmark ? "SqlBookmarkOpen" : "SqlSnippetInsert") +
            Environment.NewLine + (entry.Sql.Length > 1200 ? entry.Sql[..1200] + "…" : entry.Sql);
        public double Priority => 0;

        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        {
            var caret = textArea.Caret.Offset;
            var slash = SqlCompletionCatalog.FindSlashCommand(textArea.Document.Text, caret);
            if (slash < 0 || slash + 1 != completionSegment.Offset ||
                !Text.StartsWith(textArea.Document.GetText(slash + 1, caret - slash - 1), StringComparison.OrdinalIgnoreCase))
                return;

            var end = caret;
            while (end < textArea.Document.TextLength &&
                   SqlCompletionCatalog.IsSlashKeywordCharacter(textArea.Document.GetCharAt(end)))
                end++;

            if (entry.Kind == SqlLibraryKind.Snippet)
            {
                textArea.Document.Replace(slash, end - slash, entry.Sql);
                textArea.Caret.Offset = slash + entry.Sql.Length;
            }
            else
            {
                textArea.Document.Remove(slash, end - slash);
                owner.CreateSqlEditorTab(entry.Name, entry.Sql, entry.IsScript);
            }
        }
    }

    private void InitializeSqlLibraryActions()
    {
        this.FindControl<MenuItem>("OpenSqlBookmarksMenuItem")!.Click += async (_, _) => await ShowSqlLibraryAsync(SqlLibraryKind.Bookmark);
        this.FindControl<MenuItem>("OpenSqlSnippetsMenuItem")!.Click += async (_, _) => await ShowSqlLibraryAsync(SqlLibraryKind.Snippet);
        this.FindControl<MenuItem>("SaveSqlBookmarkMenuItem")!.Click += async (_, _) => await SaveEditorSqlAsync(SqlLibraryKind.Bookmark);
        this.FindControl<MenuItem>("SaveSqlSnippetMenuItem")!.Click += async (_, _) => await SaveEditorSqlAsync(SqlLibraryKind.Snippet);
    }

    private async Task ShowSqlLibraryAsync(SqlLibraryKind kind)
    {
        await RunSqlLibraryActionAsync(async () =>
        {
            var editor = GetActiveSqlEditorTab();
            var entries = await _sqlLibrary.LoadAsync();
            var entry = await new SqlLibraryWindow(_sqlLibrary, kind, entries).ShowDialog<SqlLibraryEntry?>(this);
            if (entry is null || _sqlQueueClosed || editor.IsClosing)
                return;

            if (kind == SqlLibraryKind.Bookmark)
                CreateSqlEditorTab(entry.Name, entry.Sql, entry.IsScript);
            else
            {
                var input = editor.Editor;
                var offset = input.SelectionLength > 0 ? input.SelectionStart : input.CaretOffset;
                input.Document.Replace(offset, input.SelectionLength, entry.Sql);
                input.Select(offset + entry.Sql.Length, 0);
                input.CaretOffset = offset + entry.Sql.Length;
                input.Focus();
            }
        });
    }

    private async Task SaveEditorSqlAsync(SqlLibraryKind kind)
    {
        await RunSqlLibraryActionAsync(async () =>
        {
            var editor = GetActiveSqlEditorTab();
            var hasSelection = editor.Editor.SelectionLength > 0;
            var sql = hasSelection ? editor.Editor.SelectedText : editor.Editor.Document.Text;
            var name = kind == SqlLibraryKind.Bookmark && !string.IsNullOrWhiteSpace(sql) ? editor.Tab.Header?.ToString() : null;
            var isScript = kind == SqlLibraryKind.Bookmark && !hasSelection && editor.IsScript;
            var entry = await SqlLibraryWindow.EditEntryAsync(this, kind, sql,
                item => _sqlLibrary.SaveAsync(item with { IsScript = isScript }), suggestedName: name);
            if (entry is not null)
                _statusText.Text = T(kind == SqlLibraryKind.Bookmark ? "SqlBookmarkSaved" : "SqlSnippetSaved");
        });
    }

    private async Task RunSqlLibraryActionAsync(Func<Task> action)
    {
        if (_sqlLibraryOpen || _sqlQueueClosed)
            return;
        _sqlLibraryOpen = true;
        try
        {
            await action();
        }
        catch (Exception error)
        {
            ReportError(T("SqlLibrary"), error);
        }
        finally
        {
            _sqlLibraryOpen = false;
        }
    }
}
