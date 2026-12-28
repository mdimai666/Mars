using System.Text.Json;
using FluentAssertions;
using Npgsql;
using NpgsqlTypes;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class CmsWriteAccessTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task Write_MissingOrMalformedContext_RejectsBeforeWriting()
    {
        await using var db = fixture.CreateApplicationConnection();
        var cancellationToken = TestContext.Current.CancellationToken;
        await db.OpenAsync(cancellationToken);
        var operations = new[]
        {
            "cms.create_post(@actor, @id, 'product', 'Title', @slug, '{}', '', '', '', '', '{}', '[]')",
            "cms.update_post(@actor, @id, 1, 'product', 'Title', @slug, '{}', '', '', '', '', '{}', '[]')",
            "cms.delete_posts(@actor, '{}'::uuid[], '{}'::bigint[])",
            "cms.upsert_generated_post_meta_values(@actor, '[]')",
            "cms.save_post_category(@actor, @id, false, 'Category', @slug, '{}', NULL, NULL, NULL, false, '[]')",
            "cms.delete_post_categories(@actor, '{}'::uuid[])",
            "cms.rebuild_post_category_paths(@actor, NULL, NULL)",
            "cms.write_meta_sequence(@actor, @id, 'scope', NULL)",
        };
        var invalidActors = new[]
        {
            null, "{}", """{"user_id":"invalid","roles":["Admin"]}""",
            JsonSerializer.Serialize(new { user_id = fixture.AuthorId, roles = new object[] { "Admin", 3 } }),
            Actor(Guid.NewGuid(), "Admin"),
        };

        foreach (var actor in invalidActors)
        {
            foreach (var operation in operations)
            {
                await using var command = Command(db, "SELECT " + operation, actor, Guid.NewGuid());
                await ExpectDenial(command, cancellationToken);
            }
        }
    }

    [Fact]
    public async Task Administration_OrdinaryUser_CannotChangeSchemaOrMenus()
    {
        await using var db = fixture.CreateApplicationConnection();
        var cancellationToken = TestContext.Current.CancellationToken;
        await db.OpenAsync(cancellationToken);
        var typeId = Guid.NewGuid();
        var user = Actor(fixture.AuthorId, "Manager");
        var operations = new[]
        {
            """
            cms.save_post_type_definition(@actor, @id, NULL, jsonb_build_object(
                'type_name', @slug, 'title', 'Type', 'tags', '[]'::jsonb, 'enabled_features', '[]'::jsonb,
                'disabled', false, 'visibility', 0, 'fields', '[]'::jsonb, 'statuses', '[]'::jsonb), true)
            """,
            "cms.delete_post_type_definitions(@actor, '{}'::uuid[], '{}'::xid[])",
            "cms.update_post_type_presentation(@actor, @id, NULL, NULL, NULL)",
            "cms.save_post_category_type(@actor, @id, true, 'Category type', @slug, '{}', '[]')",
            "cms.delete_post_category_types(@actor, '{}'::uuid[])",
            "cms.save_nav_menu(@actor, @id, true, 'Menu', @slug, false, '{}', '[]', '', '', '{}', false)",
            "cms.delete_nav_menus(@actor, '{}'::uuid[])",
        };
        foreach (var operation in operations)
        {
            await using var denied = Command(db, "SELECT " + operation, user, typeId);
            await ExpectDenial(denied, cancellationToken);
        }

        await using var storage = Command(db,
            "SELECT to_regclass('cms.post_type_' || replace(@id::text, '-', '')) IS NOT NULL", null, typeId);
        (await storage.ExecuteScalarAsync(cancellationToken)).Should().Be(false);
        await using var allowed = Command(db, "SELECT " + operations[0], Actor(fixture.AuthorId, "Admin"), typeId);
        (await allowed.ExecuteScalarAsync(cancellationToken)).Should().Be(typeId);
        (await storage.ExecuteScalarAsync(cancellationToken)).Should().Be(true);
    }

    [Fact]
    public async Task CreateAndDeletePosts_UsesContextAuthorAndRollsBackForbiddenBatch()
    {
        const string create = """
            SELECT cms.create_post(@actor, @id, 'product', 'Title', @slug, '{}', '', '', '', '', '{}', '[]')
            """;
        await using var db = fixture.CreateApplicationConnection();
        var cancellationToken = TestContext.Current.CancellationToken;
        await db.OpenAsync(cancellationToken);
        var user = JsonSerializer.Serialize(new
        {
            user_id = fixture.AuthorId,
            roles = new[] { "Manager" },
            author_id = Guid.NewGuid(),
        });
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in ids)
        {
            await using var createPost = Command(db, create, user, id);
            (await createPost.ExecuteScalarAsync(cancellationToken)).Should().Be(id);
        }

        const string delete = """
            SELECT cms.delete_posts(@actor, @ids, ARRAY(
                SELECT (post->>'version')::bigint FROM cms.read_posts_for_query(@actor, 'product', @ids, false) AS post
                ORDER BY array_position(@ids, (post->>'id')::uuid)));
            """;
        await using var batch = new NpgsqlCommand(delete + "\nSELECT cms.delete_posts(NULL, '{}'::uuid[], '{}'::bigint[]);", db);
        batch.Parameters.AddWithValue("actor", NpgsqlDbType.Jsonb, Actor(fixture.EditorId, "Manager"));
        batch.Parameters.AddWithValue("ids", ids);
        await ExpectDenial(batch, cancellationToken);

        await using var verify = new NpgsqlCommand("SELECT count(*)::int FROM cms.read_posts_for_query(NULL, 'product', @ids, false) AS post WHERE (post->>'user_id')::uuid = @author", db);
        verify.Parameters.AddWithValue("ids", ids);
        verify.Parameters.AddWithValue("author", fixture.AuthorId);
        (await verify.ExecuteScalarAsync(cancellationToken)).Should().Be(2);

        batch.CommandText = delete;
        (await batch.ExecuteScalarAsync(cancellationToken)).Should().Be(2);
        (await verify.ExecuteScalarAsync(cancellationToken)).Should().Be(0);
    }

    [Theory]
    [InlineData("SELECT cms.write_post_scalar_columns(@id, '[]', true)")]
    [InlineData("SELECT cms.write_post_field_value(NULL::cms.post_field_value, true)")]
    [InlineData("SELECT cms.clear_post_collections(@id, '{}'::uuid[])")]
    [InlineData("SELECT cms.create_post_type_storage(@id)")]
    public async Task StorageHelper_ApplicationLogin_CannotWriteDirectly(string sql)
    {
        await using var db = fixture.CreateApplicationConnection();
        var cancellationToken = TestContext.Current.CancellationToken;
        await db.OpenAsync(cancellationToken);
        await using var command = Command(db, sql, null, fixture.TypeId);
        await ExpectDenial(command, cancellationToken);
    }

    private static string Actor(Guid id, string role)
        => JsonSerializer.Serialize(new { user_id = id, roles = new[] { role } });

    private static NpgsqlCommand Command(NpgsqlConnection db, string sql, string? actor, Guid id)
    {
        var command = new NpgsqlCommand(sql, db);
        command.Parameters.AddWithValue("actor", NpgsqlDbType.Jsonb, (object?)actor ?? DBNull.Value);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("slug", $"type-{id:N}");
        return command;
    }

    private static async Task ExpectDenial(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(cancellationToken));
        error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }
}
