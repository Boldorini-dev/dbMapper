using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using dbMapper.Data;

namespace dbMapper.Services;

public enum SqlExportMode
{
    StructureAndData,
    StructureOnly,
    DataOnly,
    Backup
}

public class SqlExportOptions
{
    public DatabaseConfig Config { get; set; } = new();
    public SqlExportMode Mode { get; set; } = SqlExportMode.StructureAndData;
    public bool SeparateFilesPerTable { get; set; }
    public string OutputFolder { get; set; } = string.Empty;
    public bool UsePgDumpForPostgres { get; set; }
    public string PgDumpPath { get; set; } = string.Empty;
    public List<string>? SelectedTables { get; set; }
}

public class SqlExporter
{
    public void Export(SqlExportOptions options, Action<string>? onProgress = null)
    {
        Directory.CreateDirectory(options.OutputFolder);

        if (options.Config.Provider == DatabaseProvider.PostgreSql
            && options.UsePgDumpForPostgres
            && !string.IsNullOrWhiteSpace(options.PgDumpPath)
            && File.Exists(options.PgDumpPath))
        {
            ExportWithPgDump(options, onProgress);
            return;
        }

        ExportNative(options, onProgress);
    }

    private void ExportNative(SqlExportOptions options, Action<string>? onProgress)
    {
        var connStr = options.Config.BuildConnectionString();
        var reader = new DbSchemaReader(options.Config.Provider, connStr);
        onProgress?.Invoke("Lendo estrutura das tabelas...");
        var tables = reader.GetTables();

        if (options.SelectedTables != null && options.SelectedTables.Count > 0)
        {
            var filter = new HashSet<string>(options.SelectedTables, StringComparer.OrdinalIgnoreCase);
            tables = tables.Where(t => filter.Contains(t.Name)).ToList();
        }

        using var conn = DbSchemaReader.CreateConnection(options.Config.Provider, connStr);
        conn.Open();

        if (options.SeparateFilesPerTable)
        {
            int idx = 0;
            foreach (var table in tables)
            {
                idx++;
                onProgress?.Invoke($"Exportando tabela {idx}/{tables.Count}: {table.Name}...");
                var sb = new StringBuilder();
                AppendHeader(sb, options, table.Name);
                AppendTableScript(sb, conn, options.Config.Provider, table, options.Mode);
                if (options.Mode == SqlExportMode.Backup)
                    AppendFooter(sb, options.Config.Provider);

                string ext = options.Mode == SqlExportMode.Backup ? ".backup.sql" : ".sql";
                string filePath = Path.Combine(options.OutputFolder, $"{SanitizeFileName(table.Name)}{ext}");
                File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
            }
        }
        else
        {
            var sb = new StringBuilder();
            AppendHeader(sb, options, null);

            if (options.Mode == SqlExportMode.Backup)
            {
                sb.AppendLine(BeginTransaction(options.Config.Provider));
                sb.AppendLine();
            }

            int idx = 0;
            foreach (var table in tables)
            {
                idx++;
                onProgress?.Invoke($"Exportando tabela {idx}/{tables.Count}: {table.Name}...");
                AppendTableScript(sb, conn, options.Config.Provider, table, options.Mode);
            }

            if (options.Mode == SqlExportMode.Backup)
                AppendFooter(sb, options.Config.Provider);

            string dbName = string.IsNullOrWhiteSpace(options.Config.Database) ? "database" : SanitizeFileName(options.Config.Database);
            string suffix = options.Mode switch
            {
                SqlExportMode.StructureOnly => "_estrutura.sql",
                SqlExportMode.DataOnly => "_dados.sql",
                SqlExportMode.Backup => $"_backup_{DateTime.Now:yyyyMMdd_HHmmss}.sql",
                _ => "_completo.sql"
            };
            string filePath = Path.Combine(options.OutputFolder, dbName + suffix);
            File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
        }
    }

