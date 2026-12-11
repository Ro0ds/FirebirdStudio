using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using FirebirdStudio.Application.Connections;
using static FirebirdStudio.Desktop.Services.StudioText;

namespace FirebirdStudio.Desktop.Views;

internal sealed class ExperimentalResultsGrid : Grid
{
    private readonly Surface _surface;
    private readonly ScrollBar _horizontal = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollBar _vertical = new() { Orientation = Orientation.Vertical };

    public ExperimentalResultsGrid(string accessibleName, bool sortable)
    {
        _surface = new Surface(accessibleName, sortable);
        RowDefinitions = new RowDefinitions("*,Auto");
        ColumnDefinitions = new ColumnDefinitions("*,Auto");
        _surface.Horizontal = _horizontal;
        _surface.Vertical = _vertical;
        _horizontal.ValueChanged += (_, _) => _surface.ViewChanged();
        _vertical.ValueChanged += (_, _) => _surface.ViewChanged();
        _surface.SelectionChanged += () => SelectionChanged?.Invoke();
        _surface.CopyRequested += row => CopyRequested?.Invoke(row);

        SetColumn(_vertical, 1);
        SetRow(_horizontal, 1);
        Children.Add(_surface);
        Children.Add(_vertical);
        Children.Add(_horizontal);
    }

    public ContextMenu RowMenu => _surface.ContextMenu!;
    public event Action? SelectionChanged;
    public event Action<IReadOnlyList<string>>? CopyRequested;

    public int RowCount => _surface.RowCount;
    public int SelectedIndex => _surface.Selection;
    public IReadOnlyList<int>? DisplayedRowOrder => _surface.DisplayedRowOrder;
    public void NavigateToRow(int row) => _surface.Select(row);
    public void CopySelectedRow() => _surface.Copy();
    public void ShowRows(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows,
        IReadOnlyList<IReadOnlyList<IComparable?>>? sortValues = null, bool selectFirst = false,
        IReadOnlyDictionary<(int Row, int Column), BlobCell>? blobs = null) =>
        _surface.Load(columns, rows, sortValues, selectFirst, blobs);
    public void Clear() => ShowRows([], []);

    private sealed class Surface : Control
    {
        private const double DefaultWidth = 160;
        private const double HeaderHeight = 31;
        private const double RowHeight = 25;
        private const int MaxLayouts = 512;
        private static readonly Typeface Font = Typeface.Default;
        private IBrush _textBrush = Brushes.Black;
        private readonly Dictionary<(string Text, double Width), TextLayout> _layouts = new();
        private readonly bool _sortable;
        private IReadOnlyList<string> _columns = [];
        private IReadOnlyList<IReadOnlyList<string>> _rows = [];
        private IReadOnlyList<IReadOnlyList<IComparable?>>? _sortValues;
        private IReadOnlyDictionary<(int Row, int Column), BlobCell>? _blobs;
        private double[] _widths = [];
        private double[] _starts = [0];
        private int[]? _order;
        private int _sortColumn = -1;
        private bool _descending;
        private int _resizeColumn = -1;
        private double _resizeStart;
        private double _resizeWidth;

        public ScrollBar Horizontal { get; set; } = null!;
        public ScrollBar Vertical { get; set; } = null!;
        public int Selection { get; private set; } = -1;
        public int RowCount => _rows.Count;
        public IReadOnlyList<int>? DisplayedRowOrder => _order;
        public event Action? SelectionChanged;

        public Surface(string accessibleName, bool sortable)
        {
            _sortable = sortable;
            Focusable = true;
            AutomationProperties.SetName(this, accessibleName);
            ActualThemeVariantChanged += (_, _) =>
            {
                ClearLayouts();
                InvalidateVisual();
            };
            ClipToBounds = true;
            ToolTip.SetShowDelay(this, 500);
            var copy = new MenuItem { Header = T("CopyRow") };
            copy.Click += (_, _) => Copy();
            ContextMenu = new ContextMenu { Items = { copy } };
            ContextMenu.Opening += (_, _) => copy.IsEnabled = Selection >= 0;
        }

