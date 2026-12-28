using FluentAssertions;
using Npgsql;
using NpgsqlTypes;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class CmsSingleScalarTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task UpdatePost_PriceAddedAfterCreation_StoresOnlyTheExtensionColumn()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateCatalogConnection();
        await connection.OpenAsync(cancellationToken);
        var typeId = Guid.NewGuid();
        var postId = Guid.NewGuid();
        var fieldId = Guid.NewGuid();
        var table = $"cms.post_type_{typeId:N}";
        var column = $"field_{fieldId:N}";

        await ExecuteAsync("""
            INSERT INTO cms.post_types (id, type_name, title, tags, disabled, visibility, enabled_features)
            VALUES (@type, 'late_price_product', 'Product', '{}', false, 0, '[]');
            """);
        (await ExecuteAsync("""
            SELECT cms.create_post(jsonb_build_object('user_id', @author::uuid, 'roles', '[]'::jsonb), @post, 'late_price_product', 'Product', 'late-price-product',
                '{}'::text[], '', '', '', '', '{}'::uuid[], '[]'::jsonb)
            """)).Should().Be(postId);
        (await ExecuteAsync($"SELECT count(*) FROM {table} WHERE post_id = @post")).Should().Be(1L);

        await ExecuteAsync("""
            INSERT INTO cms.meta_fields (id, post_type_id, key, title, description, disabled,
                hidden, is_multiple, is_nullable, "order", tags, type)
            VALUES (@field, @type, 'price', 'Price', '', false, false, false, true, 0, '{}', 15)
            """);
        await AssertPriceAsync(null);

        await UpdateAsync(12.50m);
        var valueId = await AssertPriceAsync(12.50m);
        valueId.Should().NotBeNull();
        await UpdateAsync(39.875m);
        (await AssertPriceAsync(39.875m)).Should().Be(valueId);
        (await ExecuteAsync("""
            SELECT cms.regenerate_post_meta_values(jsonb_build_object('user_id', @author::uuid, 'roles', jsonb_build_array('Manager')), jsonb_build_object('values', jsonb_build_array(jsonb_build_object(
                'id', gen_random_uuid(), 'post_id', @post, 'meta_field_id', @field, 'decimal', @price))))
            """)).Should().Be(1);
        await AssertPriceAsync(null);

        await UpdateAsync(79m);
        await ExecuteAsync("""
            UPDATE cms.meta_fields SET is_nullable = false WHERE id = @field;
            """);
        var failure = await Assert.ThrowsAsync<PostgresException>(() => UpdateAsync(null));
        failure.ConstraintName.Should().Be("cms_required_scalar_value");
        await AssertPriceAsync(79m);

        (await ExecuteAsync("""
            SELECT cms.update_post(jsonb_build_object('user_id', @author::uuid, 'roles', jsonb_build_array('Manager')), @post, (SELECT version FROM cms.posts WHERE id = @post),
                'product', 'Moved product', 'late-price-product', '{}'::text[], '', '', '', '', '{}'::uuid[], '[]'::jsonb)
            """)).Should().BeOfType<long>();
        (await ExecuteAsync($"SELECT count(*) FROM {table} WHERE post_id = @post")).Should().Be(0L);
        var targetTable = $"cms.post_type_{fixture.TypeId:N}";
        (await ExecuteAsync($"SELECT count(*) FROM {targetTable} WHERE post_id = @post")).Should().Be(1L);
        (await ExecuteAsync("SELECT cms.delete_posts(jsonb_build_object('user_id', @author::uuid, 'roles', jsonb_build_array('Manager')), ARRAY[@post], ARRAY(SELECT version FROM cms.posts WHERE id = @post))")).Should().Be(1);
        (await ExecuteAsync($"SELECT count(*) FROM {targetTable} WHERE post_id = @post")).Should().Be(0L);
        (await ExecuteAsync("SELECT cms.delete_post_type_definitions(jsonb_build_object('user_id', @author::uuid, 'roles', jsonb_build_array('Admin')), ARRAY[@type], ARRAY(SELECT xmin FROM cms.post_types WHERE id = @type))")).Should().Be(1);
        (await ExecuteAsync("SELECT to_regclass('cms.post_type_' || replace(@type::text, '-', '')) IS NULL")).Should().Be(true);

        async Task UpdateAsync(decimal? price)
        {
            (await ExecuteAsync("""
                SELECT cms.update_post(jsonb_build_object('user_id', @author::uuid, 'roles', jsonb_build_array('Manager')), @post, (SELECT version FROM cms.posts WHERE id = @post),
                    'late_price_product', 'Product', 'late-price-product', '{}'::text[], '', '', '', '', '{}'::uuid[],
                    CASE WHEN @price IS NULL THEN '[]'::jsonb ELSE jsonb_build_array(jsonb_build_object(
                        'meta_field_id', @field, 'decimal', @price)) END)
                """, price)).Should().BeOfType<long>();
        }

        async Task<Guid?> AssertPriceAsync(decimal? expected)
        {
            (await ExecuteAsync($"SELECT {column} FROM {table} WHERE post_id = @post")).Should().Be((object?)expected ?? DBNull.Value);
            (await ExecuteAsync("""
                SELECT NOT EXISTS (SELECT FROM cms.post_scalar_list_values WHERE post_id = @post AND field_id = @field)
                """)).Should().Be(true);
            (await ExecuteAsync("""
                SELECT "decimal" FROM cms.read_post_meta_values(ARRAY[@post], ARRAY[@field], false)
                """)).Should().Be(expected);
            return (Guid?)await ExecuteAsync("""
                SELECT id FROM cms.read_post_meta_values(ARRAY[@post], ARRAY[@field], false)
                """);
        }

        async Task<object?> ExecuteAsync(string sql, decimal? price = null)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("type", typeId);
            command.Parameters.AddWithValue("post", postId);
            command.Parameters.AddWithValue("field", fieldId);
            command.Parameters.AddWithValue("author", fixture.AuthorId);
            command.Parameters.AddWithValue("price", NpgsqlDbType.Numeric, (object?)price ?? DBNull.Value);
            return await command.ExecuteScalarAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task CreatePost_NativeScalarTypes_ReadsAllValuesIncludingFalseAndEmptyString()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateCatalogConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO cms.meta_fields (id, post_type_id, key, title, description, disabled,
                hidden, is_multiple, is_nullable, "order", tags, type)
            SELECT gen_random_uuid(), @type, item.key, item.key, '', false, false, false, true, 0, '{}', item.type
            FROM (VALUES ('sold', 3), ('stock', 9), ('units', 11), ('weight', 13),
                ('cost', 15), ('arrival', 16), ('code', 18), ('description', 28)) AS item(key, type);

            SELECT cms.create_post(jsonb_build_object('user_id', @author::uuid, 'roles', '[]'::jsonb), @post, 'product', 'Scalar types', 'scalar-types',
                '{}'::text[], '', '', '', '', '{}'::uuid[], (
                    SELECT jsonb_agg(jsonb_build_object('meta_field_id', field.id) || item.value)
                    FROM (VALUES
                        ('sold', '{"bool":false}'::jsonb), ('stock', '{"int":0}'),
                        ('units', '{"long":2147483648}'), ('weight', '{"float":1.25}'),
                        ('cost', '{"decimal":123456789.0123456789}'), ('arrival', '{"date_time":"2026-12-28T12:30:15"}'),
                        ('code', '{"string_short":""}'), ('description', '{"string_text":"Long description"}')
                    ) AS item(key, value)
                    JOIN cms.meta_fields AS field ON field.post_type_id = @type AND field.key = item.key
                ));

            SELECT count(*) = 8
                AND bool_or("bool" IS FALSE) AND bool_or("int" = 0) AND bool_or("long" = 2147483648)
                AND bool_or("float" = 1.25) AND bool_or("decimal" = 123456789.0123456789)
                AND bool_or(date_time = timestamp '2026-12-28 12:30:15')
                AND bool_or(string_short = '') AND bool_or(string_text = 'Long description')
                AND NOT EXISTS (SELECT FROM cms.post_scalar_list_values WHERE post_id = @post)
            FROM cms.read_post_meta_values(ARRAY[@post], NULL, false);
            """, connection);
        command.Parameters.AddWithValue("type", fixture.TypeId);
        command.Parameters.AddWithValue("post", Guid.NewGuid());
        command.Parameters.AddWithValue("author", fixture.AuthorId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        (await reader.NextResultAsync(cancellationToken)).Should().BeTrue();
        (await reader.ReadAsync(cancellationToken)).Should().BeTrue();
        reader.GetBoolean(0).Should().BeTrue();
    }
}
