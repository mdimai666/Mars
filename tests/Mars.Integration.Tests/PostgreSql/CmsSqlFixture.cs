using Mars.Data.Constants;
using Mars.Data.PostgreSQL;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class CmsSqlFixture : IAsyncLifetime
{
    private const string Database = "mars_cms_test";
    private const string Migrator = "cms_test_migrator";
    private const string Application = "cms_test_app";
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:15-alpine")
        .WithDatabase(Database)
        .Build();

    public Guid AuthorId { get; } = Guid.NewGuid();
    public Guid EditorId { get; } = Guid.NewGuid();
    public Guid TypeId { get; } = Guid.NewGuid();
    public Guid PriceFieldId { get; } = Guid.NewGuid();

    public async ValueTask InitializeAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await _postgres.StartAsync(cancellationToken);
        await using var admin = new NpgsqlConnection(_postgres.GetConnectionString());
        await admin.OpenAsync(cancellationToken);
        await using (var roles = new NpgsqlCommand("""
            CREATE ROLE cms_test_owner NOLOGIN;
            CREATE ROLE cms_test_migrator LOGIN NOINHERIT PASSWORD 'test-migrator';
            CREATE ROLE cms_test_app LOGIN PASSWORD 'test-app';
            GRANT cms_test_owner TO cms_test_migrator;
            ALTER DATABASE mars_cms_test OWNER TO cms_test_owner;
            """, admin))
        {
            await roles.ExecuteNonQueryAsync(cancellationToken);
        }

        var migrationConnection = CatalogConnectionSettings();
        var factory = new MarsDbContextPostgreSQLFactory(new()
        {
            ConnectionString = migrationConnection.ConnectionString,
            ProviderName = DatabaseProviderConstants.PostgreSQL,
        });
        await using (var db = factory.CreateInstance())
        {
            await db.Database.MigrateAsync(cancellationToken);
        }

        await using var owner = new NpgsqlConnection(migrationConnection.ConnectionString);
        await owner.OpenAsync(cancellationToken);
        // The current invoker functions need access to the tables used by their triggers.
        // Stage 8 will replace these fixture grants with the operation-only boundary.
        await using var seed = new NpgsqlCommand("""
            INSERT INTO core.user_types (id, type_name, title, tags)
            VALUES (@user_type_id, 'author', 'Author', '{}');
            INSERT INTO core.users (id, user_type_id, first_name, last_name, access_failed_count,
                email_confirmed, gender, lockout_enabled, phone_number_confirmed, status, two_factor_enabled)
            VALUES (@author_id, @user_type_id, 'Test', 'Author', 0, false, 0, false, false, 0, false),
                   (@editor_id, @user_type_id, 'Test', 'Editor', 0, false, 0, false, false, 0, false);
            INSERT INTO cms.post_types (id, type_name, title, tags, disabled, visibility, enabled_features)
            VALUES (@type_id, 'product', 'Product', '{}', false, 0, '[]');
            INSERT INTO cms.meta_fields (id, post_type_id, key, title, description, disabled,
                hidden, is_multiple, is_nullable, "order", tags, type)
            VALUES (@price_field_id, @type_id, 'price', 'Price', '', false, false, false, true, 0, '{}', 15);

            GRANT USAGE ON SCHEMA cms, core TO cms_test_app;
            GRANT SELECT (id, user_name, first_name, last_name) ON core.users TO cms_test_app;
            GRANT SELECT (email, phone_number, middle_name) ON core.users TO cms_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON public.meta_fields TO cms_test_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA cms TO cms_test_app;
            ALTER DEFAULT PRIVILEGES IN SCHEMA cms GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO cms_test_app;
            """, owner);
        seed.Parameters.AddWithValue("user_type_id", Guid.NewGuid());
        seed.Parameters.AddWithValue("author_id", AuthorId);
        seed.Parameters.AddWithValue("editor_id", EditorId);
        seed.Parameters.AddWithValue("type_id", TypeId);
        seed.Parameters.AddWithValue("price_field_id", PriceFieldId);
        await seed.ExecuteNonQueryAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => _postgres.DisposeAsync();

    internal NpgsqlConnection CreateApplicationConnection() =>
        new(ConnectionSettings(Application, "test-app").ConnectionString);

    internal NpgsqlConnection CreateCatalogConnection() => new(CatalogConnectionSettings().ConnectionString);

    private NpgsqlConnectionStringBuilder CatalogConnectionSettings()
    {
        var settings = ConnectionSettings(Migrator, "test-migrator");
        settings.Options = "-c role=cms_test_owner";
        return settings;
    }

    private NpgsqlConnectionStringBuilder ConnectionSettings(string username, string password) =>
        new(_postgres.GetConnectionString())
        {
            Username = username,
            Password = password,
            Pooling = false,
        };
}
