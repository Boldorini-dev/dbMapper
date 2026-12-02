using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using dbMapper.Data;
using dbMapper.Services;

namespace dbMapper.UI;

public partial class MainWindow : Window
{
    private const double NodeWidth = 340.0;
    private const double HeaderHeight = 36.0;
    private const double ColumnsTopPadding = 6.0;
    private const double ColumnsBottomPadding = 8.0;
    private const double RowHeight = 24.0;

    private sealed record ExportConfig
    {
        public string? Provider { get; init; }
        public string? Host { get; init; }
        public int? Port { get; init; }
        public string? User { get; init; }
        public string? Database { get; init; }
        public string? SqlitePath { get; init; }
        public string? ExportType { get; init; }
        public string? ExportFormat { get; init; }
        public string? Folder { get; init; }
        public bool UsePgDump { get; init; }
        public string? PgDumpPath { get; init; }
    }

    private sealed class ConnectorVisual
    {
        public string FromTable { get; }
        public string FromColumn { get; }
        public string ToTable { get; }
        public string ToColumn { get; }
        public System.Windows.Shapes.Path CurvePath { get; }
        public Polygon ArrowHead { get; }
        public Ellipse StartDot { get; }
        public Ellipse EndDot { get; }

        public ConnectorVisual(
            string fromTable,
            string fromColumn,
            string toTable,
            string toColumn,
            System.Windows.Shapes.Path curvePath,
            Polygon arrowHead,
            Ellipse startDot,
            Ellipse endDot)
        {
            FromTable = fromTable;
            FromColumn = fromColumn;
            ToTable = toTable;
            ToColumn = toColumn;
            CurvePath = curvePath;
            ArrowHead = arrowHead;
            StartDot = startDot;
            EndDot = endDot;
        }
    }

