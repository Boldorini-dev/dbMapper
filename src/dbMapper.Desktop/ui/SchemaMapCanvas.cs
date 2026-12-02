using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using dbMapper.Data;

namespace dbMapper.UI;

public sealed class SchemaMapCanvas : FrameworkElement
{
    public const double NodeWidth = 320.0;
    public const double HeaderHeight = 34.0;
    public const double ColumnsTopPad = 6.0;
    public const double ColumnsBottomPad = 8.0;
    public const double RowHeight = 23.0;
    private const double LodColumnThreshold = 0.45;

    public sealed class NodeModel
    {
        public TableInfo Table { get; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width => NodeWidth;
        public double Height { get; }
        public Dictionary<string, double> ColumnYOffsets { get; } = new(StringComparer.OrdinalIgnoreCase);

        public NodeModel(TableInfo table, double x, double y)
        {
            Table = table;
            X = x;
            Y = y;
            int rows = Math.Max(table.Columns.Count, 1);
            Height = HeaderHeight + ColumnsTopPad + rows * RowHeight + ColumnsBottomPad;
            for (int i = 0; i < table.Columns.Count; i++)
            {
                ColumnYOffsets[table.Columns[i].Name] = HeaderHeight + ColumnsTopPad + i * RowHeight + RowHeight / 2.0;
            }
        }

        public Rect Bounds => new(X, Y, Width, Height);
    }

    private sealed class EdgeModel
    {
        public NodeModel From { get; }
        public string FromColumn { get; }
        public NodeModel To { get; }
        public string ToColumn { get; }

        public EdgeModel(NodeModel from, string fromColumn, NodeModel to, string toColumn)
        {
            From = from;
            FromColumn = fromColumn;
            To = to;
            ToColumn = toColumn;
        }
    }

