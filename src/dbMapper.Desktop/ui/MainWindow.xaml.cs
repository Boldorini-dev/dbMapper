using System.Data;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using dbMapper.Data;
using dbMapper.Services;

namespace dbMapper.UI;

public partial class MainWindow : Window
{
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

    private readonly HashSet<string> _selectedTableNames = new(StringComparer.OrdinalIgnoreCase);
    private List<TableInfo> _allTables = new();
    private List<TableInfo> _lastTables = new();
    private string? _lastUmlCode;
    private string? _lastOutputFolder;

    private bool _isUpdatingSelectAllState;
    private bool _isLoadingExportUi;

    // Data & Query tab state
    private int _currentPage = 1;
    private long _totalRows = -1;
    private string? _activeBrowseTable;
    private CancellationTokenSource? _queryCts;
    private DataTable? _lastQueryData;

    private static readonly string ExportSettingsFilePath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "dbMapper",
        "exportSettings.json");

    public MainWindow()
    {
        InitializeComponent();

        SchemaCanvas.ZoomChanged += z => ZoomText.Text = $"{(int)Math.Round(z * 100)}%";
        SchemaCanvas.QuerySelectionChanged += UpdateMapSelectionBar;
        SchemaCanvas.TableDoubleClicked += OnMapTableDoubleClicked;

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

            var sw = Stopwatch.StartNew();
            List<TableInfo> tables = await Task.Run(() =>
            {
                var reader = new DbSchemaReader(config.Provider, connStr);
                return reader.GetTables();
            });
            sw.Stop();

            _allTables = tables;
            InitializeOrKeepSelection();
            RenderTableSelectionList();
            PopulateQueryTableDropdown();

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

            SchemaCanvas.SetTables(selectedTables);
            SchemaCanvas.FitToView();

            StatusText.Text = $"Mapa gerado ({config.Provider.ToDisplayName()}) com {selectedTables.Count} tabela(s) e {SchemaCanvas.EdgeCount} relacionamento(s) em {sw.ElapsedMilliseconds} ms.";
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

    private void PopulateQueryTableDropdown()
    {
        var current = QueryTableComboBox.SelectedItem as string;
        QueryTableComboBox.Items.Clear();
        foreach (var t in _allTables.OrderBy(t => t.Name))
            QueryTableComboBox.Items.Add(t.Name);

        if (current != null && QueryTableComboBox.Items.Contains(current))
            QueryTableComboBox.SelectedItem = current;
        else if (QueryTableComboBox.Items.Count > 0)
            QueryTableComboBox.SelectedIndex = 0;
    }

    private void UpdateMapSelectionBar()
    {
        int colCount = SchemaCanvas.GetSelectedColumnCount();
        int tableCount = SchemaCanvas.GetSelectedTableCount();
        if (colCount > 0)
        {
            MapSelectionSummaryText.Text = $"{tableCount} tabela(s), {colCount} coluna(s) selecionada(s)";
            MapSelectionBar.Visibility = Visibility.Visible;
        }
        else
        {
            MapSelectionBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OnClearMapSelectionClick(object sender, RoutedEventArgs e)
    {
        SchemaCanvas.ClearQuerySelection();
    }

    private async void OnMapTableDoubleClicked(TableInfo table)
    {
        if (!QueryTableComboBox.Items.Contains(table.Name))
            QueryTableComboBox.Items.Add(table.Name);

        QueryTableComboBox.SelectedItem = table.Name;
        QuerySearchTextBox.Text = string.Empty;
        MainTabControl.SelectedItem = DataQueryTab;
        _currentPage = 1;
        await RunBrowseTableAsync(table.Name);
    }

    // ==================== VISUAL QUERY BUILDER & DATA EXPLORER ====================

    private int GetSelectedPageSize()
    {
        var text = (QueryPageSizeComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
        return int.TryParse(text, out int val) ? val : 100;
    }

    private async void OnBuildQueryFromMapClick(object sender, RoutedEventArgs e)
    {
        var selection = SchemaCanvas.GetSelectedColumnsCopy();
        if (selection.Count == 0)
        {
            StatusText.Text = "Clique em colunas ou cabeçalhos de tabelas no Mapa Visual para montar uma consulta.";
            return;
        }

        var config = DatabaseConfig.LoadFromAppSettings(ResolveAppSettingsPath());
        int limit = GetSelectedPageSize();
        string sql = QueryService.BuildSelectQueryFromSelection(config.Provider, _allTables, selection, limit);
        QuerySqlTextBox.Text = sql;
        MainTabControl.SelectedItem = DataQueryTab;
        _activeBrowseTable = null;
        UpdatePaginationButtons();
        await RunCustomQueryAsync(sql);
    }

    private async void OnBrowseTableClick(object sender, RoutedEventArgs e)
    {
        if (QueryTableComboBox.SelectedItem is not string tableName)
        {
            QueryMetricsText.Text = "Gere o mapa primeiro para carregar a lista de tabelas.";
            return;
        }
        _currentPage = 1;
        await RunBrowseTableAsync(tableName);
    }

    private async void OnQuerySearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && QueryTableComboBox.SelectedItem is string tableName)
        {
            _currentPage = 1;
            await RunBrowseTableAsync(tableName);
        }
    }

    private async void OnQueryPageSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || string.IsNullOrWhiteSpace(_activeBrowseTable))
            return;

        _currentPage = 1;
        await RunBrowseTableAsync(_activeBrowseTable);
    }

    private async void OnPrevPageClick(object sender, RoutedEventArgs e)
    {
        if (_currentPage > 1 && !string.IsNullOrWhiteSpace(_activeBrowseTable))
        {
            _currentPage--;
            await RunBrowseTableAsync(_activeBrowseTable);
        }
    }

    private async void OnNextPageClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_activeBrowseTable))
        {
            _currentPage++;
            await RunBrowseTableAsync(_activeBrowseTable);
        }
    }

    private async void OnExecuteCustomSqlClick(object sender, RoutedEventArgs e)
    {
        string sql = QuerySqlTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(sql))
        {
            QueryMetricsText.Text = "Digite ou gere uma consulta SQL.";
            return;
        }
        _activeBrowseTable = null;
        UpdatePaginationButtons();
        await RunCustomQueryAsync(sql);
    }

    private void OnCancelQueryClick(object sender, RoutedEventArgs e)
    {
        _queryCts?.Cancel();
    }

    private async Task RunBrowseTableAsync(string tableName)
    {
        var table = _allTables.FirstOrDefault(t => string.Equals(t.Name, tableName, StringComparison.OrdinalIgnoreCase));
        if (table == null)
        {
            QueryMetricsText.Text = $"Tabela '{tableName}' não encontrada.";
            return;
        }

        _queryCts?.Cancel();
        _queryCts = new CancellationTokenSource();
        var ct = _queryCts.Token;

        _activeBrowseTable = table.Name;
        int pageSize = GetSelectedPageSize();
        string search = QuerySearchTextBox.Text.Trim();

        try
        {
            SetBusy(true, $"Consultando {table.Name} (página {_currentPage})...");
            CancelQueryButton.IsEnabled = true;

            var config = DatabaseConfig.LoadFromAppSettings(ResolveAppSettingsPath());
            var service = new QueryService();
            var result = await service.BrowseTableAsync(config, table, search, _currentPage, pageSize, ct);

            _lastQueryData = result.Data;
            _totalRows = result.TotalRows;
            QuerySqlTextBox.Text = result.ExecutedSql;
            QueryResultsGrid.ItemsSource = result.Data.DefaultView;

            int totalPages = _totalRows > 0 ? (int)Math.Ceiling((double)_totalRows / pageSize) : 1;
            PageInfoText.Text = $"Página {_currentPage} de {totalPages}";
            QueryMetricsText.Text = $"{result.Data.Rows.Count} linha(s) exibida(s) • Total: {_totalRows:N0} • {result.ElapsedMs} ms";
            StatusText.Text = $"Tabela {table.Name}: {result.Data.Rows.Count} de {_totalRows:N0} registro(s) em {result.ElapsedMs} ms.";
            UpdatePaginationButtons();
        }
        catch (OperationCanceledException)
        {
            QueryMetricsText.Text = "Consulta cancelada pelo usuário.";
        }
        catch (Exception ex)
        {
            QueryMetricsText.Text = "Erro na consulta: " + ex.Message;
            StatusText.Text = "Erro na consulta: " + ex.Message;
        }
        finally
        {
            CancelQueryButton.IsEnabled = false;
            SetBusy(false, null);
        }
    }

    private async Task RunCustomQueryAsync(string sql)
    {
        _queryCts?.Cancel();
        _queryCts = new CancellationTokenSource();
        var ct = _queryCts.Token;
        int maxRows = GetSelectedPageSize();

        try
        {
            SetBusy(true, "Executando consulta SQL...");
            CancelQueryButton.IsEnabled = true;

            var config = DatabaseConfig.LoadFromAppSettings(ResolveAppSettingsPath());
            var service = new QueryService();
            var result = await service.ExecuteCustomQueryAsync(config, sql, maxRows, ct);

            _lastQueryData = result.Data;
            _totalRows = result.TotalRows;
            QueryResultsGrid.ItemsSource = result.Data.DefaultView;

            PageInfoText.Text = "Consulta SQL";
            QueryMetricsText.Text = $"{result.Data.Rows.Count} linha(s) retornada(s) (limite {maxRows}) • {result.ElapsedMs} ms";
            StatusText.Text = $"Consulta executada em {result.ElapsedMs} ms ({result.Data.Rows.Count} linhas).";
        }
        catch (OperationCanceledException)
        {
            QueryMetricsText.Text = "Consulta cancelada pelo usuário.";
        }
        catch (Exception ex)
        {
            QueryMetricsText.Text = "Erro na consulta: " + ex.Message;
            StatusText.Text = "Erro na consulta: " + ex.Message;
        }
        finally
        {
            CancelQueryButton.IsEnabled = false;
            SetBusy(false, null);
        }
    }

    private void UpdatePaginationButtons()
    {
        if (string.IsNullOrWhiteSpace(_activeBrowseTable))
        {
            PrevPageButton.IsEnabled = false;
            NextPageButton.IsEnabled = false;
            return;
        }

        int pageSize = GetSelectedPageSize();
        int totalPages = _totalRows > 0 ? (int)Math.Ceiling((double)_totalRows / pageSize) : 1;
        PrevPageButton.IsEnabled = _currentPage > 1;
        NextPageButton.IsEnabled = _currentPage < totalPages;
    }

    private void OnExportResultsCsvClick(object sender, RoutedEventArgs e)
    {
        if (_lastQueryData == null || _lastQueryData.Columns.Count == 0)
        {
            QueryMetricsText.Text = "Execute uma consulta antes de exportar CSV.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv",
            FileName = string.IsNullOrWhiteSpace(_activeBrowseTable) ? "consulta.csv" : $"{_activeBrowseTable}.csv"
        };
        if (dialog.ShowDialog() != true)
            return;

        var sb = new StringBuilder();
        sb.AppendLine(string.Join(";", _lastQueryData.Columns.Cast<DataColumn>().Select(c => EscapeCsv(c.ColumnName))));
        foreach (DataRow row in _lastQueryData.Rows)
        {
            sb.AppendLine(string.Join(";", row.ItemArray.Select(v => EscapeCsv(v?.ToString() ?? string.Empty))));
        }

        File.WriteAllText(dialog.FileName, sb.ToString(), Encoding.UTF8);
        QueryMetricsText.Text = "CSV exportado: " + dialog.FileName;
    }

    private static string EscapeCsv(string val)
    {
        if (val.Contains(';') || val.Contains('"') || val.Contains('\n') || val.Contains('\r'))
            return "\"" + val.Replace("\"", "\"\"") + "\"";
        return val;
    }

    // ==================== NAVIGATION & TOOLBAR ====================

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.FocusedElement is not TextBox and not PasswordBox)
            SchemaCanvas.SetSpacePressed(true);
    }

    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
            SchemaCanvas.SetSpacePressed(false);
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e) => SchemaCanvas.ZoomIn();
    private void OnZoomOutClick(object sender, RoutedEventArgs e) => SchemaCanvas.ZoomOut();
    private void OnFitToViewClick(object sender, RoutedEventArgs e) => SchemaCanvas.FitToView();
    private void OnResetViewClick(object sender, RoutedEventArgs e) => SchemaCanvas.ResetView();

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        SchemaCanvas.SetSearchTerm(SearchTextBox.Text);
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        UmlOutputTextBox.Clear();
        SearchTextBox.Text = string.Empty;
        SchemaCanvas.ClearAll();
        _lastUmlCode = null;
        _lastTables.Clear();
        _allTables.Clear();
        _selectedTableNames.Clear();
        TableSelectionPanel.Children.Clear();
        QueryTableComboBox.Items.Clear();
        QueryResultsGrid.ItemsSource = null;
        _lastQueryData = null;
        TableSelectionSummaryText.Text = "Tabelas: 0/0";
        SchemaCanvas.ResetView();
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
        _lastTables = BuildSelectedTables();
        SchemaCanvas.SetTables(_lastTables, resetPositions: true);
        SchemaCanvas.FitToView();
        StatusText.Text = "Mapa auto-organizado.";
    }

    // ==================== TABLE SELECTION SIDEBAR ====================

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
        SchemaCanvas.SetTables(_lastTables);
        StatusText.Text = $"Renderizando {_selectedTableNames.Count} tabela(s) e {SchemaCanvas.EdgeCount} relacionamento(s).";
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
        if (_lastTables.Count == 0 || SchemaCanvas.GetNodes().Count == 0)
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
        var nodes = SchemaCanvas.GetNodes();

        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<mxfile host=\"app.diagrams.net\" agent=\"dbMapper\" version=\"24.7.17\">");
        sb.AppendLine("  <diagram id=\"dbmapper\" name=\"Schema\">");
        sb.AppendLine("    <mxGraphModel dx=\"2200\" dy=\"1600\" grid=\"1\" gridSize=\"10\" guides=\"1\" tooltips=\"1\" connect=\"1\" arrows=\"1\" fold=\"1\" page=\"1\" pageScale=\"1\" pageWidth=\"2200\" pageHeight=\"1600\" math=\"0\" shadow=\"0\">");
        sb.AppendLine("      <root>");
        sb.AppendLine("        <mxCell id=\"0\" />");
        sb.AppendLine("        <mxCell id=\"1\" parent=\"0\" />");

        foreach (var table in _lastTables)
        {
            if (!nodes.TryGetValue(table.Name, out var node))
                continue;

            var lines = new List<string> { table.Name };
            lines.AddRange(table.Columns.Select(c =>
            {
                string tag = c.IsPrimaryKey ? "[PK] " : (c.IsForeignKey ? "[FK] " : "");
                string refInfo = c.IsForeignKey ? $" -> {c.ReferencesTable}.{c.ReferencesColumn}" : "";
                return $"{tag}{c.Name} : {c.DataType}{refInfo}";
            }));

            ids[table.Name] = nextId;
            sb.AppendLine($"        <mxCell id=\"{nextId}\" value=\"{EscapeXml(string.Join("&#xa;", lines))}\" style=\"rounded=1;whiteSpace=wrap;html=1;fillColor=#111827;strokeColor=#3B82F6;fontColor=#E5E7EB;align=left;verticalAlign=top;spacing=8;fontFamily=Consolas;fontSize=12;\" vertex=\"1\" parent=\"1\">");
            sb.AppendLine($"          <mxGeometry x=\"{node.X:F2}\" y=\"{node.Y:F2}\" width=\"{node.Width:F2}\" height=\"{node.Height:F2}\" as=\"geometry\" />");
            sb.AppendLine("        </mxCell>");
            nextId++;
        }

        foreach (var table in _lastTables)
        {
            if (!ids.TryGetValue(table.Name, out int src))
                continue;

            foreach (var fk in table.ForeignKeys)
            {
                if (!ids.TryGetValue(fk.ReferencedTable, out int dst))
                    continue;

                string label = EscapeXml($"{fk.ColumnName} → {fk.ReferencedColumn}");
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
