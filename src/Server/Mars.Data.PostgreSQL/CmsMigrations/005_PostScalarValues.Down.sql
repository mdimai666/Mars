LOCK TABLE cms.posts, public.meta_fields, cms.post_meta_values IN SHARE ROW EXCLUSIVE MODE;

DROP TRIGGER sync_post_scalar_values ON cms.post_meta_values;
DROP TRIGGER sync_post_type_field_values ON public.meta_fields;
DROP TRIGGER clear_scalar_values_before_post_type_change ON cms.posts;
DROP TRIGGER copy_scalar_values_after_post_type_change ON cms.posts;

CREATE TRIGGER sync_post_decimal_values
AFTER INSERT OR DELETE OR UPDATE OF post_id, meta_field_id, index, decimal ON cms.post_meta_values
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_decimal_values_from_eav();

CREATE TRIGGER sync_post_type_field_values
AFTER INSERT OR UPDATE OF post_type_id, type, is_nullable, is_multiple ON public.meta_fields
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_type_field_values();

CREATE TRIGGER clear_decimal_values_before_post_type_change
BEFORE UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.move_post_decimal_values();

CREATE TRIGGER copy_decimal_values_after_post_type_change
AFTER UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.move_post_decimal_values();

DO $$
DECLARE
    storage record;
BEGIN
    FOR storage IN
        SELECT owner.table_name, string_agg(format('%I = NULL', catalog.column_name), ', ') AS assignments,
            string_agg(format('%I IS NOT NULL', catalog.column_name), ' OR ') AS populated
        FROM cms.post_type_field_storage AS catalog
        JOIN cms.post_type_storage AS owner USING (post_type_id)
        JOIN public.meta_fields AS definition ON definition.id = catalog.field_id
        WHERE definition.type <> 15 AND definition.is_nullable AND NOT definition.is_multiple
          AND cms.scalar_eav_column(definition.type) IS NOT NULL
        GROUP BY owner.table_name
    LOOP
        EXECUTE format('UPDATE cms.%I SET %s WHERE %s', storage.table_name, storage.assignments, storage.populated);
        EXECUTE format(
            'DELETE FROM cms.%I AS extension
             WHERE jsonb_strip_nulls(to_jsonb(extension) - ARRAY[''post_id'', ''post_type_id'']) = ''{}''::jsonb',
            storage.table_name
        );
    END LOOP;
END;
$$;

DROP FUNCTION cms.read_post_scalar_values(uuid, uuid[], uuid[]);
DROP FUNCTION cms.sync_post_scalar_values_from_eav();
DROP FUNCTION cms.sync_post_type_scalar_field_values();
DROP FUNCTION cms.move_post_scalar_values();
DROP FUNCTION cms.sync_post_scalar_value(uuid, uuid);
DROP FUNCTION cms.backfill_post_scalar_field(uuid);
DROP FUNCTION cms.scalar_eav_column(integer);
