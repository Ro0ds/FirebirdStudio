using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using FirebirdStudio.Application.Sql;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed class GridFilterDialog : Window
{
    private readonly IReadOnlyList<string> _columns;
    private readonly StackPanel _rules = new() { Spacing = 6 };
    private readonly ComboBox _match = new();
    private readonly Button _apply = new() { Classes = { "action", "accent" } };
    private readonly List<RuleEditor> _editors = [];

    private GridFilterDialog(IReadOnlyList<string> columns, GridFilter filter, string scope)
    {
        _columns = columns;
        Title = T("AdvancedGridFilter");
        Width = 690;
        Height = 360;
        MinWidth = 565;
        MinHeight = 275;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _match.ItemsSource = new[] { T("GridFilterMatchAll"), T("GridFilterMatchAny") };
        _match.SelectedIndex = filter.MatchAny ? 1 : 0;
        AutomationProperties.SetName(_match, T("GridFilterRuleMatch"));
        var add = new Button { Classes = { "action" }, Content = T("GridFilterAddRule") };
        add.Click += (_, _) => AddRule();
        var reset = new Button { Classes = { "action" }, Content = T("GridFilterRemoveRules") };
        reset.Click += (_, _) => Close(new GridFilter(filter.Search, []));
        var cancel = new Button { Classes = { "action" }, IsCancel = true, Content = T("Cancel") };
        cancel.Click += (_, _) => Close();
        _apply.Content = T("GridFilterApply");
        _apply.Click += (_, _) =>
        {
            if (_apply.IsEnabled)
                Close(new GridFilter(filter.Search, _editors.Select(editor => editor.Read()).ToArray(), _match.SelectedIndex == 1));
        };

        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(16), RowSpacing = 12 };
        var header = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = scope, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _match, add } }
            }
        };
        var scroll = new ScrollViewer { Content = _rules };
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { reset, cancel, _apply }
        };
        Grid.SetRow(scroll, 1);
        Grid.SetRow(footer, 2);
        body.Children.AddRange([header, scroll, footer]);
        Content = body;

        foreach (var rule in filter.Rules)
            AddRule(rule);
        if (_editors.Count == 0)
            AddRule();
    }

    public static Task<GridFilter?> ShowAsync(Window owner, IReadOnlyList<string> columns, GridFilter filter, string scope) =>
        new GridFilterDialog(columns, filter, scope).ShowDialog<GridFilter?>(owner);

    private void AddRule(GridFilterRule? rule = null)
    {
        var editor = new RuleEditor(_columns, rule);
        _editors.Add(editor);
        _rules.Children.Add(editor);
        editor.Changed += UpdateApply;
        editor.Remove += () =>
        {
            _editors.Remove(editor);
            _rules.Children.Remove(editor);
            UpdateApply();
        };
        UpdateApply();
    }

    private void UpdateApply() => _apply.IsEnabled = _editors.All(editor => editor.IsValid);

    private sealed class RuleEditor : Grid
    {
        private static readonly GridFilterOperator[] Operators = Enum.GetValues<GridFilterOperator>();
        private readonly ComboBox _column = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly ComboBox _operator = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly TextBox _value = new() { Watermark = T("GridFilterValue"), MaxLength = 512 };

        public RuleEditor(IReadOnlyList<string> columns, GridFilterRule? rule)
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,Auto");
            ColumnSpacing = 8;
            _column.ItemsSource = columns;
            _column.SelectedIndex = rule?.ColumnIndex ?? 0;
            _operator.ItemsSource = Operators.Select(OperatorLabel).ToArray();
            _operator.SelectedIndex = rule is null ? 0 : Array.IndexOf(Operators, rule.Operator);
            _value.Text = rule?.Value;
            AutomationProperties.SetName(_column, T("Field"));
            AutomationProperties.SetName(_operator, T("GridFilterOperator"));
            AutomationProperties.SetName(_value, T("GridFilterValue"));
            var remove = new Button { Classes = { "action" }, Content = T("Delete") };
            remove.Click += (_, _) => Remove?.Invoke();
            SetColumn(_operator, 1);
            SetColumn(_value, 2);
            SetColumn(remove, 3);
            Children.AddRange([_column, _operator, _value, remove]);
            _column.SelectionChanged += (_, _) => Changed?.Invoke();
            _operator.SelectionChanged += (_, _) => UpdateValue();
            _value.TextChanged += (_, _) => Changed?.Invoke();
            UpdateValue();
        }

        private static string OperatorLabel(GridFilterOperator op) => T(op switch
        {
            GridFilterOperator.Contains => "GridFilterOpContains",
            GridFilterOperator.StartsWith => "GridFilterOpStartsWith",
            GridFilterOperator.Equal => "GridFilterOpEqual",
            GridFilterOperator.NotEqual => "GridFilterOpNotEqual",
            GridFilterOperator.Greater => "GridFilterOpGreater",
            GridFilterOperator.GreaterOrEqual => "GridFilterOpGreaterOrEqual",
            GridFilterOperator.Less => "GridFilterOpLess",
            GridFilterOperator.LessOrEqual => "GridFilterOpLessOrEqual",
            GridFilterOperator.IsNull => "GridFilterOpIsNull",
            GridFilterOperator.IsNotNull => "GridFilterOpIsNotNull",
            _ => throw new ArgumentOutOfRangeException(nameof(op))
        });

        public event Action? Changed;
        public event Action? Remove;

        private GridFilterOperator Operator => Operators[Math.Max(0, _operator.SelectedIndex)];
        private bool NeedsValue => Operator is not (GridFilterOperator.IsNull or GridFilterOperator.IsNotNull);
        public bool IsValid => _column.SelectedIndex >= 0 && (!NeedsValue || !string.IsNullOrEmpty(_value.Text) ||
            Operator is GridFilterOperator.Equal or GridFilterOperator.NotEqual);

        public GridFilterRule Read() => new(_column.SelectedIndex, (string)_column.SelectedItem!, Operator, _value.Text ?? string.Empty);

        private void UpdateValue()
        {
            _value.IsEnabled = NeedsValue;
            Changed?.Invoke();
        }
    }
}
