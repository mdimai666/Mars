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
        var priceId = Guid.NewGuid();
        (await CreatePostAsync(writer, null, productId, priceId, 12.50m, cancellationToken)).Should().Be(productId);

        await using var observer = fixture.CreateApplicationConnection();
        await observer.OpenAsync(cancellationToken);
        var version = await ReadProductAsync(observer, productId, priceId, 12.50m, cancellationToken);
        var provisionalId = Guid.NewGuid();
        var provisionalPriceId = Guid.NewGuid();
        var failedId = Guid.NewGuid();

        await using (var transaction = await writer.BeginTransactionAsync(cancellationToken))
        {
            (await CreatePostAsync(writer, transaction, provisionalId, provisionalPriceId, 17.75m, cancellationToken))
                .Should().Be(provisionalId);
            await ReadProductAsync(writer, provisionalId, provisionalPriceId, 17.75m, cancellationToken, transaction);

            var failure = await Assert.ThrowsAsync<PostgresException>(
                () => CreatePostAsync(writer, transaction, failedId, priceId, 99m, cancellationToken));
            failure.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
            failure.ConstraintName.Should().Be("pk_post_meta_values");
            await transaction.RollbackAsync(cancellationToken);
        }

        await using var absent = new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT FROM cms.posts WHERE id = ANY(@posts))
               AND NOT EXISTS (SELECT FROM cms.read_post_meta_values(@posts, ARRAY[@field], false))
            """, observer);
        absent.Parameters.AddWithValue("posts", new[] { provisionalId, failedId });
        absent.Parameters.AddWithValue("field", fixture.PriceFieldId);
        (await absent.ExecuteScalarAsync(cancellationToken)).Should().Be(true);
        (await ReadProductAsync(observer, productId, priceId, 12.50m, cancellationToken)).Should().Be(version);
    }

    [Fact]
    public async Task UpdatePost_StaleVersion_ReportsConflictAndPreservesCommittedPost()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateApplicationConnection();
        await connection.OpenAsync(cancellationToken);
        var postId = Guid.NewGuid();
        var priceId = Guid.NewGuid();
        await CreatePostAsync(connection, null, postId, priceId, 12.50m, cancellationToken);
        var oldVersion = await ReadProductAsync(connection, postId, priceId, 12.50m, cancellationToken);

        await using var update = new NpgsqlCommand("""
            SELECT cms.update_post(@post, @version::xid, cms.lock_writable_post_type('product'),
                'Updated product', @slug, '{}'::text[], '', '', '', '', '{}'::uuid[], NULL::jsonb)
            """, connection);
        update.Parameters.AddWithValue("post", postId);
        update.Parameters.AddWithValue("slug", postId.ToString("N"));
        update.Parameters.AddWithValue("version", oldVersion);
        (await update.ExecuteScalarAsync(cancellationToken)).Should().Be(postId);
        var version = await ReadProductAsync(connection, postId, priceId, 12.50m, cancellationToken);
        version.Should().NotBe(oldVersion);

        var failure = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteScalarAsync(cancellationToken));
        failure.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        failure.ConstraintName.Should().Be("cms_update_post_version");
        (await ReadProductAsync(connection, postId, priceId, 12.50m, cancellationToken)).Should().Be(version);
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

        await using var ddl = new NpgsqlCommand("CREATE TABLE cms.stage_one_probe (id uuid)", connection);
        var failure = await Assert.ThrowsAsync<PostgresException>(() => ddl.ExecuteNonQueryAsync(cancellationToken));
        failure.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    private async Task<Guid> CreatePostAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid postId, Guid priceId, decimal price, CancellationToken cancellationToken)
    {
        // Stage 1 uses the actor ID with the existing author argument. Stage 8 consumes
        // the full trusted context in the operation and applies authorization.
        var actor = JsonSerializer.Serialize(new { user_id = fixture.AuthorId, roles = new[] { "Manager" } });
        await using var command = new NpgsqlCommand("""
            SELECT cms.create_post(
                @post, cms.lock_writable_post_type('product'), (@actor::jsonb->>'user_id')::uuid,
                'Product', @slug, '{}'::text[], '', '', '', '', '{}'::uuid[],
                jsonb_build_array(jsonb_build_object(
                    'id', @value, 'meta_field_id', @field, 'type', 15, 'index', 0, 'decimal', @price)))
            """, connection, transaction);
        command.Parameters.AddWithValue("post", postId);
        command.Parameters.AddWithValue("slug", postId.ToString("N"));
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("value", priceId);
        command.Parameters.AddWithValue("field", fixture.PriceFieldId);
        command.Parameters.AddWithValue("price", price);
        return (Guid)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<string> ReadProductAsync(NpgsqlConnection connection, Guid postId, Guid priceId,
        decimal price, CancellationToken cancellationToken, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand("""
            SELECT post.xmin::text, post.user_id, value.id, value."decimal", storage.applied_version
            FROM cms.posts AS post
            JOIN cms.post_type_storage AS storage ON storage.post_type_id = post.post_type_id
            CROSS JOIN cms.read_post_meta_values(ARRAY[@post], ARRAY[@field], false) AS value
            WHERE post.id = @post AND post.post_type_id = @type
            """, connection, transaction);
        command.Parameters.AddWithValue("post", postId);
        command.Parameters.AddWithValue("field", fixture.PriceFieldId);
        command.Parameters.AddWithValue("type", fixture.TypeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        (await reader.ReadAsync(cancellationToken)).Should().BeTrue();
        var version = reader.GetString(0);
        version.Should().MatchRegex("^[0-9]+$");
        reader.GetGuid(1).Should().Be(fixture.AuthorId);
        reader.GetGuid(2).Should().Be(priceId);
        reader.GetDecimal(3).Should().Be(price);
        reader.GetInt64(4).Should().Be(2L);
        (await reader.ReadAsync(cancellationToken)).Should().BeFalse();
        return version;
    }
}
