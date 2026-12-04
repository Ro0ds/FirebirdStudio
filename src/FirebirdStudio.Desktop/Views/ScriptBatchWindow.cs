using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed class ScriptBatchWindow : Window
{
    internal sealed class Entry(IStorageFile file)
    {
        public IStorageFile File { get; } = file;
        public HashSet<Entry> Prerequisites { get; } = [];
        public override string ToString() => File.Name;
    }

    private readonly ObservableCollection<Entry> _entries;
    private readonly ListBox _order = new();
    private readonly StackPanel _dependencies = new() { Spacing = 4 };
    private readonly TextBlock _validation = new() { TextWrapping = TextWrapping.Wrap, Classes = { "error" } };
    private readonly Button _up = new() { Content = T("ScriptBatchMoveUp") };
    private readonly Button _down = new() { Content = T("ScriptBatchMoveDown") };

    public ScriptBatchWindow(IReadOnlyList<IStorageFile> files)
    {
        Title = T("ExecuteScriptBatch");
        Width = 660;
        Height = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _entries = new(files.Select(file => new Entry(file)));
        _order.ItemsSource = _entries;
        _order.SelectionChanged += (_, _) => RefreshSelection();
        _up.Click += (_, _) => Move(-1);
        _down.Click += (_, _) => Move(1);
        var cancel = new Button { Content = T("Cancel"), IsCancel = true };
        var run = new Button { Content = T("Execute"), IsDefault = true };
        cancel.Click += (_, _) => Close();
        run.Click += (_, _) => Confirm();

        var orderPanel = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 6 };
        orderPanel.Children.Add(new TextBlock { Text = T("ScriptBatchOrder") });
        Grid.SetRow(_order, 1);
        orderPanel.Children.Add(_order);
        var reorder = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _up, _down } };
        Grid.SetRow(reorder, 2);
        orderPanel.Children.Add(reorder);
        var layout = new Grid { Margin = new Thickness(16), RowDefinitions = new("Auto,*,Auto,Auto"), RowSpacing = 10 };
        layout.Children.Add(new TextBlock { Text = T("ScriptBatchHint"), TextWrapping = TextWrapping.Wrap });
        var columns = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 14 };
        Grid.SetRow(columns, 1);
        columns.Children.Add(orderPanel);
        var dependencyScroll = new ScrollViewer { Content = _dependencies };
        Grid.SetColumn(dependencyScroll, 1);
        columns.Children.Add(dependencyScroll);
        layout.Children.Add(columns);
        Grid.SetRow(_validation, 2);
        layout.Children.Add(_validation);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, run }
        };
        Grid.SetRow(actions, 3);
        layout.Children.Add(actions);
        Content = layout;
        _order.SelectedIndex = 0;
    }

    private void Move(int direction)
    {
        var selected = _order.SelectedIndex;
        var target = selected + direction;
        if (selected < 0 || target < 0 || target >= _entries.Count)
            return;
        _entries.Move(selected, target);
        _order.SelectedIndex = target;
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        _validation.Text = null;
        _dependencies.Children.Clear();
        _up.IsEnabled = _order.SelectedIndex > 0;
        _down.IsEnabled = _order.SelectedIndex >= 0 && _order.SelectedIndex < _entries.Count - 1;
        if (_order.SelectedItem is not Entry selected)
            return;
        _dependencies.Children.Add(new TextBlock
        {
            Text = T("ScriptBatchPrerequisites", selected.File.Name), TextWrapping = TextWrapping.Wrap
        });
        foreach (var candidate in _entries.Where(item => item != selected))
        {
            var check = new CheckBox { Content = candidate.File.Name, IsChecked = selected.Prerequisites.Contains(candidate) };
            check.Click += (_, _) =>
            {
                if (check.IsChecked == true)
                    selected.Prerequisites.Add(candidate);
                else
                    selected.Prerequisites.Remove(candidate);
                _validation.Text = null;
            };
            _dependencies.Children.Add(check);
        }
    }

    private void Confirm()
    {
        var preceding = new HashSet<Entry>();
        foreach (var entry in _entries)
        {
            if (entry.Prerequisites.FirstOrDefault(dependency => !preceding.Contains(dependency)) is { } invalid)
            {
                _validation.Text = T("ScriptBatchInvalidOrder", invalid.File.Name, entry.File.Name);
                return;
            }
            preceding.Add(entry);
        }
        Close(_entries.ToArray());
    }
}
