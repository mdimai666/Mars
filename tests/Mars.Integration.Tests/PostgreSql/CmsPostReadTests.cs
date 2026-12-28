using System.Text.Json;
using FluentAssertions;
using Npgsql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class CmsPostReadTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task ReadPosts_VisibilityAndOrderedListValues_ReturnsConsistentGridCardAndForm()
    {
        var ct = TestContext.Current.CancellationToken;
        var notes = Guid.NewGuid();
        await using (var catalog = fixture.CreateCatalogConnection())
        {
            await catalog.OpenAsync(ct);
            await ExecuteAsync(catalog, """
                INSERT INTO cms.post_types (id, type_name, title, tags, disabled, visibility, enabled_features)
                VALUES (gen_random_uuid(), 'component', 'Component', '{}', false, 1, '[]'),
                       (gen_random_uuid(), 'news', 'News', '{}', false, 0, '[]');
                INSERT INTO cms.meta_fields (id, post_type_id, key, title, description, disabled,
                    hidden, is_multiple, is_nullable, "order", tags, type)
                VALUES (@notes, @type, 'notes', 'Notes', '', false, false, true, true, 1, '{}', 18);
                """, ("notes", notes), ("type", fixture.TypeId));
        }

        await using var app = fixture.CreateApplicationConnection();
        await app.OpenAsync(ct);
        var product = Guid.NewGuid();
        var component = Guid.NewGuid();
        var news = Guid.NewGuid();
        await CreateAsync(product, "product", [
            new { meta_field_id = fixture.PriceFieldId, @decimal = 42.50m },
            new { id = Guid.NewGuid(), meta_field_id = notes, index = 2, string_short = "match me" },
            new { id = Guid.NewGuid(), meta_field_id = notes, index = 0, string_short = "first" },
        ]);
        await CreateAsync(component, "component", []);
        await CreateAsync(news, "news", []);

        var card = await ReadAsync("SELECT cms.read_post(NULL::jsonb, type_name => 'product', slug => upper(@slug))", ("slug", product.ToString("N")));
        var form = await ReadAsync("SELECT cms.read_post_form(NULL::jsonb, @id)", ("id", product));
        card.GetProperty("id").GetGuid().Should().Be(product);
        card.GetProperty("user").GetProperty("id").GetGuid().Should().Be(fixture.AuthorId);
        card.GetProperty("meta_values").EnumerateArray().Single(value => value.GetProperty("type").GetInt32() == 15)
            .GetProperty("decimal").GetDecimal().Should().Be(42.50m);
        form.GetProperty("version").GetInt64().Should().Be(card.GetProperty("version").GetInt64());
        form.GetProperty("meta_values").ToString().Should().Be(card.GetProperty("meta_values").ToString());
        form.GetProperty("type_definition").GetProperty("fields").GetArrayLength().Should().Be(2);

        var grid = await ReadAsync("""
            SELECT cms.read_post_grid(NULL::jsonb, '{
                "type":"product", "take":1, "meta_fields":["notes","price"],
                "filters":[{"key":"notes","op":"contains","value":"match me"},
                           {"key":"created_at","op":"gte","value":"2000-01-01T00:00:00Z"}]
            }')
            """);
        grid.GetProperty("total").GetInt32().Should().Be(1);
        grid.GetProperty("has_more").GetBoolean().Should().BeFalse();
        var row = grid.GetProperty("items").EnumerateArray().Single();
        row.GetProperty("id").GetGuid().Should().Be(product);
        row.GetProperty("grid_columns")[0].GetProperty("values").EnumerateArray()
            .Select(value => value.GetProperty("string_short").GetString()).Should().Equal("first", "match me");

        var mixed = await ReadAsync("""SELECT cms.list_posts(NULL::jsonb, '{"public_only":true,"sort":"Id","take":1}')""");
        mixed.GetProperty("total").GetInt32().Should().Be(2);
        mixed.GetProperty("has_more").GetBoolean().Should().BeTrue();
        var empty = await ReadAsync("""SELECT cms.list_posts(NULL::jsonb, '{"public_only":true,"sort":"Id","skip":2,"take":1}')""");
        empty.GetProperty("items").GetArrayLength().Should().Be(0);
        empty.GetProperty("total").GetInt32().Should().Be(2);
        var withoutCount = await ReadAsync("""SELECT cms.list_posts(NULL::jsonb, '{"public_only":true,"take":1,"include_total_count":false}')""");
        withoutCount.GetProperty("total").ValueKind.Should().Be(JsonValueKind.Null);
        withoutCount.GetProperty("has_more").GetBoolean().Should().BeTrue();
        (await ExecuteAsync(app, "SELECT cms.read_post(NULL::jsonb, @id, public_only => true) IS NULL", ("id", component)))
            .Should().Be(true);
        (await ReadAsync("SELECT cms.read_post(NULL::jsonb, @id)", ("id", component))).GetProperty("id").GetGuid().Should().Be(component);

        var equalPrice = Guid.NewGuid();
        var missingPrice = Guid.NewGuid();
        await CreateAsync(equalPrice, "product", [new { meta_field_id = fixture.PriceFieldId, @decimal = 42.50m }]);
        await CreateAsync(missingPrice, "product", []);
        foreach (var descending in new[] { false, true })
        {
            var order = descending ? "-meta.price" : "meta.price";
            var gridPage = await ReadAsync("SELECT cms.read_post_grid(NULL::jsonb, @query::jsonb)",
                ("query", JsonSerializer.Serialize(new { type = "product", sort = order, take = 3, public_only = true })));
            var queryPage = await ReadAsync("""
                SELECT jsonb_agg(value ORDER BY ordinal)
                FROM cms.query_content(NULL::jsonb, 'post', @type, @query::jsonb) WITH ORDINALITY AS page(value, ordinal)
                """, ("type", fixture.TypeId),
                ("query", JsonSerializer.Serialize(new { result = "List", sort = "price", descending, take = 3, public_only = true })));
            var expected = new[] { product, equalPrice }.Order().Append(missingPrice).ToArray();
            gridPage.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).Should().Equal(expected);
            queryPage.EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).Should().Equal(expected);
        }

        (await ReadAsync("""
            SELECT cms.query_content(NULL::jsonb, 'post', @type,
                '{"result":"Count","filters":[{"field":"price","op":"==","value":null}]}')
            """, ("type", fixture.TypeId))).GetInt32().Should().Be(1);
        (await ReadAsync("""
            SELECT cms.query_content(NULL::jsonb, 'post', NULL,
                jsonb_build_object('result', 'Any', 'public_only', true,
                    'filters', jsonb_build_array(jsonb_build_object('field', 'Id', 'op', '==', 'value', @id::uuid))))
            """, ("id", component))).GetBoolean().Should().BeFalse();

        Task<object?> CreateAsync(Guid id, string type, object[] values)
            => ExecuteAsync(app, """
                SELECT cms.create_post(jsonb_build_object('user_id', @author::uuid, 'roles', '[]'::jsonb), @id, @type, 'Test', @slug, '{}'::text[],
                    '', 'content', '', '', '{}'::uuid[], @values::jsonb)
                """, ("id", id), ("type", type), ("author", fixture.AuthorId), ("slug", id.ToString("N")),
                ("values", JsonSerializer.Serialize(values)));

        async Task<JsonElement> ReadAsync(string sql, params (string Name, object Value)[] parameters)
        {
            var json = (string)(await ExecuteAsync(app, sql, parameters))!;
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }

        async Task<object?> ExecuteAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value);
            return await command.ExecuteScalarAsync(ct);
        }
    }
}
