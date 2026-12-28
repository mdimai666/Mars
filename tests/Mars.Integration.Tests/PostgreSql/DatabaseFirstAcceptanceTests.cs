using FluentAssertions;
using Npgsql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class DatabaseFirstAcceptanceTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task ProductLifecycle_RuntimeLogin_UsesTypedStorageAndEnforcesSqlContract()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = fixture.CreateApplicationConnection();
        await app.OpenAsync(ct);

        await using (var context = new NpgsqlCommand("SELECT set_config('mars.test_actor', @actor, false)", app))
        {
            context.Parameters.AddWithValue("actor", fixture.AuthorId.ToString());
            await context.ExecuteNonQueryAsync(ct);
        }

        await using var scenario = new NpgsqlCommand("""
            DO $acceptance$
            DECLARE
                actor jsonb := jsonb_build_object('user_id', current_setting('mars.test_actor'), 'roles', '["Admin"]'::jsonb);
                maker_type uuid := gen_random_uuid();
                item_type uuid := gen_random_uuid();
                maker uuid := gen_random_uuid();
                other_maker uuid := gen_random_uuid();
                relation_id uuid := gen_random_uuid();
                price_id uuid := gen_random_uuid();
                ids uuid[] := ARRAY[gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid()];
                prices numeric[] := ARRAY[250, 210, 501, 220];
                definition jsonb := '{"tags":[],"disabled":false,"visibility":0,"enabled_features":[],"statuses":[],"fields":[]}';
                fields jsonb;
                relation jsonb;
                values_to_save jsonb;
                card jsonb;
                original_version bigint;
                saved_version bigint;
                type_version xid;
                grid jsonb;
                grid_query jsonb;
                failed_constraint text;
            BEGIN
                IF current_user <> 'cms_test_app' OR session_user <> current_user THEN
                    RAISE EXCEPTION 'Expected the runtime login';
                END IF;
                PERFORM cms.save_post_type_definition(actor, maker_type, NULL,
                    definition || '{"type_name":"acceptance_maker","title":"Manufacturer"}', true);
                definition := definition || '{"type_name":"acceptance_item","title":"Product"}';
                fields := jsonb_build_array(jsonb_build_object(
                    'id', relation_id, 'key', 'manufacturer', 'title', 'Manufacturer', 'type', 100,
                    'model_name', 'Post.acceptance_maker', 'description', '', 'order', 0, 'tags', '[]'::jsonb,
                    'variants', '[]'::jsonb, 'hidden', false, 'disabled', false, 'is_nullable', true, 'is_multiple', false));
                PERFORM cms.save_post_type_definition(actor, item_type, NULL, definition || jsonb_build_object('fields', fields), true);
                PERFORM cms.create_post(actor, maker, 'acceptance_maker', 'Acme', 'acme', '{}', '', '', '', '', '{}', '[]');
                PERFORM cms.create_post(actor, other_maker, 'acceptance_maker', 'Other', 'other', '{}', '', '', '', '', '{}', '[]');
                FOR i IN 1..4 LOOP
                    relation := jsonb_build_object('id', gen_random_uuid(), 'meta_field_id', relation_id, 'type', 100, 'index', 0,
                        'model_id', CASE WHEN i = 4 THEN other_maker ELSE maker END);
                    PERFORM cms.create_post(actor, ids[i], 'acceptance_item', 'Product', ids[i]::text,
                        '{}', '', '', '', '', '{}', jsonb_build_array(relation));
                END LOOP;

                SELECT ((value->'type'->>'version')::bigint::text)::xid INTO STRICT type_version
                FROM cms.read_post_type_definitions(actor, item_type, NULL) AS value;
                fields := fields || jsonb_build_array(jsonb_build_object(
                    'id', price_id, 'key', 'price', 'title', 'Price', 'type', 15, 'description', '',
                    'order', 1, 'tags', '[]'::jsonb, 'variants', '[]'::jsonb, 'hidden', false,
                    'disabled', false, 'is_nullable', true, 'is_multiple', false));
                PERFORM cms.save_post_type_definition(actor, item_type, type_version, definition || jsonb_build_object('fields', fields), false);
                IF (cms.read_post(NULL, ids[1])->'meta_values') @> jsonb_build_array(jsonb_build_object('meta_field_id', price_id)) THEN
                    RAISE EXCEPTION 'A new optional price must start empty';
                END IF;

                FOR i IN 1..4 LOOP
                    card := cms.read_post(NULL, ids[i]);
                    values_to_save := card->'meta_values' || jsonb_build_array(jsonb_build_object(
                        'meta_field_id', price_id, 'type', 15, 'decimal', prices[i]));
                    PERFORM cms.update_post(actor, ids[i], (card->>'version')::bigint, 'acceptance_item',
                        'Product', ids[i]::text, '{}', '', '', '', '', '{}', values_to_save);
                END LOOP;

                card := cms.read_post(NULL, ids[1]);
                original_version := (card->>'version')::bigint;
                values_to_save := jsonb_build_array(
                    jsonb_build_object('id', gen_random_uuid(), 'meta_field_id', relation_id, 'type', 100, 'index', 0, 'model_id', maker),
                    jsonb_build_object('meta_field_id', price_id, 'type', 15, 'decimal', 245));
                saved_version := cms.update_post(actor, ids[1], original_version, 'acceptance_item',
                    'Drill', ids[1]::text, '{}', '', '', '', '', '{}', values_to_save);
                card := cms.read_post(NULL, ids[1]);
                IF (card->'meta_values' @> values_to_save AND card->>'title' = 'Drill') IS NOT TRUE THEN
                    RAISE EXCEPTION 'Product card must return the changed price and manufacturer';
                END IF;

                grid_query := jsonb_build_object('type', 'acceptance_item', 'take', 1, 'sort', 'meta.price',
                    'meta_fields', '["price","manufacturer"]'::jsonb, 'filters', jsonb_build_array(
                        '{"key":"price","op":"gte","value":"200"}'::jsonb,
                        '{"key":"price","op":"lte","value":"500"}'::jsonb,
                        jsonb_build_object('key','manufacturer','op','in','values',jsonb_build_array(maker))));
                grid := cms.read_post_grid(NULL, grid_query);
                IF (grid->>'total')::int IS DISTINCT FROM 2 OR (grid->>'has_more')::bool IS DISTINCT FROM true
                    OR (grid#>>'{items,0,id}')::uuid IS DISTINCT FROM ids[2] THEN
                    RAISE EXCEPTION 'Unexpected first page: %', grid;
                END IF;
                grid := cms.read_post_grid(NULL, grid_query || '{"skip":1}');
                IF (grid->>'total')::int IS DISTINCT FROM 2 OR (grid->>'has_more')::bool IS DISTINCT FROM false
                    OR (grid#>>'{items,0,id}')::uuid IS DISTINCT FROM ids[1] THEN
                    RAISE EXCEPTION 'Unexpected second page: %', grid;
                END IF;

                BEGIN
                    PERFORM cms.update_post(actor, ids[1], original_version, 'acceptance_item',
                        'Stale', ids[1]::text, '{}', '', '', '', '', '{}', values_to_save);
                    RAISE EXCEPTION 'Expected stale-write rejection';
                EXCEPTION WHEN check_violation THEN
                    GET STACKED DIAGNOSTICS failed_constraint = CONSTRAINT_NAME;
                    IF failed_constraint <> 'cms_update_post_version' THEN RAISE; END IF;
                END;
                BEGIN
                    PERFORM cms.update_post(NULL, ids[1], saved_version, 'acceptance_item',
                        'Forbidden', ids[1]::text, '{}', '', '', '', '', '{}', values_to_save);
                    RAISE EXCEPTION 'Expected anonymous-write rejection';
                EXCEPTION WHEN insufficient_privilege THEN
                    GET STACKED DIAGNOSTICS failed_constraint = CONSTRAINT_NAME;
                    IF failed_constraint <> 'cms_access' THEN RAISE; END IF;
                END;
                BEGIN
                    PERFORM cms.delete_posts(actor, ARRAY[maker], ARRAY[(cms.read_post(NULL, maker)->>'version')::bigint]);
                    SET CONSTRAINTS cms.fk_post_reference_target, cms.fk_post_reference_target_type IMMEDIATE;
                    RAISE EXCEPTION 'Expected referenced manufacturer to be protected';
                EXCEPTION WHEN foreign_key_violation THEN
                    GET STACKED DIAGNOSTICS failed_constraint = CONSTRAINT_NAME;
                    IF failed_constraint NOT IN ('fk_post_reference_target', 'fk_post_reference_target_type') THEN RAISE; END IF;
                END;
                BEGIN
                    PERFORM cms.update_post(actor, ids[1], saved_version, 'acceptance_item',
                        'Provisional', ids[1]::text, '{}', '', '', '', '', '{}', '[]');
                    PERFORM cms.update_post(actor, ids[1], saved_version, 'acceptance_item',
                        'Stale', ids[1]::text, '{}', '', '', '', '', '{}', values_to_save);
                    RAISE EXCEPTION 'Expected failure to roll back the provisional write';
                EXCEPTION WHEN check_violation THEN
                    GET STACKED DIAGNOSTICS failed_constraint = CONSTRAINT_NAME;
                    IF failed_constraint <> 'cms_update_post_version' THEN RAISE; END IF;
                END;
                IF cms.read_post(NULL, ids[1]) IS DISTINCT FROM card OR cms.read_post(NULL, maker) IS NULL THEN
                    RAISE EXCEPTION 'Rejected operations must preserve the card and manufacturer';
                END IF;
            END
            $acceptance$;
            """, app);
        await scenario.ExecuteNonQueryAsync(ct);

        await using var catalog = fixture.CreateCatalogConnection();
        await catalog.OpenAsync(ct);
        await using var audit = new NpgsqlCommand("""
            SELECT NOT EXISTS (
                SELECT FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname IN ('public', 'core', 'cms')
                  AND (c.relname IN ('post_meta_values', 'post_field_entries')
                       OR (n.nspname = 'cms' AND c.relkind IN ('v', 'm') AND c.relname <> 'post_read_candidates'))
            ) AND EXISTS (
                SELECT FROM cms.post_types t
                JOIN cms.post_type_storage s ON s.post_type_id = t.id
                JOIN cms.meta_fields f ON f.post_type_id = t.id AND f.key = 'price'
                JOIN cms.post_type_field_storage fs ON fs.field_id = f.id
                JOIN pg_attribute a ON a.attrelid = to_regclass(format('cms.%I', s.table_name))
                    AND a.attname = fs.column_name AND NOT a.attisdropped
                WHERE t.type_name = 'acceptance_item' AND a.atttypid = 'numeric'::regtype
                  AND NOT EXISTS (SELECT FROM cms.post_scalar_list_values WHERE field_id = f.id)
                  AND NOT has_table_privilege('cms_test_app', a.attrelid, 'SELECT,INSERT,UPDATE,DELETE')
            )
            """, catalog);
        (await audit.ExecuteScalarAsync(ct)).Should().Be(true);
    }
}