        public void Load(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows,
            IReadOnlyList<IReadOnlyList<IComparable?>>? sortValues, bool selectFirst,
            IReadOnlyDictionary<(int Row, int Column), BlobCell>? blobs)
        {
            _blobs = blobs;
            var sameColumns = _columns.SequenceEqual(columns);
            _columns = columns;
            _rows = rows;
            _sortValues = sortValues;
            ToolTip.SetIsOpen(this, false);
            ToolTip.SetTip(this, null);
            if (!sameColumns)
            {
                _widths = Enumerable.Repeat(DefaultWidth, columns.Count).ToArray();
                RebuildStarts();
                Horizontal.Value = 0;
            }
            _order = null;
            _sortColumn = -1;
            ClearLayouts();
            Vertical.Value = 0;
            UpdateScrollbars();
            Select(selectFirst && RowCount > 0 ? 0 : -1);
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            var surface = FindBrush("StudioSurfaceBrush", Brushes.White);
            context.DrawRectangle(surface, null, new Rect(Bounds.Size));
            if (_widths.Length == 0)
                return;

            var textBrush = FindBrush("StudioTextBrush", Brushes.Black);
            if (!ReferenceEquals(_textBrush, textBrush))
            {
                ClearLayouts();
                _textBrush = textBrush;
            }

            var divider = new Pen(FindBrush("StudioDividerBrush", Brushes.Gray));
            var selection = FindBrush("StudioListSelectionBrush", Brushes.LightBlue);
            var xOffset = Horizontal.Value;
            var yOffset = Vertical.Value;
            var firstColumn = ColumnAt(0);
            var lastColumn = ColumnAt(Math.Max(0, Bounds.Width - 1));
            var firstRow = Math.Clamp((int)(yOffset / RowHeight), 0, RowCount);
            var lastRow = Math.Min(RowCount, (int)Math.Ceiling((yOffset + BodyHeight) / RowHeight));
            var bodyClip = new Rect(0, HeaderHeight, Bounds.Width, BodyHeight);
            using (context.PushClip(bodyClip))
            {
                for (var row = firstRow; row < lastRow; row++)
                {
                    var y = HeaderHeight + row * RowHeight - yOffset;
                    if (row == Selection)
                        context.DrawRectangle(selection, null, new Rect(0, y, Bounds.Width, RowHeight));
                    context.DrawLine(divider, new Point(0, y + RowHeight - 1), new Point(Bounds.Width, y + RowHeight - 1));
                    for (var column = firstColumn; column <= lastColumn; column++)
                        DrawText(context, BlobAt(row, column) is null ? ValueAt(row, column) : BlobViewer.Marker,
                            _starts[column] - xOffset, y, _widths[column], RowHeight);
                }
            }

            context.DrawRectangle(surface, null, new Rect(0, 0, Bounds.Width, HeaderHeight));
            context.DrawLine(divider, new Point(0, HeaderHeight - 1), new Point(Bounds.Width, HeaderHeight - 1));
            for (var column = firstColumn; column <= lastColumn; column++)
            {
                var x = _starts[column] - xOffset;
                var title = _columns[column];
                if (column == _sortColumn)
                    title += _descending ? " ↓" : " ↑";
                DrawText(context, title, x, 0, _widths[column], HeaderHeight);
                context.DrawLine(divider, new Point(x + _widths[column] - 1, 0), new Point(x + _widths[column] - 1, HeaderHeight));
            }
        }

        private IBrush FindBrush(string key, IBrush fallback) =>
            this.TryFindResource(key, ActualThemeVariant, out var resource) && resource is IBrush brush ? brush : fallback;

        private void DrawText(DrawingContext context, string text, double x, double y, double width, double height)
        {
            if (text.Length == 0)
                return;
            var available = Math.Max(1, width - 12);
            var key = (text, available);
            if (!_layouts.TryGetValue(key, out var layout))
            {
                if (_layouts.Count >= MaxLayouts)
                    ClearLayouts();
                layout = new TextLayout(text, Font, 13, _textBrush,
                    textTrimming: TextTrimming.CharacterEllipsis, maxWidth: available, maxLines: 1);
                _layouts.Add(key, layout);
            }
            layout.Draw(context, new Point(x + 6, y + Math.Max(0, (height - layout.Height) / 2)));
        }

        private void ClearLayouts()
        {
            foreach (var layout in _layouts.Values)
                layout.Dispose();
            _layouts.Clear();
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            UpdateScrollbars(finalSize);
            return base.ArrangeOverride(finalSize);
        }
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            ClearLayouts();
            base.OnDetachedFromVisualTree(e);
        }
        public void ViewChanged()
        {
            ToolTip.SetIsOpen(this, false);
            InvalidateVisual();
        }
        private double BodyHeight => Math.Max(0, Bounds.Height - HeaderHeight);
        private void UpdateScrollbars(Size? size = null)
        {
            var viewport = size ?? Bounds.Size;
            Horizontal.ViewportSize = viewport.Width;
            Horizontal.Maximum = Math.Max(0, _starts[^1] - viewport.Width);
            Horizontal.SmallChange = 40;
            Horizontal.LargeChange = viewport.Width;
            Vertical.ViewportSize = Math.Max(0, viewport.Height - HeaderHeight);
            Vertical.Maximum = Math.Max(0, RowCount * RowHeight - Vertical.ViewportSize);
            Vertical.SmallChange = RowHeight;
            Vertical.LargeChange = Vertical.ViewportSize;
        }
        private void RebuildStarts()
        {
            _starts = new double[_widths.Length + 1];
            for (var index = 0; index < _widths.Length; index++)
                _starts[index + 1] = _starts[index] + _widths[index];
        }
        public void ResizeColumn(int column, double width)
        {
            _widths[column] = Math.Clamp(width, 32, 2000);
            RebuildStarts();
            UpdateScrollbars();
            ViewChanged();
        }
        public int ColumnAt(double x)
        {
            var result = Array.BinarySearch(_starts, x + Horizontal.Value);
            return Math.Clamp(result < 0 ? ~result - 1 : result, 0, Math.Max(0, _widths.Length - 1));
        }
        private int RowAt(double y) => y < HeaderHeight ? -1 : (int)((y - HeaderHeight + Vertical.Value) / RowHeight);
        public string ValueAt(int row, int column) => _rows[_order?[row] ?? row][column];
        private BlobCell? BlobAt(int row, int column) => _blobs?.GetValueOrDefault((_order?[row] ?? row, column));

