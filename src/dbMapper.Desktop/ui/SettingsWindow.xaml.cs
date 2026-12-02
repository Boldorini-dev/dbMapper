using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using dbMapper.Data;

namespace dbMapper.UI;

public partial class SettingsWindow : Window
{
    private readonly string _appSettingsPath;
    private bool _isLoading;

    public SettingsWindow(string appSettingsPath)
    {
        InitializeComponent();
        _appSettingsPath = appSettingsPath;
        LoadCurrentSettings();
    }

    private void LoadCurrentSettings()
    {
        _isLoading = true;
        try
        {
            var config = DatabaseConfig.LoadFromAppSettings(_appSettingsPath);
            SelectProviderItem(config.Provider);
            HostTextBox.Text = config.Host;
            PortTextBox.Text = config.Port > 0 ? config.Port.ToString() : config.Provider.DefaultPort().ToString();
            DatabaseTextBox.Text = config.Database;
            UsernameTextBox.Text = config.Username;
            PasswordTextBox.Password = config.Password;
            SqliteFilePathTextBox.Text = config.FilePath;
            UpdateFieldsVisibility(config.Provider);
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void SelectProviderItem(DatabaseProvider provider)
    {
        string tag = provider.ToString();
        foreach (ComboBoxItem item in ProviderComboBox.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                item.IsSelected = true;
                return;
            }
        }
        ProviderComboBox.SelectedIndex = 0;
    }

    private DatabaseProvider GetSelectedProvider()
    {
        var tag = (ProviderComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return DatabaseProviderExtensions.ParseProvider(tag);
    }

    private void OnProviderSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || ServerFieldsPanel == null || SqliteFieldsPanel == null)
            return;

        var provider = GetSelectedProvider();
        UpdateFieldsVisibility(provider);

        int defaultPort = provider.DefaultPort();
        if (defaultPort > 0)
            PortTextBox.Text = defaultPort.ToString();
    }

    private void UpdateFieldsVisibility(DatabaseProvider provider)
    {
        bool isSqlite = provider == DatabaseProvider.Sqlite;
        ServerFieldsPanel.Visibility = isSqlite ? Visibility.Collapsed : Visibility.Visible;
        SqliteFieldsPanel.Visibility = isSqlite ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnBrowseSqliteClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Selecionar banco de dados SQLite",
            Filter = "SQLite Database (*.db;*.sqlite;*.sqlite3)|*.db;*.sqlite;*.sqlite3|Todos os arquivos (*.*)|*.*"
        };
        if (dialog.ShowDialog() == true)
        {
            SqliteFilePathTextBox.Text = dialog.FileName;
        }
    }

    private DatabaseConfig? BuildConfigFromUi()
    {
        var provider = GetSelectedProvider();
        if (provider == DatabaseProvider.Sqlite)
        {
            string filePath = SqliteFilePathTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(filePath))
            {
                MessageBox.Show("Selecione o arquivo do banco SQLite.", "Configurações", MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }
            return new DatabaseConfig
            {
                Provider = provider,
                FilePath = filePath,
                Database = System.IO.Path.GetFileNameWithoutExtension(filePath)
            };
        }

        if (!int.TryParse(PortTextBox.Text.Trim(), out int port) || port <= 0)
        {
            MessageBox.Show("Porta inválida.", "Configurações", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        return new DatabaseConfig
        {
            Provider = provider,
            Host = HostTextBox.Text.Trim(),
            Port = port,
            Database = DatabaseTextBox.Text.Trim(),
            Username = UsernameTextBox.Text.Trim(),
            Password = PasswordTextBox.Password
        };
    }

    private void OnTestConnectionClick(object sender, RoutedEventArgs e)
    {
        var config = BuildConfigFromUi();
        if (config == null)
            return;

        try
        {
            var reader = new DbSchemaReader(config.Provider, config.BuildConnectionString());
            reader.TestConnection();
            TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
            TestStatusText.Text = $"Conexão com {config.Provider.ToDisplayName()} realizada com sucesso!";
        }
        catch (Exception ex)
        {
            TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            TestStatusText.Text = "Falha na conexão: " + ex.Message;
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var config = BuildConfigFromUi();
        if (config == null)
            return;

        config.SaveToAppSettings(_appSettingsPath);
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
