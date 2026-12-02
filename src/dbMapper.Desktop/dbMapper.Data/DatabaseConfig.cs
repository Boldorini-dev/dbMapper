using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace dbMapper.Data;

public class DatabaseConfig
{
    public DatabaseProvider Provider { get; set; } = DatabaseProvider.PostgreSql;
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5432;
    public string Database { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;

    public string BuildConnectionString()
    {
        return Provider switch
        {
            DatabaseProvider.PostgreSql => new NpgsqlConnectionStringBuilder
            {
                Host = Host,
                Port = Port > 0 ? Port : 5432,
                Database = Database,
                Username = Username,
                Password = Password
            }.ConnectionString,

            DatabaseProvider.MySql => new MySqlConnectionStringBuilder
            {
                Server = Host,
                Port = (uint)(Port > 0 ? Port : 3306),
                Database = Database,
                UserID = Username,
                Password = Password
            }.ConnectionString,

            DatabaseProvider.SqlServer => new SqlConnectionStringBuilder
            {
                DataSource = Port > 0 ? $"{Host},{Port}" : Host,
                InitialCatalog = Database,
                UserID = Username,
                Password = Password,
                TrustServerCertificate = true,
                IntegratedSecurity = string.IsNullOrWhiteSpace(Username)
            }.ConnectionString,

            DatabaseProvider.Sqlite => new SqliteConnectionStringBuilder
            {
                DataSource = string.IsNullOrWhiteSpace(FilePath) ? Database : FilePath
            }.ConnectionString,

            _ => throw new NotSupportedException($"Provider não suportado: {Provider}")
        };
    }

    public static DatabaseConfig LoadFromAppSettings(string appSettingsPath)
    {
        var config = new DatabaseConfig();
        if (!File.Exists(appSettingsPath))
            return config;

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(appSettingsPath))?.AsObject();
            if (root == null)
                return config;

            var providerStr = root["DatabaseProvider"]?.GetValue<string>();
            config.Provider = DatabaseProviderExtensions.ParseProvider(providerStr);

            var connStrings = root["ConnectionStrings"]?.AsObject();
            if (connStrings == null)
                return config;

            string? connStr = config.Provider switch
            {
                DatabaseProvider.PostgreSql => connStrings["Postgres"]?.GetValue<string>() ?? connStrings["Default"]?.GetValue<string>(),
                DatabaseProvider.MySql => connStrings["MySql"]?.GetValue<string>() ?? connStrings["Default"]?.GetValue<string>(),
                DatabaseProvider.SqlServer => connStrings["SqlServer"]?.GetValue<string>() ?? connStrings["Default"]?.GetValue<string>(),
                DatabaseProvider.Sqlite => connStrings["Sqlite"]?.GetValue<string>() ?? connStrings["Default"]?.GetValue<string>(),
                _ => connStrings["Postgres"]?.GetValue<string>()
            };

            if (string.IsNullOrWhiteSpace(connStr))
                return config;

            PopulateFromConnectionString(config, connStr);
        }
        catch
        {
            // Keep defaults on parse error
        }

        return config;
    }

    public static void PopulateFromConnectionString(DatabaseConfig config, string connectionString)
    {
        switch (config.Provider)
        {
            case DatabaseProvider.PostgreSql:
            {
                var b = new NpgsqlConnectionStringBuilder(connectionString);
                config.Host = b.Host ?? "localhost";
                config.Port = b.Port;
                config.Database = b.Database ?? string.Empty;
                config.Username = b.Username ?? string.Empty;
                config.Password = b.Password ?? string.Empty;
                break;
            }
            case DatabaseProvider.MySql:
            {
                var b = new MySqlConnectionStringBuilder(connectionString);
                config.Host = b.Server ?? "localhost";
                config.Port = (int)b.Port;
                config.Database = b.Database ?? string.Empty;
                config.Username = b.UserID ?? string.Empty;
                config.Password = b.Password ?? string.Empty;
                break;
            }
            case DatabaseProvider.SqlServer:
            {
                var b = new SqlConnectionStringBuilder(connectionString);
                var ds = b.DataSource ?? "localhost";
                if (ds.Contains(','))
                {
                    var parts = ds.Split(',', 2);
                    config.Host = parts[0];
                    config.Port = int.TryParse(parts[1], out var p) ? p : 1433;
                }
                else
                {
                    config.Host = ds;
                    config.Port = 1433;
                }
                config.Database = b.InitialCatalog ?? string.Empty;
                config.Username = b.UserID ?? string.Empty;
                config.Password = b.Password ?? string.Empty;
                break;
            }
            case DatabaseProvider.Sqlite:
            {
                var b = new SqliteConnectionStringBuilder(connectionString);
                config.FilePath = b.DataSource ?? string.Empty;
                config.Database = Path.GetFileNameWithoutExtension(config.FilePath);
                config.Port = 0;
                break;
            }
        }
    }

    public void SaveToAppSettings(string appSettingsPath)
    {
        JsonObject root = File.Exists(appSettingsPath)
            ? (JsonNode.Parse(File.ReadAllText(appSettingsPath))?.AsObject() ?? new JsonObject())
            : new JsonObject();

        root["DatabaseProvider"] = Provider.ToString();

        var connStrings = root["ConnectionStrings"] as JsonObject;
        if (connStrings == null)
        {
            connStrings = new JsonObject();
            root["ConnectionStrings"] = connStrings;
        }

        string connStr = BuildConnectionString();
        string key = Provider switch
        {
            DatabaseProvider.PostgreSql => "Postgres",
            DatabaseProvider.MySql => "MySql",
            DatabaseProvider.SqlServer => "SqlServer",
            DatabaseProvider.Sqlite => "Sqlite",
            _ => "Postgres"
        };

        connStrings[key] = connStr;
        connStrings["Default"] = connStr;

        File.WriteAllText(appSettingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
