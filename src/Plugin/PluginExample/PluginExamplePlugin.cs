using Mars.Options.Abstractions.Services;
using Mars.Plugin.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using PluginExample;
using PluginExample.Data;
using PluginExample.Data.Seeds;
using PluginExample.Options;

[assembly: MarsPlugin(typeof(PluginExamplePlugin))]

namespace PluginExample;

public class PluginExamplePlugin : MarsPlugin, IPluginDatabaseMigrator
{
    public const string PluginName = "PluginExample";
    public const string PluginNameFullName = "PackageName.PluginExample";

    public override void ConfigureWebApplicationBuilder(WebApplicationBuilder builder, PluginSettings settings)
    {
        var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")!;

        builder.Services.AddTransient<MyPluginDbContext>(sp =>
        {
            return MyPluginDbContext.CreateInstance(connectionString);
        });

    }

    public override void ConfigureWebApplication(WebApplication app, PluginSettings settings)
    {
        var logger = app.Services.GetRequiredService<ILogger<PluginExamplePlugin>>();
        logger.LogWarning("> Example1Plugin - Work!!!!");

        var op = app.Services.GetRequiredService<IOptionService>();

        op.RegisterOption<PluginExampleOption1>(appendToInitialSiteData: true);
        op.SaveOption(new PluginExampleOption1 { Value = "200" });
        op.SetConstOption(new PluginConstOption2() { Value = "222" }, appendToInitialSiteData: true);

        // минимал-апи плагина: обычный эндпоинт и с резолвом сервиса из DI
        app.MapGet("/api/PluginExample/Ping", () => "pong");
        app.MapGet("/api/PluginExample/OptionValue", (IOptionService optionService) => optionService.GetOption<PluginExampleOption1>().Value);
    }

    public async Task ApplyMigrations(IServiceProvider rootServices, IConfiguration configuration, PluginSettings settings)
    {
        using var serviceScope = rootServices.CreateScope();
        var runtime = configuration.GetConnectionString("DefaultConnection")!;
        var migration = configuration.GetConnectionString("MigrationConnection");
        await using var ef = MyPluginDbContext.CreateInstance(migration ?? runtime);
        if (!ef.Database.GetMigrations().Any())
            throw new InvalidOperationException("Plugin migrations are missing.");

        if ((await ef.Database.GetPendingMigrationsAsync()).Any())
            await ef.Database.MigrateAsync();

        if (migration is not null)
        {
            var username = new NpgsqlConnectionStringBuilder(runtime).Username
                ?? throw new InvalidOperationException("A runtime username is required.");
            using var builder = new NpgsqlCommandBuilder();
            var role = builder.QuoteIdentifier(username);
            var grants = $"""
                GRANT USAGE ON SCHEMA "PackageName.PluginExample" TO {role};
                GRANT SELECT ON "PackageName.PluginExample"."__PluginEFMigrationsHistory" TO {role};
                GRANT SELECT, INSERT, UPDATE, DELETE ON "PackageName.PluginExample".news TO {role};
                """;
            await ef.Database.ExecuteSqlRawAsync(grants);
        }

        await using var appDb = MyPluginDbContext.CreateInstance(runtime);
        await PluginNewsSeed.SeedFirstData(appDb, serviceScope.ServiceProvider, configuration, settings.ContentRootPath);
    }
}
