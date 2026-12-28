using Mars.Data.Contexts;
using Mars.Data.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Mars.Data.PostgreSQL;

public class MarsDbContextPostgreSQLFactory(DatabaseConnectionOpt connectionOpt) : IMarsDbContextFactory
{
    private readonly object _optionsLock = new();
    private DbContextOptions<MarsDbContext>? _options;

    public void OptionsBuilderAction(DbContextOptionsBuilder optionsBuilder)
    {
#pragma warning disable CS0618 // Type or member is obsolete
        NpgsqlConnection.GlobalTypeMapper.UseJsonNet();
        NpgsqlConnection.GlobalTypeMapper.EnableDynamicJson();
#pragma warning restore CS0618 // Type or member is obsolete
        optionsBuilder.UseNpgsql(connectionOpt.ConnectionString, opt =>
        {
            opt.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
            opt.MigrationsAssembly(GetType().Assembly);
        });
        optionsBuilder.UseSnakeCaseNamingConvention();
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

        ((IDbContextOptionsBuilderInfrastructure)optionsBuilder).AddOrUpdateExtension(new MarsDbContextOptionExtension(this));
    }

    public MarsDbContext CreateInstance()
    {
        return new MarsDbContext(GetOptions());
    }

    private DbContextOptions<MarsDbContext> GetOptions()
    {
        if (_options is not null) return _options;

        lock (_optionsLock)
        {
            if (_options is null)
            {
                var optionsBuilder = new DbContextOptionsBuilder<MarsDbContext>();
                OptionsBuilderAction(optionsBuilder);
                _options = optionsBuilder.Options;
            }
            return _options;
        }
    }

    public void OnModelCreating(ModelBuilder builder)
    {
        builder.ApplyConfigurationsFromAssembly(GetType().Assembly);
        builder.UseSerialColumns();

        // CMS owns its DDL, including tables mapped for projections and plugin relationships.
        foreach (var entity in builder.Model.GetEntityTypes().Where(entity => entity.GetSchema() == "cms"))
            entity.SetIsTableExcludedFromMigrations(true);
    }

}