    private readonly Dictionary<string, Border> _nodeBorders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Point> _nodePositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Table, string Column), double> _columnYOffsets = new();
    private readonly List<ConnectorVisual> _connectors = new();
    private readonly HashSet<string> _selectedTableNames = new(StringComparer.OrdinalIgnoreCase);

    private List<TableInfo> _allTables = new();
    private List<TableInfo> _lastTables = new();
    private string? _lastUmlCode;
    private string? _lastOutputFolder;

    private Border? _draggingNode;
    private Point _dragStartMouseWorld;
    private Point _dragStartNode;
    private int _topZIndex = 10;

    private bool _isPanning;
    private Point _panStartScreen;
    private double _panStartX;
    private double _panStartY;
    private bool _spacePressed;
    private bool _isUpdatingSelectAllState;
    private bool _isLoadingExportUi;

    private readonly ScaleTransform _zoomTransform = new(1.0, 1.0);
    private readonly TranslateTransform _panTransform = new(0.0, 0.0);
    private double _zoomLevel = 1.0;

    private static readonly SolidColorBrush DefaultConnectorBrush = new(Color.FromRgb(96, 165, 250));
    private static readonly SolidColorBrush HighlightConnectorBrush = new(Color.FromRgb(251, 191, 36));

    private static readonly string ExportSettingsFilePath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "dbMapper",
        "exportSettings.json");

    public MainWindow()
    {
        InitializeComponent();

        var group = new TransformGroup();
        group.Children.Add(_zoomTransform);
        group.Children.Add(_panTransform);
        DiagramWorld.RenderTransform = group;

        PreviewKeyDown += OnWindowPreviewKeyDown;
        PreviewKeyUp += OnWindowPreviewKeyUp;

        RefreshProviderBadge();
        LoadExportSettings();
    }

    private void RefreshProviderBadge()
    {
        var config = DatabaseConfig.LoadFromAppSettings(ResolveAppSettingsPath());
        ProviderBadgeText.Text = string.IsNullOrWhiteSpace(config.Database)
            ? config.Provider.ToDisplayName()
            : $"{config.Provider.ToDisplayName()} • {config.Database}";
    }

    private async void OnGenerateFromSettingsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy(true, "Lendo schema e desenhando mapa...");
            var config = DatabaseConfig.LoadFromAppSettings(ResolveAppSettingsPath());
            string connStr = config.BuildConnectionString();
            if (string.IsNullOrWhiteSpace(connStr))
            {
                StatusText.Text = "Configure a conexão antes de gerar o mapa.";
                StatusBadgeText.Text = "Config inválida";
                return;
            }

            RefreshProviderBadge();

            List<TableInfo> tables = await Task.Run(() =>
            {
                var reader = new DbSchemaReader(config.Provider, connStr);
                return reader.GetTables();
            });

            _allTables = tables;
            InitializeOrKeepSelection();
            RenderTableSelectionList();

            var selectedTables = BuildSelectedTables();
            var umlGen = new PlantUmlGenerator();
            var umlExporter = new UmlExporter();
            string umlCode = umlGen.Generate(selectedTables);

            string umlDir = System.IO.Path.Combine(AppContext.BaseDirectory, "uml");
            Directory.CreateDirectory(umlDir);
            string umlFile = System.IO.Path.Combine(umlDir, "esquema.puml");
            umlExporter.SaveToFile(umlCode, umlFile);

            _lastTables = selectedTables;
            _lastUmlCode = umlCode;
            _lastOutputFolder = umlDir;
            UmlOutputTextBox.Text = umlCode;

            RenderSchemaMap(selectedTables);
            FitToView();

            StatusText.Text = $"Mapa gerado ({config.Provider.ToDisplayName()}) com {selectedTables.Count} tabela(s) e {_connectors.Count} relacionamento(s).";
            StatusBadgeText.Text = "Sucesso";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Erro ao gerar mapa: " + ex.Message;
            StatusBadgeText.Text = "Erro";
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void RenderSchemaMap(List<TableInfo> tables)
    {
        NodeCanvas.Children.Clear();
        ConnectorCanvas.Children.Clear();
        _nodeBorders.Clear();
        _columnYOffsets.Clear();
        _connectors.Clear();

        if (tables.Count == 0)
            return;

        int cols = Math.Clamp((int)Math.Ceiling(Math.Sqrt(tables.Count)), 2, 6);
        double[] colHeights = Enumerable.Repeat(40.0, cols).ToArray();
        double colSpacing = NodeWidth + 90.0;
        double rowGap = 48.0;

        var ordered = tables
            .OrderByDescending(t => t.ForeignKeys.Count + tables.Count(x => x.ForeignKeys.Any(fk => string.Equals(fk.ReferencedTable, t.Name, StringComparison.OrdinalIgnoreCase))))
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

            if (_nodePositions.TryGetValue(table.Name, out var saved))
            {
                x = saved.X;
                y = saved.Y;
            }

            var border = CreateTableNode(table);
            NodeCanvas.Children.Add(border);
            Canvas.SetLeft(border, x);
            Canvas.SetTop(border, y);
            Panel.SetZIndex(border, 1);

            _nodeBorders[table.Name] = border;
            _nodePositions[table.Name] = new Point(x, y);

            colHeights[bestCol] = y + border.Height + rowGap;
        }

        // Create column-to-column connectors
        foreach (var table in tables)
        {
            foreach (var fk in table.ForeignKeys)
            {
                if (!_nodeBorders.ContainsKey(fk.ReferencedTable))
                    continue;

                var path = new System.Windows.Shapes.Path
                {
                    Stroke = DefaultConnectorBrush,
                    StrokeThickness = 2.0,
                    Fill = Brushes.Transparent,
                    StrokeLineJoin = PenLineJoin.Round,
                    Cursor = Cursors.Hand,
                    ToolTip = $"{table.Name}.{fk.ColumnName}  →  {fk.ReferencedTable}.{fk.ReferencedColumn}"
                };

                var arrow = new Polygon
                {
                    Fill = DefaultConnectorBrush,
                    IsHitTestVisible = false
                };

                var startDot = new Ellipse
                {
                    Width = 7,
                    Height = 7,
                    Fill = DefaultConnectorBrush,
                    IsHitTestVisible = false
                };

                var endDot = new Ellipse
                {
                    Width = 7,
                    Height = 7,
                    Fill = DefaultConnectorBrush,
                    IsHitTestVisible = false
                };

                var connector = new ConnectorVisual(
                    table.Name,
                    fk.ColumnName,
                    fk.ReferencedTable,
                    fk.ReferencedColumn,
                    path,
                    arrow,
                    startDot,
                    endDot);

                path.MouseEnter += (_, _) => HighlightConnector(connector, true);
                path.MouseLeave += (_, _) => HighlightConnector(connector, false);

                ConnectorCanvas.Children.Add(path);
                ConnectorCanvas.Children.Add(arrow);
                ConnectorCanvas.Children.Add(startDot);
                ConnectorCanvas.Children.Add(endDot);
                _connectors.Add(connector);
            }
        }

        UpdateAllConnectors();
    }

    private static void HighlightConnector(ConnectorVisual connector, bool highlight)
    {
        var brush = highlight ? HighlightConnectorBrush : DefaultConnectorBrush;
        connector.CurvePath.Stroke = brush;
        connector.CurvePath.StrokeThickness = highlight ? 3.2 : 2.0;
        connector.ArrowHead.Fill = brush;
        connector.StartDot.Fill = brush;
        connector.EndDot.Fill = brush;
        Panel.SetZIndex(connector.CurvePath, highlight ? 50 : 1);
        Panel.SetZIndex(connector.ArrowHead, highlight ? 51 : 2);
    }

    private Border CreateTableNode(TableInfo table)
    {
        int rowCount = Math.Max(table.Columns.Count, 1);
        double totalHeight = HeaderHeight + ColumnsTopPadding + rowCount * RowHeight + ColumnsBottomPadding;

        var border = new Border
        {
            Width = NodeWidth,
            Height = totalHeight,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(55, 65, 81)),
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(8),
            Tag = table.Name,
            Cursor = Cursors.Hand
        };

        var rootStack = new StackPanel();

        var header = new Border
        {
            Height = HeaderHeight,
            Background = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
            CornerRadius = new CornerRadius(7, 7, 0, 0),
            Padding = new Thickness(10, 0, 10, 0),
            Child = new TextBlock
            {
                Text = table.Name,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };
        rootStack.Children.Add(header);

        var colsStack = new StackPanel
        {
            Margin = new Thickness(0, ColumnsTopPadding, 0, ColumnsBottomPadding)
        };

        if (table.Columns.Count == 0)
        {
            colsStack.Children.Add(new TextBlock
            {
                Height = RowHeight,
                Text = "(sem colunas)",
                Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175)),
                FontStyle = FontStyles.Italic,
                Margin = new Thickness(10, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        else
        {
            for (int i = 0; i < table.Columns.Count; i++)
            {
                var col = table.Columns[i];
                double yCenter = HeaderHeight + ColumnsTopPadding + i * RowHeight + RowHeight / 2.0;
                _columnYOffsets[(table.Name.ToLowerInvariant(), col.Name.ToLowerInvariant())] = yCenter;

                var rowBorder = new Border
                {
                    Height = RowHeight,
                    Padding = new Thickness(10, 0, 10, 0),
                    Background = i % 2 == 1
                        ? new SolidColorBrush(Color.FromArgb(24, 255, 255, 255))
                        : Brushes.Transparent
                };

                string badge = col.IsPrimaryKey && col.IsForeignKey ? "[PK/FK] "
                    : col.IsPrimaryKey ? "[PK] "
                    : col.IsForeignKey ? "[FK] "
                    : string.Empty;

                var fg = col.IsPrimaryKey
                    ? new SolidColorBrush(Color.FromRgb(253, 224, 71))
                    : col.IsForeignKey
                        ? new SolidColorBrush(Color.FromRgb(147, 197, 253))
                        : new SolidColorBrush(Color.FromRgb(229, 231, 235));

                var rowGrid = new Grid();
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var nameText = new TextBlock
                {
                    Text = badge + col.Name,
                    Foreground = fg,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(nameText, 0);

                var typeText = new TextBlock
                {
                    Text = col.DataType,
                    Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175)),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(typeText, 1);

                rowGrid.Children.Add(nameText);
                rowGrid.Children.Add(typeText);
                rowBorder.Child = rowGrid;

                if (col.IsForeignKey)
                {
                    rowBorder.ToolTip = $"FK: {table.Name}.{col.Name} → {col.ReferencesTable}.{col.ReferencesColumn}";
                }

                colsStack.Children.Add(rowBorder);
            }
        }

        rootStack.Children.Add(colsStack);
        border.Child = rootStack;

        border.MouseLeftButtonDown += OnNodeMouseDown;
        border.MouseMove += OnNodeMouseMove;
        border.MouseLeftButtonUp += OnNodeMouseUp;

        return border;
    }

    private double GetColumnYOffset(string tableName, string columnName, Border nodeBorder)
    {
        if (_columnYOffsets.TryGetValue((tableName.ToLowerInvariant(), columnName.ToLowerInvariant()), out double offset))
            return offset;

        return nodeBorder.Height / 2.0;
    }

    private void UpdateAllConnectors()
    {
        foreach (var connector in _connectors)
            UpdateConnector(connector);
    }

    private void UpdateConnectorsForTable(string tableName)
    {
        foreach (var connector in _connectors)
        {
            if (string.Equals(connector.FromTable, tableName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(connector.ToTable, tableName, StringComparison.OrdinalIgnoreCase))
            {
                UpdateConnector(connector);
            }
        }
    }

    private void UpdateConnector(ConnectorVisual connector)
    {
        if (!_nodeBorders.TryGetValue(connector.FromTable, out var fromNode)
            || !_nodeBorders.TryGetValue(connector.ToTable, out var toNode))
        {
            return;
        }

        double fromLeft = Canvas.GetLeft(fromNode);
        double fromTop = Canvas.GetTop(fromNode);
        double toLeft = Canvas.GetLeft(toNode);
        double toTop = Canvas.GetTop(toNode);

        double fromY = fromTop + GetColumnYOffset(connector.FromTable, connector.FromColumn, fromNode);
        double toY = toTop + GetColumnYOffset(connector.ToTable, connector.ToColumn, toNode);

        Point start;
        Point end;
        double dir; // +1 means left-to-right into target's left edge, -1 means right-to-left into target's right edge

        if (string.Equals(connector.FromTable, connector.ToTable, StringComparison.OrdinalIgnoreCase))
        {
            // Self-referencing FK: loop on the right side
            start = new Point(fromLeft + fromNode.Width, fromY);
            end = new Point(toLeft + toNode.Width, toY);
            dir = -1;

            double loopOffset = 55.0;
            var fig = new PathFigure { StartPoint = start, IsClosed = false };
            fig.Segments.Add(new BezierSegment(
                new Point(start.X + loopOffset, start.Y),
                new Point(end.X + loopOffset, end.Y),
                end,
                true));
            connector.CurvePath.Data = new PathGeometry(new[] { fig });
        }
        else
        {
            double fromCenterX = fromLeft + fromNode.Width / 2.0;
            double toCenterX = toLeft + toNode.Width / 2.0;

            if (fromCenterX <= toCenterX)
            {
                start = new Point(fromLeft + fromNode.Width, fromY);
                end = new Point(toLeft, toY);
                dir = 1;
            }
            else
            {
                start = new Point(fromLeft, fromY);
                end = new Point(toLeft + toNode.Width, toY);
                dir = -1;
            }

            double dx = Math.Max(50.0, Math.Min(180.0, Math.Abs(end.X - start.X) * 0.45));
            var c1 = new Point(start.X + dir * dx, start.Y);
            var c2 = new Point(end.X - dir * dx, end.Y);

            var fig = new PathFigure { StartPoint = start, IsClosed = false };
            fig.Segments.Add(new BezierSegment(c1, c2, end, true));
            connector.CurvePath.Data = new PathGeometry(new[] { fig });
        }

        // Position anchor dots on the exact column edges
        Canvas.SetLeft(connector.StartDot, start.X - 3.5);
        Canvas.SetTop(connector.StartDot, start.Y - 3.5);
        Canvas.SetLeft(connector.EndDot, end.X - 3.5);
        Canvas.SetTop(connector.EndDot, end.Y - 3.5);

        // Arrowhead pointing horizontally into the target column
        double arrowLen = 9.0;
        double arrowHalfW = 4.5;
        connector.ArrowHead.Points = new PointCollection
        {
            end,
            new Point(end.X - dir * arrowLen, end.Y - arrowHalfW),
            new Point(end.X - dir * arrowLen, end.Y + arrowHalfW)
        };
    }

    // ==================== NODE DRAGGING (ZOOM-AWARE) ====================

    private void OnNodeMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_spacePressed)
            return;

        if (sender is Border { Tag: string tableName } border)
        {
            _draggingNode = border;
            _dragStartMouseWorld = ScreenToWorld(e.GetPosition(DiagramViewport));
            _dragStartNode = _nodePositions[tableName];
            Panel.SetZIndex(border, ++_topZIndex);
            border.CaptureMouse();
            e.Handled = true;
        }
    }

    private void OnNodeMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingNode != null && e.LeftButton == MouseButtonState.Pressed && _draggingNode.Tag is string tableName)
        {
            Point currentWorld = ScreenToWorld(e.GetPosition(DiagramViewport));
            double dx = currentWorld.X - _dragStartMouseWorld.X;
            double dy = currentWorld.Y - _dragStartMouseWorld.Y;

            var newPos = new Point(_dragStartNode.X + dx, _dragStartNode.Y + dy);
            _nodePositions[tableName] = newPos;
            Canvas.SetLeft(_draggingNode, newPos.X);
            Canvas.SetTop(_draggingNode, newPos.Y);
            UpdateConnectorsForTable(tableName);
            e.Handled = true;
        }
    }

    private void OnNodeMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingNode != null)
        {
            _draggingNode.ReleaseMouseCapture();
            _draggingNode = null;
            e.Handled = true;
        }
    }

    // ==================== SMOOTH PAN & ZOOM ====================

    private Point ScreenToWorld(Point screenPos)
    {
        return new Point(
            (screenPos.X - _panTransform.X) / _zoomLevel,
            (screenPos.Y - _panTransform.Y) / _zoomLevel);
    }

    private void ZoomAtPoint(double factor, Point viewportPoint)
    {
        double oldZoom = _zoomLevel;
        double newZoom = Math.Clamp(oldZoom * factor, 0.15, 3.0);
        if (Math.Abs(newZoom - oldZoom) < 0.0001)
            return;

        double worldX = (viewportPoint.X - _panTransform.X) / oldZoom;
        double worldY = (viewportPoint.Y - _panTransform.Y) / oldZoom;

        _zoomLevel = newZoom;
        _zoomTransform.ScaleX = _zoomLevel;
        _zoomTransform.ScaleY = _zoomLevel;

        _panTransform.X = viewportPoint.X - worldX * _zoomLevel;
        _panTransform.Y = viewportPoint.Y - worldY * _zoomLevel;

        ZoomText.Text = $"{(int)Math.Round(_zoomLevel * 100)}%";
    }

    private void OnDiagramMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        double factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
        ZoomAtPoint(factor, e.GetPosition(DiagramViewport));
    }

    private void OnDiagramMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_draggingNode != null)
            return;

        BeginPan(e.GetPosition(DiagramViewport));
        e.Handled = true;
    }

    private void OnDiagramMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning)
        {
            EndPan();
            e.Handled = true;
        }
    }

    private void OnDiagramMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            BeginPan(e.GetPosition(DiagramViewport));
            e.Handled = true;
        }
    }

    private void OnDiagramMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            EndPan();
            e.Handled = true;
        }
    }

    private void OnDiagramMouseMove(object sender, MouseEventArgs e)
    {
        if (_isPanning)
        {
            Point current = e.GetPosition(DiagramViewport);
            _panTransform.X = _panStartX + (current.X - _panStartScreen.X);
            _panTransform.Y = _panStartY + (current.Y - _panStartScreen.Y);
        }
    }

    private void BeginPan(Point screenPos)
    {
        _isPanning = true;
        _panStartScreen = screenPos;
        _panStartX = _panTransform.X;
        _panStartY = _panTransform.Y;
        DiagramViewport.CaptureMouse();
        Cursor = Cursors.SizeAll;
    }

    private void EndPan()
    {
        if (_isPanning)
        {
            _isPanning = false;
            DiagramViewport.ReleaseMouseCapture();
            Cursor = _spacePressed ? Cursors.SizeAll : Cursors.Arrow;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.FocusedElement is not TextBox and not PasswordBox)
        {
            _spacePressed = true;
            Cursor = Cursors.SizeAll;
        }
    }

    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            _spacePressed = false;
            if (!_isPanning)
                Cursor = Cursors.Arrow;
        }
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        ZoomAtPoint(1.2, new Point(DiagramViewport.ActualWidth / 2.0, DiagramViewport.ActualHeight / 2.0));
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        ZoomAtPoint(1.0 / 1.2, new Point(DiagramViewport.ActualWidth / 2.0, DiagramViewport.ActualHeight / 2.0));
    }

    private void OnFitToViewClick(object sender, RoutedEventArgs e)
    {
        FitToView();
    }

    private void FitToView()
    {
        if (_nodeBorders.Count == 0 || DiagramViewport.ActualWidth <= 0 || DiagramViewport.ActualHeight <= 0)
            return;

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (var node in _nodeBorders.Values)
        {
            double x = Canvas.GetLeft(node);
            double y = Canvas.GetTop(node);
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x + node.Width);
            maxY = Math.Max(maxY, y + node.Height);
        }

        double contentW = Math.Max(100, maxX - minX);
        double contentH = Math.Max(100, maxY - minY);
        double padding = 48.0;

        double scaleX = (DiagramViewport.ActualWidth - padding * 2) / contentW;
        double scaleY = (DiagramViewport.ActualHeight - padding * 2) / contentH;
        _zoomLevel = Math.Clamp(Math.Min(scaleX, scaleY), 0.15, 1.2);

        _zoomTransform.ScaleX = _zoomLevel;
        _zoomTransform.ScaleY = _zoomLevel;

        _panTransform.X = (DiagramViewport.ActualWidth - contentW * _zoomLevel) / 2.0 - minX * _zoomLevel;
        _panTransform.Y = (DiagramViewport.ActualHeight - contentH * _zoomLevel) / 2.0 - minY * _zoomLevel;

        ZoomText.Text = $"{(int)Math.Round(_zoomLevel * 100)}%";
    }

    private void OnResetViewClick(object sender, RoutedEventArgs e)
    {
        _zoomLevel = 1.0;
        _zoomTransform.ScaleX = 1.0;
        _zoomTransform.ScaleY = 1.0;
        _panTransform.X = 0.0;
        _panTransform.Y = 0.0;
        ZoomText.Text = "100%";
    }

    // ==================== SEARCH, FILTER & SELECTION ====================

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        string term = SearchTextBox.Text.Trim();
        foreach (var table in _lastTables)
        {
            if (_nodeBorders.TryGetValue(table.Name, out var border))
            {
                bool match = string.IsNullOrWhiteSpace(term)
                    || table.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || table.Columns.Any(c => c.Name.Contains(term, StringComparison.OrdinalIgnoreCase));

                border.Opacity = match ? 1.0 : 0.22;
                border.BorderBrush = match && !string.IsNullOrWhiteSpace(term)
                    ? new SolidColorBrush(Color.FromRgb(59, 130, 246))
                    : new SolidColorBrush(Color.FromRgb(55, 65, 81));
            }
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        UmlOutputTextBox.Clear();
        SearchTextBox.Text = string.Empty;
        NodeCanvas.Children.Clear();
        ConnectorCanvas.Children.Clear();
        _lastUmlCode = null;
        _lastTables.Clear();
        _allTables.Clear();
        _nodeBorders.Clear();
        _columnYOffsets.Clear();
        _connectors.Clear();
        _nodePositions.Clear();
        _selectedTableNames.Clear();
        TableSelectionPanel.Children.Clear();
        TableSelectionSummaryText.Text = "Tabelas: 0/0";
        OnResetViewClick(sender, e);
        StatusText.Text = "Saída limpa.";
        StatusBadgeText.Text = "Pronto";
    }

    private void OnAutoLayoutClick(object sender, RoutedEventArgs e)
    {
        if (_lastTables.Count == 0)
        {
            StatusText.Text = "Gere o mapa antes de auto-organizar.";
            return;
        }
        _nodePositions.Clear();
        _lastTables = BuildSelectedTables();
        RenderSchemaMap(_lastTables);
        FitToView();
        StatusText.Text = "Mapa auto-organizado.";
    }

    private void InitializeOrKeepSelection()
    {
        if (_selectedTableNames.Count == 0)
        {
            foreach (var t in _allTables)
                _selectedTableNames.Add(t.Name);
            return;
        }

        var names = _allTables.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _selectedTableNames.RemoveWhere(n => !names.Contains(n));
        if (_selectedTableNames.Count == 0)
        {
            foreach (var t in _allTables)
                _selectedTableNames.Add(t.Name);
        }
    }

    private void RenderTableSelectionList()
    {
        TableSelectionPanel.Children.Clear();
        foreach (var table in _allTables.OrderBy(t => t.Name))
        {
            var cb = new CheckBox
            {
                Content = table.Name,
                Tag = table.Name,
                IsChecked = _selectedTableNames.Contains(table.Name),
                Foreground = new SolidColorBrush(Color.FromRgb(229, 231, 235)),
                Margin = new Thickness(0, 0, 0, 6)
            };
            cb.Checked += OnTableCheckBoxChanged;
            cb.Unchecked += OnTableCheckBoxChanged;
            TableSelectionPanel.Children.Add(cb);
        }
        UpdateTableSelectionSummary();
    }

    private void UpdateTableSelectionSummary()
    {
        TableSelectionSummaryText.Text = $"Tabelas: {_selectedTableNames.Count}/{_allTables.Count}";
        _isUpdatingSelectAllState = true;
        try
        {
            if (_allTables.Count == 0 || _selectedTableNames.Count == 0)
                SelectAllTablesCheckBox.IsChecked = false;
            else if (_selectedTableNames.Count == _allTables.Count)
                SelectAllTablesCheckBox.IsChecked = true;
            else
                SelectAllTablesCheckBox.IsChecked = null;
        }
        finally
        {
            _isUpdatingSelectAllState = false;
        }
    }

    private void OnSelectAllTablesCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingSelectAllState || _allTables.Count == 0 || sender is not CheckBox cb)
            return;

        if (cb.IsChecked == true)
        {
            foreach (var t in _allTables)
                _selectedTableNames.Add(t.Name);
        }
        else
        {
            _selectedTableNames.Clear();
        }
        RenderTableSelectionList();
        RegenerateFromCurrentSelection();
    }

    private void OnTableCheckBoxChanged(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { Tag: string tag } cb)
        {
            if (cb.IsChecked == true)
                _selectedTableNames.Add(tag);
            else
                _selectedTableNames.Remove(tag);

            UpdateTableSelectionSummary();
            RegenerateFromCurrentSelection();
        }
    }

    private void OnTableSelectionExpanderCollapsed(object sender, RoutedEventArgs e)
    {
        TableSelectionColumn.MinWidth = 44;
        TableSelectionColumn.Width = new GridLength(44);
    }

    private void OnTableSelectionExpanderExpanded(object sender, RoutedEventArgs e)
    {
        TableSelectionColumn.MinWidth = 220;
        TableSelectionColumn.Width = new GridLength(270);
    }

    private List<TableInfo> BuildSelectedTables()
    {
        var list = _allTables
            .Where(t => _selectedTableNames.Contains(t.Name))
            .Select(CloneTable)
            .ToList();

        var selectedNames = list.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var table in list)
        {
            table.ForeignKeys = table.ForeignKeys
                .Where(fk => selectedNames.Contains(fk.ReferencedTable))
                .ToList();

            foreach (var col in table.Columns.Where(c => c.IsForeignKey))
            {
                if (col.ReferencesTable != null && !selectedNames.Contains(col.ReferencesTable))
                {
                    col.IsForeignKey = false;
                    col.ReferencesTable = null;
                    col.ReferencesColumn = null;
                }
            }
        }
        return list;
    }

    private static TableInfo CloneTable(TableInfo source) => new()
    {
        Name = source.Name,
        Columns = source.Columns.Select(c => new ColumnInfo
        {
            Name = c.Name,
            DataType = c.DataType,
            IsPrimaryKey = c.IsPrimaryKey,
            IsForeignKey = c.IsForeignKey,
            ReferencesTable = c.ReferencesTable,
            ReferencesColumn = c.ReferencesColumn
        }).ToList(),
        ForeignKeys = source.ForeignKeys.Select(fk => new ForeignKeyInfo
        {
            ColumnName = fk.ColumnName,
            ReferencedTable = fk.ReferencedTable,
            ReferencedColumn = fk.ReferencedColumn
        }).ToList()
    };

    private void RegenerateFromCurrentSelection()
    {
        if (_allTables.Count == 0)
            return;

        _lastTables = BuildSelectedTables();
        var umlGen = new PlantUmlGenerator();
        _lastUmlCode = umlGen.Generate(_lastTables);
        UmlOutputTextBox.Text = _lastUmlCode;
        RenderSchemaMap(_lastTables);
        StatusText.Text = $"Renderizando {_selectedTableNames.Count} tabela(s) e {_connectors.Count} relacionamento(s).";
    }

    // ==================== DIAGRAM EXPORTS ====================

    private void OnCopyUmlClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastUmlCode))
        {
            StatusText.Text = "Gere um diagrama antes de copiar o UML.";
            return;
        }
        Clipboard.SetText(_lastUmlCode);
        StatusText.Text = "UML copiado para a área de transferência.";
    }

    private void OnExportJsonClick(object sender, RoutedEventArgs e)
    {
        if (_lastTables.Count == 0)
        {
            StatusText.Text = "Gere um mapa antes de exportar.";
            return;
        }
        var dialog = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = "schema-map.json" };
        if (dialog.ShowDialog() == true)
        {
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(_lastTables, new JsonSerializerOptions { WriteIndented = true }));
            StatusText.Text = "JSON exportado: " + dialog.FileName;
        }
    }

    private void OnExportGraphMlClick(object sender, RoutedEventArgs e)
    {
        if (_lastTables.Count == 0)
        {
            StatusText.Text = "Gere um mapa antes de exportar.";
            return;
        }
        var dialog = new SaveFileDialog { Filter = "GraphML (*.graphml)|*.graphml", FileName = "schema-map.graphml" };
        if (dialog.ShowDialog() == true)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            sb.AppendLine("<graphml xmlns=\"http://graphml.graphdrawing.org/xmlns\">");
            sb.AppendLine("  <graph edgedefault=\"directed\">");
            foreach (var t in _lastTables)
                sb.AppendLine($"    <node id=\"{EscapeXml(t.Name)}\"/>");
            int edgeId = 1;
            foreach (var t in _lastTables)
                foreach (var fk in t.ForeignKeys)
                    sb.AppendLine($"    <edge id=\"e{edgeId++}\" source=\"{EscapeXml(t.Name)}\" target=\"{EscapeXml(fk.ReferencedTable)}\"/>");
            sb.AppendLine("  </graph>");
            sb.AppendLine("</graphml>");
            File.WriteAllText(dialog.FileName, sb.ToString(), Encoding.UTF8);
            StatusText.Text = "GraphML exportado: " + dialog.FileName;
        }
    }

    private void OnExportSvgClick(object sender, RoutedEventArgs e)
    {
        if (_lastTables.Count == 0 || _nodeBorders.Count == 0)
        {
            StatusText.Text = "Gere um mapa antes de exportar.";
            return;
        }
        var dialog = new SaveFileDialog { Filter = "Draw.io (*.drawio)|*.drawio", FileName = "schema-map.drawio" };
        if (dialog.ShowDialog() == true)
        {
            File.WriteAllText(dialog.FileName, BuildDrawIoDiagram(), Encoding.UTF8);
            StatusText.Text = "Diagrama Draw.io exportado: " + dialog.FileName;
        }
    }

    private string BuildDrawIoDiagram()
    {
        var sb = new StringBuilder();
        int nextId = 2;
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<mxfile host=\"app.diagrams.net\" agent=\"dbMapper\" version=\"24.7.17\">");
        sb.AppendLine("  <diagram id=\"dbmapper\" name=\"Schema\">");
        sb.AppendLine("    <mxGraphModel dx=\"2200\" dy=\"1600\" grid=\"1\" gridSize=\"10\" guides=\"1\" tooltips=\"1\" connect=\"1\" arrows=\"1\" fold=\"1\" page=\"1\" pageScale=\"1\" pageWidth=\"2200\" pageHeight=\"1600\" math=\"0\" shadow=\"0\">");
        sb.AppendLine("      <root>");
        sb.AppendLine("        <mxCell id=\"0\" />");
        sb.AppendLine("        <mxCell id=\"1\" parent=\"0\" />");

        foreach (var table in _lastTables)
        {
            if (!_nodeBorders.TryGetValue(table.Name, out var node))
                continue;

            double x = Canvas.GetLeft(node);
            double y = Canvas.GetTop(node);
            var lines = new List<string> { table.Name };
            lines.AddRange(table.Columns.Select(c =>
            {
                string tag = c.IsPrimaryKey ? "[PK] " : (c.IsForeignKey ? "[FK] " : "");
                string refInfo = c.IsForeignKey ? $" -> {c.ReferencesTable}.{c.ReferencesColumn}" : "";
                return $"{tag}{c.Name} : {c.DataType}{refInfo}";
            }));

            ids[table.Name] = nextId;
            sb.AppendLine($"        <mxCell id=\"{nextId}\" value=\"{EscapeXml(string.Join("&#xa;", lines))}\" style=\"rounded=1;whiteSpace=wrap;html=1;fillColor=#111827;strokeColor=#3B82F6;fontColor=#E5E7EB;align=left;verticalAlign=top;spacing=8;fontFamily=Consolas;fontSize=12;\" vertex=\"1\" parent=\"1\">");
            sb.AppendLine($"          <mxGeometry x=\"{x:F2}\" y=\"{y:F2}\" width=\"{node.Width:F2}\" height=\"{node.Height:F2}\" as=\"geometry\" />");
            sb.AppendLine("        </mxCell>");
            nextId++;
        }

        foreach (var c in _connectors)
        {
            if (ids.TryGetValue(c.FromTable, out int src) && ids.TryGetValue(c.ToTable, out int dst))
            {
                string label = EscapeXml($"{c.FromColumn} → {c.ToColumn}");
                sb.AppendLine($"        <mxCell id=\"{nextId}\" value=\"{label}\" style=\"edgeStyle=orthogonalEdgeStyle;rounded=1;orthogonalLoop=1;jettySize=auto;html=1;strokeColor=#60A5FA;fontColor=#93C5FD;fontSize=10;endArrow=block;endFill=1;\" edge=\"1\" source=\"{src}\" target=\"{dst}\" parent=\"1\">");
                sb.AppendLine("          <mxGeometry relative=\"1\" as=\"geometry\" />");
                sb.AppendLine("        </mxCell>");
                nextId++;
            }
        }

        sb.AppendLine("      </root>");
        sb.AppendLine("    </mxGraphModel>");
        sb.AppendLine("  </diagram>");
        sb.AppendLine("</mxfile>");
        return sb.ToString();
    }

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");

    // ==================== SETTINGS & SQL EXPORT ====================

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        string path = ResolveAppSettingsPath();
        var win = new SettingsWindow(path) { Owner = this };
        if (win.ShowDialog() == true)
        {
            RefreshProviderBadge();
            StatusText.Text = "Configurações salvas em: " + path;
            StatusBadgeText.Text = "Config atualizada";
        }
    }

    private void OnOpenOutputFolderClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastOutputFolder) || !Directory.Exists(_lastOutputFolder))
        {
            StatusText.Text = "Nenhuma pasta de saída disponível ainda.";
            return;
        }
        Process.Start(new ProcessStartInfo { FileName = _lastOutputFolder, UseShellExecute = true });
    }

    private void OnOpenExportFolderClick(object sender, RoutedEventArgs e)
    {
        string folder = ExportFolderTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            ExportStatusText.Text = "A pasta de destino ainda não existe.";
            return;
        }
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
    }

    private void OnSelectExportFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Selecione a pasta de destino para os arquivos SQL / Backup" };
        if (dialog.ShowDialog() == true)
            ExportFolderTextBox.Text = dialog.FolderName;
    }

    private void OnBrowseExportSqliteClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Selecionar banco SQLite",
            Filter = "SQLite Database (*.db;*.sqlite;*.sqlite3)|*.db;*.sqlite;*.sqlite3|Todos os arquivos (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
            ExportSqlitePathTextBox.Text = dialog.FileName;
    }

    private void OnLoadExportFromSettingsClick(object sender, RoutedEventArgs e)
    {
        var config = DatabaseConfig.LoadFromAppSettings(ResolveAppSettingsPath());
        _isLoadingExportUi = true;
        try
        {
            SelectComboByTag(ExportProviderComboBox, config.Provider.ToString());
            ExportHostTextBox.Text = config.Host;
            ExportPortTextBox.Text = config.Port > 0 ? config.Port.ToString() : config.Provider.DefaultPort().ToString();
            ExportUserTextBox.Text = config.Username;
            ExportPasswordBox.Password = config.Password;
            ExportDatabaseTextBox.Text = config.Database;
            ExportSqlitePathTextBox.Text = config.FilePath;
            UpdateExportProviderUi(config.Provider);
            ExportStatusText.Text = $"Dados de conexão carregados ({config.Provider.ToDisplayName()}).";
        }
        finally
        {
            _isLoadingExportUi = false;
        }
    }

    private void OnExportProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingExportUi || ExportServerFieldsPanel == null)
            return;

        var provider = GetExportProvider();
        UpdateExportProviderUi(provider);
        int defaultPort = provider.DefaultPort();
        if (defaultPort > 0)
            ExportPortTextBox.Text = defaultPort.ToString();
    }

    private void UpdateExportProviderUi(DatabaseProvider provider)
    {
        bool isSqlite = provider == DatabaseProvider.Sqlite;
        ExportServerFieldsPanel.Visibility = isSqlite ? Visibility.Collapsed : Visibility.Visible;
        ExportSqliteFieldsPanel.Visibility = isSqlite ? Visibility.Visible : Visibility.Collapsed;
        PgDumpOptionsPanel.Visibility = provider == DatabaseProvider.PostgreSql ? Visibility.Visible : Visibility.Collapsed;
    }

    private DatabaseProvider GetExportProvider()
    {
        var tag = (ExportProviderComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return DatabaseProviderExtensions.ParseProvider(tag);
    }

    private SqlExportMode GetSelectedExportMode()
    {
        var tag = (ExportTypeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return tag switch
        {
            "StructureOnly" => SqlExportMode.StructureOnly,
            "DataOnly" => SqlExportMode.DataOnly,
            "Backup" => SqlExportMode.Backup,
            _ => SqlExportMode.StructureAndData
        };
    }

    private async void OnExportSqlClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var provider = GetExportProvider();
            var dbConfig = new DatabaseConfig { Provider = provider };

            if (provider == DatabaseProvider.Sqlite)
            {
                dbConfig.FilePath = ExportSqlitePathTextBox.Text.Trim();
                dbConfig.Database = System.IO.Path.GetFileNameWithoutExtension(dbConfig.FilePath);
                if (string.IsNullOrWhiteSpace(dbConfig.FilePath))
                {
                    ExportStatusText.Text = "Selecione o arquivo SQLite.";
                    return;
                }
            }
            else
            {
                dbConfig.Host = ExportHostTextBox.Text.Trim();
                dbConfig.Port = int.TryParse(ExportPortTextBox.Text.Trim(), out int p) ? p : provider.DefaultPort();
                dbConfig.Username = ExportUserTextBox.Text.Trim();
                dbConfig.Password = ExportPasswordBox.Password;
                dbConfig.Database = ExportDatabaseTextBox.Text.Trim();

                if (string.IsNullOrWhiteSpace(dbConfig.Host) || string.IsNullOrWhiteSpace(dbConfig.Database))
                {
                    ExportStatusText.Text = "Preencha Host e Banco de Dados.";
                    return;
                }
            }

            string folder = ExportFolderTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(folder))
            {
                folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "dbMapper_Export");
                ExportFolderTextBox.Text = folder;
            }

            var options = new SqlExportOptions
            {
                Config = dbConfig,
                Mode = GetSelectedExportMode(),
                SeparateFilesPerTable = ExportFormatComboBox.SelectedIndex == 1,
                OutputFolder = folder,
                UsePgDumpForPostgres = UsePgDumpCheckBox.IsChecked == true,
                PgDumpPath = PgDumpPathTextBox.Text.Trim(),
                SelectedTables = ExportSelectedOnlyCheckBox.IsChecked == true && _selectedTableNames.Count > 0
                    ? _selectedTableNames.ToList()
                    : null
            };

            SetBusy(true, "Exportando SQL...");
            ExportStatusText.Text = "Iniciando exportação...";

            var exporter = new SqlExporter();
            await Task.Run(() =>
            {
                exporter.Export(options, msg => Dispatcher.Invoke(() => ExportStatusText.Text = msg));
            });

            SaveExportSettings();
            ExportStatusText.Text = $"Exportação concluída com sucesso em: {folder}";
            StatusText.Text = $"SQL exportado ({options.Mode}) para: {folder}";
            StatusBadgeText.Text = "Sucesso";
        }
        catch (Exception ex)
        {
            ExportStatusText.Text = "Erro na exportação: " + ex.Message;
            StatusText.Text = "Erro na exportação SQL: " + ex.Message;
            StatusBadgeText.Text = "Erro";
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void LoadExportSettings()
    {
        _isLoadingExportUi = true;
        try
        {
            if (File.Exists(ExportSettingsFilePath))
            {
                var cfg = JsonSerializer.Deserialize<ExportConfig>(File.ReadAllText(ExportSettingsFilePath));
                if (cfg != null)
                {
                    var provider = DatabaseProviderExtensions.ParseProvider(cfg.Provider);
                    SelectComboByTag(ExportProviderComboBox, provider.ToString());
                    ExportHostTextBox.Text = cfg.Host ?? string.Empty;
                    ExportPortTextBox.Text = (cfg.Port ?? provider.DefaultPort()).ToString();
                    ExportUserTextBox.Text = cfg.User ?? string.Empty;
                    ExportDatabaseTextBox.Text = cfg.Database ?? string.Empty;
                    ExportSqlitePathTextBox.Text = cfg.SqlitePath ?? string.Empty;
                    ExportFolderTextBox.Text = cfg.Folder ?? string.Empty;
                    UsePgDumpCheckBox.IsChecked = cfg.UsePgDump;
                    PgDumpPathTextBox.Text = cfg.PgDumpPath ?? string.Empty;
                    SelectComboByTag(ExportTypeComboBox, cfg.ExportType);
                    SetComboByContent(ExportFormatComboBox, cfg.ExportFormat);
                    UpdateExportProviderUi(provider);
                }
            }
        }
        catch
        {
        }
        finally
        {
            _isLoadingExportUi = false;
        }
    }

    private void SaveExportSettings()
    {
        try
        {
            var cfg = new ExportConfig
            {
                Provider = GetExportProvider().ToString(),
                Host = ExportHostTextBox.Text.Trim(),
                Port = int.TryParse(ExportPortTextBox.Text.Trim(), out int p) ? p : null,
                User = ExportUserTextBox.Text.Trim(),
                Database = ExportDatabaseTextBox.Text.Trim(),
                SqlitePath = ExportSqlitePathTextBox.Text.Trim(),
                ExportType = (ExportTypeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(),
                ExportFormat = (ExportFormatComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString(),
                Folder = ExportFolderTextBox.Text.Trim(),
                UsePgDump = UsePgDumpCheckBox.IsChecked == true,
                PgDumpPath = PgDumpPathTextBox.Text.Trim()
            };

            string? dir = System.IO.Path.GetDirectoryName(ExportSettingsFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(ExportSettingsFilePath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
        }
    }

    private static void SelectComboByTag(ComboBox comboBox, string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return;

        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                item.IsSelected = true;
                break;
            }
        }
    }

    private static void SetComboByContent(ComboBox comboBox, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return;

        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Content?.ToString(), content, StringComparison.OrdinalIgnoreCase))
            {
                item.IsSelected = true;
                break;
            }
        }
    }

    private void SetBusy(bool isBusy, string? status)
    {
        BusyProgressBar.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(status))
            StatusText.Text = status;
    }

    private static string ResolveAppSettingsPath()
    {
        string current = System.IO.Path.Combine(Environment.CurrentDirectory, "appsettings.json");
        if (File.Exists(current))
            return current;

        string baseDir = System.IO.Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (File.Exists(baseDir))
            return baseDir;

        return current;
    }
}
