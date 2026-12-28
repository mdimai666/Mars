using DotNet.Testcontainers.Builders;
using Mars.Data.Constants;
using Mars.Data.Contexts;
using Mars.Data.PostgreSQL;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NSubstitute;
using Respawn;
using Testcontainers.PostgreSql;

namespace Mars.Integration.Tests.Common;

public class DatabaseFixture : IDatabaseFixture
{
    private readonly PostgreSqlContainer _container = default!;
    public DbContextOptions<MarsDbContext> _dbContextOptions = default!;
    private Respawner _respawner = default!;
    public MarsDbContext DbContext => new(_dbContextOptions);

    protected string? SkipTest => TestConstants.SkipTest;

    public string ConnectionString => _container.GetConnectionString();
    public string ApplicationConnectionString => new NpgsqlConnectionStringBuilder(ConnectionString)
    {
        Username = "mars_test_runtime",
        Password = "mars_test_runtime",
    }.ConnectionString;

    public DatabaseFixture()
    {
        if (SkipTest is not null)
        {
            return;
        }

        _container = new PostgreSqlBuilder("postgres:15-alpine")
            .WithName($"mars-test-{Guid.NewGuid()}")
            .WithUsername("postgres1")
            .WithPassword("postgres1")
            .WithDatabase("test_db")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("pg_isready"))
            .WithCleanUp(true)
            .Build();
    }

    public async ValueTask InitializeAsync()
    {
        if (SkipTest is not null)
        {
            return;
        }

        await _container.StartAsync();

        var path = Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json");

        var configuration = new ConfigurationBuilder().AddJsonFile(path).Build();
        configuration.Providers.First().Set("ConnectionStrings:DefaultConnection", _container.GetConnectionString());

        _dbContextOptions = CreateOptions<MarsDbContext>(configuration, typeof(MarsDbContext).Assembly.FullName!);

        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
#pragma warning disable CS0618 // Type or member is obsolete
        NpgsqlConnection.GlobalTypeMapper.UseJsonNet();
        NpgsqlConnection.GlobalTypeMapper.EnableDynamicJson();
#pragma warning restore CS0618 // Type or member is obsolete

        var canConnect = await DbContext.Database.CanConnectAsync();

        if (!canConnect) throw new Exception("cannot connect to Database");

        await using var db = DbContext;
        await db.Database.ExecuteSqlRawAsync("CREATE ROLE mars_test_runtime LOGIN PASSWORD 'mars_test_runtime'");
        await db.MigrateMarsAsync(runtimeRole: "mars_test_runtime");

        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();

        _respawner = await Respawner.CreateAsync(connection,
            new RespawnerOptions
            {
                DbAdapter = DbAdapter.Postgres,
                TablesToIgnore = ["__EFMigrationsHistory", "schema_migrations"]
            });
    }

    public async ValueTask DisposeAsync()
    {
        if (SkipTest is not null)
        {
            return;
        }

        await _container.DisposeAsync();
    }

    public async Task Reset()
    {
        // Remove dynamic storage through the CMS delete trigger before Respawn clears the tables.
        await using var db = DbContext;
        await db.PostTypes.ExecuteDeleteAsync();

        await using var connection = new NpgsqlConnection(_container.GetConnectionString() + ";Include Error Detail=True;");
        await connection.OpenAsync();
        await _respawner.ResetAsync(connection);
    }

    private static DbContextOptions<TDbContext> CreateOptions<TDbContext>(IConfiguration configuration, string migrationAssembly) where TDbContext : DbContext
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")!;
        var optionsBuilder = new DbContextOptionsBuilder<TDbContext>();
        var factory = new MarsDbContextPostgreSQLFactory(new() { ConnectionString = connectionString, ProviderName = DatabaseProviderConstants.PostgreSQL });
        factory.OptionsBuilderAction(optionsBuilder);
        return optionsBuilder.EnableSensitiveDataLogging()
                            .UseApplicationServiceProvider(GetServiceProviderMock())
                            .EnableDetailedErrors()
                            .Options;
    }

    private static IServiceProvider GetServiceProviderMock()
    {
        var serviceProvider = Substitute.For<IServiceProvider>();

        //serviceProvider.GetService<ISoftDeleteParams>()
        //    .Returns(new PostgresDbContextDefaultValues());

        return serviceProvider;
    }
}
