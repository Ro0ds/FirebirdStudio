using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.VisualTree;
using FirebirdStudio.Desktop.Services;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class SqlLibraryWindow : Window
{
    private readonly SqlLibraryStore _store;
    private readonly SqlLibraryKind _kind;
    private readonly SqlLibraryEntry[] _builtIns;
    private IReadOnlyList<SqlLibraryEntry> _entries;
    private bool _busy;

    public SqlLibraryWindow(SqlLibraryStore store, SqlLibraryKind kind, IReadOnlyList<SqlLibraryEntry> entries)
    {
        _store = store;
        _kind = kind;
        _entries = entries;
        _builtIns = kind == SqlLibraryKind.Bookmark ? [] : GetBuiltInSnippets();

        InitializeComponent();
        Title = T(kind == SqlLibraryKind.Bookmark ? "SqlBookmarks" : "SqlSnippets");
        UseButton.Content = T(kind == SqlLibraryKind.Bookmark ? "SqlBookmarkOpen" : "SqlSnippetInsert");
        SearchBox.TextChanged += (_, _) => Refresh();
        EntriesBox.SelectionChanged += (_, _) => UpdateSelection();
        NewButton.Click += async (_, _) => await ChangeAsync(null);
        EditButton.Click += async (_, _) => await ChangeAsync(Selected);
        DeleteButton.Click += async (_, _) =>
        {
            if (Selected is { BuiltIn: false } entry &&
                await MainWindow.ConfirmConnectionActionAsync(this, T("Delete"), T("SqlLibraryConfirmDelete", entry.Name), T("Delete")))
                await UpdateAsync(() => _store.DeleteAsync(entry.Id));
        };
        UseButton.Click += (_, _) => UseSelected();
        EntriesBox.DoubleTapped += (_, args) =>
        {
            if (args.Source is Control source &&
                source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
                UseSelected();
        };
        CloseButton.Click += (_, _) => Close();
        Closing += (_, args) => args.Cancel = _busy;
        Refresh();
    }

    internal static SqlLibraryEntry[] GetBuiltInSnippets() =>
        [
            new(Guid.Empty, SqlLibraryKind.Snippet, T("SqlSnippetCurrentTimestamp"), "SELECT CURRENT_TIMESTAMP FROM RDB$DATABASE;") { Keyword = SqlLibraryStore.BuiltInKeywords[0] },
            new(Guid.Empty, SqlLibraryKind.Snippet, T("SqlSnippetUserTables"), """
                SELECT TRIM(RDB$RELATION_NAME) AS TABLE_NAME
                FROM RDB$RELATIONS
                WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0
                  AND RDB$VIEW_BLR IS NULL
                ORDER BY RDB$RELATION_NAME;
                """) { Keyword = SqlLibraryStore.BuiltInKeywords[1] },
            new(Guid.Empty, SqlLibraryKind.Snippet, T("SqlSnippetTableColumns"), """
                SELECT TRIM(RDB$FIELD_NAME) AS COLUMN_NAME
                FROM RDB$RELATION_FIELDS
                WHERE RDB$RELATION_NAME = :TABLE_NAME
                ORDER BY RDB$FIELD_POSITION;
                """) { Keyword = SqlLibraryStore.BuiltInKeywords[2] }
        ];

    private SqlLibraryEntry? Selected => EntriesBox.SelectedItem as SqlLibraryEntry;

    private void Refresh(SqlLibraryEntry? select = null)
    {
        select ??= Selected;
        var search = SearchBox.Text?.Trim() ?? string.Empty;
        var items = _entries.Where(entry => entry.Kind == _kind).Concat(_builtIns)
            .Where(entry => entry.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                entry.Sql.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                entry.Keyword?.Contains(search.TrimStart('/'), StringComparison.OrdinalIgnoreCase) == true)
            .OrderBy(entry => entry.BuiltIn).ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        EntriesBox.ItemsSource = items;
        EntriesBox.SelectedItem = items.Contains(select) ? select : items.FirstOrDefault();
        EmptyText.IsVisible = items.Length == 0;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        PreviewBox.Text = Selected?.Sql;
        EditButton.IsEnabled = DeleteButton.IsEnabled = !_busy && Selected is { BuiltIn: false };
        UseButton.IsEnabled = !_busy && Selected is not null;
        NewButton.IsEnabled = CloseButton.IsEnabled = !_busy;
    }

    private async Task ChangeAsync(SqlLibraryEntry? entry)
    {
        if (entry?.BuiltIn == true)
            return;
        var edited = await EditEntryAsync(this, _kind, entry?.Sql ?? string.Empty, _store.SaveAsync, entry);
        if (edited is not null)
            await UpdateAsync(selected: edited);
    }

    private async Task UpdateAsync(Func<Task>? change = null, SqlLibraryEntry? selected = null)
    {
        if (_busy)
            return;
        _busy = true;
        StatusText.IsVisible = false;
        UpdateSelection();
        try
        {
            if (change is not null)
                await change();
            _entries = await _store.LoadAsync();
            if (selected is not null)
                SearchBox.Text = string.Empty;
            Refresh(selected);
        }
        catch (Exception error)
        {
            StatusText.Text = error.Message;
            StatusText.IsVisible = true;
        }
        finally
        {
            _busy = false;
            UpdateSelection();
        }
    }

    private void UseSelected()
    {
        if (!_busy && Selected is { } entry)
            Close(entry);
    }

    internal static Task<SqlLibraryEntry?> EditEntryAsync(Window owner, SqlLibraryKind kind, string initialSql,
        Func<SqlLibraryEntry, Task> saveEntry, SqlLibraryEntry? existing = null, string? suggestedName = null)
    {
        var name = new TextBox { Text = existing?.Name ?? suggestedName, MaxLength = 120 };
        var keyword = new TextBox { Text = existing?.Keyword, MaxLength = 60 };
        AutomationProperties.SetName(keyword, T("SqlLibraryKeyword"));
        var sql = new TextBox
        {
            Text = initialSql, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.NoWrap
        };
        sql.FontFamily = Avalonia.Media.FontFamily.Parse("monospace");
        ScrollViewer.SetHorizontalScrollBarVisibility(sql, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        AutomationProperties.SetName(sql, T("SqlLibrarySql"));
        AutomationProperties.SetName(name, T("SqlLibraryName"));
        var cancel = new Button { Content = T("Cancel"), IsCancel = true, Classes = { "action" } };
        var save = new Button { Content = T("Save"), Classes = { "action", "accent" } };
        var header = new StackPanel { Spacing = 6, Children =
            {
                new TextBlock { Text = T("SqlLibraryName") }, name,
                new TextBlock { Text = T("SqlLibraryKeyword") }, keyword,
                new TextBlock { Text = T("SqlLibraryKeywordHint"), Classes = { "secondary" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap }
            } };
        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, save }
        };
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"), RowSpacing = 8, Margin = new Thickness(18) };
        var sqlLabel = new TextBlock { Text = T("SqlLibrarySql") };
        Grid.SetRow(sqlLabel, 1);
        Grid.SetRow(sql, 2);
        var status = new TextBlock { IsVisible = false, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "error" } };
        Grid.SetRow(status, 3);
        Grid.SetRow(actions, 4);
        content.Children.AddRange([header, sqlLabel, sql, status, actions]);
        var dialog = new Window
        {
            Title = T(existing is not null ? "Edit" : kind == SqlLibraryKind.Bookmark ? "SqlBookmarkSave" : "SqlSnippetSave"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 620, Height = 500, MinWidth = 420, MinHeight = 410, Content = content
        };
        var saving = false;
        void Validate() => save.IsEnabled = !saving && !string.IsNullOrWhiteSpace(name.Text) && !string.IsNullOrWhiteSpace(sql.Text);
        void UpdateSuggestedKeyword() => keyword.Watermark = "/" + SqlLibraryStore.SuggestKeyword(name.Text ?? string.Empty);
        name.TextChanged += (_, _) => { UpdateSuggestedKeyword(); Validate(); };
        UpdateSuggestedKeyword();
        sql.TextChanged += (_, _) => Validate();
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closing += (_, args) => args.Cancel = saving;
        save.Click += async (_, _) =>
        {
            if (!save.IsEnabled || name.Text is not { } title || sql.Text is not { } text)
                return;
            var entry = new SqlLibraryEntry(existing?.Id ?? Guid.NewGuid(), kind, title.Trim(), text)
                {
                    IsScript = existing?.IsScript == true,
                    Keyword = string.IsNullOrWhiteSpace(keyword.Text)
                        ? SqlLibraryStore.SuggestKeyword(title) : keyword.Text.Trim().TrimStart('/').ToLowerInvariant()
                };
            saving = true;
            cancel.IsEnabled = false;
            name.IsReadOnly = keyword.IsReadOnly = sql.IsReadOnly = true;
            status.IsVisible = false;
            Validate();
            try
            {
                await saveEntry(entry);
            }
            catch (Exception error)
            {
                status.Text = error.Message;
                status.IsVisible = true;
                return;
            }
            finally
            {
                saving = false;
                cancel.IsEnabled = true;
                name.IsReadOnly = keyword.IsReadOnly = sql.IsReadOnly = false;
                Validate();
            }
            dialog.Close(entry);
        };
        dialog.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        Validate();
        return dialog.ShowDialog<SqlLibraryEntry?>(owner);
    }
}