    private void AppendHeader(StringBuilder sb, SqlExportOptions options, string? tableName)
    {
        sb.AppendLine("-- =============================================================");
        sb.AppendLine($"-- dbMapper SQL Export ({options.Config.Provider.ToDisplayName()})");
        sb.AppendLine($"-- Banco: {options.Config.Database}");
        if (!string.IsNullOrWhiteSpace(tableName))
            sb.AppendLine($"-- Tabela: {tableName}");
        sb.AppendLine($"-- Modo: {options.Mode}");
        sb.AppendLine($"-- Gerado em: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine("-- =============================================================");
        sb.AppendLine();
    }

    private void AppendFooter(StringBuilder sb, DatabaseProvider provider)
    {
        sb.AppendLine(CommitTransaction(provider));
    }

    private void AppendTableScript(StringBuilder sb, DbConnection conn, DatabaseProvider provider, TableInfo table, SqlExportMode mode)
    {
        string qTable = QuoteIdent(provider, table.Name);

        if (mode == SqlExportMode.Backup)
        {
            sb.AppendLine($"-- Backup da tabela {table.Name}");
            sb.AppendLine(provider == DatabaseProvider.PostgreSql
                ? $"DROP TABLE IF EXISTS {qTable} CASCADE;"
                : $"DROP TABLE IF EXISTS {qTable};");
        }

        if (mode is SqlExportMode.StructureOnly or SqlExportMode.StructureAndData or SqlExportMode.Backup)
        {
            sb.AppendLine($"CREATE TABLE {qTable} (");
            var lines = new List<string>();
            foreach (var col in table.Columns)
            {
                lines.Add($"    {QuoteIdent(provider, col.Name)} {col.DataType}");
            }

            var pks = table.Columns.Where(c => c.IsPrimaryKey).Select(c => QuoteIdent(provider, c.Name)).ToList();
            if (pks.Count > 0)
            {
                lines.Add($"    PRIMARY KEY ({string.Join(", ", pks)})");
            }

            foreach (var fk in table.ForeignKeys)
            {
                lines.Add($"    FOREIGN KEY ({QuoteIdent(provider, fk.ColumnName)}) REFERENCES {QuoteIdent(provider, fk.ReferencedTable)} ({QuoteIdent(provider, fk.ReferencedColumn)})");
            }

            sb.AppendLine(string.Join(",\n", lines));
            sb.AppendLine(");");
            sb.AppendLine();
        }

        if (mode is SqlExportMode.DataOnly or SqlExportMode.StructureAndData or SqlExportMode.Backup)
        {
            AppendTableInserts(sb, conn, provider, table);
        }
    }

    private void AppendTableInserts(StringBuilder sb, DbConnection conn, DatabaseProvider provider, TableInfo table)
    {
        if (table.Columns.Count == 0)
            return;

        string qTable = QuoteIdent(provider, table.Name);
        var colNames = table.Columns.Select(c => QuoteIdent(provider, c.Name)).ToList();
        string colList = string.Join(", ", colNames);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {colList} FROM {qTable}";
        using var reader = cmd.ExecuteReader();

        int rowCount = 0;
        while (reader.Read())
        {
            var values = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                values[i] = FormatSqlValue(reader.GetValue(i), provider);
            }
            sb.AppendLine($"INSERT INTO {qTable} ({colList}) VALUES ({string.Join(", ", values)});");
            rowCount++;
        }

        if (rowCount > 0)
            sb.AppendLine();
    }

    private static string FormatSqlValue(object? val, DatabaseProvider provider)
    {
        if (val == null || val == DBNull.Value)
            return "NULL";

        return val switch
        {
            bool b => provider == DatabaseProvider.PostgreSql ? (b ? "TRUE" : "FALSE") : (b ? "1" : "0"),
            byte or sbyte or short or ushort or int or uint or long or ulong => Convert.ToString(val, CultureInfo.InvariantCulture)!,
            float or double or decimal => Convert.ToString(val, CultureInfo.InvariantCulture)!,
            DateTime dt => $"'{dt:yyyy-MM-dd HH:mm:ss}'",
            DateTimeOffset dto => $"'{dto:yyyy-MM-dd HH:mm:sszzz}'",
            byte[] bytes => provider switch
            {
                DatabaseProvider.PostgreSql => $"'\\x{Convert.ToHexString(bytes)}'",
                DatabaseProvider.MySql => $"X'{Convert.ToHexString(bytes)}'",
                DatabaseProvider.Sqlite => $"X'{Convert.ToHexString(bytes)}'",
                _ => $"0x{Convert.ToHexString(bytes)}"
            },
            _ => $"'{val.ToString()!.Replace("'", "''")}'"
        };
    }

    private static string QuoteIdent(DatabaseProvider provider, string ident) => provider switch
    {
        DatabaseProvider.MySql => $"`{ident.Replace("`", "``")}`",
        DatabaseProvider.SqlServer => $"[{ident.Replace("]", "]]")}]",
        _ => $"\"{ident.Replace("\"", "\"\"")}\""
    };

    private static string BeginTransaction(DatabaseProvider provider) => provider switch
    {
        DatabaseProvider.SqlServer => "BEGIN TRANSACTION;",
        _ => "BEGIN;"
    };

    private static string CommitTransaction(DatabaseProvider provider) => provider switch
    {
        DatabaseProvider.SqlServer => "COMMIT TRANSACTION;",
        _ => "COMMIT;"
    };

    private static string SanitizeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name;
    }

    private void ExportWithPgDump(SqlExportOptions options, Action<string>? onProgress)
    {
        onProgress?.Invoke("Executando pg_dump...");
        Environment.SetEnvironmentVariable("PGPASSWORD", options.Config.Password);
        try
        {
            string dbName = string.IsNullOrWhiteSpace(options.Config.Database) ? "database" : SanitizeFileName(options.Config.Database);
            string ext = options.Mode == SqlExportMode.Backup ? ".backup" : ".sql";
            string filePath = Path.Combine(options.OutputFolder, $"{dbName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");

            var args = new StringBuilder();
            args.Append($"--host={options.Config.Host} --port={(options.Config.Port > 0 ? options.Config.Port : 5432)} --username={options.Config.Username} --dbname={options.Config.Database} --no-password");

            switch (options.Mode)
            {
                case SqlExportMode.StructureOnly:
                    args.Append(" --schema-only");
                    break;
                case SqlExportMode.DataOnly:
                    args.Append(" --data-only --inserts");
                    break;
                case SqlExportMode.Backup:
                    args.Append(" --format=custom --blobs");
                    break;
                case SqlExportMode.StructureAndData:
                    args.Append(" --inserts");
                    break;
            }

            args.Append($" --file=\"{filePath}\"");

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = options.PgDumpPath,
                Arguments = args.ToString(),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }) ?? throw new InvalidOperationException("Não foi possível iniciar o pg_dump.");

            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                string err = process.StandardError.ReadToEnd();
                throw new Exception("pg_dump falhou: " + err);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PGPASSWORD", null);
        }
    }
}