        public void Sort(int column)
        {
            if (!_sortable)
                return;
            var selected = Selection >= 0 ? _order?[Selection] ?? Selection : -1;
            _descending = _sortColumn == column && !_descending;
            _sortColumn = column;
            IComparable? KeyAt(int index) => _sortValues is { } keys ? keys[index][column] : _rows[index][column];
            var comparer = QueryResultsView.SortValueComparer;
            var indices = Enumerable.Range(0, RowCount);
            _order = (_descending ? indices.OrderByDescending(KeyAt, comparer) : indices.OrderBy(KeyAt, comparer)).ToArray();
            Select(Array.IndexOf(_order, selected));
        }
        public void Select(int row)
        {
            Selection = row < 0 || row >= RowCount ? -1 : row;
            if (Selection >= 0)
            {
                var top = Selection * RowHeight;
                if (top < Vertical.Value)
                    Vertical.Value = top;
                else if (top + RowHeight > Vertical.Value + BodyHeight)
                    Vertical.Value = Math.Max(0, top + RowHeight - BodyHeight);
            }
            SelectionChanged?.Invoke();
            InvalidateVisual();
        }

        public bool Move(Key key)
        {
            if (RowCount == 0)
                return false;
            var page = Math.Max(1, (int)(BodyHeight / RowHeight));
            var next = key switch
            {
                Key.Up => Selection - 1,
                Key.Down => Selection + 1,
                Key.Home => 0,
                Key.End => RowCount - 1,
                Key.PageUp => Selection - page,
                Key.PageDown => Selection + page,
                _ => int.MinValue
            };
            if (next == int.MinValue)
                return false;
            Select(Math.Clamp(next, 0, RowCount - 1));
            return true;
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (TextBox.CopyGesture?.Matches(e) == true)
            {
                e.Handled = true;
                Copy();
            }
            else
                e.Handled = Move(e.Key);
        }
        public event Action<IReadOnlyList<string>>? CopyRequested;

        public void Copy()
        {
            if (Selection >= 0)
                CopyRequested?.Invoke(_rows[_order?[Selection] ?? Selection]);
        }
        protected override async void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (_widths.Length == 0)
                return;
            var point = e.GetPosition(this);
            if (point.Y < HeaderHeight && point.X + Horizontal.Value < _starts[^1] &&
                e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                var column = ColumnAt(point.X);
                var edge = Math.Abs(point.X + Horizontal.Value - _starts[column + 1]) < 5 ? column :
                    column > 0 && Math.Abs(point.X + Horizontal.Value - _starts[column]) < 5 ? column - 1 : -1;
                if (edge >= 0)
                {
                    _resizeColumn = edge;
                    _resizeStart = point.X;
                    _resizeWidth = _widths[edge];
                    e.Pointer.Capture(this);
                }
                else
                    Sort(column);
                e.Handled = true;
            }
            else if (RowAt(point.Y) is var row && row >= 0 && row < RowCount)
            {
                Focus();
                Select(row);
                if (e.ClickCount == 2 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
                    point.X + Horizontal.Value < _starts[^1] && BlobAt(row, ColumnAt(point.X)) is { } blob)
                {
                    e.Handled = true;
                    await BlobViewer.ShowAsync(this, blob);
                }
            }
            else if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
                Select(-1);
        }
        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_widths.Length == 0)
                return;
            var point = e.GetPosition(this);
            if (_resizeColumn >= 0)
            {
                ResizeColumn(_resizeColumn, _resizeWidth + point.X - _resizeStart);
                return;
            }
            var row = RowAt(point.Y);
            var withinColumns = point.X + Horizontal.Value < _starts[^1];
            var column = withinColumns ? ColumnAt(point.X) : -1;
            var isBlob = column >= 0 && row >= 0 && row < RowCount && BlobAt(row, column) is not null;
            Cursor = isBlob ? BlobViewer.OpenCursor : null;
            var tip = isBlob ? T("OpenBlobHint") :
                withinColumns && row >= 0 && row < RowCount ? ValueAt(row, column) : null;
            if (!Equals(tip, ToolTip.GetTip(this)))
            {
                ToolTip.SetIsOpen(this, false);
                ToolTip.SetTip(this, tip);
            }
        }
        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_resizeColumn < 0)
                return;
            _resizeColumn = -1;
            e.Pointer.Capture(null);
        }
        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            _resizeColumn = -1;
            base.OnPointerCaptureLost(e);
        }
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y))
                Horizontal.Value -= (e.Delta.X != 0 ? e.Delta.X : e.Delta.Y) * 120;
            else
                Vertical.Value -= e.Delta.Y * RowHeight * 3;
            e.Handled = true;
        }
    }
}
