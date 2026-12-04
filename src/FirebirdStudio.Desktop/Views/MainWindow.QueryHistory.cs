using FirebirdStudio.Desktop.Services;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

public sealed partial class MainWindow
{
    private readonly SemaphoreSlim _historyChanges = new(1, 1);
    private bool _showAllQueryHistory;

    private void SetQueryHistoryScope(bool allTabs)
    {
        if (_showAllQueryHistory == allTabs)
            return;
        _showAllQueryHistory = allTabs;
        _dockedQueryHistory.SetScope(allTabs);
        _tabbedQueryHistory.SetScope(allTabs);
        RefreshQueryHistory();
    }

    private void RefreshQueryHistory()
    {
        var editorId = _displayedSqlEditor.HistoryId;
        var entries = (_showAllQueryHistory ? _queryHistory : _queryHistory.Where(entry => entry.EditorId == editorId)).ToArray();
        _dockedQueryHistory.BindEntries(entries);
        _tabbedQueryHistory.BindEntries(entries);
    }

    private async Task AppendQueryHistoryAsync(SqlEditorState editor, QueryHistoryEntry entry)
    {
        await _historyChanges.WaitAsync();
        try
        {
            _queryHistory.Insert(0, entry);
            while (_queryHistory.Count > 250)
                _queryHistory.RemoveAt(_queryHistory.Count - 1);
            RefreshQueryHistory();
            await _queryHistoryStore.SaveAsync(_queryHistory.ToArray());
        }
        catch (Exception exception)
        {
            ReportError(T("SavingHistory"), exception, editor: editor);
        }
        finally { _historyChanges.Release(); }
    }
}
