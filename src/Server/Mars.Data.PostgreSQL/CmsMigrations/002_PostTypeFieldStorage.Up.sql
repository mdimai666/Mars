CREATE TABLE cms.post_type_field_storage (
    field_id uuid PRIMARY KEY REFERENCES public.meta_fields(id) DEFERRABLE INITIALLY DEFERRED,
    post_type_id uuid NOT NULL REFERENCES cms.post_type_storage(post_type_id) ON DELETE CASCADE,
    column_name name NOT NULL,
    UNIQUE (post_type_id, column_name)
);

CREATE FUNCTION cms.sync_decimal_field_storage(type_id uuid, meta_field_id uuid, keep_column boolean)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    storage_table name;
    storage_column name;
BEGIN
    PERFORM 1 FROM cms.post_types WHERE id = type_id FOR KEY SHARE;

    -- A post type being deleted already drops its extension table.
    IF NOT FOUND THEN
        RETURN;
    END IF;

    SELECT table_name INTO STRICT storage_table
    FROM cms.post_type_storage
    WHERE post_type_id = type_id
    FOR UPDATE;

    SELECT column_name INTO storage_column
    FROM cms.post_type_field_storage
    WHERE post_type_id = type_id AND field_id = meta_field_id;

    IF keep_column AND storage_column IS NULL THEN
        storage_column := 'field_' || replace(meta_field_id::text, '-', '');
        EXECUTE format('ALTER TABLE cms.%I ADD COLUMN %I numeric', storage_table, storage_column);

        INSERT INTO cms.post_type_field_storage (field_id, post_type_id, column_name)
        VALUES (meta_field_id, type_id, storage_column);
    ELSIF NOT keep_column AND storage_column IS NOT NULL THEN
        EXECUTE format('ALTER TABLE cms.%I DROP COLUMN %I', storage_table, storage_column);

        DELETE FROM cms.post_type_field_storage WHERE field_id = meta_field_id;
    ELSE
        RETURN;
    END IF;

    UPDATE cms.post_type_storage
    SET applied_version = applied_version + 1
    WHERE post_type_id = type_id;
END;
$$;

CREATE FUNCTION cms.sync_post_type_field_storage() RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    old_has_column boolean := false;
    new_has_column boolean := false;
BEGIN
    -- 15 is EMetaFieldType.Decimal (System.TypeCode.Decimal).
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

REVOKE EXECUTE ON FUNCTION cms.sync_decimal_field_storage(uuid, uuid, boolean) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.sync_post_type_field_storage() FROM PUBLIC;

CREATE TRIGGER sync_post_type_field_storage
AFTER INSERT OR UPDATE OR DELETE ON public.meta_fields
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_type_field_storage();

DO $$
DECLARE
    field record;
BEGIN
    FOR field IN
        SELECT post_type_id, id
        FROM public.meta_fields
        WHERE post_type_id IS NOT NULL AND type = 15 AND is_nullable AND NOT is_multiple
        ORDER BY post_type_id, id
    LOOP
        PERFORM cms.sync_decimal_field_storage(field.post_type_id, field.id, true);
    END LOOP;
END;
$$;
