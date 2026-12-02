using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace dbMapper.Data;

public class DbSchemaReader
{
    private readonly DatabaseProvider _provider;
    private readonly string _connectionString;

    public DbSchemaReader(DatabaseProvider provider, string connectionString)
    {
        _provider = provider;
        _connectionString = connectionString;
    }

    public DbSchemaReader(string connectionString)
        : this(DatabaseProvider.PostgreSql, connectionString)
    {
    }

    public static DbConnection CreateConnection(DatabaseProvider provider, string connectionString) => provider switch
    {
        DatabaseProvider.PostgreSql => new NpgsqlConnection(connectionString),
        DatabaseProvider.MySql => new MySqlConnection(connectionString),
        DatabaseProvider.SqlServer => new SqlConnection(connectionString),
        DatabaseProvider.Sqlite => new SqliteConnection(connectionString),
        _ => throw new NotSupportedException($"Provider não suportado: {provider}")
    };

    public void TestConnection()
    {
        using var conn = CreateConnection(_provider, _connectionString);
        conn.Open();
    }

    public List<TableInfo> GetTables() => _provider switch
    {
        DatabaseProvider.PostgreSql => GetPostgresTables(),
        DatabaseProvider.MySql => GetMySqlTables(),
        DatabaseProvider.SqlServer => GetSqlServerTables(),
        DatabaseProvider.Sqlite => GetSqliteTables(),
        _ => throw new NotSupportedException($"Provider não suportado: {_provider}")
    };

    private List<TableInfo> GetPostgresTables()
    {
        var tableMap = new Dictionary<string, TableInfo>(StringComparer.OrdinalIgnoreCase);
        using var conn = new NpgsqlConnection(_connectionString);
        conn.Open();

        using (var cmd = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' ORDER BY table_name;", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                string name = reader.GetString(0);
                tableMap[name] = new TableInfo { Name = name };
            }
        }

        // Single query for all columns (eliminates N+1)
        using (var cmd = new NpgsqlCommand(
            @"SELECT table_name, column_name, data_type
              FROM information_schema.columns
              WHERE table_schema = 'public'
              ORDER BY table_name, ordinal_position;", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                string tName = reader.GetString(0);
                if (tableMap.TryGetValue(tName, out var table))
                {
                    table.Columns.Add(new ColumnInfo
                    {
                        Name = reader.GetString(1),
                        DataType = reader.GetString(2)
                    });
                }
            }
        }

        var primaryKeys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = new NpgsqlCommand(
            @"SELECT kcu.table_name, kcu.column_name
              FROM information_schema.table_constraints tc
              JOIN information_schema.key_column_usage kcu
                ON tc.constraint_name = kcu.constraint_name
               AND tc.table_schema = kcu.table_schema
              WHERE tc.constraint_type = 'PRIMARY KEY'
                AND tc.table_schema = 'public';", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                AddToSet(primaryKeys, reader.GetString(0), reader.GetString(1));
        }

