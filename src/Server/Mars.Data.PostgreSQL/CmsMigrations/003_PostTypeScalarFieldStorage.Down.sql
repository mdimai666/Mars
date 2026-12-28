CREATE OR REPLACE FUNCTION cms.sync_post_type_field_storage() RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    old_has_column boolean := false;
    new_has_column boolean := false;
BEGIN
    IF TG_OP <> 'INSERT' THEN
        old_has_column := OLD.post_type_id IS NOT NULL AND OLD.type = 15
            AND OLD.is_nullable AND NOT OLD.is_multiple;
    END IF;
    IF TG_OP <> 'DELETE' THEN
        new_has_column := NEW.post_type_id IS NOT NULL AND NEW.type = 15
            AND NEW.is_nullable AND NOT NEW.is_multiple;
    END IF;

    IF old_has_column AND new_has_column
        AND OLD.post_type_id = NEW.post_type_id AND OLD.id = NEW.id THEN
        RETURN NULL;
    END IF;

    IF old_has_column THEN
        PERFORM cms.sync_decimal_field_storage(OLD.post_type_id, OLD.id, false);
    END IF;
    IF new_has_column THEN
        PERFORM cms.sync_decimal_field_storage(NEW.post_type_id, NEW.id, true);
    END IF;

    RETURN NULL;
END;
$$;

DO $$
DECLARE
    field record;
BEGIN
    FOR field IN
        SELECT storage.post_type_id, storage.field_id
        FROM cms.post_type_field_storage AS storage
        JOIN public.meta_fields AS definition ON definition.id = storage.field_id
        WHERE definition.type <> 15
        ORDER BY storage.post_type_id, storage.field_id
    LOOP
        PERFORM cms.apply_scalar_field_storage(field.post_type_id, field.field_id, NULL, true);
    END LOOP;
END;
$$;

DROP FUNCTION cms.apply_scalar_field_storage(uuid, uuid, text, boolean);
DROP FUNCTION cms.optional_scalar_field_sql_type(integer, boolean, boolean);
