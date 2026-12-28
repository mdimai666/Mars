using System.Text.Json;
using Mars.Data.PostgreSQL;
using Mars.SiteEngine.Contracts.Options;
using Mars.SiteEngine.Host.Services;
using Npgsql;

namespace Mars.Setup;

public class SetupService
{
    public string ConfigPath { get => field ?? SetupWizardHost.WizardConfigPath; init; }
    public bool DatabaseInstalled { get; private set; }

    // Intermediate data collected during wizard steps
    public string DbHost { get; set; } = "127.0.0.1";
    public int DbPort { get; set; } = 5432;
    public string DbName { get; set; } = "mars";
    public string DbUser { get; set; } = "mars_runtime";
    public string DbPassword { get; set; } = "";

    public string SiteUrl { get; set; } = "";
    public string SiteName { get; set; } = "Mars";
    public string SiteDescription { get; set; } = "";
    public string LoggingLevel { get; set; } = "Information";

    /// <summary>
    /// Выбор фронта: имя стартового шаблона (default/landing/...) или <see cref="FrontsOption.ExistingFrontChoice"/>.
    /// </summary>
    public string FrontChoice { get; set; } = FrontTemplateService.DefaultTemplateName;
    public string FrontPath { get; set; } = "";
    public string FrontEngineId { get; set; } = FrontItem.HandlebarsEngine;

    /// <summary>
    /// Доступные стартовые шаблоны фронтов (папки в Res/front_templates, кроме служебного admin).
    /// </summary>
    public IReadOnlyList<string> GetAvailableFrontTemplates()
    {
        var root = Path.Combine(Directory.GetCurrentDirectory(), "Res", "front_templates");
        if (!Directory.Exists(root)) return [];

        return Directory.GetDirectories(root)
            .Select(dir => Path.GetFileName(dir)!)
            .Where(name => !string.Equals(name, FrontTemplateService.AdminTemplateName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name)
            .ToList();
    }

    public string AdminEmail { get; set; } = "admin@example.com";
    public string AdminPassword { get; set; } = "";
    public string AdminFirstName { get; set; } = "Admin";

    private static NpgsqlConnectionStringBuilder Connection(string host, int port, string database, string username, string password)
        => new() { Host = host, Port = port, Database = database, Username = username, Password = password };

    public async Task InstallDatabaseAsync(string host, int port, string database, string runtimeUser,
        string migrator, string migrationPassword, string owner)
    {
        DatabaseInstalled = false;
        var settings = Connection(host, port, database, migrator, migrationPassword);
        settings.Pooling = false;
        if (!string.IsNullOrWhiteSpace(owner))
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(owner, @"\A[a-z_][a-z0-9_]{0,62}\z"))
                throw new ArgumentException("Некорректное имя роли владельца.");
            settings.Options = $"-c role={owner}";
        }
        await MarsDatabaseInstaller.InstallAsync(settings.ConnectionString, runtimeUser);
        DatabaseInstalled = true;
    }

    public async Task<(bool Success, string Message)> TestDatabaseConnectionAsync(
        string host, int port, string database, string username, string password)
    {
        var connectionString = Connection(host, port, database, username, password).ConnectionString;

        try
        {
            using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT version();";
            var version = (await cmd.ExecuteScalarAsync())?.ToString() ?? "unknown";

            return (true, $"Подключение успешно! PostgreSQL версия: {version}");
        }
        catch (Exception ex)
        {
            return (false, $"Ошибка подключения: {ex.Message}");
        }
    }

    public void WriteLocalConfig()
    {
        var fullConfigPath = Path.GetFullPath(ConfigPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullConfigPath)!);

        var config = new Dictionary<string, object>
        {
            ["ConnectionStrings"] = new Dictionary<string, string>
            {
                ["DefaultConnection"] = Connection(DbHost, DbPort, DbName, DbUser, DbPassword).ConnectionString
            },
            ["AppDatabaseMigrationOptions"] = new { AutoMigrate = false },
            ["Setup"] = new Dictionary<string, string>
            {
                ["AdminEmail"] = AdminEmail,
                ["AdminPassword"] = AdminPassword,
                ["AdminFirstName"] = AdminFirstName,
                ["SiteUrl"] = SiteUrl,
                ["SiteName"] = SiteName,
                ["SiteDescription"] = SiteDescription,
                // выбор фронта в визарде — подбирает AppFrontMigration.EnsureDefaultFront при первом старте
                ["FrontChoice"] = FrontChoice,
                ["FrontPath"] = FrontPath,
                ["FrontEngineId"] = FrontEngineId
            },
            ["Logging"] = new Dictionary<string, object>
            {
                ["LogLevel"] = new Dictionary<string, string>
                {
                    ["Default"] = LoggingLevel
                }
            }
        };

        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(fullConfigPath, json);
    }
}
