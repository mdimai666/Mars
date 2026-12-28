using System.Text.Json;
using FluentAssertions;
using Npgsql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class CmsSqlBoundaryTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task CreatePost_FailedWriteAfterSuccessfulCreate_RollsBackWholeTransaction()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var writer = fixture.CreateApplicationConnection();
        await writer.OpenAsync(cancellationToken);

        var productId = Guid.NewGuid();
        (await CreatePostAsync(writer, null, productId, 12.50m, cancellationToken)).Should().Be(productId);

        await using var observer = fixture.CreateApplicationConnection();
        await observer.OpenAsync(cancellationToken);
        var version = await ReadProductAsync(observer, productId, 12.50m, cancellationToken);
        var provisionalId = Guid.NewGuid();
        var failedId = Guid.NewGuid();

        await using (var transaction = await writer.BeginTransactionAsync(cancellationToken))
        {
            (await CreatePostAsync(writer, transaction, provisionalId, 17.75m, cancellationToken))
                .Should().Be(provisionalId);
            await ReadProductAsync(writer, provisionalId, 17.75m, cancellationToken, transaction);

            var failure = await Assert.ThrowsAsync<PostgresException>(
                () => CreatePostAsync(writer, transaction, failedId, 99m, cancellationToken, duplicateField: true));
            failure.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            failure.ConstraintName.Should().Be("cms_update_post_fields");
            await transaction.RollbackAsync(cancellationToken);
        }

        await using var absent = new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT FROM cms.read_posts_for_query(NULL, 'product', @posts, true))
            """, observer);
        absent.Parameters.AddWithValue("posts", new[] { provisionalId, failedId });
        (await absent.ExecuteScalarAsync(cancellationToken)).Should().Be(true);
        (await ReadProductAsync(observer, productId, 12.50m, cancellationToken)).Should().Be(version);
    }

    [Fact]
    public async Task UpdatePost_StaleVersion_ReportsConflictAndPreservesCommittedPost()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateApplicationConnection();
        await connection.OpenAsync(cancellationToken);
        var postId = Guid.NewGuid();
        await CreatePostAsync(connection, null, postId, 12.50m, cancellationToken);
        var oldVersion = await ReadProductAsync(connection, postId, 12.50m, cancellationToken);

        await using var update = new NpgsqlCommand("""
            SELECT cms.update_post(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Manager')), @post, @version, 'product',
                'Product', @slug, '{}'::text[], '', '', '', '', '{}'::uuid[],
                jsonb_build_array(jsonb_build_object('meta_field_id', @field, 'type', 15, 'decimal', @price)))
            """, connection);
        update.Parameters.AddWithValue("actor_id", fixture.AuthorId);
        update.Parameters.AddWithValue("post", postId);
        update.Parameters.AddWithValue("slug", postId.ToString("N"));
        update.Parameters.AddWithValue("version", oldVersion);
        update.Parameters.AddWithValue("field", fixture.PriceFieldId);
        update.Parameters.AddWithValue("price", 21m);
        var version = (long)(await update.ExecuteScalarAsync(cancellationToken))!;
        version.Should().BeGreaterThan(oldVersion);
        (await ReadProductAsync(connection, postId, 21m, cancellationToken)).Should().Be(version);

        update.Parameters["price"].Value = 99m;
        var failure = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteScalarAsync(cancellationToken));
        failure.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        failure.ConstraintName.Should().Be("cms_update_post_version");
        (await ReadProductAsync(connection, postId, 21m, cancellationToken)).Should().Be(version);
    }

    [Fact]
    public async Task UpsertGeneratedValues_SameTransaction_AdvancesVersionAndRejectsOpenedForm()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateApplicationConnection();
        await connection.OpenAsync(ct);
        var postId = Guid.NewGuid();
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await CreatePostAsync(connection, transaction, postId, 12.50m, ct);
        var openedVersion = await ReadProductAsync(connection, postId, 12.50m, ct, transaction);

        await using var generate = new NpgsqlCommand("""
            SELECT cms.regenerate_post_meta_values(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Manager')), jsonb_build_object('values', jsonb_build_array(jsonb_build_object(
                'post_id', @post, 'meta_field_id', @field, 'type', 15, 'decimal', @price))))
            """, connection, transaction);
        generate.Parameters.AddWithValue("actor_id", fixture.AuthorId);
        generate.Parameters.AddWithValue("post", postId);
        generate.Parameters.AddWithValue("field", fixture.PriceFieldId);
        generate.Parameters.AddWithValue("price", 22m);
        (await generate.ExecuteScalarAsync(ct)).Should().Be(1);
        var generatedVersion = await ReadProductAsync(connection, postId, 22m, ct, transaction);
        generatedVersion.Should().BeGreaterThan(openedVersion);
        await transaction.CommitAsync(ct);

        await using var save = new NpgsqlCommand("""
            SELECT cms.update_post(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Manager')), @post, @version, 'product', 'Product', @slug,
                '{}'::text[], '', '', '', '', '{}'::uuid[], '[]'::jsonb)
            """, connection);
        save.Parameters.AddWithValue("actor_id", fixture.AuthorId);
        save.Parameters.AddWithValue("post", postId);
        save.Parameters.AddWithValue("version", openedVersion);
        save.Parameters.AddWithValue("slug", postId.ToString("N"));
        (await Assert.ThrowsAsync<PostgresException>(() => save.ExecuteScalarAsync(ct)))
            .ConstraintName.Should().Be("cms_update_post_version");
        (await ReadProductAsync(connection, postId, 22m, ct)).Should().Be(generatedVersion);
    }

    [Fact]
    public async Task UpsertGeneratedValues_InvalidSecondValue_RollsBackWholeBatch()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateApplicationConnection();
        await connection.OpenAsync(ct);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await CreatePostAsync(connection, null, first, 10m, ct);
        await CreatePostAsync(connection, null, second, 20m, ct);
        var firstVersion = await ReadProductAsync(connection, first, 10m, ct);
        var secondVersion = await ReadProductAsync(connection, second, 20m, ct);

        await using var command = new NpgsqlCommand("""
            SELECT cms.regenerate_post_meta_values(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Manager')), jsonb_build_object('values', jsonb_build_array(
                jsonb_build_object('post_id', @first, 'meta_field_id', @field, 'type', 15, 'decimal', 100),
                jsonb_build_object('post_id', @second, 'meta_field_id', @field, 'type', 18, 'string_short', 'invalid'))))
            """, connection);
        command.Parameters.AddWithValue("actor_id", fixture.AuthorId);
        command.Parameters.AddWithValue("first", first);
        command.Parameters.AddWithValue("second", second);
        command.Parameters.AddWithValue("field", fixture.PriceFieldId);
        (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync(ct)))
            .ConstraintName.Should().Be("cms_update_post_fields");

        (await ReadProductAsync(connection, first, 10m, ct)).Should().Be(firstVersion);
        (await ReadProductAsync(connection, second, 20m, ct)).Should().Be(secondVersion);
    }

    [Theory]
    [InlineData(null, "P0041")]
    [InlineData(1L, "P0001")]
    public async Task RegenerateMetaValues_FailedValueWrite_RollsBackCounterAndValues(long? resetValue, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var sequenceField = Guid.NewGuid();
        var scope = sequenceField.ToString();
        await using var owner = fixture.CreateCatalogConnection();
        await owner.OpenAsync(ct);
        await using var define = new NpgsqlCommand("""
            INSERT INTO cms.meta_fields (id, post_type_id, key, title, description, disabled,
                hidden, is_multiple, is_nullable, "order", tags, type)
            VALUES (@field, @type, @scope, 'Number', '', false, false, false, true, 0, '{}', 18);
            INSERT INTO cms.meta_sequences (id, meta_field_id, scope_key, last_value)
            VALUES (gen_random_uuid(), @field, @scope, 40);
            """, owner);
        define.Parameters.AddWithValue("field", sequenceField);
        define.Parameters.AddWithValue("type", fixture.TypeId);
        define.Parameters.AddWithValue("scope", scope);
        await define.ExecuteNonQueryAsync(ct);

        await using var connection = fixture.CreateApplicationConnection();
        await connection.OpenAsync(ct);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await CreatePostAsync(connection, null, first, 10m, ct);
        await CreatePostAsync(connection, null, second, 20m, ct);
        var firstVersion = await ReadProductAsync(connection, first, 10m, ct);

        await using var command = new NpgsqlCommand("""
            SELECT cms.regenerate_post_meta_values(
                jsonb_build_object('user_id', @author::uuid, 'roles', jsonb_build_array('Admin')),
                jsonb_build_object(
                    'values', jsonb_build_array(
                        jsonb_build_object('post_id', @first, 'meta_field_id', @price, 'type', 15, 'decimal', 100),
                        jsonb_build_object('post_id', @second, 'meta_field_id', @price, 'type', @value_type, 'decimal', 200)),
                    'sequences', jsonb_build_array(jsonb_build_object('post_id', @first, 'meta_field_id', @field,
                        'scope', @scope, 'prefix', 'P', 'padding_width', 4, 'reset_value', @reset_value::bigint))))
            """, connection);
        command.Parameters.AddWithValue("author", fixture.AuthorId);
        command.Parameters.AddWithValue("first", first);
        command.Parameters.AddWithValue("second", second);
        command.Parameters.AddWithValue("price", fixture.PriceFieldId);
        command.Parameters.AddWithValue("field", sequenceField);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("value_type", 18);
        command.Parameters.AddWithValue("reset_value", NpgsqlTypes.NpgsqlDbType.Bigint, (object?)resetValue ?? DBNull.Value);

        (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteScalarAsync(ct)))
            .ConstraintName.Should().Be("cms_update_post_fields");
        (await ReadProductAsync(connection, first, 10m, ct)).Should().Be(firstVersion);
        await ReadProductAsync(connection, second, 20m, ct);

        await using var readCounter = new NpgsqlCommand(
            "SELECT last_value FROM cms.meta_sequences WHERE meta_field_id = @field AND scope_key = @scope", owner);
        readCounter.Parameters.AddWithValue("field", sequenceField);
        readCounter.Parameters.AddWithValue("scope", scope);
        (await readCounter.ExecuteScalarAsync(ct)).Should().Be(40L);

        command.Parameters["value_type"].Value = 15;
        (await command.ExecuteScalarAsync(ct)).Should().Be(3);
        (await readCounter.ExecuteScalarAsync(ct)).Should().Be(resetValue ?? 41L);
        await using var readValue = new NpgsqlCommand("""
            SELECT value->>'string_short' FROM jsonb_array_elements(cms.read_post(NULL, @post)->'meta_values') AS value
            WHERE (value->>'meta_field_id')::uuid = @field
            """, connection);
        readValue.Parameters.AddWithValue("post", first);
        readValue.Parameters.AddWithValue("field", sequenceField);
        (await readValue.ExecuteScalarAsync(ct)).Should().Be(expected);
        await ReadProductAsync(connection, first, 100m, ct);
        await ReadProductAsync(connection, second, 200m, ct);
    }

    [Fact]
    public async Task DeletePosts_OneStaleVersion_RollsBackWholeBatch()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateApplicationConnection();
        await connection.OpenAsync(ct);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await CreatePostAsync(connection, null, first, 10m, ct);
        await CreatePostAsync(connection, null, second, 20m, ct);
        var firstVersion = await ReadProductAsync(connection, first, 10m, ct);
        var secondVersion = await ReadProductAsync(connection, second, 20m, ct);
        await using var delete = new NpgsqlCommand("SELECT cms.delete_posts(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Manager')), @ids, @versions)", connection);
        delete.Parameters.AddWithValue("actor_id", fixture.AuthorId);
        delete.Parameters.AddWithValue("ids", new[] { first, second });
        delete.Parameters.AddWithValue("versions", new[] { firstVersion, secondVersion - 1 });
        (await Assert.ThrowsAsync<PostgresException>(() => delete.ExecuteScalarAsync(ct)))
            .ConstraintName.Should().Be("cms_delete_post_version");
        (await ReadProductAsync(connection, first, 10m, ct)).Should().Be(firstVersion);
        (await ReadProductAsync(connection, second, 20m, ct)).Should().Be(secondVersion);

        delete.Parameters["versions"].Value = new[] { firstVersion, secondVersion };
        (await delete.ExecuteScalarAsync(ct)).Should().Be(2);
    }

    [Fact]
    public async Task WritePost_DisabledTypeOrInvalidStatus_RejectsDirectSql()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var owner = fixture.CreateCatalogConnection();
        await owner.OpenAsync(ct);
        await using var connection = fixture.CreateApplicationConnection();
        await connection.OpenAsync(ct);
        var post = Guid.NewGuid();
        var type = $"post_{post:N}";
        await using var definition = new NpgsqlCommand("""
            INSERT INTO cms.post_types (id, type_name, title, tags, disabled, visibility, enabled_features)
            VALUES (@post, @type, 'Status test', '{}', false, 0, '["Status"]');
            INSERT INTO cms.post_statuses (id, post_type_id, slug, title, color, "order")
            VALUES (gen_random_uuid(), @post, 'draft', 'Draft', '', 0);
            """, owner);
        definition.Parameters.AddWithValue("post", post);
        definition.Parameters.AddWithValue("type", type);
        await definition.ExecuteNonQueryAsync(ct);
        await using var seed = new NpgsqlCommand("""
            SELECT cms.create_post(jsonb_build_object('user_id', @author::uuid, 'roles', '[]'::jsonb), @post, @type, 'Status test', 'status-test', '{}'::text[],
                @status, '', '', '', '{}'::uuid[], '[]'::jsonb)
            """, connection);
        seed.Parameters.AddWithValue("post", post);
        seed.Parameters.AddWithValue("type", type);
        seed.Parameters.AddWithValue("author", fixture.AuthorId);
        seed.Parameters.AddWithValue("status", "missing");
        (await Assert.ThrowsAsync<PostgresException>(() => seed.ExecuteScalarAsync(ct)))
            .ConstraintName.Should().Be("cms_post_status");
        seed.Parameters["status"].Value = "draft";
        (await seed.ExecuteScalarAsync(ct)).Should().Be(post);

        await using var update = new NpgsqlCommand("""
            SELECT cms.update_post(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Manager')), @post, @version, @type,
                'Changed title', 'status-test', '{}'::text[], @status, '', '', '', '{}'::uuid[], NULL)
            """, connection);
        update.Parameters.AddWithValue("actor_id", fixture.AuthorId);
        update.Parameters.AddWithValue("post", post);
        update.Parameters.AddWithValue("type", type);
        await using var readVersion = new NpgsqlCommand("SELECT (cms.read_post(NULL, @post)->>'version')::bigint", connection);
        readVersion.Parameters.AddWithValue("post", post);
        update.Parameters.AddWithValue("version", (long)(await readVersion.ExecuteScalarAsync(ct))!);
        update.Parameters.AddWithValue("status", "missing");
        (await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteScalarAsync(ct)))
            .ConstraintName.Should().Be("cms_post_status");

        await using var change = new NpgsqlCommand("UPDATE cms.post_types SET enabled_features = '[]' WHERE id = @type", owner);
        change.Parameters.AddWithValue("type", post);
        await change.ExecuteNonQueryAsync(ct);
        update.Parameters["status"].Value = "draft";
        (await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteScalarAsync(ct)))
            .ConstraintName.Should().Be("cms_post_status");

        change.CommandText = "UPDATE cms.post_types SET disabled = true WHERE id = @type";
        await change.ExecuteNonQueryAsync(ct);
        update.Parameters["status"].Value = "";
        (await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteScalarAsync(ct)))
            .ConstraintName.Should().Be("cms_writable_post_type");
        seed.Parameters["post"].Value = Guid.NewGuid();
        seed.Parameters["status"].Value = "";
        (await Assert.ThrowsAsync<PostgresException>(() => seed.ExecuteScalarAsync(ct)))
            .ConstraintName.Should().Be("cms_writable_post_type");

        await using var check = new NpgsqlCommand("""
            SELECT cms.read_post(jsonb_build_object('user_id', @author::uuid, 'roles', '["Admin"]'::jsonb), @post)->>'title'
            """, connection);
        check.Parameters.AddWithValue("author", fixture.AuthorId);
        check.Parameters.AddWithValue("post", post);
        (await check.ExecuteScalarAsync(ct)).Should().Be("Status test");
    }

    [Fact]
    public async Task SqlBoundary_ApplicationLogin_CannotAssumeOwnershipOrChangeSchema()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateApplicationConnection();
        await connection.OpenAsync(cancellationToken);
        await using var roles = new NpgsqlCommand("""
            SELECT current_setting('server_version_num')::int / 10000 = 15
                AND session_user = 'cms_test_app' AND current_user = session_user
                AND pg_get_userbyid(relowner) = 'cms_test_owner'
                AND NOT (SELECT rolcanlogin FROM pg_roles WHERE rolname = 'cms_test_owner')
                AND pg_has_role('cms_test_migrator', 'cms_test_owner', 'MEMBER')
                AND NOT pg_has_role(current_user, 'cms_test_owner', 'MEMBER')
            FROM pg_class WHERE oid = 'cms.posts'::regclass
            """, connection);
        (await roles.ExecuteScalarAsync(cancellationToken)).Should().Be(true);

        await using var create = new NpgsqlCommand("""
            SELECT cms.save_post_type_definition(
                jsonb_build_object('user_id', @author::uuid, 'roles', '["Admin"]'::jsonb),
                @id, NULL, '{"type_name":"restricted_type","title":"Restricted type","visibility":0,"disabled":false,
                    "enabled_features":[],"tags":[],"fields":[],"statuses":[]}', true)
            """, connection);
        var id = Guid.NewGuid();
        create.Parameters.AddWithValue("author", fixture.AuthorId);
        create.Parameters.AddWithValue("id", id);
        (await create.ExecuteScalarAsync(cancellationToken)).Should().Be(id);

        string[] forbidden =
        [
            "SELECT * FROM cms.posts",
            "UPDATE cms.posts SET title = 'blocked' WHERE false",
            "INSERT INTO cms.posts DEFAULT VALUES",
            "DELETE FROM cms.posts WHERE false",
            "ALTER TABLE cms.posts ADD COLUMN unsafe integer",
            "CREATE TABLE cms.runtime_probe (id uuid)",
            "SELECT * FROM cms.read_post_meta_values(NULL, NULL, false)",
            "SELECT * FROM cms.post_read_candidates",
            $"SELECT * FROM cms.post_type_{id:N}",
            $"INSERT INTO cms.post_type_{id:N} DEFAULT VALUES",
            $"ALTER TABLE cms.post_type_{id:N} ADD COLUMN unsafe integer",
        ];
        foreach (var sql in forbidden)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(cancellationToken)))
                .SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sql);
        }
    }

    private async Task<Guid> CreatePostAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid postId, decimal price, CancellationToken cancellationToken, bool duplicateField = false)
    {
        var actor = JsonSerializer.Serialize(new { user_id = fixture.AuthorId, roles = new[] { "Manager" } });
        await using var command = new NpgsqlCommand("""
            SELECT cms.create_post(
                @actor::jsonb, @post, 'product',
                'Product', @slug, '{}'::text[], '', '', '', '', '{}'::uuid[],
                (SELECT jsonb_agg(jsonb_build_object(
                    'id', gen_random_uuid(), 'meta_field_id', @field, 'type', 15, 'index', 0, 'decimal', @price))
                 FROM generate_series(1, @count)))
            """, connection, transaction);
        command.Parameters.AddWithValue("post", postId);
        command.Parameters.AddWithValue("slug", postId.ToString("N"));
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("count", duplicateField ? 2 : 1);
        command.Parameters.AddWithValue("field", fixture.PriceFieldId);
        command.Parameters.AddWithValue("price", price);
        return (Guid)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<long> ReadProductAsync(NpgsqlConnection connection, Guid postId,
        decimal price, CancellationToken cancellationToken, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand("""
            SELECT (post->>'version')::bigint, (post->'user'->>'id')::uuid,
                (value->>'id')::uuid, (value->>'decimal')::numeric
            FROM cms.read_post(NULL, @post) AS post
            CROSS JOIN LATERAL jsonb_array_elements(post->'meta_values') AS value
            WHERE (post->>'post_type_id')::uuid = @type AND (value->>'meta_field_id')::uuid = @field
            """, connection, transaction);
        command.Parameters.AddWithValue("post", postId);
        command.Parameters.AddWithValue("field", fixture.PriceFieldId);
        command.Parameters.AddWithValue("type", fixture.TypeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        (await reader.ReadAsync(cancellationToken)).Should().BeTrue();
        var version = reader.GetInt64(0);
        version.Should().BePositive();
        reader.GetGuid(1).Should().Be(fixture.AuthorId);
        reader.GetGuid(2).Should().NotBeEmpty();
        reader.GetDecimal(3).Should().Be(price);
        (await reader.ReadAsync(cancellationToken)).Should().BeFalse();
        return version;
    }
}
