using FluentAssertions;
using Mars.Data.Constants;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.OwnedTypes.MetaFields;
using Mars.Data.Options;
using Mars.Data.PostgreSQL;
using Mars.Data.Repositories.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Testcontainers.PostgreSql;

using Mars.Integration.Tests.Extensions;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class PostgreSqlContainerTests : IAsyncLifetime
{
    private const string BeforeCatalogMove = "20261228164000_SplitCmsPostFieldValues";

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
    public async Task Migrate_GeneratedPostTypeViewsExist_RemovesCmsViewsAndPreservesOtherViews()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateMarsDbContextFactory().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261228154000_ValidateCmsPostFieldTypeChanges", cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE VIEW public.mt_view_article AS
                SELECT post.id, post.title
                FROM cms.posts AS post JOIN cms.post_types AS post_type ON post.post_type_id = post_type.id
                WHERE post_type.type_name = 'article';
            CREATE VIEW public.mt_view_unrelated AS SELECT 1 AS value;
            """, cancellationToken);

        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);

        var views = await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('public.mt_view_article') IS NULL
               AND to_regclass('public.mt_view_unrelated') IS NOT NULL AS "Value"
            """).SingleAsync(cancellationToken);
        views.Should().BeTrue();
    }

    [Fact]
    public async Task Migrate_ExistingPostFieldValues_SeparatesIdentityFromPayloadAndCanRollBack()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateHistoricalContext().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261228162000_RouteCmsFieldValueWrites";
        await migrator.MigrateAsync(previous, cancellationToken);

        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var price = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "price", Title = "Price",
            Type = EMetaFieldType.Decimal, IsNullable = true,
        };
        var post = new PostEntity
        {
            Id = Guid.NewGuid(), PostType = type, Slug = "product", Title = "Product",
            User = new UserEntity
            {
                Id = Guid.NewGuid(), FirstName = "Test", LastName = "Author",
                UserType = new UserTypeEntity { Id = Guid.NewGuid(), TypeName = "author", Title = "Author" },
            },
        };
        var valueId = Guid.NewGuid();
        db.PostMetaValues.Add(new PostMetaValueEntity
        {
            Id = valueId, Post = post, MetaField = price, Type = price.Type, Decimal = 12.5m,
        });
        await db.SaveChangesAsync(cancellationToken);
        db.ChangeTracker.Clear();

        // The type and field identifiers are GUIDs formatted as hexadecimal.
        var setPrice = $"UPDATE cms.post_type_{type.Id:N} SET field_{price.Id:N} = {{0}} WHERE post_id = {{1}}";
        await db.Database.ExecuteSqlRawAsync(setPrice, [17.75m, post.Id], cancellationToken);
        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);

        (await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (
                SELECT FROM pg_catalog.pg_class WHERE oid = 'cms.post_meta_values'::regclass AND relkind = 'v'
            ) AND NOT EXISTS (
                SELECT FROM information_schema.columns
                WHERE table_schema = 'cms' AND table_name = 'post_field_entries'
                    AND column_name IN ('decimal', 'string_short', 'variant_id')
            ) AS "Value"
            """).SingleAsync(cancellationToken)).Should().BeTrue();
        IQueryable<PostMetaValueEntity> ReadStoredPrice() => db.PostMetaValues.FromSql($"""
            SELECT * FROM cms.read_post_meta_values({new[] { post.Id }}, {new[] { price.Id }}, false)
            """).AsNoTracking();

        var stored = await ReadStoredPrice()
            .SingleAsync(cancellationToken);
        stored.Id.Should().Be(valueId);
        stored.Decimal.Should().Be(17.75m);

        await db.PostMetaValues.Where(item => item.Id == valueId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Decimal, 20.25m), cancellationToken);
        (await ReadStoredPrice()
            .SingleAsync(cancellationToken)).Decimal.Should().Be(20.25m);

        await db.MetaFields.Where(field => field.Id == price.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(field => field.IsNullable, false), cancellationToken);
        await db.Database.ExecuteSqlRawAsync(setPrice, [21.5m, post.Id], cancellationToken);
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER VIEW cms.post_meta_values RENAME TO post_meta_values_probe", cancellationToken);
            (await ReadStoredPrice()
                .SingleAsync(cancellationToken)).Decimal.Should().Be(21.5m);
            await transaction.RollbackAsync(cancellationToken);
        }

        await migrator.MigrateAsync(previous, cancellationToken);
        var restored = await db.PostMetaValues.AsNoTracking().SingleAsync(item => item.Id == valueId, cancellationToken);
        restored.Decimal.Should().Be(21.5m);
        restored.CreatedAt.Should().Be(stored.CreatedAt);
    }

    [Fact]
    public async Task Migrate_EmptyDatabase_CreatesSchemasAndPreservesDataOnRepeat()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var factory = CreateMarsDbContextFactory();

        await using var db = factory.CreateInstance();
        await db.Database.MigrateAsync(cancellationToken);
        db.Options.Add(new OptionEntity { Key = "schema-check", Type = "string", Value = "preserved" });
        await db.SaveChangesAsync(cancellationToken);

        await using var reopened = factory.CreateInstance();
        await reopened.Database.MigrateAsync(cancellationToken);
        var option = await reopened.Options.SingleAsync(option => option.Key == "schema-check", cancellationToken);
        option.Value.Should().Be("preserved");

        var schemaReady = await reopened.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('core.users') IS NOT NULL
               AND to_regclass('cms.posts') IS NOT NULL
               AND to_regclass('cms.ix_posts_slug_lower') IS NOT NULL
               AND to_regclass('cms.post_type_storage') IS NOT NULL
               AND to_regclass('public.files') IS NOT NULL
               AND to_regclass('public.meta_fields') IS NOT NULL AS "Value"
            """).SingleAsync(cancellationToken);
        schemaReady.Should().BeTrue();
    }

    [Fact]
    public async Task CmsDatabaseOperations_ReadOnlyRole_CanReadButCannotWriteOrApplySchema()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateMarsDbContextFactory().CreateInstance();
        await db.Database.MigrateAsync(cancellationToken);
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
            GRANT SELECT ON ALL TABLES IN SCHEMA cms TO cms_content_reader;
            GRANT EXECUTE ON FUNCTION cms.scalar_eav_column(integer) TO cms_content_reader;
            """, cancellationToken);

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL ROLE cms_content_reader", cancellationToken);
            var activeMenus = await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM cms.read_active_nav_menus(NULL::jsonb, NULL)")
                .SingleAsync(cancellationToken);
            activeMenus.Should().Be(0);
            var storedPrice = await db.Database.SqlQuery<decimal>($"""
                SELECT "decimal" AS "Value" FROM cms.read_post_meta_values(ARRAY[{post.Id}], ARRAY[{price.Id}], false)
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
        await db.Database.MigrateAsync(cancellationToken);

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
        await db.Database.MigrateAsync(cancellationToken);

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

    [Fact]
    public async Task Migrate_ExistingOptionalDecimalField_BackfillsStorageAndCascadesOnTypeDeletion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateHistoricalContext().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string previousMigration = "20261228081623_CreateCmsPostTypeStorage";
        await migrator.MigrateAsync(previousMigration, cancellationToken);
        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var price = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "price", Title = "Price",
            Type = EMetaFieldType.Decimal, IsNullable = true,
        };
        db.MetaFields.Add(price);
        await db.SaveChangesAsync(cancellationToken);
        var tableName = $"post_type_{type.Id:N}";
        var columnName = $"field_{price.Id:N}";

        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        (await ColumnExistsAsync()).Should().BeTrue();

        await migrator.MigrateAsync(previousMigration, cancellationToken);
        (await ColumnExistsAsync()).Should().BeFalse();
        (await db.MetaFields.AnyAsync(field => field.Id == price.Id, cancellationToken)).Should().BeTrue();

        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        (await ColumnExistsAsync()).Should().BeTrue();
        await db.PostTypes.Where(postType => postType.Id == type.Id).ExecuteDeleteAsync(cancellationToken);
        (await db.Database.SqlQuery<bool>($"""
            SELECT NOT EXISTS (SELECT 1 FROM cms.post_type_field_storage WHERE field_id = {price.Id})
                AND to_regclass('cms.' || {tableName}) IS NULL AS "Value"
            """).SingleAsync(cancellationToken)).Should().BeTrue();

        Task<bool> ColumnExistsAsync() => db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema = 'cms' AND table_name = {tableName} AND column_name = {columnName}
            ) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    [Fact]
    public async Task Migrate_ExistingScalarFieldDefinitions_BackfillsOnlyOptionalScalars()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateHistoricalContext().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string previousMigration = "20261228090000_CreateCmsPostTypeFieldStorage";
        await migrator.MigrateAsync(previousMigration, cancellationToken);

        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var expected = new Dictionary<EMetaFieldType, string>
        {
            [EMetaFieldType.Bool] = "boolean",
            [EMetaFieldType.Int] = "integer",
            [EMetaFieldType.Long] = "bigint",
            [EMetaFieldType.Float] = "double precision",
            [EMetaFieldType.Decimal] = "numeric",
            [EMetaFieldType.DateTime] = "timestamp without time zone",
            [EMetaFieldType.String] = "character varying(256)",
            [EMetaFieldType.Text] = "text",
        };
        var fields = expected.Keys.ToDictionary(fieldType => fieldType, fieldType => CreateField(fieldType, fieldType.ToString()));
        db.MetaFields.AddRange(fields.Values);
        db.MetaFields.AddRange(
            CreateField(EMetaFieldType.Int, "required", nullable: false),
            CreateField(EMetaFieldType.String, "multiple", multiple: true),
            CreateField(EMetaFieldType.Relation, "relation"));
        await db.SaveChangesAsync(cancellationToken);

        await migrator.MigrateAsync("20261228092000_CreateCmsPostTypeScalarFieldStorage", cancellationToken);
        var columns = await ReadColumnsAsync();
        columns.Should().BeEquivalentTo(expected.Select(pair => FormatColumn(fields[pair.Key], pair.Value)));

        await migrator.MigrateAsync(previousMigration, cancellationToken);
        (await ReadColumnsAsync()).Should().Equal(FormatColumn(fields[EMetaFieldType.Decimal], "numeric"));

        MetaFieldEntity CreateField(EMetaFieldType fieldType, string key, bool nullable = true, bool multiple = false)
            => new()
            {
                Id = Guid.NewGuid(),
                PostType = type,
                Key = key,
                Title = key,
                Type = fieldType,
                IsNullable = nullable,
                IsMultiple = multiple,
            };

        static string FormatColumn(MetaFieldEntity field, string sqlType) => $"{field.Id:D}:field_{field.Id:N}:{sqlType}";

        Task<List<string>> ReadColumnsAsync() => db.Database.SqlQuery<string>($"""
            SELECT field.field_id || ':' || field.column_name || ':' ||
                pg_catalog.format_type(attribute.atttypid, attribute.atttypmod) AS "Value"
            FROM cms.post_type_field_storage AS field
            JOIN cms.post_type_storage AS storage USING (post_type_id)
            JOIN pg_catalog.pg_attribute AS attribute
                ON attribute.attrelid = to_regclass('cms.' || quote_ident(storage.table_name))
                AND attribute.attname = field.column_name AND NOT attribute.attisdropped
            WHERE field.post_type_id = {type.Id} AND NOT attribute.attnotnull
            """).ToListAsync(cancellationToken);
    }

    [Fact]
    public async Task Migrate_ExistingDecimalValues_BackfillsAndSynchronizesTransactionalChanges()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateHistoricalContext().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261228092000_CreateCmsPostTypeScalarFieldStorage";
        await migrator.MigrateAsync(previous, cancellationToken);
        var productType = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var otherType = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "article", Title = "Article" };
        var price = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = productType, Key = "price", Title = "Price",
            Type = EMetaFieldType.Decimal, IsNullable = true,
        };
        var post = new PostEntity
        {
            Id = Guid.NewGuid(), PostType = productType, Slug = "product", Title = "Product",
            User = new UserEntity
            {
                Id = Guid.NewGuid(), FirstName = "Test", LastName = "Author",
                UserType = new UserTypeEntity { Id = Guid.NewGuid(), TypeName = "author", Title = "Author" },
            },
        };
        var value = new PostMetaValueEntity
        {
            Id = Guid.NewGuid(), Post = post, MetaField = price, Type = price.Type, Decimal = 12.3456789m,
        };
        db.PostTypes.Add(otherType);
        db.PostMetaValues.Add(value);
        await db.SaveChangesAsync(cancellationToken);

        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        (await ReadPriceAsync()).Should().Be(12.3456789m);
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await SetPriceAsync(99m);
            (await ReadPriceAsync()).Should().Be(99m);
            await transaction.RollbackAsync(cancellationToken);
        }
        (await ReadPriceAsync()).Should().Be(12.3456789m);

        await using var backfillDb = CreateHistoricalContext().CreateInstance();
        await backfillDb.Database.OpenConnectionAsync(cancellationToken);
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await SetPriceAsync(55.125m);
            var backfill = backfillDb.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT cms.backfill_post_decimal_field({price.Id})", cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await backfill;
        }
        (await ReadPriceAsync()).Should().Be(55.125m);

        await db.Posts.Where(p => p.Id == post.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.PostTypeId, otherType.Id), cancellationToken);
        (await ReadPriceAsync()).Should().BeNull();
        await db.Posts.Where(p => p.Id == post.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.PostTypeId, productType.Id), cancellationToken);
        (await ReadPriceAsync()).Should().Be(55.125m);

        await migrator.MigrateAsync(previous, cancellationToken);
        (await db.PostMetaValues.Where(v => v.Id == value.Id).Select(v => v.Decimal).SingleAsync(cancellationToken))
            .Should().Be(55.125m);
        await SetPriceAsync(72.25m);
        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        (await ReadPriceAsync()).Should().Be(72.25m);

        Task<int> SetPriceAsync(decimal newPrice) => db.PostMetaValues.Where(v => v.Id == value.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(v => v.Decimal, newPrice), cancellationToken);

        Task<decimal?> ReadPriceAsync() => db.Database.SqlQuery<decimal?>($"""
            SELECT decimal_value AS "Value"
            FROM cms.read_post_decimal_values({productType.Id}, {new[] { price.Id }}, {new[] { post.Id }})
            """).SingleOrDefaultAsync(cancellationToken);
    }

    [Fact]
    public async Task Migrate_ExistingScalarValues_CopiesNativeTypesAndRetainsEavOnDowngrade()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateHistoricalContext().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261228094000_SyncCmsPostDecimalValues";
        await migrator.MigrateAsync(previous, cancellationToken);

        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var post = new PostEntity
        {
            Id = Guid.NewGuid(), PostType = type, Slug = "product", Title = "Product",
            User = new UserEntity
            {
                Id = Guid.NewGuid(), FirstName = "Test", LastName = "Author",
                UserType = new UserTypeEntity { Id = Guid.NewGuid(), TypeName = "author", Title = "Author" },
            },
        };
        var expected = new Dictionary<EMetaFieldType, object>
        {
            [EMetaFieldType.Bool] = false,
            [EMetaFieldType.Int] = -12,
            [EMetaFieldType.Long] = 9_007_199_254_740_993L,
            [EMetaFieldType.Float] = 12.125d,
            [EMetaFieldType.Decimal] = 17.125m,
            [EMetaFieldType.DateTime] = new DateTime(2026, 12, 28, 10, 15, 30, DateTimeKind.Unspecified),
            [EMetaFieldType.String] = "Сливовый",
            [EMetaFieldType.Text] = "Первый абзац\nВторой абзац",
        };
        var fields = expected.Keys.ToDictionary(fieldType => fieldType, fieldType => new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = fieldType.ToString(), Title = fieldType.ToString(),
            Type = fieldType, IsNullable = true,
        });
        foreach (var (fieldType, field) in fields)
        {
            var value = new PostMetaValueEntity { Id = Guid.NewGuid(), Post = post, MetaField = field, Type = fieldType };
            value.Set(field, expected[fieldType]);
            db.PostMetaValues.Add(value);
        }
        await db.SaveChangesAsync(cancellationToken);

        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        await AssertTypedValuesAsync();
        var intField = fields[EMetaFieldType.Int].Id;
        await db.PostMetaValues.Where(value => value.MetaFieldId == intField)
            .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.Int, 15), cancellationToken);
        expected[EMetaFieldType.Int] = 15;
        await AssertTypedValuesAsync();

        await migrator.MigrateAsync(previous, cancellationToken);
        var retained = await db.PostMetaValues.Where(value => value.PostId == post.Id).Include(value => value.MetaField)
            .AsNoTracking().ToDictionaryAsync(value => value.Type, value => value.Get(), cancellationToken);
        retained.Should().BeEquivalentTo(expected);
        var decimalStillTyped = await db.Database.SqlQuery<decimal>($"""
            SELECT decimal_value AS "Value"
            FROM cms.read_post_decimal_values({type.Id}, {new[] { fields[EMetaFieldType.Decimal].Id }}, {new[] { post.Id }})
            """).SingleAsync(cancellationToken);
        decimalStillTyped.Should().Be(17.125m);
        var intColumn = $"SELECT field_{intField:N} AS \"Value\" FROM cms.post_type_{type.Id:N} WHERE post_id = {{0}}";
        (await db.Database.SqlQueryRaw<int?>(intColumn, post.Id).SingleAsync(cancellationToken)).Should().BeNull();

        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        await AssertTypedValuesAsync();

        async Task AssertTypedValuesAsync()
        {
            var values = await PostScalarStorage.Query(db, type.Id, fields.Values.Select(field => field.Id).ToArray(), [post.Id])
                .ToDictionaryAsync(value => value.FieldId, cancellationToken);
            values.Should().HaveCount(fields.Count);
            foreach (var (fieldType, field) in fields)
            {
                var value = new PostMetaValueEntity { MetaField = field };
                PostScalarStorage.Apply(value, values[field.Id]);
                value.Get().Should().Be(expected[fieldType]);
            }
        }
    }

    [Fact]
    public async Task Migrate_RequiredScalarWithIncompleteLegacyData_LeavesMissingValuesOnEavUntilActivation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateHistoricalContext().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261228100000_SyncCmsPostScalarValues";
        await migrator.MigrateAsync(previous, cancellationToken);

        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var post = new PostEntity
        {
            Id = Guid.NewGuid(), PostType = type, Slug = "product", Title = "Product",
            User = new UserEntity
            {
                Id = Guid.NewGuid(), FirstName = "Test", LastName = "Author",
                UserType = new UserTypeEntity { Id = Guid.NewGuid(), TypeName = "author", Title = "Author" },
            },
        };
        var active = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "available", Title = "Available", Type = EMetaFieldType.Bool,
        };
        var pending = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "code", Title = "Code", Type = EMetaFieldType.String,
        };
        db.MetaFields.Add(pending);
        db.PostMetaValues.Add(new PostMetaValueEntity
        {
            Id = Guid.NewGuid(), Post = post, MetaField = active, Type = active.Type, Bool = false,
        });
        await db.SaveChangesAsync(cancellationToken);

        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        var activeIds = await PostScalarStorage.RequiredFieldIdsAsync(db, [active.Id, pending.Id], cancellationToken);
        activeIds.Should().Equal(active.Id);
        var initial = await PostScalarStorage.Query(db, type.Id, [active.Id, pending.Id], [post.Id]).SingleAsync(cancellationToken);
        initial.Bool.Should().BeFalse();
        (await db.PostMetaValues.AnyAsync(value => value.MetaFieldId == pending.Id, cancellationToken)).Should().BeFalse();

        pending.Default = new MetaFieldDefaultValue { StringShort = "legacy-code" };
        await db.SaveChangesAsync(cancellationToken);
        var filled = await PostScalarStorage.Query(db, type.Id, [pending.Id], [post.Id]).SingleAsync(cancellationToken);
        filled.StringShort.Should().Be("legacy-code");

        await migrator.MigrateAsync(previous, cancellationToken);
        var legacyValue = await db.PostMetaValues.Where(value => value.MetaFieldId == pending.Id)
            .Select(value => value.StringShort).SingleAsync(cancellationToken);
        legacyValue.Should().Be("legacy-code");
        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        (await PostScalarStorage.RequiredFieldIdsAsync(db, [active.Id, pending.Id], cancellationToken))
            .Should().BeEquivalentTo([active.Id, pending.Id]);

        pending.Disabled = true;
        await db.SaveChangesAsync(cancellationToken);
        (await PostScalarStorage.RequiredFieldIdsAsync(db, [active.Id, pending.Id], cancellationToken))
            .Should().Equal(active.Id);
        (await db.PostMetaValues.Where(value => value.MetaFieldId == pending.Id)
            .Select(value => value.StringShort).SingleAsync(cancellationToken)).Should().Be("legacy-code");
    }

    [Fact]
    public async Task Migrate_ExistingScalarList_BackfillsStableItemsAndPreservesEavOnDowngrade()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateHistoricalContext().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261228102000_RequireCmsPostScalarValues";
        await migrator.MigrateAsync(previous, cancellationToken);

        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var other = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "article", Title = "Article" };
        var post = new PostEntity
        {
            Id = Guid.NewGuid(), PostType = type, Slug = "product", Title = "Product",
            User = new UserEntity
            {
                Id = Guid.NewGuid(), FirstName = "Test", LastName = "Author",
                UserType = new UserTypeEntity { Id = Guid.NewGuid(), TypeName = "author", Title = "Author" },
            },
        };
        var price = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "prices", Title = "Prices",
            Type = EMetaFieldType.Decimal, IsMultiple = true, IsNullable = true,
        };
        var availability = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "availability", Title = "Availability",
            Type = EMetaFieldType.Bool, IsMultiple = true, IsNullable = true,
        };
        var expected = new (Guid Id, int Index, decimal? Price)[]
        {
            (Guid.Parse("00000000-0000-0000-0000-000000000001"), 2, 125.125m),
            (Guid.Parse("00000000-0000-0000-0000-000000000002"), 2, 125.125m),
            (Guid.Parse("00000000-0000-0000-0000-000000000003"), 5, null),
        };
        db.PostTypes.Add(other);
        db.PostMetaValues.AddRange(expected.Reverse().Select(item => new PostMetaValueEntity
        {
            Id = item.Id, Post = post, MetaField = price, Type = price.Type, Index = item.Index, Decimal = item.Price,
        }));
        db.PostMetaValues.Add(new PostMetaValueEntity
        {
            Id = Guid.NewGuid(), Post = post, MetaField = availability, Type = availability.Type, Bool = false,
        });
        await db.SaveChangesAsync(cancellationToken);

        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        await AssertItemsAsync();
        var flag = await ReadListAsync(type.Id, availability.Id).SingleAsync(cancellationToken);
        flag.Bool.Should().BeFalse();
        flag.HasValue.Should().BeTrue();

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.PostMetaValues.Where(value => value.Id == expected[0].Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.Decimal, 600m), cancellationToken);
            (await ReadTypedAsync(type.Id))[0].Decimal.Should().Be(600m);
            await transaction.RollbackAsync(cancellationToken);
        }
        await AssertItemsAsync();

        await db.Posts.Where(p => p.Id == post.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.PostTypeId, other.Id), cancellationToken);
        (await ReadTypedAsync(type.Id)).Should().BeEmpty();
        (await ReadTypedAsync(other.Id)).Should().BeEmpty();
        await db.Posts.Where(p => p.Id == post.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.PostTypeId, type.Id), cancellationToken);
        await AssertItemsAsync();

        await migrator.MigrateAsync(previous, cancellationToken);
        var rows = await db.PostMetaValues.AsNoTracking().Where(value => value.PostId == post.Id && value.MetaFieldId == price.Id)
            .OrderBy(value => value.Index).ThenBy(value => value.Id).ToListAsync(cancellationToken);
        rows.Select(value => (value.Id, value.Index, value.Decimal)).Should().Equal(expected);
        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        await AssertItemsAsync();

        async Task AssertItemsAsync()
        {
            var rows = await ReadTypedAsync(type.Id);
            rows.Select(value => (value.ValueId!.Value, value.Index, value.Decimal)).Should().Equal(expected);
        }

        Task<List<PostScalarStorage>> ReadTypedAsync(Guid typeId)
            => ReadListAsync(typeId, price.Id)
                .OrderBy(value => value.Index).ThenBy(value => value.ValueId).ToListAsync(cancellationToken);

        IQueryable<PostScalarStorage> ReadListAsync(Guid typeId, Guid fieldId)
            => db.Database.SqlQuery<PostScalarStorage>($"""
                SELECT value.post_id, value.field_id, value.value_id, value."index",
                    num_nonnulls(value."bool", value."decimal") > 0 AS has_value, value."bool",
                    value."int", value."long", value."float", value."decimal", value.date_time,
                    value.string_short, value.string_text
                FROM cms.post_scalar_list_values AS value
                JOIN cms.posts AS post ON post.id = value.post_id
                JOIN public.meta_fields AS field ON field.id = value.field_id AND field.post_type_id = post.post_type_id
                WHERE post.post_type_id = {typeId} AND value.field_id = {fieldId} AND value.post_id = {post.Id}
                """);
    }

    [Fact]
    public async Task Migrate_ExistingPostChoices_CopiesIdsAndPreservesEavOnDowngrade()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateHistoricalContext().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261228104000_SyncCmsPostScalarListValues";
        await migrator.MigrateAsync(previous, cancellationToken);

        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var other = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "article", Title = "Article" };
        var post = new PostEntity
        {
            Id = Guid.NewGuid(), PostType = type, Slug = "product", Title = "Product",
            User = new UserEntity
            {
                Id = Guid.NewGuid(), FirstName = "Test", LastName = "Author",
                UserType = new UserTypeEntity { Id = Guid.NewGuid(), TypeName = "author", Title = "Author" },
            },
        };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var removed = Guid.NewGuid();
        var single = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "state", Title = "State", IsNullable = true,
            Type = EMetaFieldType.Select, Variants = [new() { Id = first, Key = "draft", Title = "Draft" }],
        };
        var many = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "labels", Title = "Labels", IsNullable = true,
            Type = EMetaFieldType.SelectMany,
            Variants = [new() { Id = first, Key = "one", Title = "One" }, new() { Id = second, Key = "two", Title = "Two" }],
        };
        var chosen = new PostMetaValueEntity
        {
            Id = Guid.NewGuid(), Post = post, MetaField = single, Type = single.Type, VariantId = first,
        };
        var sequence = new PostMetaValueEntity
        {
            Id = Guid.NewGuid(), Post = post, MetaField = many, Type = many.Type, VariantsIds = [second, removed, first, second],
        };
        db.PostTypes.Add(other);
        db.PostMetaValues.AddRange(chosen, sequence);
        await db.SaveChangesAsync(cancellationToken);

        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        await AssertChoicesAsync();

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.PostMetaValues.Where(value => value.Id == sequence.Id)
                .ExecuteDeleteAsync(cancellationToken);
            (await ReadChoicesAsync()).Should().ContainSingle();
            await transaction.RollbackAsync(cancellationToken);
        }
        await AssertChoicesAsync();

        await db.Posts.Where(value => value.Id == post.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.PostTypeId, other.Id), cancellationToken);
        (await ReadChoicesAsync()).Should().BeEmpty();
        await db.Posts.Where(value => value.Id == post.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.PostTypeId, type.Id), cancellationToken);
        await AssertChoicesAsync();

        await migrator.MigrateAsync(previous, cancellationToken);
        var retained = await db.PostMetaValues.AsNoTracking().Where(value => value.Id == sequence.Id)
            .Select(value => value.VariantsIds).SingleAsync(cancellationToken);
        retained.Should().Equal(sequence.VariantsIds);
        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        await AssertChoicesAsync();

        Task<List<PostChoiceStorage>> ReadChoicesAsync() => db.Database.SqlQuery<PostChoiceStorage>($"""
                SELECT choice.value_id, choice.post_id, choice.field_id, choice."index",
                    choice.variant_id, choice.variants_ids
                FROM cms.post_choice_values AS choice
                JOIN cms.posts AS post ON post.id = choice.post_id
                JOIN public.meta_fields AS field ON field.id = choice.field_id AND field.post_type_id = post.post_type_id
                WHERE post.post_type_id = {type.Id} AND choice.post_id = {post.Id}
                  AND choice.field_id = ANY({new[] { single.Id, many.Id }})
                """)
            .ToListAsync(cancellationToken);

        async Task AssertChoicesAsync()
        {
            var values = await ReadChoicesAsync();
            values.Should().HaveCount(2);
            values.Single(value => value.ValueId == chosen.Id).VariantId.Should().Be(first);
            values.Single(value => value.ValueId == sequence.Id).VariantsIds.Should().Equal(sequence.VariantsIds);
        }
    }

    [Fact]
    public async Task Migrate_ExistingPostReferences_CopiesValidLinksAndRetainsUnresolvedLegacyValues()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateHistoricalContext().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261228110000_SyncCmsPostChoiceValues";
        await migrator.MigrateAsync(previous, cancellationToken);

        var productType = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var manufacturerType = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "manufacturer", Title = "Manufacturer" };
        var user = new UserEntity
        {
            Id = Guid.NewGuid(), FirstName = "Test", LastName = "Author",
            UserType = new UserTypeEntity { Id = Guid.NewGuid(), TypeName = "author", Title = "Author" },
        };
        var source = Post(productType, "product");
        var target = Post(manufacturerType, "manufacturer");
        var wrongType = Post(productType, "wrong-type");
        var missing = Guid.NewGuid();
        var relation = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = productType, Key = "maker", Title = "Maker",
            Type = EMetaFieldType.Relation, ModelName = "Post.manufacturer", IsNullable = true, IsMultiple = true,
        };
        db.Posts.AddRange(source, target, wrongType);
        db.PostMetaValues.AddRange(new[] { target.Id, missing, wrongType.Id }.Select((id, index) => new PostMetaValueEntity
        {
            Id = Guid.NewGuid(), Post = source, MetaField = relation, Type = relation.Type, Index = index, ModelId = id,
        }));
        await db.SaveChangesAsync(cancellationToken);

        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        await AssertValidReferenceAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.Posts.Where(post => post.Id == target.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(post => post.PostTypeId, productType.Id), cancellationToken));
        error.ConstraintName.Should().Be("fk_post_reference_target_type");
        await AssertValidReferenceAsync();

        await migrator.MigrateAsync(previous, cancellationToken);
        var legacy = await db.PostMetaValues.Where(value => value.PostId == source.Id && value.MetaFieldId == relation.Id)
            .OrderBy(value => value.Index).Select(value => value.ModelId).ToListAsync(cancellationToken);
        legacy.Should().Equal(target.Id, missing, wrongType.Id);
        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        await AssertValidReferenceAsync();

        var generic = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostTypeId = productType.Id, Key = "related", Title = "Related",
            Type = EMetaFieldType.Relation, ModelName = "Post", IsNullable = true,
        };
        db.PostMetaValues.Add(new PostMetaValueEntity
        {
            Id = Guid.NewGuid(), PostId = source.Id, MetaField = generic,
            Type = generic.Type, ModelId = target.Id,
        });
        await db.SaveChangesAsync(cancellationToken);
        await db.PostMetaValues.Where(value => value.MetaFieldId == relation.Id && value.ModelId == target.Id)
            .ExecuteDeleteAsync(cancellationToken);
        await db.Posts.Where(post => post.Id == target.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(post => post.PostTypeId, productType.Id), cancellationToken);
        (await PostReferenceStorage.Query(db, productType.Id, [generic.Id], [source.Id]).SingleAsync(cancellationToken))
            .TargetId.Should().Be(target.Id);

        PostEntity Post(PostTypeEntity type, string slug)
            => new() { Id = Guid.NewGuid(), PostType = type, Slug = slug, Title = slug, User = user };

        async Task AssertValidReferenceAsync()
        {
            var stored = await PostReferenceStorage.Query(db, productType.Id, [relation.Id], [source.Id]).SingleAsync(cancellationToken);
            stored.TargetId.Should().Be(target.Id);
            stored.Index.Should().Be(0);
        }
    }

    [Fact]
    public async Task Migrate_ExistingPostMedia_BackfillsValidFilesAndCascadesOnFileDeletion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = CreateHistoricalContext().CreateInstance();
        var migrator = db.GetService<IMigrator>();
        const string previous = "20261228112000_SyncCmsPostReferenceValues";
        await migrator.MigrateAsync(previous, cancellationToken);

        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "article", Title = "Article" };
        var user = new UserEntity
        {
            Id = Guid.NewGuid(), FirstName = "Test", LastName = "Author",
            UserType = new UserTypeEntity { Id = Guid.NewGuid(), TypeName = "author", Title = "Author" },
        };
        var file = new FileEntity
        {
            Id = Guid.NewGuid(), User = user, FileName = "cover.jpg", FileExt = "jpg",
            FilePhysicalPath = "cover.jpg", FileVirtualPath = "/cover.jpg",
        };
        var post = new PostEntity { Id = Guid.NewGuid(), PostType = type, User = user, Title = "Article", Slug = "article" };
        var field = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "images", Title = "Images",
            Type = EMetaFieldType.Image, IsNullable = true, IsMultiple = true,
        };
        var missing = Guid.NewGuid();
        db.Files.Add(file);
        db.PostMetaValues.AddRange(new[] { file.Id, missing, file.Id }.Select((fileId, index) => new PostMetaValueEntity
        {
            Id = Guid.NewGuid(), Post = post, MetaField = field, Type = field.Type, ModelId = fileId, Index = index,
        }));
        await db.SaveChangesAsync(cancellationToken);

        var references = PostReferenceStorage.Query(db, type.Id, [field.Id], [post.Id]);
        var values = db.PostMetaValues.Where(value => value.PostId == post.Id && value.MetaFieldId == field.Id);
        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        await AssertBackfillAsync();
        await migrator.MigrateAsync(previous, cancellationToken);
        (await values.OrderBy(value => value.Index).Select(value => value.ModelId).ToListAsync(cancellationToken))
            .Should().Equal(file.Id, missing, file.Id);
        await migrator.MigrateAsync(BeforeCatalogMove, cancellationToken);
        await AssertBackfillAsync();

        var invalid = await Assert.ThrowsAsync<PostgresException>(() => values.Where(value => value.Index == 0)
            .ExecuteUpdateAsync(setters => setters.SetProperty(value => value.ModelId, missing), cancellationToken));
        invalid.ConstraintName.Should().Be("cms_post_media_target");
        await AssertBackfillAsync();

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            await db.Files.Where(item => item.Id == file.Id).ExecuteDeleteAsync(cancellationToken);
            (await references.AnyAsync(cancellationToken)).Should().BeFalse();
            await transaction.RollbackAsync(cancellationToken);
        }
        await AssertBackfillAsync();
        await db.Files.Where(item => item.Id == file.Id).ExecuteDeleteAsync(cancellationToken);
        (await references.AnyAsync(cancellationToken)).Should().BeFalse();

        async Task AssertBackfillAsync()
        {
            var stored = await references.OrderBy(value => value.Index).ToListAsync(cancellationToken);
            stored.Select(value => value.Index).Should().Equal(0, 2);
            stored.Select(value => value.TargetId).Should().Equal(file.Id, file.Id);
        }
    }

    private HistoricalContextFactory CreateHistoricalContext() => new(new()
    {
        ConnectionString = _postgreSqlContainer.GetConnectionString(),
        ProviderName = DatabaseProviderConstants.PostgreSQL,
    });

    private sealed class HistoricalContextFactory(DatabaseConnectionOpt connection) : IMarsDbContextFactory
    {
        private readonly MarsDbContextPostgreSQLFactory _factory = new(connection);

        public void OptionsBuilderAction(DbContextOptionsBuilder options)
        {
            _factory.OptionsBuilderAction(options);
            options.EnableServiceProviderCaching(false);
            ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(new MarsDbContextOptionExtension(this));
        }

        public MarsDbContext CreateInstance()
        {
            var options = new DbContextOptionsBuilder<MarsDbContext>();
            OptionsBuilderAction(options);
            return new MarsDbContext(options.Options);
        }

        public void OnModelCreating(ModelBuilder builder)
        {
            _factory.OnModelCreating(builder);
            builder.Entity<NonPostMetaFieldEntity>().ToTable("non_post_fields", "public");
            builder.Entity<MetaFieldEntity>().ToTable("meta_fields", "public");
            builder.Entity<PostEntity>().Ignore(post => post.Version);
            builder.Entity<PostMetaValueEntity>().Metadata.SetSqlQuery(null);
            builder.Entity<PostMetaValueEntity>().ToTable("post_meta_values", "cms")
                .Property(value => value.CreatedAt).HasDefaultValueSql("now()");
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