        var foreignKeys = new List<(string Table, string Column, string RefTable, string RefColumn)>();
        using (var cmd = new NpgsqlCommand(
            @"SELECT tc.table_name,
                     kcu.column_name,
                     ccu.table_name AS foreign_table_name,
                     ccu.column_name AS foreign_column_name
              FROM information_schema.table_constraints tc
              JOIN information_schema.key_column_usage kcu
                ON tc.constraint_name = kcu.constraint_name
               AND tc.table_schema = kcu.table_schema
              JOIN information_schema.constraint_column_usage ccu
                ON ccu.constraint_name = tc.constraint_name
               AND ccu.table_schema = tc.table_schema
              WHERE tc.constraint_type = 'FOREIGN KEY'
                AND tc.table_schema = 'public';", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                foreignKeys.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        var tables = tableMap.Values.ToList();
        ApplyKeys(tables, primaryKeys, foreignKeys);
        return tables;
    }

    private List<TableInfo> GetMySqlTables()
    {
        var tableMap = new Dictionary<string, TableInfo>(StringComparer.OrdinalIgnoreCase);
        using var conn = new MySqlConnection(_connectionString);
        conn.Open();

        using (var cmd = new MySqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_type = 'BASE TABLE' ORDER BY table_name;", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                string name = reader.GetString(0);
                tableMap[name] = new TableInfo { Name = name };
            }
        }

        // Single query for all columns
        using (var cmd = new MySqlCommand(
            @"SELECT table_name, column_name, column_type
              FROM information_schema.columns
              WHERE table_schema = DATABASE()
              ORDER BY table_name, ordinal_position;", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                string tName = reader.GetString(0);
                if (tableMap.TryGetValue(tName, out var table))
                {
                    table.Columns.Add(new ColumnInfo
                    {
                        Name = reader.GetString(1),
                        DataType = reader.GetString(2)
                    });
                }
            }
        }

        var primaryKeys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = new MySqlCommand(
            @"SELECT table_name, column_name
              FROM information_schema.key_column_usage
              WHERE table_schema = DATABASE() AND constraint_name = 'PRIMARY';", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                AddToSet(primaryKeys, reader.GetString(0), reader.GetString(1));
        }

        var foreignKeys = new List<(string Table, string Column, string RefTable, string RefColumn)>();
        using (var cmd = new MySqlCommand(
            @"SELECT table_name, column_name, referenced_table_name, referenced_column_name
              FROM information_schema.key_column_usage
              WHERE table_schema = DATABASE() AND referenced_table_name IS NOT NULL;", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                foreignKeys.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        var tables = tableMap.Values.ToList();
        ApplyKeys(tables, primaryKeys, foreignKeys);
        return tables;
    }

    private List<TableInfo> GetSqlServerTables()
    {
        var tableMap = new Dictionary<string, TableInfo>(StringComparer.OrdinalIgnoreCase);
        using var conn = new SqlConnection(_connectionString);
        conn.Open();

        using (var cmd = new SqlCommand(
            "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' ORDER BY TABLE_NAME;", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                string name = reader.GetString(0);
                tableMap[name] = new TableInfo { Name = name };
            }
        }

        // Single query for all columns
        using (var cmd = new SqlCommand(
            @"SELECT TABLE_NAME, COLUMN_NAME, DATA_TYPE
              FROM INFORMATION_SCHEMA.COLUMNS
              ORDER BY TABLE_NAME, ORDINAL_POSITION;", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                string tName = reader.GetString(0);
                if (tableMap.TryGetValue(tName, out var table))
                {
                    table.Columns.Add(new ColumnInfo
                    {
                        Name = reader.GetString(1),
                        DataType = reader.GetString(2)
                    });
                }
            }
        }

        var primaryKeys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = new SqlCommand(
            @"SELECT ku.TABLE_NAME, ku.COLUMN_NAME
              FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS tc
              JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE ku
                ON tc.CONSTRAINT_NAME = ku.CONSTRAINT_NAME
              WHERE tc.CONSTRAINT_TYPE = 'PRIMARY KEY';", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                AddToSet(primaryKeys, reader.GetString(0), reader.GetString(1));
        }

        var foreignKeys = new List<(string Table, string Column, string RefTable, string RefColumn)>();
        using (var cmd = new SqlCommand(
            @"SELECT tp.name AS TableName,
                     cp.name AS ColumnName,
                     tr.name AS RefTableName,
                     cr.name AS RefColumnName
              FROM sys.foreign_keys fk
              JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
              JOIN sys.tables tp ON fkc.parent_object_id = tp.object_id
              JOIN sys.columns cp ON fkc.parent_object_id = cp.object_id AND fkc.parent_column_id = cp.column_id
              JOIN sys.tables tr ON fkc.referenced_object_id = tr.object_id
              JOIN sys.columns cr ON fkc.referenced_object_id = cr.object_id AND fkc.referenced_column_id = cr.column_id;", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                foreignKeys.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        var tables = tableMap.Values.ToList();
        ApplyKeys(tables, primaryKeys, foreignKeys);
        return tables;
    }

    private List<TableInfo> GetSqliteTables()
    {
        var tables = new List<TableInfo>();
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using (var cmd = new SqliteCommand(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;", conn))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                tables.Add(new TableInfo { Name = reader.GetString(0) });
        }

        var primaryKeys = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var foreignKeys = new List<(string Table, string Column, string RefTable, string RefColumn)>();

        foreach (var table in tables)
        {
            string escaped = table.Name.Replace("\"", "\"\"");
            using (var cmd = new SqliteCommand($"PRAGMA table_info(\"{escaped}\");", conn))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    string colName = reader.GetString(1);
                    string colType = reader.IsDBNull(2) ? "TEXT" : reader.GetString(2);
                    bool isPk = reader.GetInt32(5) > 0;
                    table.Columns.Add(new ColumnInfo
                    {
                        Name = colName,
                        DataType = string.IsNullOrWhiteSpace(colType) ? "TEXT" : colType,
                        IsPrimaryKey = isPk
                    });
                    if (isPk)
                        AddToSet(primaryKeys, table.Name, colName);
                }
            }

            using (var cmd = new SqliteCommand($"PRAGMA foreign_key_list(\"{escaped}\");", conn))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    string refTable = reader.GetString(2);
                    string fromCol = reader.GetString(3);
                    string toCol = reader.IsDBNull(4) ? "id" : reader.GetString(4);
                    foreignKeys.Add((table.Name, fromCol, refTable, toCol));
                }
            }
        }

        ApplyKeys(tables, primaryKeys, foreignKeys);
        return tables;
    }

    private static void AddToSet(Dictionary<string, HashSet<string>> dict, string key, string value)
    {
        if (!dict.TryGetValue(key, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            dict[key] = set;
        }
        set.Add(value);
    }

    private static void ApplyKeys(
        List<TableInfo> tables,
        Dictionary<string, HashSet<string>> primaryKeys,
        List<(string Table, string Column, string RefTable, string RefColumn)> foreignKeys)
    {
        var fkByTable = foreignKeys
            .GroupBy(fk => fk.Table, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var table in tables)
        {
            primaryKeys.TryGetValue(table.Name, out var pkSet);
            fkByTable.TryGetValue(table.Name, out var fksForTable);
            fksForTable ??= new List<(string Table, string Column, string RefTable, string RefColumn)>();

            table.ForeignKeys = fksForTable.Select(fk => new ForeignKeyInfo
            {
                ColumnName = fk.Column,
                ReferencedTable = fk.RefTable,
                ReferencedColumn = fk.RefColumn
            }).ToList();

            var fkByCol = fksForTable
                .GroupBy(x => x.Column, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var col in table.Columns)
            {
                if (pkSet != null && pkSet.Contains(col.Name))
                    col.IsPrimaryKey = true;

                if (fkByCol.TryGetValue(col.Name, out var fk))
                {
                    col.IsForeignKey = true;
                    col.ReferencesTable = fk.RefTable;
                    col.ReferencesColumn = fk.RefColumn;
                }
            }
        }
    }
}
