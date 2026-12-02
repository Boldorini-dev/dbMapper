using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using dbMapper.Data;

namespace dbMapper.Services;

public sealed class QueryResult
{
    public DataTable Data { get; init; } = new();
    public long TotalRows { get; init; } = -1;
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 100;
    public long ElapsedMs { get; init; }
    public string ExecutedSql { get; init; } = string.Empty;
}

public class QueryService
{
    public static string QuoteIdent(DatabaseProvider provider, string ident) => provider switch
    {
        DatabaseProvider.MySql => $"`{ident.Replace("`", "``")}`",
        DatabaseProvider.SqlServer => $"[{ident.Replace("]", "]]")}]",
        _ => $"\"{ident.Replace("\"", "\"\"")}\""
    };

    public static string BuildBrowseSql(
        DatabaseProvider provider,
        TableInfo table,
        string? searchTerm,
        int page,
        int pageSize,
        out string countSql)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 5000);
        int offset = (page - 1) * pageSize;

        string qTable = QuoteIdent(provider, table.Name);
        string whereClause = string.Empty;

        if (!string.IsNullOrWhiteSpace(searchTerm) && table.Columns.Count > 0)
        {
            var conditions = new List<string>();
            foreach (var col in table.Columns)
            {
                string qCol = QuoteIdent(provider, col.Name);
                string expr = provider switch
                {
                    DatabaseProvider.PostgreSql => $"CAST({qCol} AS TEXT) ILIKE @search",
                    DatabaseProvider.MySql => $"CAST({qCol} AS CHAR) LIKE @search",
                    DatabaseProvider.SqlServer => $"CAST({qCol} AS NVARCHAR(MAX)) LIKE @search",
                    _ => $"CAST({qCol} AS TEXT) LIKE @search"
                };
                conditions.Add(expr);
            }
            whereClause = " WHERE " + string.Join(" OR ", conditions);
        }

        countSql = $"SELECT COUNT(*) FROM {qTable}{whereClause};";

        if (provider == DatabaseProvider.SqlServer)
        {
            string orderCol = table.Columns.FirstOrDefault()?.Name ?? "1";
            string orderExpr = table.Columns.Count > 0 ? QuoteIdent(provider, orderCol) : "(SELECT NULL)";
            return $"SELECT * FROM {qTable}{whereClause} ORDER BY {orderExpr} OFFSET {offset} ROWS FETCH NEXT {pageSize} ROWS ONLY;";
        }

        return $"SELECT * FROM {qTable}{whereClause} LIMIT {pageSize} OFFSET {offset};";
    }

    public static string BuildSelectQueryFromSelection(
        DatabaseProvider provider,
        List<TableInfo> allTables,
        Dictionary<string, HashSet<string>> selectedColumnsByTable,
        int limit = 100)
    {
        if (selectedColumnsByTable.Count == 0)
            return string.Empty;

        var tableLookup = allTables.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var selectedTableNames = selectedColumnsByTable.Keys
            .Where(tableLookup.ContainsKey)
            .ToList();

        if (selectedTableNames.Count == 0)
            return string.Empty;

        // Build SELECT list
        var selectCols = new List<string>();
        foreach (var tName in selectedTableNames)
        {
            var cols = selectedColumnsByTable[tName];
            string qTable = QuoteIdent(provider, tName);
            if (cols.Count == 0)
            {
                selectCols.Add($"    {qTable}.*");
            }
            else
            {
                foreach (var c in cols)
                {
                    selectCols.Add($"    {qTable}.{QuoteIdent(provider, c)}");
                }
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("SELECT");
        sb.AppendLine(string.Join(",\n", selectCols));

        string baseTable = selectedTableNames[0];
        sb.AppendLine($"FROM {QuoteIdent(provider, baseTable)}");

        // Auto-JOIN remaining selected tables using FK relationships
        var joined = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { baseTable };
        var remaining = new Queue<string>(selectedTableNames.Skip(1));
        int safety = remaining.Count * remaining.Count + 4;

        while (remaining.Count > 0 && safety-- > 0)
        {
            string target = remaining.Dequeue();
            var joinClause = FindJoinClause(provider, tableLookup, joined, target);
            if (joinClause != null)
            {
                sb.AppendLine(joinClause);
                joined.Add(target);
            }
            else if (safety > remaining.Count)
            {
                // Try again after other tables join
                remaining.Enqueue(target);
            }
            else
            {
                // No direct FK found; fallback to CROSS JOIN with comment
                sb.AppendLine($"CROSS JOIN {QuoteIdent(provider, target)} -- sem FK direta detectada");
                joined.Add(target);
            }
        }

        if (provider == DatabaseProvider.SqlServer)
        {
            sb.AppendLine($"ORDER BY (SELECT NULL) OFFSET 0 ROWS FETCH NEXT {limit} ROWS ONLY;");
        }
        else
        {
            sb.AppendLine($"LIMIT {limit};");
        }

        return sb.ToString();
    }

    private static string? FindJoinClause(
        DatabaseProvider provider,
        Dictionary<string, TableInfo> tableLookup,
        HashSet<string> joined,
        string candidate)
    {
        if (!tableLookup.TryGetValue(candidate, out var candTable))
            return null;

        // 1. Candidate has FK pointing to an already-joined table
        foreach (var fk in candTable.ForeignKeys)
        {
            if (joined.Contains(fk.ReferencedTable))
            {
                return $"INNER JOIN {QuoteIdent(provider, candidate)} ON {QuoteIdent(provider, candidate)}.{QuoteIdent(provider, fk.ColumnName)} = {QuoteIdent(provider, fk.ReferencedTable)}.{QuoteIdent(provider, fk.ReferencedColumn)}";
            }
        }

        // 2. An already-joined table has FK pointing to candidate
        foreach (var jName in joined)
        {
            if (!tableLookup.TryGetValue(jName, out var jTable))
                continue;

            foreach (var fk in jTable.ForeignKeys)
            {
                if (string.Equals(fk.ReferencedTable, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return $"INNER JOIN {QuoteIdent(provider, candidate)} ON {QuoteIdent(provider, jName)}.{QuoteIdent(provider, fk.ColumnName)} = {QuoteIdent(provider, candidate)}.{QuoteIdent(provider, fk.ReferencedColumn)}";
                }
            }
        }

        return null;
    }

    public async Task<QueryResult> BrowseTableAsync(
        DatabaseConfig config,
        TableInfo table,
        string? searchTerm,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        string sql = BuildBrowseSql(config.Provider, table, searchTerm, page, pageSize, out string countSql);
        var sw = Stopwatch.StartNew();

        using var conn = DbSchemaReader.CreateConnection(config.Provider, config.BuildConnectionString());
        await conn.OpenAsync(ct);

        long totalRows = -1;
        using (var countCmd = conn.CreateCommand())
        {
            countCmd.CommandText = countSql;
            countCmd.CommandTimeout = 30;
            if (!string.IsNullOrWhiteSpace(searchTerm))
                AddParameter(countCmd, "@search", $"%{searchTerm.Trim()}%");

            var scalar = await countCmd.ExecuteScalarAsync(ct);
            if (scalar != null && scalar != DBNull.Value)
                totalRows = Convert.ToInt64(scalar);
        }

        var dt = new DataTable();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = sql;
            cmd.CommandTimeout = 30;
            if (!string.IsNullOrWhiteSpace(searchTerm))
                AddParameter(cmd, "@search", $"%{searchTerm.Trim()}%");

            using var reader = await cmd.ExecuteReaderAsync(ct);
            LoadDataTable(reader, dt, pageSize, ct);
        }

        sw.Stop();
        return new QueryResult
        {
            Data = dt,
            TotalRows = totalRows,
            Page = page,
            PageSize = pageSize,
            ElapsedMs = sw.ElapsedMilliseconds,
            ExecutedSql = sql
        };
    }

    public async Task<QueryResult> ExecuteCustomQueryAsync(
        DatabaseConfig config,
        string sql,
        int maxRows,
        CancellationToken ct)
    {
        maxRows = Math.Clamp(maxRows, 1, 10000);
        var sw = Stopwatch.StartNew();

        using var conn = DbSchemaReader.CreateConnection(config.Provider, config.BuildConnectionString());
        await conn.OpenAsync(ct);

        var dt = new DataTable();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = sql;
            cmd.CommandTimeout = 60;
            using var reader = await cmd.ExecuteReaderAsync(ct);
            LoadDataTable(reader, dt, maxRows, ct);
        }

        sw.Stop();
        return new QueryResult
        {
            Data = dt,
            TotalRows = dt.Rows.Count,
            Page = 1,
            PageSize = maxRows,
            ElapsedMs = sw.ElapsedMilliseconds,
            ExecutedSql = sql
        };
    }

    private static void AddParameter(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static void LoadDataTable(DbDataReader reader, DataTable dt, int maxRows, CancellationToken ct)
    {
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < reader.FieldCount; i++)
        {
            string baseName = reader.GetName(i);
            if (string.IsNullOrWhiteSpace(baseName))
                baseName = $"col_{i + 1}";

            string uniqueName = baseName;
            int suffix = 2;
            while (!usedNames.Add(uniqueName))
                uniqueName = $"{baseName}_{suffix++}";

            dt.Columns.Add(uniqueName, typeof(string));
        }

        int count = 0;
        while (count < maxRows && reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var row = dt.NewRow();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                row[i] = reader.IsDBNull(i) ? "(NULL)" : reader.GetValue(i)?.ToString() ?? string.Empty;
            }
            dt.Rows.Add(row);
            count++;
        }
    }
}
