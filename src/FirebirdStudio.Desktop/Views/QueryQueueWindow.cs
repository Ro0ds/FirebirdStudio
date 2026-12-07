using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using System.Diagnostics;
using System.Globalization;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed partial class QueryQueueWindow : Window
{
    internal sealed record Row(object Key, string Sql, string Profile, bool Active, bool Cancelling, long StartTimestamp, Action Stop);
    internal sealed record Group(object Key, string Title, IReadOnlyList<Row> Entries, Action Stop);

    private IReadOnlyList<Group> _previousGroups = [];
    private readonly List<(long Start, TextBlock Label)> _elapsedLabels = [];
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };

    public QueryQueueWindow(Action stopAll)
    {
        InitializeComponent();
        StopAllButton.Click += (_, _) => stopAll();
        CloseButton.Click += (_, _) => Close();
        _timer.Tick += (_, _) => UpdateElapsedLabels();
        Opened += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    public void ShowGroups(IReadOnlyList<Group> groups)
    {
        var active = groups.Sum(group => group.Entries.Count(entry => entry.Active));
        var waiting = groups.Sum(group => group.Entries.Count(entry => !entry.Active));
        ActiveCount.Text = T("QueueActiveCount", active);
        WaitingCount.Text = T("QueueWaitingCount", waiting);
        EmptyState.IsVisible = groups.Count == 0;
        StopAllButton.IsEnabled = groups.Any(group => group.Entries.Any(entry => !entry.Cancelling));
        if (HasSameRows(groups))
            return;

        _previousGroups = groups;
        _elapsedLabels.Clear();
        GroupsPanel.Children.Clear();

        foreach (var group in groups)
        {
            var heading = new TextBlock { Text = group.Title, Classes = { "panel-title" },
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var stopTab = ActionButton(T("StopTabQueue"), group.Stop);
            stopTab.IsEnabled = group.Entries.Any(entry => !entry.Cancelling);
            var section = new StackPanel
            {
                Children = { new Border { Classes = { "queue-header" }, Child = WithAction(heading, stopTab) } }
            };
            foreach (var entry in group.Entries)
            {
                var status = new TextBlock
                {
                    Text = T(entry.Cancelling ? "QueueCancelling" : entry.Active ? "QueueRunning" : "QueuePending"),
                    Classes = { "secondary" }, FontWeight = FontWeight.SemiBold
                };
                status.Classes.Set(entry.Cancelling ? "information" : "success", entry.Active);
                var profile = new TextBlock { Text = entry.Profile, Classes = { "secondary" }, TextTrimming = TextTrimming.CharacterEllipsis };
                var subtitle = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 8, Children = { status, profile } };
                Grid.SetColumn(profile, 1);
                if (entry.Active)
                {
                    var elapsed = new TextBlock { Classes = { "secondary", "queue-sql" } };
                    ToolTip.SetTip(elapsed, T("QueueElapsedHint"));
                    Grid.SetColumn(elapsed, 2);
                    subtitle.Children.Add(elapsed);
                    _elapsedLabels.Add((entry.StartTimestamp, elapsed));
                }

                var text = new TextBlock { Text = entry.Sql, Classes = { "queue-sql" } };
                ToolTip.SetTip(text, entry.Sql);
                var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { subtitle, text } };
                var stop = ActionButton(T(entry.Active ? "Cancel" : "QueueRemoveItem"), entry.Stop);
                stop.IsEnabled = !entry.Cancelling;
                var row = new Border
                {
                    Classes = { "queue-row" }, BorderThickness = new Thickness(0, 1, 0, 0), Child = WithAction(labels, stop)
                };
                row.Classes.Set("active", entry.Active);
                section.Children.Add(row);
            }
            GroupsPanel.Children.Add(new Border { Classes = { "queue-group" }, ClipToBounds = true, Child = section });
        }
        UpdateElapsedLabels();
    }

    private bool HasSameRows(IReadOnlyList<Group> groups)
    {
        static (object Key, string Sql, string Profile, bool Active, bool Cancelling, long StartTimestamp) RowSnapshot(Row row) =>
            (row.Key, row.Sql, row.Profile, row.Active, row.Cancelling, row.StartTimestamp);
        return _previousGroups.Count == groups.Count && _previousGroups.Zip(groups).All(pair =>
            ReferenceEquals(pair.First.Key, pair.Second.Key) && pair.First.Title == pair.Second.Title &&
            pair.First.Entries.Select(RowSnapshot).SequenceEqual(pair.Second.Entries.Select(RowSnapshot)));
    }

    private void UpdateElapsedLabels()
    {
        foreach (var (start, label) in _elapsedLabels)
        {
            var elapsed = Stopwatch.GetElapsedTime(start);
            label.Text = TimeSpan.FromSeconds((long)elapsed.TotalSeconds).ToString("c", CultureInfo.InvariantCulture);
        }
    }

    private static Grid WithAction(Control content, Button action)
    {
        Grid.SetColumn(action, 1);
        return new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12, Children = { content, action } };
    }

    private static Button ActionButton(string label, Action action)
    {
        var button = new Button { Content = label, Classes = { "action", "compact" } };
        button.Click += (_, _) => action();
        return button;
    }
}
