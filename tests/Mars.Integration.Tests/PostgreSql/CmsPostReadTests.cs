using System.Text.Json;
using FluentAssertions;
using Npgsql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class CmsPostReadTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task ReadPost_ParameterizedLookup_HonorsCombinedFiltersAndDetailFlag()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = fixture.CreateApplicationConnection();
        await app.OpenAsync(ct);
        await using var transaction = await app.BeginTransactionAsync(ct);
        var id = Guid.NewGuid();
        var slug = id.ToString("N");
        await ExecuteAsync(app, """
            SELECT cms.create_post(jsonb_build_object('user_id', @author::uuid, 'roles', '[]'::jsonb),
                @id, 'product', 'Card', @slug, '{}', '', 'content', '', '', '{}',
                jsonb_build_array(jsonb_build_object('meta_field_id', @price, 'decimal', 123.45)))
            """, ("author", fixture.AuthorId), ("id", id), ("slug", slug), ("price", fixture.PriceFieldId));

        await using var command = new NpgsqlCommand("""
            SELECT cms.read_post(NULL, @id, @type, @slug, @detail)
            """, app);
        command.Parameters.AddWithValue("id", NpgsqlTypes.NpgsqlDbType.Uuid, id);
        command.Parameters.AddWithValue("type", NpgsqlTypes.NpgsqlDbType.Text, "product");
        command.Parameters.AddWithValue("slug", NpgsqlTypes.NpgsqlDbType.Text, slug.ToUpperInvariant());
        command.Parameters.AddWithValue("detail", true);
        await command.PrepareAsync(ct);
        var expected = (string)(await command.ExecuteScalarAsync(ct))!;
        using var card = JsonDocument.Parse(expected);
        card.RootElement.GetProperty("meta_values").EnumerateArray()
            .Single(value => value.GetProperty("meta_field_id").GetGuid() == fixture.PriceFieldId)
            .GetProperty("decimal").GetDecimal().Should().Be(123.45m);

        // Exercise ID and slug lookup on a prepared connection.
        foreach (var withId in new[] { true, false })
        {
            command.Parameters["id"].Value = withId ? id : DBNull.Value;
            for (var repeat = 0; repeat < 8; repeat++)
                (await command.ExecuteScalarAsync(ct)).Should().Be(expected);
        }
        command.Parameters["slug"].Value = DBNull.Value;
        command.Parameters["id"].Value = id;
        (await command.ExecuteScalarAsync(ct)).Should().Be(expected);
        command.Parameters["type"].Value = DBNull.Value;
        (await command.ExecuteScalarAsync(ct)).Should().Be(expected);
        command.Parameters["detail"].Value = false;
        using var summary = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct))!);
        summary.RootElement.GetProperty("id").GetGuid().Should().Be(id);
        summary.RootElement.TryGetProperty("meta_values", out _).Should().BeFalse();
        summary.RootElement.TryGetProperty("content", out _).Should().BeFalse();
        command.Parameters["slug"].Value = "missing-'quote";
        (await command.ExecuteScalarAsync(ct)).Should().Be(DBNull.Value);
        command.Parameters["slug"].Value = slug;
        command.Parameters["type"].Value = "missing-'type";
        (await command.ExecuteScalarAsync(ct)).Should().Be(DBNull.Value);
        command.Parameters["type"].Value = "product";
        command.Parameters["id"].Value = Guid.NewGuid();
        (await command.ExecuteScalarAsync(ct)).Should().Be(DBNull.Value);
    }

    [Fact]
    public async Task ReadPostMetaValues_NullEmptyAndSelectedIds_ReturnsOnlyRequestedValues()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var owner = fixture.CreateCatalogConnection();
        await owner.OpenAsync(ct);
        await using var transaction = await owner.BeginTransactionAsync(ct);
        var field = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await ExecuteAsync(owner, """
            INSERT INTO cms.meta_fields (id, post_type_id, key, title, description, disabled,
                hidden, is_multiple, is_nullable, "order", tags, type)
            VALUES (@field, @type, @key, 'List', '', false, false, true, true, 9, '{}', 18);
            SELECT cms.create_post(jsonb_build_object('user_id', @author::uuid, 'roles', '[]'::jsonb),
                id, 'product', 'Meta', id::text, '{}', '', '', '', '', '{}',
                jsonb_build_array(jsonb_build_object('meta_field_id', @price, 'decimal', 50),
                    jsonb_build_object('id', gen_random_uuid(), 'meta_field_id', @field, 'index', 2, 'string_short', 'last'),
                    jsonb_build_object('id', gen_random_uuid(), 'meta_field_id', @field, 'index', 0, 'string_short', 'first')))
            FROM unnest(ARRAY[@first::uuid, @second::uuid]) AS id;
            """, ("field", field), ("type", fixture.TypeId), ("key", field.ToString("N")),
            ("author", fixture.AuthorId), ("first", first), ("second", second), ("price", fixture.PriceFieldId));

        await using var read = new NpgsqlCommand("""
            SELECT coalesce(jsonb_agg(to_jsonb(value) ORDER BY value.post_id, value."index", value.id), '[]')
            FROM cms.read_post_meta_values(@posts, @fields, false) AS value
            """, owner);
        read.Parameters.AddWithValue("posts", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, new[] { first });
        read.Parameters.AddWithValue("fields", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, new[] { field });
        await read.PrepareAsync(ct);
        using var selected = JsonDocument.Parse((string)(await read.ExecuteScalarAsync(ct))!);
        selected.RootElement.EnumerateArray().Select(value => value.GetProperty("string_short").GetString())
            .Should().Equal("first", "last");
        selected.RootElement.EnumerateArray().Should().OnlyContain(value => value.GetProperty("post_id").GetGuid() == first);
        read.Parameters["posts"].Value = DBNull.Value;
        using var allPosts = JsonDocument.Parse((string)(await read.ExecuteScalarAsync(ct))!);
        allPosts.RootElement.GetArrayLength().Should().Be(4);
        read.Parameters["posts"].Value = new[] { first };
        read.Parameters["fields"].Value = DBNull.Value;
        using var allFields = JsonDocument.Parse((string)(await read.ExecuteScalarAsync(ct))!);
        allFields.RootElement.GetArrayLength().Should().Be(3);
        allFields.RootElement.EnumerateArray().Should().OnlyContain(value => value.GetProperty("post_id").GetGuid() == first);
        read.Parameters["posts"].Value = Array.Empty<Guid>();
        (await read.ExecuteScalarAsync(ct)).Should().Be("[]");
        read.Parameters["posts"].Value = new[] { first };
        read.Parameters["fields"].Value = Array.Empty<Guid>();
        (await read.ExecuteScalarAsync(ct)).Should().Be("[]");
    }

    [Fact]
    public async Task CheckPostUniqueness_HiddenPost_ReservesSlugAndValueForAuthenticatedWriters()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateApplicationConnection();
        await connection.OpenAsync(ct);
        var id = Guid.NewGuid();
        var slug = id.ToString("N");
        var manager = JsonSerializer.Serialize(new { user_id = fixture.AuthorId, roles = new[] { "Manager" } });
        var admin = JsonSerializer.Serialize(new { user_id = fixture.AuthorId, roles = new[] { "Admin" } });
        await ExecuteAsync(connection, """
            SELECT cms.create_post(@actor::jsonb, @id, 'product', 'Hidden', @slug, '{}', '', '', '', '', '{}',
                jsonb_build_array(jsonb_build_object('meta_field_id', @field, 'decimal', 9999)))
            """, ("actor", manager), ("id", id), ("slug", slug), ("field", fixture.PriceFieldId));
        await using var owner = fixture.CreateCatalogConnection();
        await owner.OpenAsync(ct);
        await ExecuteAsync(owner, "UPDATE cms.posts SET deleted_at = now() WHERE id = @id", ("id", id));

        (await ExecuteAsync(connection, "SELECT cms.read_post(@actor::jsonb, @id) IS NULL", ("actor", manager), ("id", id)))
            .Should().Be(true);
        foreach (var sql in new[]
        {
            "SELECT cms.post_slug_occupied(@actor::jsonb, 'product', upper(@slug), @exclude)",
            "SELECT cms.post_or_category_value_occupied(@actor::jsonb, false, @field, 15, '9999', @exclude)",
        })
        {
            await using var check = new NpgsqlCommand(sql, connection);
            check.Parameters.AddWithValue("actor", manager);
            check.Parameters.AddWithValue("slug", slug);
            check.Parameters.AddWithValue("field", fixture.PriceFieldId);
            check.Parameters.AddWithValue("exclude", NpgsqlTypes.NpgsqlDbType.Uuid, DBNull.Value);
            (await check.ExecuteScalarAsync(ct)).Should().Be(true);
            check.Parameters["exclude"].Value = id;
            (await check.ExecuteScalarAsync(ct)).Should().Be(true);
            check.Parameters["actor"].Value = admin;
            (await check.ExecuteScalarAsync(ct)).Should().Be(false);
            check.Parameters["actor"].Value = "{}";
            var denied = await Assert.ThrowsAsync<PostgresException>(() => check.ExecuteScalarAsync(ct));
            denied.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            denied.ConstraintName.Should().Be("cms_access");
        }
    }

    [Fact]
    public async Task ReadPosts_VisibilityAndOrderedListValues_ReturnsConsistentGridCardAndForm()
    {
        var ct = TestContext.Current.CancellationToken;
        var notes = Guid.NewGuid();
        var maker = Guid.NewGuid();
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
                INSERT INTO cms.meta_fields (id, post_type_id, key, title, description, disabled,
                    hidden, is_multiple, is_nullable, "order", tags, type, model_name)
                VALUES (@maker, @type, 'maker', 'Maker', '', false, false, false, true, 2, '{}', 100, 'Post.product');
                """, ("notes", notes), ("maker", maker), ("type", fixture.TypeId));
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
        form.GetProperty("type_definition").GetProperty("fields").GetArrayLength().Should().Be(3);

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

        var hidden = Guid.NewGuid();
        await CreateAsync(hidden, "product", [new { meta_field_id = fixture.PriceFieldId, @decimal = 100m }]);
        await using (var catalog = fixture.CreateCatalogConnection())
        {
            await catalog.OpenAsync(ct);
            await ExecuteAsync(catalog, "UPDATE cms.posts SET deleted_at = now() WHERE id = @hidden", ("hidden", hidden));
        }
        // References are written while the target is valid, then hidden from public reads.
        var visibleReference = Guid.NewGuid();
        var target = Guid.NewGuid();
        await CreateAsync(target, "product", [new { meta_field_id = fixture.PriceFieldId, @decimal = 200m }]);
        await CreateAsync(visibleReference, "product", [
            new { meta_field_id = fixture.PriceFieldId, @decimal = 40m },
            new { id = Guid.NewGuid(), meta_field_id = maker, index = 0, model_id = target },
        ]);
        await using (var catalog = fixture.CreateCatalogConnection())
        {
            await catalog.OpenAsync(ct);
            await ExecuteAsync(catalog, "UPDATE cms.posts SET deleted_at = now() WHERE id = @target", ("target", target));
        }

        var gridFiltered = await ReadAsync("""
            SELECT cms.read_post_grid(NULL, '{"type":"product","sort":"-meta.price","take":2,
                "filters":[{"key":"price","op":"gte","value":"40"}]}')
            """);
        gridFiltered.GetProperty("total").GetInt32().Should().Be(3);
        gridFiltered.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid())
            .Should().Equal(new[] { product, equalPrice }.Order());

        foreach (var result in new[] { "List", "Count", "Any", "First" })
        {
            var onlyHidden = JsonSerializer.Serialize(new { result, filters = new[] { new { field = "price", op = ">", value = 50 } } });
            var anonymous = await ReadAsync("""
                SELECT coalesce(jsonb_agg(value), '[]')
                FROM cms.query_content(NULL, 'post', @type, @query::jsonb) AS value
                """, ("type", fixture.TypeId), ("query", onlyHidden));
            anonymous.ToString().Should().Be(result switch { "Count" => "[0]", "Any" => "[false]", _ => "[]" });
        }

        (await ReadAsync("""
            SELECT cms.query_content(NULL, 'post', @type,
                '{"result":"Count","filters":[{"field":"price","op":">=","value":40}]}')
            """, ("type", fixture.TypeId))).GetInt32().Should().Be(3);
        var filteredPage = await ReadAsync("""
            SELECT jsonb_agg(value ORDER BY ordinal)
            FROM cms.query_content(NULL, 'post', @type,
                '{"result":"List","sort":"price","descending":true,"take":2,"filters":[{"field":"price","op":">=","value":40}]}')
                WITH ORDINALITY AS page(value, ordinal)
            """, ("type", fixture.TypeId));
        filteredPage.EnumerateArray().Select(item => item.GetProperty("id").GetGuid())
            .Should().Equal(gridFiltered.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));

        (await ExecuteAsync(app, "SELECT cms.read_post(NULL, @hidden) IS NULL AND cms.read_post_form(NULL, @hidden) IS NULL",
            ("hidden", hidden))).Should().Be(true);
        var guestCard = await ReadAsync("SELECT cms.read_post(NULL, @id)", ("id", visibleReference));
        guestCard.GetProperty("meta_values").EnumerateArray().Should()
            .NotContain(value => value.GetProperty("meta_field_id").GetGuid() == maker);
        var guestGrid = await ReadAsync("""
            SELECT cms.read_post_grid(NULL, jsonb_build_object('type','product','ids',jsonb_build_array(@id::uuid),
                'meta_fields', '["maker"]'::jsonb))
            """, ("id", visibleReference));
        var makerCell = guestGrid.GetProperty("items")[0].GetProperty("grid_columns")[0];
        makerCell.GetProperty("values").GetArrayLength().Should().Be(0);
        makerCell.GetProperty("post_titles").ValueKind.Should().Be(JsonValueKind.Null);
        (await ExecuteAsync(app, "SELECT count(*) FROM cms.read_post_back_references(NULL, @maker, ARRAY[@target])",
            ("maker", maker), ("target", target))).Should().Be(0L);

        var actor = JsonSerializer.Serialize(new { user_id = fixture.AuthorId, roles = new[] { "Admin" } });
        const string gridByMaker = """
            SELECT cms.read_post_grid(@actor::jsonb, jsonb_build_object('type', 'product', 'public_only', @publicOnly,
                'filters', jsonb_build_array(jsonb_build_object('key', 'maker', 'op', 'in',
                    'values', jsonb_build_array('invalid UUID', @target::uuid))))) -> 'items'
            """;
        (await ReadAsync(gridByMaker, ("actor", "{}"), ("publicOnly", false), ("target", target)))
            .GetArrayLength().Should().Be(0);
        (await ReadAsync(gridByMaker, ("actor", actor), ("publicOnly", true), ("target", target)))
            .GetArrayLength().Should().Be(0);
        (await ReadAsync(gridByMaker, ("actor", actor), ("publicOnly", false), ("target", target)))
            .EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).Should().Equal(visibleReference);

        var invalidRange = await ReadAsync("""
            SELECT cms.read_post_grid(NULL, '{"type":"product","take":1,
                "filters":[{"key":"price","op":"gte","value":"invalid"},{"key":"price","op":"lte","value":"50"}]}')
            """);
        invalidRange.GetProperty("total").GetInt32().Should().Be(0);

        (await ExecuteAsync(app, "SELECT count(*) FROM cms.read_post_back_references(@actor::jsonb, @maker, ARRAY[@target])",
            ("actor", actor), ("maker", maker), ("target", target))).Should().Be(1L);
        (await ReadAsync("SELECT cms.read_post(@actor::jsonb, @target)", ("actor", actor), ("target", target)))
            .GetProperty("id").GetGuid().Should().Be(target);
        (await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(app,
            """SELECT cms.query_content(@actor::jsonb, 'post', NULL, '{"result":"List","sort":"Unknown"}')""",
            ("actor", actor)))).SqlState.Should().Be(PostgresErrorCodes.FeatureNotSupported);
        (await ExecuteAsync(app, "SELECT cms.read_post(NULL, @target) IS NULL", ("target", target))).Should().Be(true);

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
    }

    private static async Task<object?> ExecuteAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }
}
