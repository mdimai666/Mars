using System.Text.Json.Nodes;
using FluentAssertions;
using Mars.Data.Constants;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.OwnedTypes.MetaFields;
using Mars.Data.PostgreSQL;
using Mars.Data.Repositories.Helpers;
using Mars.Setup;
using Mars.Test.Common.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class PostgreSqlContainerTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgreSqlContainer = new PostgreSqlBuilder("postgres:15-alpine").Build();

    public ValueTask InitializeAsync()
    {
        return new ValueTask(_postgreSqlContainer.StartAsync());
    }

    public ValueTask DisposeAsync()
    {
        return _postgreSqlContainer.DisposeAsync();
    }

    [Fact]
    public async Task ExecuteCommand_SelectOne_ReturnsOne()
    {
        using var connection = new NpgsqlConnection(_postgreSqlContainer.GetConnectionString());

        await connection.OpenAsync();

        string sql = "SELECT 1";
        int expected = 1;

        await using var cmd = new NpgsqlCommand(sql, connection);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();

        var actual = reader.GetInt32(0);

        actual.Should().Be(expected);
    }

    [Fact]
    public async Task Migrate_EmptyDatabase_CreatesSchemasAndPreservesDataOnRepeat()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var factory = CreateMarsDbContextFactory();

        await using var db = factory.CreateInstance();
        await db.MigrateMarsAsync(cancellationToken);
        db.Options.Add(new OptionEntity { Key = "schema-check", Type = "string", Value = "preserved" });
        await db.SaveChangesAsync(cancellationToken);

        await using var reopened = factory.CreateInstance();
        await reopened.MigrateMarsAsync(cancellationToken);
        var option = await reopened.Options.SingleAsync(option => option.Key == "schema-check", cancellationToken);
        option.Value.Should().Be("preserved");

        reopened.Database.HasPendingModelChanges().Should().BeFalse();
        var schemaReady = await reopened.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('core.users') IS NOT NULL
               AND to_regclass('cms.posts') IS NOT NULL
               AND to_regclass('cms.ix_posts_slug_lower') IS NOT NULL
               AND to_regclass('cms.post_type_storage') IS NOT NULL
               AND to_regclass('public.files') IS NOT NULL
               AND to_regclass('public.meta_fields') IS NOT NULL
               AND to_regclass('core.user_meta_values') IS NULL
               AND to_regclass('cms.post_meta_values') IS NULL
               AND to_regclass('cms.post_field_entries') IS NULL
               AND (SELECT array_agg(version ORDER BY version) FROM cms.schema_migrations)
                    = ARRAY['001_Initial', '002_GridSelection', '003_CardRead', '004_PostExistence'] AS "Value"
            """).SingleAsync(cancellationToken);
        schemaReady.Should().BeTrue();
        (await reopened.Database.GetAppliedMigrationsAsync(cancellationToken)).Should().Equal(reopened.Database.GetMigrations());
    }

    [Fact]
    public async Task MigrateCore_NonemptyLegacyStorage_RejectsCutoverAndPreservesValues()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = CreateMarsDbContextFactory();
        await using var db = factory.CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string initialCore = "20261228203619_InitialCore";
        await migrator.MigrateAsync(initialCore, ct);

        var type = new UserTypeEntity { Id = Guid.NewGuid(), TypeName = "legacy", Title = "Legacy" };
        var user = new UserEntity { Id = Guid.NewGuid(), UserType = type, FirstName = "Test", LastName = "User" };
        var field = new NonPostMetaFieldEntity
        {
            Id = Guid.NewGuid(), UserType = type, Title = "Name", Key = "name",
            Options = JsonNode.Parse("""{"validators":[{"type":"unique"}]}"""),
        };
        var valueId = Guid.NewGuid();
        db.Users.Add(user);
        db.NonPostMetaFields.Add(field);
        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.user_meta_values (id, user_id, meta_field_id, type, index, string_short, variants_ids)
            VALUES ({valueId}, {user.Id}, {field.Id}, {(int)EMetaFieldType.String}, 0, 'legacy', ARRAY[]::uuid[])
            """, ct);

        const string beforeCutover = "20261229100000_UserValueUniqueness";
        await migrator.MigrateAsync(beforeCutover, ct);
        var failure = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(cancellationToken: ct));
        failure.MessageText.Should().Contain("core.user_meta_values").And.Contain("contains user data");
        (await db.Database.GetAppliedMigrationsAsync(ct)).Last().Should().Be(beforeCutover);
        var table = $"user_data.user_{type.Id:N}";
        var column = $"field_{field.Id:N}";
        var catalogCheck = $"""
            SELECT to_regnamespace('cms') IS NULL AND NOT EXISTS (SELECT FROM {table})
                AND EXISTS (SELECT FROM information_schema.columns
                    WHERE table_schema = 'user_data' AND table_name = 'user_{type.Id:N}' AND column_name = '{column}')
                AND EXISTS (SELECT FROM user_data_private.uniqueness_locks WHERE field_id = '{field.Id}')
                AND EXISTS (SELECT FROM core.user_meta_values WHERE string_short = 'legacy') AS "Value"
            """;
        (await db.Database.SqlQueryRaw<bool>(catalogCheck).SingleAsync(ct)).Should().BeTrue();

        var insert = $"INSERT INTO {table} (user_id) VALUES ({{0}})";
        await db.Database.ExecuteSqlRawAsync(insert, [user.Id], ct);
        await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(initialCore, ct));
        var delete = $"DELETE FROM {table}";
        await db.Database.ExecuteSqlRawAsync(delete, ct);
        await migrator.MigrateAsync(initialCore, ct);
        (await db.Database.SqlQuery<bool>($"""
            SELECT to_regclass({table}) IS NULL AND EXISTS (SELECT FROM core.user_meta_values WHERE id = {valueId}) AS "Value"
            """).SingleAsync(ct)).Should().BeTrue();
    }

    [Fact]
    public async Task MigrateCore_RollbackCutover_RequiresEmptyNewStorageAndRestoresLegacySchema()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateMarsDbContextFactory().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string beforeCutover = "20261229100000_UserValueUniqueness";
        await migrator.MigrateAsync(cancellationToken: ct);

        var type = new UserTypeEntity { TypeName = "rollback", Title = "Rollback" };
        var user = new UserEntity { UserType = type, FirstName = "Test", LastName = "User" };
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);

        var table = $"user_data.user_{type.Id:N}";
        await db.Database.ExecuteSqlRawAsync($"INSERT INTO {table} (user_id) VALUES ({{0}})", [user.Id], ct);
        var error = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(beforeCutover, ct));
        error.MessageText.Should().Contain("user_data contains rows");
        var owners = await db.Database.SqlQueryRaw<Guid>($"SELECT user_id AS \"Value\" FROM {table}").ToListAsync(ct);
        owners.Should().ContainSingle().Which.Should().Be(user.Id);

        await db.Database.ExecuteSqlRawAsync($"DELETE FROM {table}", ct);
        await migrator.MigrateAsync(beforeCutover, ct);
        var restored = await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('core.user_meta_values') IS NOT NULL
                AND to_regprocedure('core.update_legacy_user_field_storage()') IS NOT NULL
                AND EXISTS (SELECT FROM pg_trigger WHERE tgname = 'update_legacy_user_field_storage') AS "Value"
            """).SingleAsync(ct);
        restored.Should().BeTrue();
    }

    [Fact]
    public async Task InstallDatabase_TwoDatabases_PreservesProductAndIsolatesRuntimeData()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = new NpgsqlConnectionStringBuilder(_postgreSqlContainer.GetConnectionString());
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync(ct);
        await using var roles = new NpgsqlCommand("""
            CREATE ROLE mars_owner NOLOGIN;
            CREATE ROLE mars_migrator LOGIN NOINHERIT PASSWORD 'test-migrate';
            GRANT mars_owner TO mars_migrator;
            CREATE ROLE mars_runtime LOGIN PASSWORD 'test-runtime';
            """, admin);
        await roles.ExecuteNonQueryAsync(ct);
        await using var first = new NpgsqlCommand("CREATE DATABASE first_site OWNER mars_owner", admin);
        await first.ExecuteNonQueryAsync(ct);
        await using var second = new NpgsqlCommand("CREATE DATABASE second_site OWNER mars_owner", admin);
        await second.ExecuteNonQueryAsync(ct);

        var wizard = new SetupService();
        Task Install(string database) => wizard.InstallDatabaseAsync(settings.Host!, settings.Port, database,
            "mars_runtime", "mars_migrator", "test-migrate", "mars_owner");
        await Install("first_site");
        settings.Username = "mars_runtime";
        settings.Password = "test-runtime";
        settings.Database = "first_site";
        settings.Pooling = false;
        await using (var runtime = new NpgsqlConnection(settings.ConnectionString))
        {
            await runtime.OpenAsync(ct);
            await using var seed = new NpgsqlCommand("""
                INSERT INTO core.user_types (id, type_name, title, tags)
                VALUES (gen_random_uuid(), 'author', 'Author', '{}');
                INSERT INTO core.users (id, user_type_id, first_name, last_name, access_failed_count,
                    email_confirmed, gender, lockout_enabled, phone_number_confirmed, status, two_factor_enabled)
                SELECT gen_random_uuid(), id, 'Test', 'Author', 0, false, 0, false, false, 0, false FROM core.user_types;
                INSERT INTO core.roles (id, is_active, name) VALUES (gen_random_uuid(), true, 'Admin');
                INSERT INTO core.user_roles (user_id, role_id) SELECT u.id, r.id FROM core.users u CROSS JOIN core.roles r;
                """, runtime);
            await seed.ExecuteNonQueryAsync(ct);
            var example = await File.ReadAllTextAsync(SolutionPathHelper.Resolve("docs", "dev_docs", "Product.sql"), ct);
            await using var create = new NpgsqlCommand(example, runtime);
            await create.ExecuteNonQueryAsync(ct);
        }

        await Install("first_site");
        await Install("second_site");
        await using var disable = new NpgsqlCommand("ALTER ROLE mars_migrator NOLOGIN", admin);
        await disable.ExecuteNonQueryAsync(ct);
        foreach (var database in new[] { "first_site", "second_site" })
        {
            settings.Database = database;
            await using var runtime = new NpgsqlConnection(settings.ConnectionString);
            await runtime.OpenAsync(ct);
            await using var read = new NpgsqlCommand("""
                SELECT (cms.read_post(NULL, NULL, 'product', 'tea')->'meta_values'->0->>'decimal')::numeric
                """, runtime);
            var price = await read.ExecuteScalarAsync(ct);
            if (database == "first_site") price.Should().Be(12.50m);
            else price.Should().Be(DBNull.Value);
        }
    }

    [Fact]
    public async Task CmsDatabaseOperations_ReadOnlyRole_CanReadButCannotWriteOrApplySchema()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateMarsDbContextFactory().CreateInstance();
        await db.MigrateMarsAsync(cancellationToken);
        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "fixture", Title = "Fixture" };
        var author = new UserEntity
        {
            Id = Guid.NewGuid(), FirstName = "Test", LastName = "Author",
            UserType = new UserTypeEntity { Id = Guid.NewGuid(), TypeName = "author", Title = "Author" },
        };
        var post = new PostEntity { Id = Guid.NewGuid(), PostType = type, Slug = "product", Title = "Product", User = author };
        var price = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "price", Title = "Price", Type = EMetaFieldType.Decimal, IsNullable = true,
        };
        db.Posts.Add(post);
        db.MetaFields.Add(price);
        await db.SaveChangesAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"""
            SELECT cms.regenerate_post_meta_values(jsonb_build_object('user_id', {author.Id}::uuid, 'roles', '[]'::jsonb), jsonb_build_object('values', jsonb_build_array(jsonb_build_object(
                'post_id', {post.Id}, 'meta_field_id', {price.Id}, 'decimal', 4.125
            ))))
            """, cancellationToken);

        await db.Database.ExecuteSqlRawAsync("""
            CREATE ROLE cms_content_reader;
            GRANT USAGE ON SCHEMA cms, public TO cms_content_reader;
            GRANT EXECUTE ON FUNCTION cms.read_active_nav_menus(jsonb, uuid[]),
                cms.read_post(jsonb, uuid, text, text, boolean, boolean) TO cms_content_reader;
            """, cancellationToken);

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL ROLE cms_content_reader", cancellationToken);
            var activeMenus = await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM cms.read_active_nav_menus(NULL::jsonb, NULL)")
                .SingleAsync(cancellationToken);
            activeMenus.Should().Be(0);
            var storedPrice = await db.Database.SqlQuery<decimal>($"""
                SELECT (cms.read_post(NULL, {post.Id})->'meta_values'->0->>'decimal')::numeric AS "Value"
                """).SingleAsync(cancellationToken);
            storedPrice.Should().Be(4.125m);
            var write = await Assert.ThrowsAsync<PostgresException>(async () =>
                await db.Database.SqlQueryRaw<string>("SELECT type_id::text AS \"Value\" FROM cms.resolve_post_write_target('fixture', '', ARRAY[]::uuid[])")
                    .SingleAsync(cancellationToken));
            write.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            await transaction.RollbackAsync(cancellationToken);
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL ROLE cms_content_reader", cancellationToken);
            var ddl = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT cms.create_post_type_storage({type.Id})", cancellationToken));
            ddl.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            await transaction.RollbackAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task CreatePostType_Rollback_RemovesCatalogRowAndExtensionTable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateMarsDbContextFactory().CreateInstance();
        await db.MigrateMarsAsync(cancellationToken);

        var typeId = Guid.NewGuid();
        var tableName = $"cms.post_type_{typeId:N}";
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            db.PostTypes.Add(new PostTypeEntity { Id = typeId, TypeName = "product", Title = "Product" });
            await db.SaveChangesAsync(cancellationToken);
            (await StorageMatches(expected: true)).Should().BeTrue();
            await transaction.RollbackAsync(cancellationToken);
        }

        (await StorageMatches(expected: false)).Should().BeTrue();
        (await db.PostTypes.AnyAsync(t => t.Id == typeId, cancellationToken)).Should().BeFalse();

        Task<bool> StorageMatches(bool expected) => db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM cms.post_type_storage WHERE post_type_id = {typeId}) = {expected}
                AND (to_regclass({tableName}) IS NOT NULL) = {expected} AS "Value"
            """).SingleAsync(cancellationToken);
    }

    [Fact]
    public async Task AddOptionalDecimalField_TransactionFails_RollsBackFieldColumnAndVersion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var factory = CreateMarsDbContextFactory();
        await using var db = factory.CreateInstance();
        await db.MigrateMarsAsync(cancellationToken);

        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        db.PostTypes.Add(type);
        await db.SaveChangesAsync(cancellationToken);
        var price = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostTypeId = type.Id, Key = "price", Title = "Price",
            Type = EMetaFieldType.Decimal, IsNullable = true,
        };
        var tableName = $"post_type_{type.Id:N}";
        var columnName = $"field_{price.Id:N}";

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            db.MetaFields.Add(price);
            await db.SaveChangesAsync(cancellationToken);
            (await StorageMatchesAsync(db, expected: true)).Should().BeTrue();

            var error = await Assert.ThrowsAsync<PostgresException>(async () =>
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE cms.post_type_storage SET applied_version = 0 WHERE post_type_id = {type.Id}
                    """, cancellationToken));
            error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            await transaction.RollbackAsync(cancellationToken);
        }

        await using var reopened = factory.CreateInstance();
        (await StorageMatchesAsync(reopened, expected: false)).Should().BeTrue();
        (await reopened.MetaFields.AnyAsync(field => field.Id == price.Id, cancellationToken)).Should().BeFalse();

        Task<bool> StorageMatchesAsync(MarsDbContext context, bool expected)
        {
            var version = expected ? 2L : 1L;
            return context.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM cms.post_type_field_storage WHERE field_id = {price.Id}
                ) = {expected}
                AND EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_schema = 'cms' AND table_name = {tableName} AND column_name = {columnName}
                ) = {expected}
                AND (SELECT applied_version FROM cms.post_type_storage WHERE post_type_id = {type.Id}) = {version}
                AS "Value"
                """).SingleAsync(cancellationToken);
        }
    }

    private MarsDbContextPostgreSQLFactory CreateMarsDbContextFactory() => new(new()
    {
        ConnectionString = _postgreSqlContainer.GetConnectionString(),
        ProviderName = DatabaseProviderConstants.PostgreSQL
    });

    [Fact]
    public async Task AddPriceColumn_ExistingProduct_PreservesProductAndAllowsPriceUpdate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(_postgreSqlContainer.GetConnectionString());
        await connection.OpenAsync(cancellationToken);

        await ProductPrototype.CreateContentSchemaAsync(connection, cancellationToken);

        var productId = Guid.NewGuid();
        var manufacturerId = Guid.NewGuid();
        await InsertProductAndManufacturerAsync(connection, productId, manufacturerId, cancellationToken);

        await ProductPrototype.AddPriceColumnAsync(connection, cancellationToken);

        const string selectProduct = """
            SELECT product_post.title, manufacturer_post.id, manufacturer_post.title, product.price
            FROM content.product AS product
            JOIN posts AS product_post ON product_post.id = product.post_id
            JOIN content.manufacturer AS manufacturer ON manufacturer.post_id = product.manufacturer_id
            JOIN posts AS manufacturer_post ON manufacturer_post.id = manufacturer.post_id
            WHERE product.post_id = @product_id
            """;
        await using var select = new NpgsqlCommand(selectProduct, connection);
        select.Parameters.AddWithValue("product_id", productId);

        await AssertProductAsync(expectedPrice: null);

        const decimal price = 125.75m;
        const string updatePrice = "UPDATE content.product SET price = @price WHERE post_id = @product_id";
        await using var update = new NpgsqlCommand(updatePrice, connection);
        update.Parameters.AddWithValue("price", price);
        update.Parameters.AddWithValue("product_id", productId);
        (await update.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);

        await AssertProductAsync(price);

        // The extension FK also protects the post type when a post is updated.
        const string changeType = "UPDATE posts SET post_type = 'manufacturer' WHERE id = @product_id";
        await using var change = new NpgsqlCommand(changeType, connection);
        change.Parameters.AddWithValue("product_id", productId);
        var error = await Assert.ThrowsAsync<PostgresException>(() => change.ExecuteNonQueryAsync(cancellationToken));
        error.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);

        async Task AssertProductAsync(decimal? expectedPrice)
        {
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            (await reader.ReadAsync(cancellationToken)).Should().BeTrue();
            reader.GetString(0).Should().Be("Test product");
            reader.GetGuid(1).Should().Be(manufacturerId);
            reader.GetString(2).Should().Be("Test manufacturer");
            decimal? actualPrice = reader.IsDBNull(3) ? null : reader.GetDecimal(3);
            actualPrice.Should().Be(expectedPrice);
            (await reader.ReadAsync(cancellationToken)).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveProduct_SharedTransaction_PersistsBothRowsOrRollsBackBoth(bool failBeforeCommit)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var connectionString = _postgreSqlContainer.GetConnectionString();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await ProductPrototype.CreateContentSchemaAsync(connection, cancellationToken);
        await ProductPrototype.AddPriceColumnAsync(connection, cancellationToken);

        var productId = Guid.NewGuid();
        const string title = "Transactional product";
        const decimal price = 125.75m;
        const string failureMessage = "Simulated failure before commit.";

        if (failBeforeCommit)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(SaveProductAsync);
            error.Message.Should().Be(failureMessage);
        }
        else
        {
            await SaveProductAsync();
        }

        await using var readConnection = new NpgsqlConnection(connectionString);
        await readConnection.OpenAsync(cancellationToken);
        await using var readContext = new PrototypePostContext(readConnection);
        var savedPost = await readContext.Posts.AsNoTracking().SingleOrDefaultAsync(post => post.Id == productId, cancellationToken);
        const string selectPrice = "SELECT price FROM content.product WHERE post_id = @product_id";
        await using var select = new NpgsqlCommand(selectPrice, readConnection);
        select.Parameters.AddWithValue("product_id", productId);
        var savedPrice = await select.ExecuteScalarAsync(cancellationToken);

        if (failBeforeCommit)
        {
            savedPost.Should().BeNull();
            savedPrice.Should().BeNull();
        }
        else
        {
            savedPost.Should().BeEquivalentTo(new PrototypePost { Id = productId, PostType = "product", Title = title });
            savedPrice.Should().Be(price);
        }

        async Task SaveProductAsync()
        {
            await using var writeContext = new PrototypePostContext(connection);
            await using var transaction = await writeContext.Database.BeginTransactionAsync(cancellationToken);
            writeContext.Posts.Add(new PrototypePost { Id = productId, PostType = "product", Title = title });
            (await writeContext.SaveChangesAsync(cancellationToken)).Should().Be(1);

            const string insertProduct = "INSERT INTO content.product (post_id, price) VALUES (@product_id, @price)";
            await using var insert = new NpgsqlCommand(insertProduct, connection, (NpgsqlTransaction)transaction.GetDbTransaction());
            insert.Parameters.AddWithValue("product_id", productId);
            insert.Parameters.AddWithValue("price", price);
            (await insert.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);

            if (failBeforeCommit)
            {
                throw new InvalidOperationException(failureMessage);
            }

            await transaction.CommitAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task DeleteManufacturer_ReferencedByProduct_RejectsDeletion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(_postgreSqlContainer.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await ProductPrototype.CreateContentSchemaAsync(connection, cancellationToken);

        var manufacturerId = Guid.NewGuid();
        await InsertProductAndManufacturerAsync(connection, Guid.NewGuid(), manufacturerId, cancellationToken);

        await using var context = new PrototypePostContext(connection);
        var error = await Assert.ThrowsAsync<PostgresException>(() => context.Posts
            .Where(post => post.Id == manufacturerId)
            .ExecuteDeleteAsync(cancellationToken));
        error.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        error.ConstraintName.Should().Be("product_manufacturer_id_fkey");
        (await context.Posts.AnyAsync(post => post.Id == manufacturerId, cancellationToken)).Should().BeTrue();
    }

    private static async Task InsertProductAndManufacturerAsync(
        NpgsqlConnection connection, Guid productId, Guid manufacturerId, CancellationToken cancellationToken)
    {
        const string insertRows = """
            INSERT INTO posts (id, post_type, title)
            VALUES (@product_id, 'product', 'Test product'),
                   (@manufacturer_id, 'manufacturer', 'Test manufacturer');
            INSERT INTO content.manufacturer (post_id) VALUES (@manufacturer_id);
            INSERT INTO content.product (post_id, manufacturer_id) VALUES (@product_id, @manufacturer_id);
            """;
        await using var insert = new NpgsqlCommand(insertRows, connection);
        insert.Parameters.AddWithValue("product_id", productId);
        insert.Parameters.AddWithValue("manufacturer_id", manufacturerId);
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed class PrototypePostContext(NpgsqlConnection connection)
        : DbContext(new DbContextOptionsBuilder<PrototypePostContext>().UseNpgsql(connection).Options)
    {
        public DbSet<PrototypePost> Posts => Set<PrototypePost>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var post = modelBuilder.Entity<PrototypePost>().ToTable("posts");
            post.Property(entity => entity.Id).HasColumnName("id");
            post.Property(entity => entity.PostType).HasColumnName("post_type");
            post.Property(entity => entity.Title).HasColumnName("title");
        }
    }

    private sealed class PrototypePost
    {
        public Guid Id { get; init; }
        public required string PostType { get; init; }
        public required string Title { get; init; }
    }
}