    // Frozen brushes & pens for max OnRender speed
    private static readonly Brush BgBrush = Freeze(new SolidColorBrush(Color.FromRgb(11, 18, 32)));
    private static readonly Brush CardBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(17, 24, 39)));
    private static readonly Brush CardHeaderBrush = Freeze(new SolidColorBrush(Color.FromRgb(37, 99, 235)));
    private static readonly Brush CardHeaderSelectedBrush = Freeze(new SolidColorBrush(Color.FromRgb(16, 185, 129)));
    private static readonly Brush RowAltBrush = Freeze(new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)));
    private static readonly Brush RowSelectedBrush = Freeze(new SolidColorBrush(Color.FromArgb(75, 16, 185, 129)));
    private static readonly Brush TextWhiteBrush = Freeze(new SolidColorBrush(Colors.White));
    private static readonly Brush TextPkBrush = Freeze(new SolidColorBrush(Color.FromRgb(253, 224, 71)));
    private static readonly Brush TextFkBrush = Freeze(new SolidColorBrush(Color.FromRgb(147, 197, 253)));
    private static readonly Brush TextNormalBrush = Freeze(new SolidColorBrush(Color.FromRgb(229, 231, 235)));
    private static readonly Brush TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(156, 163, 175)));
    private static readonly Brush EdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(96, 165, 250)));
    private static readonly Brush EdgeHighlightBrush = Freeze(new SolidColorBrush(Color.FromRgb(251, 191, 36)));
    private static readonly Brush TooltipBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(235, 15, 23, 42)));

    private static readonly Pen CardBorderPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(55, 65, 81)), 1.2));
    private static readonly Pen CardBorderSearchPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(59, 130, 246)), 2.0));
    private static readonly Pen CardBorderSelectedPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(16, 185, 129)), 2.0));
    private static readonly Pen EdgePen = Freeze(new Pen(EdgeBrush, 1.8));
    private static readonly Pen EdgeHighlightPen = Freeze(new Pen(EdgeHighlightBrush, 3.0));
    private static readonly Pen TooltipBorderPen = Freeze(new Pen(EdgeHighlightBrush, 1.0));

    private static readonly Typeface HeaderTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface ColTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface TooltipTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);

    private readonly List<NodeModel> _nodes = new();
    private readonly Dictionary<string, NodeModel> _nodeByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Point> _savedPositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EdgeModel> _edges = new();
    private readonly Dictionary<string, HashSet<string>> _selectedColumns = new(StringComparer.OrdinalIgnoreCase);

    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private string _searchTerm = string.Empty;

    private NodeModel? _draggingNode;
    private Point _dragStartScreen;
    private Point _dragStartNodePos;
    private bool _dragMoved;

    private bool _isPanning;
    private Point _panStartScreen;
    private double _panStartX;
    private double _panStartY;
    private bool _spacePressed;

    private EdgeModel? _hoveredEdge;
    private Point _lastMouseScreen;

    public event Action<double>? ZoomChanged;
    public event Action? QuerySelectionChanged;
    public event Action<TableInfo>? TableDoubleClicked;

    public double ZoomLevel => _zoom;
    public int EdgeCount => _edges.Count;

    public SchemaMapCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze)
            freezable.Freeze();
        return freezable;
    }

    public void SetSpacePressed(bool pressed)
    {
        _spacePressed = pressed;
        if (!_isPanning)
            Cursor = pressed ? Cursors.SizeAll : Cursors.Arrow;
    }

    public void SetSearchTerm(string term)
    {
        _searchTerm = term?.Trim() ?? string.Empty;
        InvalidateVisual();
    }

    public void ClearAll()
    {
        _nodes.Clear();
        _nodeByName.Clear();
        _savedPositions.Clear();
        _edges.Clear();
        _selectedColumns.Clear();
        _hoveredEdge = null;
        QuerySelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public void ClearQuerySelection()
    {
        _selectedColumns.Clear();
        QuerySelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public Dictionary<string, HashSet<string>> GetSelectedColumnsCopy()
    {
        var copy = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _selectedColumns)
            copy[kv.Key] = new HashSet<string>(kv.Value, StringComparer.OrdinalIgnoreCase);
        return copy;
    }

    public int GetSelectedColumnCount() => _selectedColumns.Values.Sum(s => s.Count);
    public int GetSelectedTableCount() => _selectedColumns.Count;

    public IReadOnlyDictionary<string, NodeModel> GetNodes() => _nodeByName;

    public void SetTables(List<TableInfo> tables, bool resetPositions = false)
    {
        if (resetPositions)
            _savedPositions.Clear();

        _nodes.Clear();
        _nodeByName.Clear();
        _edges.Clear();
        _hoveredEdge = null;

        if (tables.Count == 0)
        {
            InvalidateVisual();
            return;
        }

        int cols = Math.Clamp((int)Math.Ceiling(Math.Sqrt(tables.Count)), 2, 8);
        double[] colHeights = Enumerable.Repeat(40.0, cols).ToArray();
        double colSpacing = NodeWidth + 86.0;
        double rowGap = 42.0;

        // Precompute incoming FK counts in O(N)
        var incomingCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tables)
        {
            foreach (var fk in t.ForeignKeys)
            {
                incomingCounts.TryGetValue(fk.ReferencedTable, out int c);
                incomingCounts[fk.ReferencedTable] = c + 1;
            }
        }

        var ordered = tables
            .OrderByDescending(t => t.ForeignKeys.Count + (incomingCounts.TryGetValue(t.Name, out int inc) ? inc : 0))
            .ThenBy(t => t.Name)
            .ToList();

        foreach (var table in ordered)
        {
            int bestCol = 0;
            for (int i = 1; i < cols; i++)
            {
                if (colHeights[i] < colHeights[bestCol])
                    bestCol = i;
            }

            double x = 40.0 + bestCol * colSpacing;
            double y = colHeights[bestCol];

            if (_savedPositions.TryGetValue(table.Name, out var saved))
            {
                x = saved.X;
                y = saved.Y;
            }

            var node = new NodeModel(table, x, y);
            _nodes.Add(node);
            _nodeByName[table.Name] = node;
            _savedPositions[table.Name] = new Point(x, y);
            colHeights[bestCol] = y + node.Height + rowGap;
        }

        foreach (var node in _nodes)
        {
            foreach (var fk in node.Table.ForeignKeys)
            {
                if (_nodeByName.TryGetValue(fk.ReferencedTable, out var target))
                {
                    _edges.Add(new EdgeModel(node, fk.ColumnName, target, fk.ReferencedColumn));
                }
            }
        }

        // Remove selections for tables no longer present
        var stale = _selectedColumns.Keys.Where(k => !_nodeByName.ContainsKey(k)).ToList();
        foreach (var s in stale)
            _selectedColumns.Remove(s);

        QuerySelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public void ZoomIn() => ZoomAtPoint(1.2, new Point(ActualWidth / 2.0, ActualHeight / 2.0));
    public void ZoomOut() => ZoomAtPoint(1.0 / 1.2, new Point(ActualWidth / 2.0, ActualHeight / 2.0));

    public void ResetView()
    {
        _zoom = 1.0;
        _panX = 0;
        _panY = 0;
        ZoomChanged?.Invoke(_zoom);
        InvalidateVisual();
    }

    public void FitToView()
    {
        if (_nodes.Count == 0 || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (var n in _nodes)
        {
            minX = Math.Min(minX, n.X);
            minY = Math.Min(minY, n.Y);
            maxX = Math.Max(maxX, n.X + n.Width);
            maxY = Math.Max(maxY, n.Y + n.Height);
        }

        double contentW = Math.Max(100, maxX - minX);
        double contentH = Math.Max(100, maxY - minY);
        double pad = 44.0;

        double sx = (ActualWidth - pad * 2) / contentW;
        double sy = (ActualHeight - pad * 2) / contentH;
        _zoom = Math.Clamp(Math.Min(sx, sy), 0.15, 1.2);
        _panX = (ActualWidth - contentW * _zoom) / 2.0 - minX * _zoom;
        _panY = (ActualHeight - contentH * _zoom) / 2.0 - minY * _zoom;

        ZoomChanged?.Invoke(_zoom);
        InvalidateVisual();
    }

    private Point ScreenToWorld(Point screen) => new((screen.X - _panX) / _zoom, (screen.Y - _panY) / _zoom);

    private void ZoomAtPoint(double factor, Point screenPt)
    {
        double oldZoom = _zoom;
        double newZoom = Math.Clamp(oldZoom * factor, 0.15, 3.0);
        if (Math.Abs(newZoom - oldZoom) < 0.0001)
            return;

        double wx = (screenPt.X - _panX) / oldZoom;
        double wy = (screenPt.Y - _panY) / oldZoom;

        _zoom = newZoom;
        _panX = screenPt.X - wx * _zoom;
        _panY = screenPt.Y - wy * _zoom;

        ZoomChanged?.Invoke(_zoom);
        InvalidateVisual();
    }

    // ==================== RENDERING (ONRENDER + CULLING + LOD) ====================

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        // Background
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, ActualWidth, ActualHeight));

        if (_nodes.Count == 0)
            return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Visible world rect for culling
        double invZoom = 1.0 / _zoom;
        var visibleWorld = new Rect(
            -_panX * invZoom - 60,
            -_panY * invZoom - 60,
            ActualWidth * invZoom + 120,
            ActualHeight * invZoom + 120);

        dc.PushTransform(new TranslateTransform(_panX, _panY));
        dc.PushTransform(new ScaleTransform(_zoom, _zoom));

        // 1. Draw visible connectors first (underneath cards)
        foreach (var edge in _edges)
        {
            if (edge == _hoveredEdge)
                continue; // Draw hovered edge on top
            DrawEdge(dc, edge, visibleWorld, isHighlighted: false);
        }

        // 2. Draw visible table cards
        bool drawColumns = _zoom >= LodColumnThreshold;
        bool hasSearch = !string.IsNullOrWhiteSpace(_searchTerm);

        foreach (var node in _nodes)
        {
            if (!node.Bounds.IntersectsWith(visibleWorld))
                continue;

            bool isSearchMatch = !hasSearch
                || node.Table.Name.Contains(_searchTerm, StringComparison.OrdinalIgnoreCase)
                || node.Table.Columns.Any(c => c.Name.Contains(_searchTerm, StringComparison.OrdinalIgnoreCase));

            if (hasSearch && !isSearchMatch)
                dc.PushOpacity(0.22);

            DrawNode(dc, node, drawColumns, hasSearch && isSearchMatch, dpi);

            if (hasSearch && !isSearchMatch)
                dc.Pop();
        }

        // 3. Draw hovered edge on top so it's crystal clear
        if (_hoveredEdge != null)
        {
            DrawEdge(dc, _hoveredEdge, visibleWorld, isHighlighted: true);
        }

        dc.Pop(); // Scale
        dc.Pop(); // Translate

        // 4. Draw tooltip in screen space if hovering an edge
        if (_hoveredEdge != null)
        {
            string tip = $"{_hoveredEdge.From.Table.Name}.{_hoveredEdge.FromColumn}  →  {_hoveredEdge.To.Table.Name}.{_hoveredEdge.ToColumn}";
            var ft = new FormattedText(tip, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, TooltipTypeface, 12, TextWhiteBrush, dpi);
            double tx = Math.Min(_lastMouseScreen.X + 14, ActualWidth - ft.Width - 20);
            double ty = Math.Max(8, _lastMouseScreen.Y - 30);
            var tipRect = new Rect(tx, ty, ft.Width + 16, ft.Height + 10);
            dc.DrawRoundedRectangle(TooltipBgBrush, TooltipBorderPen, tipRect, 5, 5);
            dc.DrawText(ft, new Point(tx + 8, ty + 5));
        }
    }

    private void DrawNode(DrawingContext dc, NodeModel node, bool drawColumns, bool isSearchHighlight, double dpi)
    {
        bool hasSelectedCols = _selectedColumns.TryGetValue(node.Table.Name, out var selCols) && selCols.Count > 0;
        Pen borderPen = hasSelectedCols ? CardBorderSelectedPen
            : isSearchHighlight ? CardBorderSearchPen
            : CardBorderPen;

        // Card body
        dc.DrawRoundedRectangle(CardBgBrush, borderPen, node.Bounds, 7, 7);

        // Header
        var headerRect = new Rect(node.X, node.Y, node.Width, HeaderHeight);
        dc.DrawRoundedRectangle(hasSelectedCols ? CardHeaderSelectedBrush : CardHeaderBrush, null, headerRect, 7, 7);
        // Square off bottom corners of header
        dc.DrawRectangle(hasSelectedCols ? CardHeaderSelectedBrush : CardHeaderBrush, null, new Rect(node.X, node.Y + HeaderHeight - 7, node.Width, 7));

        // Header title
        string title = hasSelectedCols ? $"{node.Table.Name} ({selCols!.Count})" : node.Table.Name;
        var titleFt = new FormattedText(title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, HeaderTypeface, 13, TextWhiteBrush, dpi)
        {
            MaxTextWidth = node.Width - 20,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        dc.DrawText(titleFt, new Point(node.X + 10, node.Y + (HeaderHeight - titleFt.Height) / 2.0));

        if (!drawColumns)
            return;

        // Columns
        if (node.Table.Columns.Count == 0)
        {
            var emptyFt = new FormattedText("(sem colunas)", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, ColTypeface, 11.5, TextMutedBrush, dpi);
            dc.DrawText(emptyFt, new Point(node.X + 10, node.Y + HeaderHeight + ColumnsTopPad + 4));
            return;
        }

        double y = node.Y + HeaderHeight + ColumnsTopPad;
        for (int i = 0; i < node.Table.Columns.Count; i++)
        {
            var col = node.Table.Columns[i];
            bool isColSelected = selCols != null && selCols.Contains(col.Name);

            if (isColSelected)
                dc.DrawRectangle(RowSelectedBrush, null, new Rect(node.X + 1, y, node.Width - 2, RowHeight));
            else if (i % 2 == 1)
                dc.DrawRectangle(RowAltBrush, null, new Rect(node.X + 1, y, node.Width - 2, RowHeight));

            string prefix = isColSelected ? "✓ "
                : col.IsPrimaryKey && col.IsForeignKey ? "[PK/FK] "
                : col.IsPrimaryKey ? "[PK] "
                : col.IsForeignKey ? "[FK] "
                : "  ";

            Brush colBrush = isColSelected ? TextWhiteBrush
                : col.IsPrimaryKey ? TextPkBrush
                : col.IsForeignKey ? TextFkBrush
                : TextNormalBrush;

            var nameFt = new FormattedText(prefix + col.Name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, ColTypeface, 11.5, colBrush, dpi)
            {
                MaxTextWidth = node.Width - 115,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            dc.DrawText(nameFt, new Point(node.X + 8, y + (RowHeight - nameFt.Height) / 2.0));

            var typeFt = new FormattedText(col.DataType, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, ColTypeface, 10.5, TextMutedBrush, dpi)
            {
                MaxTextWidth = 96,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            dc.DrawText(typeFt, new Point(node.X + node.Width - typeFt.Width - 8, y + (RowHeight - typeFt.Height) / 2.0));

            y += RowHeight;
        }
    }

    private static (Point Start, Point C1, Point C2, Point End, double Dir) ComputeEdgeGeometry(EdgeModel edge)
    {
        double fromY = edge.From.Y + (edge.From.ColumnYOffsets.TryGetValue(edge.FromColumn, out double fy) ? fy : edge.From.Height / 2.0);
        double toY = edge.To.Y + (edge.To.ColumnYOffsets.TryGetValue(edge.ToColumn, out double ty) ? ty : edge.To.Height / 2.0);

        if (ReferenceEquals(edge.From, edge.To))
        {
            var s = new Point(edge.From.X + edge.From.Width, fromY);
            var e = new Point(edge.To.X + edge.To.Width, toY);
            return (s, new Point(s.X + 55, s.Y), new Point(e.X + 55, e.Y), e, -1.0);
        }

        double fromCenter = edge.From.X + edge.From.Width / 2.0;
        double toCenter = edge.To.X + edge.To.Width / 2.0;

        Point start, end;
        double dir;
        if (fromCenter <= toCenter)
        {
            start = new Point(edge.From.X + edge.From.Width, fromY);
            end = new Point(edge.To.X, toY);
            dir = 1.0;
        }
        else
        {
            start = new Point(edge.From.X, fromY);
            end = new Point(edge.To.X + edge.To.Width, toY);
            dir = -1.0;
        }

        double dx = Math.Clamp(Math.Abs(end.X - start.X) * 0.45, 45.0, 170.0);
        return (start, new Point(start.X + dir * dx, start.Y), new Point(end.X - dir * dx, end.Y), end, dir);
    }

    private static void DrawEdge(DrawingContext dc, EdgeModel edge, Rect visibleWorld, bool isHighlighted)
    {
        var (start, c1, c2, end, dir) = ComputeEdgeGeometry(edge);

        double minX = Math.Min(Math.Min(start.X, end.X), Math.Min(c1.X, c2.X));
        double maxX = Math.Max(Math.Max(start.X, end.X), Math.Max(c1.X, c2.X));
        double minY = Math.Min(start.Y, end.Y) - 10;
        double maxY = Math.Max(start.Y, end.Y) + 10;
        if (!new Rect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY)).IntersectsWith(visibleWorld))
            return;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.BezierTo(c1, c2, end, true, false);
        }
        geo.Freeze();

        dc.DrawGeometry(null, isHighlighted ? EdgeHighlightPen : EdgePen, geo);

        var dotBrush = isHighlighted ? EdgeHighlightBrush : EdgeBrush;
        dc.DrawEllipse(dotBrush, null, start, 3.2, 3.2);

        // Arrowhead pointing into target column
        var arrowGeo = new StreamGeometry();
        using (var ctx = arrowGeo.Open())
        {
            ctx.BeginFigure(end, true, true);
            ctx.LineTo(new Point(end.X - dir * 9.0, end.Y - 4.2), true, false);
            ctx.LineTo(new Point(end.X - dir * 9.0, end.Y + 4.2), true, false);
        }
        arrowGeo.Freeze();
        dc.DrawGeometry(dotBrush, null, arrowGeo);
    }

    // ==================== HIT TESTING & MOUSE INTERACTION ====================

    private NodeModel? HitTestNode(Point worldPt)
    {
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            if (_nodes[i].Bounds.Contains(worldPt))
                return _nodes[i];
        }
        return null;
    }

    private EdgeModel? HitTestEdge(Point worldPt)
    {
        double thresholdSq = Math.Pow(8.0 / _zoom, 2);
        foreach (var edge in _edges)
        {
            var (start, c1, c2, end, _) = ComputeEdgeGeometry(edge);
            // Sample 10 points along cubic Bezier
            for (int i = 0; i <= 10; i++)
            {
                double t = i / 10.0;
                double u = 1.0 - t;
                double x = u * u * u * start.X + 3 * u * u * t * c1.X + 3 * u * t * t * c2.X + t * t * t * end.X;
                double y = u * u * u * start.Y + 3 * u * u * t * c1.Y + 3 * u * t * t * c2.Y + t * t * t * end.Y;
                double dx = worldPt.X - x;
                double dy = worldPt.Y - y;
                if (dx * dx + dy * dy <= thresholdSq)
                    return edge;
            }
        }
        return null;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        e.Handled = true;
        double factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
        ZoomAtPoint(factor, e.GetPosition(this));
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();

        Point screenPt = e.GetPosition(this);
        Point worldPt = ScreenToWorld(screenPt);

        if (e.ChangedButton is MouseButton.Middle or MouseButton.Right || (e.ChangedButton == MouseButton.Left && _spacePressed))
        {
            BeginPan(screenPt);
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.Left)
        {
            var hitNode = HitTestNode(worldPt);
            if (hitNode != null)
            {
                // Double-click on header opens Table Data Viewer
                if (e.ClickCount == 2 && worldPt.Y <= hitNode.Y + HeaderHeight)
                {
                    TableDoubleClicked?.Invoke(hitNode.Table);
                    e.Handled = true;
                    return;
                }

                // Bring to front
                _nodes.Remove(hitNode);
                _nodes.Add(hitNode);

                _draggingNode = hitNode;
                _dragStartScreen = screenPt;
                _dragStartNodePos = new Point(hitNode.X, hitNode.Y);
                _dragMoved = false;
                CaptureMouse();
                e.Handled = true;
            }
            else
            {
                BeginPan(screenPt);
                e.Handled = true;
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point screenPt = e.GetPosition(this);
        _lastMouseScreen = screenPt;

        if (_isPanning)
        {
            _panX = _panStartX + (screenPt.X - _panStartScreen.X);
            _panY = _panStartY + (screenPt.Y - _panStartScreen.Y);
            InvalidateVisual();
            return;
        }

        if (_draggingNode != null && e.LeftButton == MouseButtonState.Pressed)
        {
            double dxScreen = screenPt.X - _dragStartScreen.X;
            double dyScreen = screenPt.Y - _dragStartScreen.Y;
            if (!_dragMoved && (Math.Abs(dxScreen) > 4 || Math.Abs(dyScreen) > 4))
                _dragMoved = true;

            if (_dragMoved)
            {
                _draggingNode.X = _dragStartNodePos.X + dxScreen / _zoom;
                _draggingNode.Y = _dragStartNodePos.Y + dyScreen / _zoom;
                _savedPositions[_draggingNode.Table.Name] = new Point(_draggingNode.X, _draggingNode.Y);
                InvalidateVisual();
            }
            return;
        }

        // Edge hover detection
        Point worldPt = ScreenToWorld(screenPt);
        var hitNode = HitTestNode(worldPt);
        var newHover = hitNode == null ? HitTestEdge(worldPt) : null;
        if (!ReferenceEquals(newHover, _hoveredEdge))
        {
            _hoveredEdge = newHover;
            Cursor = _hoveredEdge != null ? Cursors.Hand : (_spacePressed ? Cursors.SizeAll : Cursors.Arrow);
            InvalidateVisual();
        }
        else if (_hoveredEdge != null)
        {
            InvalidateVisual(); // Update tooltip position
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);

        if (_isPanning)
        {
            EndPan();
            e.Handled = true;
            return;
        }

        if (_draggingNode != null)
        {
            var node = _draggingNode;
            bool wasClick = !_dragMoved;
            _draggingNode = null;
            ReleaseMouseCapture();

            if (wasClick)
            {
                HandleNodeClick(node, ScreenToWorld(e.GetPosition(this)));
            }
            e.Handled = true;
        }
    }

    private void HandleNodeClick(NodeModel node, Point worldPt)
    {
        double localY = worldPt.Y - node.Y;
        if (localY <= HeaderHeight)
        {
            // Toggle all columns of this table
            if (_selectedColumns.TryGetValue(node.Table.Name, out var existing) && existing.Count == node.Table.Columns.Count)
            {
                _selectedColumns.Remove(node.Table.Name);
            }
            else
            {
                _selectedColumns[node.Table.Name] = new HashSet<string>(
                    node.Table.Columns.Select(c => c.Name),
                    StringComparer.OrdinalIgnoreCase);
            }
        }
        else if (node.Table.Columns.Count > 0)
        {
            int colIdx = (int)((localY - HeaderHeight - ColumnsTopPad) / RowHeight);
            if (colIdx >= 0 && colIdx < node.Table.Columns.Count)
            {
                string colName = node.Table.Columns[colIdx].Name;
                if (!_selectedColumns.TryGetValue(node.Table.Name, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _selectedColumns[node.Table.Name] = set;
                }

                if (!set.Remove(colName))
                    set.Add(colName);

                if (set.Count == 0)
                    _selectedColumns.Remove(node.Table.Name);
            }
        }

        QuerySelectionChanged?.Invoke();
        InvalidateVisual();
    }

    private void BeginPan(Point screenPt)
    {
        _isPanning = true;
        _panStartScreen = screenPt;
        _panStartX = _panX;
        _panStartY = _panY;
        CaptureMouse();
        Cursor = Cursors.SizeAll;
    }

    private void EndPan()
    {
        if (_isPanning)
        {
            _isPanning = false;
            ReleaseMouseCapture();
            Cursor = _spacePressed ? Cursors.SizeAll : Cursors.Arrow;
        }
    }
}
