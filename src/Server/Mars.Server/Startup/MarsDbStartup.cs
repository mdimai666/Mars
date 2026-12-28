using System.Reflection;
using System.Text.Json;
using Mars.Data.PostgreSQL;
using Mars.Data.Contexts;
using Mars.Data.Seeding;
using Mars.Server.Abstractions.Startup;
using Mars.Server.Models;
using Mars.Server.Seeding;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Mars.Server.Startup;

public static class MarsDbStartup
{
    public const string MigrationStateFileName = ".migration-state";

    // Увеличивать при изменении сид-логики: сид отработает без новой миграции
    public const int SeedDataVersion = 1;

    static readonly JsonSerializerOptions StateJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    class DatabaseMigrationState
    {
        public string LastMigration { get; set; } = string.Empty;
        public int SeedVersion { get; set; }
        public string AppVersion { get; set; } = string.Empty;
        public DatabaseTarget? Target { get; set; }
    }

    sealed record DatabaseTarget(string Host, int Port, string Database, string? SearchPath);

    /// <summary>
    /// Дешёвая проверка файла состояния до создания DbContext: если последняя миграция,
    /// версия сида и версия приложения совпадают, миграции и сид можно пропустить.
    /// </summary>
    public static bool IsDatabaseStateCurrent(this IServiceProvider services, IConfiguration configuration)
    {
        var migrateOptions = configuration.GetSection(AppDatabaseMigrationOptions.SectionName).Get<AppDatabaseMigrationOptions>();
        if (migrateOptions is not { AutoMigrate: true }) return false;

        var state = ReadMigrationState();
        var target = GetDatabaseTarget(configuration);
        if (state is null || target is null || state.Target != target) return false;

        var lastMigration = GetLastMigrationId(services);
        if (lastMigration is null) return false;

        return state.LastMigration == lastMigration
               && state.SeedVersion == SeedDataVersion
               && state.AppVersion == GetAppVersion(services);
    }

    public static void SaveDatabaseState(this IServiceProvider services, IConfiguration configuration, ILogger? logger = null)
    {
        try
        {
            var lastMigration = GetLastMigrationId(services);
            var target = GetDatabaseTarget(configuration);
            if (lastMigration is null || target is null) return;

            var path = GetMigrationStateFilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var state = new DatabaseMigrationState
            {
                LastMigration = lastMigration,
                SeedVersion = SeedDataVersion,
                AppVersion = GetAppVersion(services),
                Target = target,
            };
            File.WriteAllText(path, JsonSerializer.Serialize(state, StateJsonOptions));
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Cannot save database migration state.");
        }
    }

    static DatabaseMigrationState? ReadMigrationState()
    {
        try
        {
            var path = GetMigrationStateFilePath();
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<DatabaseMigrationState>(File.ReadAllText(path), StateJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    static string GetMigrationStateFilePath() =>
        Path.Combine(Directory.GetCurrentDirectory(), "data", MigrationStateFileName);

    static DatabaseTarget? GetDatabaseTarget(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString)) return null;

        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.Database))
            return null;

        return new(settings.Host, settings.Port, settings.Database, settings.SearchPath);
    }

    static string GetAppVersion(IServiceProvider services) =>
        services.GetService<IMarsStartupInfo>()?.Version ?? string.Empty;

    /// <summary>
    /// Последний ID миграции из сборки фабрики DbContext: атрибуты [Migration] читаются
    /// рефлексией, без создания DbContext и построения EF-модели.
    /// </summary>
    static string? GetLastMigrationId(IServiceProvider services)
    {
        try
        {
            var factory = services.GetService<IMarsDbContextFactory>();
            if (factory is null) return null;

            var ids = factory.GetType().Assembly.GetTypes()
                .Select(t => t.GetCustomAttribute<MigrationAttribute>()?.Id)
                .Where(id => !string.IsNullOrEmpty(id))
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();

            return ids.Count > 0 ? ids[^1] + "/" + MarsDatabaseInstaller.LatestCmsVersion : null;
        }
        catch
        {
            return null;
        }
    }

    public static async Task<bool> MigrateAsync(IServiceProvider services, IConfiguration configuration, ILogger logger)
    {
        logger.LogInformation("Applying core and CMS migrations");
        if (configuration.GetConnectionString("MigrationConnection") is { Length: > 0 } migration)
        {
            var runtime = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("DefaultConnection"));
            return await MarsDatabaseInstaller.InstallAsync(migration, runtime.Username
                ?? throw new InvalidOperationException("A runtime username is required."));
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MarsDbContext>();
        return await db.MigrateMarsAsync();
    }

    public static IServiceProvider MarsAutoMigrateCheck(this IServiceProvider services, IConfiguration configuration, ILogger logger, out bool migrated)
    {
        migrated = configuration.GetValue<bool>("AppDatabaseMigrationOptions:AutoMigrate")
            && MigrateAsync(services, configuration, logger).GetAwaiter().GetResult();
        return services;
    }

    // replace by Standard Entity framework migrations
    public static IServiceProvider SeedData(this IServiceProvider services, IConfiguration configuration, ILogger logger, bool migrated)
    {
        using var serviceScope = services.CreateScope();
        using var marsDbContext = serviceScope.ServiceProvider.GetRequiredService<MarsDbContext>();
        if (migrated)
        {
            //
        }
        SeedDataAsync(marsDbContext, serviceScope.ServiceProvider, configuration, logger).ConfigureAwait(false).GetAwaiter().GetResult();
        marsDbContext.ChangeTracker.Clear();
        return services;
    }

    static async Task SeedDataAsync(MarsDbContext marsDbContext, IServiceProvider services, IConfiguration configuration, ILogger logger)
    {
        services.GetRequiredService<ISeedFirstOptionHandler>().Seed(configuration);

        var handlers = services.GetServices<ISeedDataHandler>().OrderBy(h => h.Order);
        foreach (var handler in handlers)
            await handler.SeedAsync(marsDbContext, services, configuration);
    }
}
