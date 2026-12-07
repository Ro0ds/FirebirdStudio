using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class ScriptBatchWindow : Window
{
    internal sealed class Entry(IStorageFile file)
    {
        public IStorageFile File { get; } = file;
        public HashSet<Entry> Prerequisites { get; } = [];
    }

    private readonly Entry[] _entries;

    public ScriptBatchWindow(IReadOnlyList<IStorageFile> files)
    {
        InitializeComponent();
        _entries = files.Select(file => new Entry(file)).ToArray();
        for (var position = 0; position < _entries.Length; position++)
            OrderList.Items.Add(CreateFileLabel(_entries[position], position));

        OrderList.SelectionChanged += (_, _) => RefreshSelection();
        MoveUpButton.Click += (_, _) => Move(-1);
        MoveDownButton.Click += (_, _) => Move(1);
        CancelButton.Click += (_, _) => Close();
        RunButton.Click += (_, _) =>
        {
            if (ValidateOrder())
                Close(_entries);
        };
        OrderList.SelectedIndex = 0;
        RefreshSelection();
        ValidateOrder();
    }

    private void Move(int direction)
    {
        var selected = OrderList.SelectedIndex;
        var target = selected + direction;
        if (selected < 0 || target < 0 || target >= _entries.Length)
            return;
        (_entries[selected], _entries[target]) = (_entries[target], _entries[selected]);
        UpdateFileLabel((TextBlock)OrderList.Items[selected]!, _entries[selected], selected);
        UpdateFileLabel((TextBlock)OrderList.Items[target]!, _entries[target], target);
        OrderList.SelectedIndex = target;
        OrderList.ScrollIntoView(target);
        ValidateOrder();
    }

    private void RefreshSelection()
    {
        var selectedIndex = OrderList.SelectedIndex;
        DependencyList.Children.Clear();
        MoveUpButton.IsEnabled = selectedIndex > 0;
        MoveDownButton.IsEnabled = selectedIndex >= 0 && selectedIndex < _entries.Length - 1;
        if (selectedIndex < 0)
            return;

        var selected = _entries[selectedIndex];
        DependencyHeading.Text = T("ScriptBatchPrerequisites", selected.File.Name);
        ToolTip.SetTip(DependencyHeading, selected.File.Path.LocalPath);
        DependencyHint.Text = T("ScriptBatchDependencyHint");
        for (var position = 0; position < _entries.Length; position++)
        {
            var candidate = _entries[position];
            var eligible = position < selectedIndex;
            var isRequired = selected.Prerequisites.Contains(candidate);
            if (!eligible && !isRequired)
                continue;

            var label = CreateFileLabel(candidate, position);
            var check = new CheckBox { Content = label, IsChecked = isRequired };
            ToolTip.SetTip(check, candidate.File.Path.LocalPath);
            check.Click += (_, _) =>
            {
                if (check.IsChecked == true)
                    selected.Prerequisites.Add(candidate);
                else
                    selected.Prerequisites.Remove(candidate);
                if (!eligible)
                    RefreshSelection();
                ValidateOrder();
            };
            DependencyList.Children.Add(check);
        }

        if (DependencyList.Children.Count == 0)
            DependencyHint.Text = T("ScriptBatchNoEarlierFiles");
    }

    private static TextBlock CreateFileLabel(Entry entry, int position)
    {
        var label = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        UpdateFileLabel(label, entry, position);
        return label;
    }

    private static void UpdateFileLabel(TextBlock label, Entry entry, int position)
    {
        label.Text = $"{position + 1}. {entry.File.Name}";
        ToolTip.SetTip(label, entry.File.Path.LocalPath);
    }

    private bool ValidateOrder()
    {
        string? error = null;
        var preceding = new HashSet<Entry>();
        foreach (var entry in _entries)
        {
            if (entry.Prerequisites.FirstOrDefault(dependency => !preceding.Contains(dependency)) is { } invalid)
            {
                error = T("ScriptBatchInvalidOrder", invalid.File.Name, entry.File.Name);
                break;
            }
            preceding.Add(entry);
        }
        ValidationMessage.Text = error;
        RunButton.IsEnabled = error is null && _entries.Length > 0;
        return RunButton.IsEnabled;
    }
}
