using Mars.Data.Constants;
using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Mars.Data.PostgreSQL;

public static class MarsDatabaseInstaller
{
    private static readonly System.Reflection.Assembly Assembly = typeof(MarsDatabaseInstaller).Assembly;
    private static readonly string[] Scripts = Assembly.GetManifestResourceNames()
        .Where(name => name.Contains(".CmsMigrations.") && name.EndsWith(".sql", StringComparison.Ordinal))
        .Order(StringComparer.Ordinal).ToArray();

    public static string LatestCmsVersion => Scripts.Last().Split('.')[^2];

    public static async Task<bool> InstallAsync(string migrationConnection, string runtimeRole, CancellationToken cancellationToken = default)
    {
        var factory = new MarsDbContextPostgreSQLFactory(new()
        {
            ConnectionString = migrationConnection,
            ProviderName = DatabaseProviderConstants.PostgreSQL,
        });
        await using var db = factory.CreateInstance();
        return await db.MigrateMarsAsync(cancellationToken, runtimeRole);
    }

    public static async Task<bool> MigrateMarsAsync(this MarsDbContext db, CancellationToken cancellationToken = default,
        string? runtimeRole = null)
    {
        var changed = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any();
        await db.Database.MigrateAsync(cancellationToken);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            SELECT pg_advisory_xact_lock(hashtext('mars.cms.migrations'));
            CREATE SCHEMA IF NOT EXISTS cms;
            CREATE TABLE IF NOT EXISTS cms.schema_migrations (
                version text PRIMARY KEY, installed_at timestamptz NOT NULL DEFAULT now()
            );
            """, cancellationToken);
        var applied = await db.Database.SqlQueryRaw<string>("SELECT version FROM cms.schema_migrations ORDER BY version")
            .ToListAsync(cancellationToken);
        var versions = Scripts.Select(name => name.Split('.')[^2]).ToArray();
        if (!applied.SequenceEqual(versions.Take(applied.Count)))
            throw new InvalidOperationException("Unexpected CMS migration history for this Mars version.");

        foreach (var resource in Scripts.Skip(applied.Count))
        {
            using var reader = new StreamReader(Assembly.GetManifestResourceStream(resource)!);
            var sql = await reader.ReadToEndAsync(cancellationToken);
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await db.Database.ExecuteSqlAsync($"INSERT INTO cms.schema_migrations(version) VALUES ({resource.Split('.')[^2]})", cancellationToken);
            changed = true;
        }

        if (runtimeRole is not null)
        {
            await db.Database.ExecuteSqlAsync($"CALL cms.grant_runtime_access({runtimeRole}::name)", cancellationToken);
            await db.Database.ExecuteSqlAsync($"CALL core.grant_user_storage_access({runtimeRole}::name)", cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return changed;
    }
}
