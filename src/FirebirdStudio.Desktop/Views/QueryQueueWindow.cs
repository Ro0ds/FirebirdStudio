using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed class QueryQueueWindow : Window
{
    internal sealed record Row(string Sql, string Profile, string Status, bool CanStop, Action Stop);
    internal sealed record Group(string Title, IReadOnlyList<Row> Entries, Action Stop);

    private readonly StackPanel _groups = new() { Spacing = 12 };
    private readonly Button _stopAll;

    public QueryQueueWindow(Action stopAll)
    {
        Title = T("SqlQueue");
        Width = 690;
        Height = 450;
        MinWidth = 440;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _stopAll = ActionButton(T("StopAllQueues"), stopAll);
        var close = ActionButton(T("Close"), Close);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { _stopAll, close } };
        var scroll = new ScrollViewer { Content = _groups, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(buttons, 1);
        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            RowSpacing = 12,
            Margin = new Thickness(16),
            Children = { scroll, buttons }
        };
    }

    public void ShowGroups(IReadOnlyList<Group> groups)
    {
        _groups.Children.Clear();
        _stopAll.IsEnabled = groups.Count > 0;
        if (groups.Count == 0)
        {
            _groups.Children.Add(new TextBlock { Text = T("EmptyQueryQueue"), Classes = { "secondary" } });
            return;
        }

        foreach (var group in groups)
        {
            var heading = new TextBlock { Text = group.Title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            var stopTab = ActionButton(T("StopTabQueue"), group.Stop);
            Grid.SetColumn(stopTab, 1);
            var section = new StackPanel
            {
                Spacing = 6,
                Children = { new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { heading, stopTab } } }
            };
            foreach (var entry in group.Entries)
            {
                var status = new TextBlock { Text = $"{entry.Status} · {entry.Profile}", Classes = { "secondary" },
                    TextTrimming = TextTrimming.CharacterEllipsis };
                var sql = new TextBlock { Text = entry.Sql, TextTrimming = TextTrimming.CharacterEllipsis };
                ToolTip.SetTip(sql, entry.Sql);
                var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { status, sql } };
                var cancel = ActionButton(T("Cancel"), entry.Stop);
                cancel.IsEnabled = entry.CanStop;
                Grid.SetColumn(cancel, 1);
                section.Children.Add(new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    ColumnSpacing = 10,
                    Children = { labels, cancel }
                });
            }
            _groups.Children.Add(section);
        }
    }

    private static Button ActionButton(string label, Action action)
    {
        var button = new Button { Content = label, Classes = { "action", "compact" } };
        button.Click += (_, _) => action();
        return button;
    }
}
