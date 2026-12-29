using System.Text.Json;
using FluentAssertions;
using Mars.Data.PostgreSQL;
using Npgsql;
using NpgsqlTypes;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class CmsPostExistenceTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task PostExists_DifferentContextsAndVisibility_MatchesCardWithoutLeakingAdminContext()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var owner = fixture.CreateCatalogConnection();
        await owner.OpenAsync(ct);
        await using var app = fixture.CreateApplicationConnection();
        await app.OpenAsync(ct);
        var visible = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var disabled = Guid.NewGuid();
        var component = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO cms.post_types (id, type_name, title, tags, disabled, visibility, enabled_features)
            VALUES (gen_random_uuid(), 'exist_disabled', 'Disabled', '{}', false, 0, '[]'),
                   (gen_random_uuid(), 'exist_component', 'Component', '{}', false, 1, '[]');
            SELECT cms.create_post(jsonb_build_object('user_id', @author::uuid, 'roles', '[]'::jsonb),
                input.id, input.type, 'Exists', input.id::text, '{}', '', '', '', '', '{}', '[]')
            FROM (VALUES (@visible::uuid, 'product'), (@deleted::uuid, 'product'),
                (@disabled::uuid, 'exist_disabled'), (@component::uuid, 'exist_component')) AS input(id, type);
            UPDATE cms.posts SET deleted_at = now() WHERE id = @deleted;
            UPDATE cms.post_types SET disabled = true WHERE type_name = 'exist_disabled';
            """, owner))
        {
            seed.Parameters.AddWithValue("author", fixture.AuthorId);
            seed.Parameters.AddWithValue("visible", visible);
            seed.Parameters.AddWithValue("deleted", deleted);
            seed.Parameters.AddWithValue("disabled", disabled);
            seed.Parameters.AddWithValue("component", component);
            await seed.ExecuteNonQueryAsync(ct);
        }

        var admin = JsonSerializer.Serialize(new { user_id = fixture.AuthorId, roles = new[] { "Admin" } });
        var manager = JsonSerializer.Serialize(new { user_id = fixture.AuthorId, roles = new[] { "Manager" } });
        var unknown = JsonSerializer.Serialize(new { user_id = Guid.NewGuid(), roles = new[] { "Admin" } });
        await using var check = new NpgsqlCommand("""
            SELECT cms.post_exists(@actor::jsonb, @id), cms.read_post(@actor::jsonb, @id) IS NOT NULL
            """, app);
        check.Parameters.AddWithValue("actor", NpgsqlDbType.Text, DBNull.Value);
        check.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, visible);
        await check.PrepareAsync(ct);
        foreach (var actor in new[] { admin, manager, unknown, "{}", "{\"user_id\":\"invalid\",\"roles\":[\"Admin\"]}", null })
        {
            check.Parameters["actor"].Value = (object?)actor ?? DBNull.Value;
            foreach (var id in new Guid?[] { visible, deleted, disabled, component, Guid.NewGuid(), null })
            {
                check.Parameters["id"].Value = (object?)id ?? DBNull.Value;
                await using var result = await check.ExecuteReaderAsync(ct);
                (await result.ReadAsync(ct)).Should().BeTrue();
                var expected = id == visible || id == component || (actor == admin && (id == deleted || id == disabled));
                // A null ID means "first post" to read_post, but is never an existing ID.
                if (id.HasValue)
                    result.GetBoolean(0).Should().Be(result.GetBoolean(1), "actor {0}, post {1}", actor, id);
                result.GetBoolean(0).Should().Be(expected, "actor {0}, post {1}", actor, id);
            }
        }

        await using var forbidden = new NpgsqlCommand("SELECT id FROM cms.posts", app);
        (await Assert.ThrowsAsync<PostgresException>(() => forbidden.ExecuteScalarAsync(ct)))
            .SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        check.Parameters["actor"].Value = DBNull.Value;
        check.Parameters["id"].Value = deleted;
        (await check.ExecuteScalarAsync(ct)).Should().Be(false);
    }

    [Fact]
    public async Task PostExists_UpgradeWithExistingReadGrants_GrantsOnlyTheNamedOperation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var owner = fixture.CreateCatalogConnection();
        await owner.OpenAsync(ct);
        await using (var drop = new NpgsqlCommand("DROP FUNCTION cms.post_exists(jsonb, uuid)", owner))
            await drop.ExecuteNonQueryAsync(ct);
        var assembly = typeof(MarsDatabaseInstaller).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(name => name.EndsWith(".004_PostExistence.sql", StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
        await using (var upgrade = new NpgsqlCommand(await reader.ReadToEndAsync(ct), owner))
            await upgrade.ExecuteNonQueryAsync(ct);

        await using var app = fixture.CreateApplicationConnection();
        await app.OpenAsync(ct);
        await using var privileges = new NpgsqlCommand("""
            SELECT NOT cms.post_exists(NULL, gen_random_uuid())
                AND has_function_privilege(current_user, 'cms.post_exists(jsonb,uuid)', 'EXECUTE')
                AND NOT has_table_privilege(current_user, 'cms.posts', 'SELECT')
                AND NOT has_function_privilege(current_user, 'cms.read_post_meta_values(uuid[],uuid[],boolean)', 'EXECUTE')
                AND NOT EXISTS (
                    SELECT FROM pg_proc AS operation CROSS JOIN LATERAL aclexplode(operation.proacl) AS permission
                    WHERE operation.oid = 'cms.post_exists(jsonb,uuid)'::regprocedure AND permission.grantee = 0)
            """, app);
        (await privileges.ExecuteScalarAsync(ct)).Should().Be(true);
    }
}
