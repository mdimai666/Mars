using System.Text.Json;
using FluentAssertions;
using Npgsql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class CmsPostCollectionTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task WriteCollections_InvalidItemOrMissingRequiredValue_RollsBackThePost()
    {
        await using var db = fixture.CreateCatalogConnection();
        await db.OpenAsync(TestContext.Current.CancellationToken);
        var type = Guid.NewGuid();
        var list = Guid.NewGuid();
        var single = Guid.NewGuid();
        var many = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await ExecuteAsync(db, """
            INSERT INTO cms.post_types (id, type_name, title, tags, disabled, visibility, enabled_features)
            VALUES (@type, 'collection_item', 'Item', '{}', false, 0, '[]');
            INSERT INTO cms.meta_fields (id, post_type_id, key, title, description, disabled, hidden,
                is_multiple, is_nullable, "order", tags, type, variants)
            VALUES
                (@list, @type, 'prices', 'Prices', '', false, false, true, true, 0, '{}', 15, '[]'),
                (@single, @type, 'state', 'State', '', false, false, false, false, 1, '{}', 30,
                    jsonb_build_array(jsonb_build_object('Id', @first, 'Key', 'first'))),
                (@many, @type, 'labels', 'Labels', '', false, false, false, true, 2, '{}', 31,
                    jsonb_build_array(jsonb_build_object('Id', @first, 'Key', 'first'),
                                      jsonb_build_object('Id', @second, 'Key', 'second')));
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA cms TO cms_test_app;
            """, ("type", type), ("list", list), ("single", single), ("many", many), ("first", first), ("second", second));

        await using var app = fixture.CreateApplicationConnection();
        await app.OpenAsync(TestContext.Current.CancellationToken);
        var post = Guid.NewGuid();
        object[] values = [
            new { id = Guid.NewGuid(), meta_field_id = list, index = 2, @decimal = 4.5m },
            new { id = Guid.NewGuid(), meta_field_id = list, index = 0, @decimal = 4.5m },
            new { id = Guid.NewGuid(), meta_field_id = list, index = 1, @decimal = (decimal?)null },
            new { id = Guid.NewGuid(), meta_field_id = single, index = 0, variant_id = first },
            new { id = Guid.NewGuid(), meta_field_id = many, index = 0, variants_ids = new[] { second, first, second } },
        ];
        await CreateAsync(app, post, "collection_item", values);

        (await ExecuteAsync(app, """
            SELECT array_agg("decimal" ORDER BY "index") IS NOT DISTINCT FROM ARRAY[4.5, NULL, 4.5]::numeric[]
            FROM cms.read_post_meta_values(ARRAY[@post], ARRAY[@list], false)
            """, ("post", post), ("list", list))).Should().Be(true);
        (await ExecuteAsync(app, """
            SELECT variants_ids FROM cms.read_post_meta_values(ARRAY[@post], ARRAY[@many], false)
            """, ("post", post), ("many", many))).Should().BeEquivalentTo(new[] { second, first, second },
                options => options.WithStrictOrdering());

        (await ExecuteAsync(app, """
            SELECT cms.upsert_generated_post_meta_values(jsonb_build_object('user_id', @author::uuid, 'roles', jsonb_build_array('Manager')), jsonb_build_array(jsonb_build_object(
                'post_id', @post, 'meta_field_id', @list, 'decimal', 9.5
            )))
            """, ("post", post), ("list", list), ("author", fixture.AuthorId))).Should().Be(1);
        (await ExecuteAsync(app, """
            SELECT array_agg("decimal" ORDER BY "index") IS NOT DISTINCT FROM ARRAY[9.5, NULL, 4.5]::numeric[]
            FROM cms.read_post_meta_values(ARRAY[@post], ARRAY[@list], false)
            """, ("post", post), ("list", list))).Should().Be(true);

        await RejectCreateAsync("cms_post_choice_variant", [ListItem(), new
        {
            id = Guid.NewGuid(), meta_field_id = single, index = 0, variant_id = second,
        }]);
        await RejectCreateAsync("cms_required_post_collection", [ListItem()]);
        await RejectCreateAsync("cms_post_collection_cardinality", [new { id = Guid.NewGuid(), meta_field_id = single, index = 0, variant_id = first }, new
        {
            id = Guid.NewGuid(), meta_field_id = single, index = 1, variant_id = first,
        }]);
        var removal = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(db,
            "UPDATE cms.meta_fields SET variants = '[]' WHERE id = @field", ("field", many)));
        removal.ConstraintName.Should().Be("cms_post_choice_variant");
        (await ExecuteAsync(app, """
            SELECT to_regclass('cms.post_meta_values') IS NULL AND to_regclass('cms.post_field_entries') IS NULL
            """)).Should().Be(true);

        object ListItem() => new { id = Guid.NewGuid(), meta_field_id = list, index = 0, @decimal = 4.5m };

        async Task RejectCreateAsync(string constraint, object[] requested)
        {
            var rejected = Guid.NewGuid();
            var error = await Assert.ThrowsAsync<PostgresException>(() => CreateAsync(app, rejected, "collection_item", requested));
            error.ConstraintName.Should().Be(constraint);
            (await ExecuteAsync(db, """
                SELECT NOT EXISTS (SELECT FROM cms.posts WHERE id = @post)
                    AND NOT EXISTS (SELECT FROM cms.post_scalar_list_values WHERE post_id = @post)
                """, ("post", rejected))).Should().Be(true);
        }
    }

    [Fact]
    public async Task DeleteReferenceTargets_UsedProducerIsProtectedAndOwnedValuesCascade()
    {
        await using var db = fixture.CreateCatalogConnection();
        await db.OpenAsync(TestContext.Current.CancellationToken);
        var productType = Guid.NewGuid();
        var producerType = Guid.NewGuid();
        var relation = Guid.NewGuid();
        var external = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var producer = Guid.NewGuid();
        var product = Guid.NewGuid();
        var author = Guid.NewGuid();
        var providerId = Guid.NewGuid();
        var authoredPost = Guid.NewGuid();
        await ExecuteAsync(db, """
            INSERT INTO core.users (id, user_type_id, first_name, last_name, access_failed_count, email_confirmed,
                gender, lockout_enabled, phone_number_confirmed, status, two_factor_enabled)
            SELECT @author, user_type_id, 'Other', 'Author', 0, false, 0, false, false, 0, false
            FROM core.users WHERE id = @original_author;
            INSERT INTO cms.post_types (id, type_name, title, tags, disabled, visibility, enabled_features)
            VALUES (@type, 'reference_item', 'Item', '{}', false, 0, '[]'),
                   (@producer_type, 'reference_producer', 'Producer', '{}', false, 0, '[]');
            INSERT INTO cms.meta_fields (id, post_type_id, key, title, description, disabled, hidden,
                is_multiple, is_nullable, "order", tags, type, model_name)
            VALUES (@relation, @type, 'producer', 'Producer', '', false, false, true, true, 0, '{}', 100, 'Post.reference_producer'),
                   (@external, @type, 'provider', 'Provider', '', false, false, false, true, 1, '{}', 100, 'Provider.Item'),
                   (@owner, @type, 'owner', 'Owner', '', false, false, false, true, 2, '{}', 100, 'User');
            """, ("type", productType), ("producer_type", producerType), ("relation", relation), ("external", external),
            ("owner", owner), ("author", author), ("original_author", fixture.AuthorId));

        await CreateAsync(db, producer, "reference_producer", []);
        await CreateAsync(db, product, "reference_item", [
            Link(relation, producer, 1), Link(relation, producer, 0),
            Link(external, providerId, 0), Link(owner, author, 0),
        ]);
        (await ExecuteAsync(db, """
            SELECT array_agg("index" ORDER BY "index") FROM cms.post_reference_values
            WHERE target_post_id = @target AND field_id = @field AND post_id = @post
            """, ("target", producer), ("field", relation), ("post", product)))
            .Should().BeEquivalentTo(new[] { 0, 1 }, options => options.WithStrictOrdering());
        (await ExecuteAsync(db, """
            SELECT model_id FROM cms.read_post_meta_values(ARRAY[@post], ARRAY[@field], false)
            """, ("post", product), ("field", external))).Should().Be(providerId);

        var wrong = await Assert.ThrowsAsync<PostgresException>(() => CreateAsync(db, Guid.NewGuid(), "reference_item",
            [Link(relation, product, 0)]));
        wrong.ConstraintName.Should().Be("cms_post_reference_model");
        var used = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(db,
            "DELETE FROM cms.posts WHERE id = @post", ("post", producer)));
        used.ConstraintName.Should().Be("fk_post_reference_target");

        await CreateAsync(db, authoredPost, "reference_item", [Link(external, providerId, 0)], author);
        await ExecuteAsync(db, "DELETE FROM core.users WHERE id = @user", ("user", author));
        (await ExecuteAsync(db, """
            SELECT EXISTS (SELECT FROM cms.post_builtin_reference_values WHERE field_id = @field AND user_id IS NULL)
                AND EXISTS (SELECT FROM cms.posts WHERE id = @post)
                AND NOT EXISTS (SELECT FROM cms.posts WHERE id = @authored_post)
                AND NOT EXISTS (SELECT FROM cms.post_external_reference_values WHERE post_id = @authored_post)
            """, ("field", owner), ("post", product), ("authored_post", authoredPost))).Should().Be(true);
        await ExecuteAsync(db, "DELETE FROM cms.meta_fields WHERE id = @field", ("field", relation));
        (await ExecuteAsync(db, "SELECT NOT EXISTS (SELECT FROM cms.post_reference_values WHERE field_id = @field)",
            ("field", relation))).Should().Be(true);
        await ExecuteAsync(db, "DELETE FROM cms.posts WHERE id = @post", ("post", producer));
        await ExecuteAsync(db, "DELETE FROM cms.post_types WHERE id = @type", ("type", productType));
        (await ExecuteAsync(db, """
            SELECT NOT EXISTS (SELECT FROM cms.posts WHERE id = @post)
                AND NOT EXISTS (SELECT FROM cms.post_external_reference_values WHERE post_id = @post)
                AND NOT EXISTS (SELECT FROM cms.meta_fields WHERE post_type_id = @type)
            """, ("post", product), ("type", productType))).Should().Be(true);

        static object Link(Guid field, Guid target, int index) =>
            new { id = Guid.NewGuid(), meta_field_id = field, model_id = target, index };
    }

    private Task<object?> CreateAsync(NpgsqlConnection db, Guid id, string type, object[] fields, Guid? author = null) =>
        ExecuteAsync(db, """
            SELECT cms.create_post(jsonb_build_object('user_id', @author::uuid, 'roles', '[]'::jsonb), @post, @type, 'Test', @slug, '{}'::text[],
                '', '', '', '', '{}'::uuid[], @fields::jsonb)
            """, ("post", id), ("type", type), ("author", author ?? fixture.AuthorId), ("slug", id.ToString("N")),
            ("fields", JsonSerializer.Serialize(fields)));

    private static async Task<object?> ExecuteAsync(NpgsqlConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, db);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }
}
