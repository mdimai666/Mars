using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Npgsql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class CmsPostTypeDefinitionTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task SaveDefinition_PopulatedType_WidensStorageAndRollsBackInvalidChanges()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var writer = fixture.CreateCatalogConnection();
        await using var observer = fixture.CreateCatalogConnection();
        await writer.OpenAsync(cancellationToken);
        await observer.OpenAsync(cancellationToken);

        var typeId = Guid.NewGuid();
        var fieldId = Guid.NewGuid();
        var selectId = Guid.NewGuid();
        var variantId = Guid.NewGuid();
        var statusId = Guid.NewGuid();
        var postId = Guid.NewGuid();
        var definition = new JsonObject
        {
            ["type_name"] = "stage_two_product",
            ["title"] = "Product",
            ["tags"] = new JsonArray(),
            ["enabled_features"] = new JsonArray("Status"),
            ["disabled"] = false,
            ["visibility"] = 0,
            ["fields"] = new JsonArray(Field(fieldId, "stock", 9), Field(selectId, "state", 30,
                new JsonArray(new JsonObject { ["Id"] = variantId, ["Key"] = "ready", ["Title"] = "Ready" }))),
            ["statuses"] = JsonSerializer.SerializeToNode(new[] { new { id = statusId, slug = "draft", title = "Draft", color = "", order = 0 } }),
        };

        (await SaveAsync(writer, null, create: true)).Should().Be(typeId);
        await using (var create = new NpgsqlCommand("""
            SELECT cms.create_post(jsonb_build_object('user_id', @author::uuid, 'roles', '[]'::jsonb), @id, 'stage_two_product',
                'Product', 'stage-two-product', '{}'::text[], 'draft', '', '', '', '{}'::uuid[],
                jsonb_build_array(jsonb_build_object('id', gen_random_uuid(), 'meta_field_id', @field,
                    'type', 9, 'index', 0, 'int', 2147483647)))
            """, writer))
        {
            create.Parameters.AddWithValue("id", postId);
            create.Parameters.AddWithValue("author", fixture.AuthorId);
            create.Parameters.AddWithValue("field", fieldId);
            (await create.ExecuteScalarAsync(cancellationToken)).Should().Be(postId);
        }

        await using var getPostVersion = new NpgsqlCommand("SELECT version FROM cms.posts WHERE id = @post", observer);
        getPostVersion.Parameters.AddWithValue("post", postId);
        var openedPostVersion = (long)(await getPostVersion.ExecuteScalarAsync(cancellationToken))!;

        var before = await ReadAsync();
        var version = Version(before);
        before["statuses"]![0]!["id"]!.GetValue<Guid>().Should().Be(statusId);
        before["fields"]!.AsArray().Single(field => field!["key"]!.GetValue<string>() == "state")!["variants"]![0]!["Id"]!
            .GetValue<Guid>().Should().Be(variantId);
        var field = definition["fields"]![0]!;
        field["type"] = 11;
        field["key"] = "quantity";
        definition["type_name"] = "stage_two_renamed_product";
        (await SaveAsync(writer, version, create: false)).Should().Be(typeId);

        var changed = await ReadAsync();
        var changedVersion = Version(changed);
        changedVersion.Should().NotBe(version);
        var stale = await Assert.ThrowsAsync<PostgresException>(() => SaveAsync(writer, version, create: false));
        stale.ConstraintName.Should().Be("cms_post_type_edit_version");
        var missingVersion = await Assert.ThrowsAsync<PostgresException>(() => SaveAsync(writer, null, create: false));
        missingVersion.ConstraintName.Should().Be("cms_post_type_edit_version");

        field["type"] = 9;
        var narrowing = await Assert.ThrowsAsync<PostgresException>(() => SaveAsync(writer, changedVersion, create: false));
        narrowing.ConstraintName.Should().Be("cms_post_field_conversion");
        field["type"] = 11;

        definition["fields"]!.AsArray().Insert(0, Field(Guid.NewGuid(), "optional_extra", 9));
        var required = Field(Guid.NewGuid(), "required_extra", 9);
        required["is_nullable"] = false;
        definition["fields"]!.AsArray().Add(required);
        var invalid = await Assert.ThrowsAsync<PostgresException>(() => SaveAsync(writer, changedVersion, create: false));
        invalid.ConstraintName.Should().Be("cms_required_scalar_value");
        JsonNode.DeepEquals(await ReadAsync(), changed).Should().BeTrue();
        var fields = definition["fields"]!.AsArray();
        fields.RemoveAt(fields.Count - 1);
        fields.RemoveAt(0);

        await using var storage = new NpgsqlCommand("""
            SELECT storage.table_name::text, field.column_name::text, value."long",
                NOT EXISTS (SELECT FROM public.meta_fields WHERE id = @field)
            FROM cms.post_type_storage AS storage
            JOIN cms.post_type_field_storage AS field USING (post_type_id)
            CROSS JOIN cms.read_post_meta_values(ARRAY[@post], ARRAY[@field], false) AS value
            WHERE storage.post_type_id = @type AND field.field_id = @field
            """, observer);
        storage.Parameters.AddWithValue("type", typeId);
        storage.Parameters.AddWithValue("field", fieldId);
        storage.Parameters.AddWithValue("post", postId);
        await using (var reader = await storage.ExecuteReaderAsync(cancellationToken))
        {
            (await reader.ReadAsync(cancellationToken)).Should().BeTrue();
            reader.GetString(0).Should().Be($"post_type_{typeId:N}");
            reader.GetString(1).Should().Be($"field_{fieldId:N}");
            reader.GetInt64(2).Should().Be(int.MaxValue);
            reader.GetBoolean(3).Should().BeTrue();
        }

        await using var saveOpenedForm = new NpgsqlCommand("""
            SELECT cms.update_post(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Manager')), @post, @version, 'stage_two_renamed_product',
                'Product', 'stage-two-product', '{}'::text[], 'draft', '', '', '', '{}'::uuid[],
                jsonb_build_array(jsonb_build_object('meta_field_id', @field, 'type', 9, 'int', -123)))
            """, writer);
        saveOpenedForm.Parameters.AddWithValue("actor_id", fixture.AuthorId);
        saveOpenedForm.Parameters.AddWithValue("post", postId);
        saveOpenedForm.Parameters.AddWithValue("field", fieldId);
        saveOpenedForm.Parameters.AddWithValue("version", openedPostVersion);
        ((long)(await saveOpenedForm.ExecuteScalarAsync(cancellationToken))!).Should().BeGreaterThan(openedPostVersion);
        await using (var reader = await storage.ExecuteReaderAsync(cancellationToken))
        {
            (await reader.ReadAsync(cancellationToken)).Should().BeTrue();
            reader.GetInt64(2).Should().Be(-123L);
        }

        await using var drop = new NpgsqlCommand("""
            SELECT cms.delete_post_type_definitions(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Admin')), ARRAY[@type], ARRAY[@version::xid])
            """, observer);
        drop.Parameters.AddWithValue("actor_id", fixture.AuthorId);
        drop.Parameters.AddWithValue("type", typeId);
        drop.Parameters.AddWithValue("version", changedVersion);

        await using (var transaction = await writer.BeginTransactionAsync(cancellationToken))
        {
            definition["title"] = "Changed before delete";
            (await SaveAsync(writer, changedVersion, create: false)).Should().Be(typeId);
            var competingDelete = drop.ExecuteScalarAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await using var blocked = new NpgsqlCommand("SELECT @writer = ANY(pg_blocking_pids(@deleter))", writer, transaction);
            blocked.Parameters.AddWithValue("writer", writer.ProcessID);
            blocked.Parameters.AddWithValue("deleter", observer.ProcessID);
            while ((bool)(await blocked.ExecuteScalarAsync(timeout.Token))! == false)
                await Task.Delay(20, timeout.Token);

            await transaction.CommitAsync(cancellationToken);
            (await Assert.ThrowsAsync<PostgresException>(() => competingDelete))
                .ConstraintName.Should().Be("cms_post_type_edit_version");
        }

        var afterConflict = await ReadAsync();
        afterConflict["type"]!["title"]!.GetValue<string>().Should().Be("Changed before delete");
        await using (var reader = await storage.ExecuteReaderAsync(cancellationToken))
        {
            (await reader.ReadAsync(cancellationToken)).Should().BeTrue();
            reader.GetInt64(2).Should().Be(-123L);
        }

        drop.Parameters["version"].Value = Version(afterConflict);
        (await drop.ExecuteScalarAsync(cancellationToken)).Should().Be(1);

        async Task<object?> SaveAsync(NpgsqlConnection connection, string? expectedVersion, bool create)
        {
            await using var save = new NpgsqlCommand("""
                SELECT cms.save_post_type_definition(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Admin')), @id, @version::xid, @definition::jsonb, @create)
                """, connection);
            save.Parameters.AddWithValue("actor_id", fixture.AuthorId);
            save.Parameters.AddWithValue("id", typeId);
            save.Parameters.AddWithValue("version", NpgsqlTypes.NpgsqlDbType.Text, (object?)expectedVersion ?? DBNull.Value);
            save.Parameters.AddWithValue("definition", definition.ToJsonString());
            save.Parameters.AddWithValue("create", create);
            return await save.ExecuteScalarAsync(cancellationToken);
        }

        async Task<JsonNode> ReadAsync()
        {
            await using var read = new NpgsqlCommand("""
                SELECT definition::text FROM cms.read_post_type_definitions(NULL::jsonb, @id, NULL) AS definition
                """, observer);
            read.Parameters.AddWithValue("id", typeId);
            return JsonNode.Parse((string)(await read.ExecuteScalarAsync(cancellationToken))!)!;
        }
    }

    private static string Version(JsonNode definition) => definition["type"]!["version"]!.ToJsonString();

    [Fact]
    public async Task WriteMetaSequence_PostUserAndCategoryFields_UsesTheirOwningCatalogs()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateCatalogConnection();
        await connection.OpenAsync(cancellationToken);
        var userField = Guid.NewGuid();
        var categoryField = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO cms.post_category_types (id, type_name, title, tags)
            VALUES (@category_type, 'sequence_category', 'Category', '{}');
            INSERT INTO public.meta_fields (id, user_type_id, key, title, description, disabled,
                hidden, is_multiple, is_nullable, "order", tags, type)
            SELECT @user_field, user_type_id, 'number', 'Number', '', false, false, false, true, 0, '{}', 9
            FROM core.users WHERE id = @author;
            INSERT INTO public.meta_fields (id, post_category_type_id, key, title, description, disabled,
                hidden, is_multiple, is_nullable, "order", tags, type)
            VALUES (@category_field, @category_type, 'number', 'Number', '', false, false, false, true, 0, '{}', 9);
            """, connection))
        {
            seed.Parameters.AddWithValue("author", fixture.AuthorId);
            seed.Parameters.AddWithValue("category_type", Guid.NewGuid());
            seed.Parameters.AddWithValue("user_field", userField);
            seed.Parameters.AddWithValue("category_field", categoryField);
            await seed.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var next = new NpgsqlCommand("SELECT cms.write_meta_sequence(jsonb_build_object('user_id', @actor_id::uuid, 'roles', jsonb_build_array('Manager')), @field, 'test', NULL)", connection))
        {
            next.Parameters.AddWithValue("actor_id", fixture.AuthorId);
            var field = next.Parameters.AddWithValue("field", fixture.PriceFieldId);
            (await next.ExecuteScalarAsync(cancellationToken)).Should().Be(1L);
            (await next.ExecuteScalarAsync(cancellationToken)).Should().Be(2L);
            field.Value = userField;
            (await next.ExecuteScalarAsync(cancellationToken)).Should().Be(1L);
            field.Value = categoryField;
            (await next.ExecuteScalarAsync(cancellationToken)).Should().Be(1L);
        }

        await using var inspect = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM cms.meta_sequences WHERE meta_field_id = @post_field AND last_value = 2) = 1
               AND NOT EXISTS (SELECT FROM public.meta_sequences WHERE meta_field_id = @post_field)
               AND (SELECT count(*) FROM public.meta_sequences WHERE meta_field_id = ANY(@other_fields)) = 2
               AND NOT EXISTS (SELECT FROM cms.meta_sequences WHERE meta_field_id = ANY(@other_fields))
            """, connection);
        inspect.Parameters.AddWithValue("post_field", fixture.PriceFieldId);
        inspect.Parameters.AddWithValue("other_fields", new[] { userField, categoryField });
        (await inspect.ExecuteScalarAsync(cancellationToken)).Should().Be(true);
    }

    private static JsonObject Field(Guid id, string key, int type, JsonArray? variants = null) => new()
    {
        ["id"] = id,
        ["key"] = key,
        ["title"] = key,
        ["type"] = type,
        ["variants"] = variants ?? new JsonArray(),
        ["description"] = "",
        ["tags"] = new JsonArray(),
        ["order"] = 0,
        ["hidden"] = false,
        ["disabled"] = false,
        ["is_nullable"] = true,
        ["is_multiple"] = false,
    };
}
