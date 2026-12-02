namespace dbMapper.Data;

public enum DatabaseProvider
{
    PostgreSql,
    MySql,
    SqlServer,
    Sqlite
}

public static class DatabaseProviderExtensions
{
    public static string ToDisplayName(this DatabaseProvider provider) => provider switch
    {
        DatabaseProvider.PostgreSql => "PostgreSQL",
        DatabaseProvider.MySql => "MySQL / MariaDB",
        DatabaseProvider.SqlServer => "SQL Server",
        DatabaseProvider.Sqlite => "SQLite",
        _ => "PostgreSQL"
    };

    public static int DefaultPort(this DatabaseProvider provider) => provider switch
    {
        DatabaseProvider.PostgreSql => 5432,
        DatabaseProvider.MySql => 3306,
        DatabaseProvider.SqlServer => 1433,
        DatabaseProvider.Sqlite => 0,
        _ => 5432
    };

    public static DatabaseProvider ParseProvider(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return DatabaseProvider.PostgreSql;

        return value.Trim().ToLowerInvariant() switch
        {
            "mysql" or "mysql / mariadb" or "mariadb" => DatabaseProvider.MySql,
            "sqlserver" or "sql server" or "mssql" => DatabaseProvider.SqlServer,
            "sqlite" => DatabaseProvider.Sqlite,
            _ => DatabaseProvider.PostgreSql
        };
    }
}
