using FluentAssertions;
using Npgsql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class CmsCategoryOperationTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task CheckCategoryUniqueness_HiddenCategory_ReservesValueAndIgnoresHiddenExclusion()
    {
        var ct = TestContext.Current.CancellationToken;
        var postType = Guid.NewGuid();
        var category = Guid.NewGuid();
        var field = Guid.NewGuid();
        await using var owner = fixture.CreateCatalogConnection();
        await owner.OpenAsync(ct);
        await using var seed = new NpgsqlCommand("""
            INSERT INTO cms.post_types (id, type_name, title, tags, disabled, visibility, enabled_features)
            VALUES (@post_type, 'hidden_catalog', 'Hidden catalog', '{}', false, 0, '[]');
            SELECT cms.save_post_category_type(jsonb_build_object('user_id', @author::uuid, 'roles', jsonb_build_array('Admin')),
                @category_type, true, 'Unique catalog', 'unique_catalog', '{}',
                jsonb_build_array(jsonb_build_object('id', @field, 'key', 'code', 'title', 'Code',
                    'description', '', 'type', 18, 'tags', '[]'::jsonb, 'order', 0, 'hidden', false,
                    'disabled', false, 'is_nullable', true, 'is_multiple', false, 'variants', '[]'::jsonb)));
            SELECT cms.save_post_category(jsonb_build_object('user_id', @author::uuid, 'roles', jsonb_build_array('Manager')),
                @category, true, 'Hidden category', 'hidden-category', '{}', @category_type, @post_type, NULL, false,
                jsonb_build_array(jsonb_build_object('id', gen_random_uuid(), 'meta_field_id', @field, 'type', 18,
                    'index', 0, 'string_short', 'taken', 'variants_ids', '[]'::jsonb)));
            UPDATE cms.post_types SET disabled = true WHERE id = @post_type;
            """, owner);
        seed.Parameters.AddWithValue("author", fixture.AuthorId);
        seed.Parameters.AddWithValue("category_type", Guid.NewGuid());
        seed.Parameters.AddWithValue("category", category);
        seed.Parameters.AddWithValue("post_type", postType);
        seed.Parameters.AddWithValue("field", field);
        await seed.ExecuteNonQueryAsync(ct);

        await using var app = fixture.CreateApplicationConnection();
        await app.OpenAsync(ct);
        await using var check = new NpgsqlCommand("""
            SELECT cms.post_or_category_value_occupied(
                jsonb_build_object('user_id', @author::uuid, 'roles', jsonb_build_array(@role::text)),
                true, @field, 18, to_jsonb(@value::text), @exclude)
            """, app);
        check.Parameters.AddWithValue("author", fixture.AuthorId);
        check.Parameters.AddWithValue("role", "Manager");
        check.Parameters.AddWithValue("field", field);
        check.Parameters.AddWithValue("value", "taken");
        check.Parameters.AddWithValue("exclude", NpgsqlTypes.NpgsqlDbType.Uuid, DBNull.Value);
        (await check.ExecuteScalarAsync(ct)).Should().Be(true);
        check.Parameters["exclude"].Value = category;
        (await check.ExecuteScalarAsync(ct)).Should().Be(true);
        check.Parameters["role"].Value = "Admin";
        (await check.ExecuteScalarAsync(ct)).Should().Be(false);
        check.Parameters["exclude"].Value = DBNull.Value;
        check.Parameters["value"].Value = "free";
        (await check.ExecuteScalarAsync(ct)).Should().Be(false);
    }

    [Fact]
    public async Task SaveCategoryType_ChangesFieldType_PreservesConvertibleValues()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var categoryTypeId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var fieldId = Guid.NewGuid();
        var valueId = Guid.NewGuid();
        await using var connection = fixture.CreateApplicationConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT cms.save_post_category_type(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Admin')), @type, true, 'Catalog', 'catalog', '{}',
                jsonb_build_array(jsonb_build_object('id', @field, 'key', 'rank', 'title', 'Rank',
                    'description', '', 'type', 18, 'tags', '[]'::jsonb, 'order', 0, 'hidden', false,
                    'disabled', false, 'is_nullable', true, 'is_multiple', false, 'variants', '[]'::jsonb)));
            SELECT cms.save_post_category(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Manager')), @category, true, 'Parent', 'parent', '{}', @type, @post_type, NULL, false,
                jsonb_build_array(jsonb_build_object('id', @value, 'meta_field_id', @field, 'type', 18,
                    'index', 0, 'string_short', '27', 'variants_ids', '[]'::jsonb)));
            SELECT cms.save_post_category_type(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Admin')), @type, false, 'Catalog', 'catalog', '{}',
                jsonb_build_array(jsonb_build_object('id', @field, 'key', 'rank', 'title', 'Rank',
                    'description', '', 'type', 9, 'tags', '[]'::jsonb, 'order', 0, 'hidden', false,
                    'disabled', false, 'is_nullable', true, 'is_multiple', false, 'variants', '[]'::jsonb)));
            """, connection);
        command.Parameters.AddWithValue("actor_id", fixture.AuthorId);
        command.Parameters.AddWithValue("type", categoryTypeId);
        command.Parameters.AddWithValue("category", categoryId);
        command.Parameters.AddWithValue("field", fieldId);
        command.Parameters.AddWithValue("value", valueId);
        command.Parameters.AddWithValue("post_type", fixture.TypeId);
        await command.ExecuteNonQueryAsync(cancellationToken);

        await using var direct = new NpgsqlCommand("UPDATE public.meta_fields SET title = 'Blocked' WHERE id = @field", connection);
        direct.Parameters.AddWithValue("field", fieldId);
        (await direct.ExecuteNonQueryAsync(cancellationToken)).Should().Be(0);
        direct.CommandText = "SELECT count(*) FROM public.meta_fields WHERE id = @field";
        (await direct.ExecuteScalarAsync(cancellationToken)).Should().Be(0L);

        await using var read = new NpgsqlCommand("""
            SELECT (entry->>'id')::uuid, (entry->>'int')::integer, entry->>'string_short'
            FROM jsonb_array_elements(cms.read_post_category_detail(NULL::jsonb, @category)->'meta_values') AS entry
            """, connection);
        read.Parameters.AddWithValue("category", categoryId);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        (await reader.ReadAsync(cancellationToken)).Should().BeTrue();
        reader.GetGuid(0).Should().Be(valueId);
        reader.GetInt32(1).Should().Be(27);
        reader.IsDBNull(2).Should().BeTrue();
        (await reader.ReadAsync(cancellationToken)).Should().BeFalse();
    }
}
