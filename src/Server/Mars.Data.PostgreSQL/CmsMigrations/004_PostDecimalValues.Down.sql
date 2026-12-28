DROP TRIGGER sync_post_decimal_values ON cms.post_meta_values;
DROP TRIGGER sync_post_type_field_values ON public.meta_fields;
DROP TRIGGER clear_decimal_values_before_post_type_change ON cms.posts;
DROP TRIGGER copy_decimal_values_after_post_type_change ON cms.posts;

DROP FUNCTION cms.read_post_decimal_values(uuid, uuid[], uuid[]);
DROP FUNCTION cms.sync_post_decimal_values_from_eav();
DROP FUNCTION cms.sync_post_type_field_values();
DROP FUNCTION cms.move_post_decimal_values();
DROP FUNCTION cms.sync_post_decimal_value(uuid, uuid);
DROP FUNCTION cms.backfill_post_decimal_field(uuid);

-- EAV retained the values. Clear only the Decimal columns restored by this migration.
DO $$
DECLARE
    field record;
    storage_table name;
BEGIN
    FOR field IN
        SELECT catalog.column_name, storage.table_name
        FROM cms.post_type_field_storage AS catalog
        JOIN cms.post_type_storage AS storage USING (post_type_id)
        JOIN public.meta_fields AS definition ON definition.id = catalog.field_id
        WHERE definition.type = 15 AND definition.is_nullable AND NOT definition.is_multiple
    LOOP
        EXECUTE format('UPDATE cms.%I SET %I = NULL WHERE %I IS NOT NULL',
            field.table_name, field.column_name, field.column_name);
    END LOOP;

    FOR storage_table IN
        SELECT DISTINCT storage.table_name
        FROM cms.post_type_storage AS storage
        JOIN cms.post_type_field_storage AS catalog USING (post_type_id)
        JOIN public.meta_fields AS definition ON definition.id = catalog.field_id
        WHERE definition.type = 15 AND definition.is_nullable AND NOT definition.is_multiple
    LOOP
        EXECUTE format(
            'DELETE FROM cms.%I AS extension
             WHERE jsonb_strip_nulls(to_jsonb(extension) - ARRAY[''post_id'', ''post_type_id'']) = ''{}''::jsonb',
            storage_table
        );
    END LOOP;
END;
$$;
