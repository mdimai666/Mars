CREATE FUNCTION cms.optional_scalar_field_sql_type(field_type integer, nullable boolean, multiple boolean)
RETURNS text
LANGUAGE sql
IMMUTABLE STRICT
SET search_path = pg_catalog, pg_temp
AS $$
    -- EMetaFieldType uses System.TypeCode for primitives and 28 for Text.
    SELECT CASE WHEN nullable AND NOT multiple THEN
        CASE field_type
            WHEN 3 THEN 'boolean'
            WHEN 9 THEN 'integer'
            WHEN 11 THEN 'bigint'
            WHEN 13 THEN 'double precision'
            WHEN 15 THEN 'numeric'
            WHEN 16 THEN 'timestamp without time zone'
            WHEN 18 THEN 'character varying(256)'
            WHEN 28 THEN 'text'
        END
    END;
$$;

CREATE FUNCTION cms.apply_scalar_field_storage(
    type_id uuid, meta_field_id uuid, sql_type text, preserve_values boolean
) RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    storage_table name;
    storage_column name;
    empty_column_constraint name;
BEGIN
    PERFORM 1 FROM cms.post_types WHERE id = type_id FOR KEY SHARE;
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

    IF storage_column IS NOT NULL AND preserve_values THEN
        empty_column_constraint := 'empty_' || replace(meta_field_id::text, '-', '');
        EXECUTE format(
            'ALTER TABLE cms.%I ADD CONSTRAINT %I CHECK (%I IS NULL)',
            storage_table, empty_column_constraint, storage_column
        );
    END IF;

    IF sql_type IS NULL THEN
        -- The previous migration already handles removing a catalogued column.
        PERFORM cms.sync_decimal_field_storage(type_id, meta_field_id, false);
        RETURN;
    END IF;

    -- sql_type comes only from cms.optional_scalar_field_sql_type.
    IF storage_column IS NULL THEN
        storage_column := 'field_' || replace(meta_field_id::text, '-', '');
        EXECUTE format('ALTER TABLE cms.%I ADD COLUMN %I %s', storage_table, storage_column, sql_type);
        INSERT INTO cms.post_type_field_storage (field_id, post_type_id, column_name)
        VALUES (meta_field_id, type_id, storage_column);
    ELSE
        EXECUTE format(
            'ALTER TABLE cms.%I DROP CONSTRAINT %I, ALTER COLUMN %I TYPE %s USING NULL::%s',
            storage_table, empty_column_constraint, storage_column, sql_type, sql_type
        );
    END IF;

    UPDATE cms.post_type_storage
    SET applied_version = applied_version + 1
    WHERE post_type_id = type_id;
END;
$$;

REVOKE EXECUTE ON FUNCTION cms.optional_scalar_field_sql_type(integer, boolean, boolean) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.apply_scalar_field_storage(uuid, uuid, text, boolean) FROM PUBLIC;

CREATE OR REPLACE FUNCTION cms.sync_post_type_field_storage() RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    old_sql_type text;
    new_sql_type text;
BEGIN
    IF TG_OP <> 'INSERT' AND OLD.post_type_id IS NOT NULL THEN
        old_sql_type := cms.optional_scalar_field_sql_type(OLD.type, OLD.is_nullable, OLD.is_multiple);
    END IF;
    IF TG_OP <> 'DELETE' AND NEW.post_type_id IS NOT NULL THEN
        new_sql_type := cms.optional_scalar_field_sql_type(NEW.type, NEW.is_nullable, NEW.is_multiple);
    END IF;

    IF TG_OP = 'UPDATE' AND OLD.post_type_id = NEW.post_type_id AND OLD.id = NEW.id THEN
        IF old_sql_type IS DISTINCT FROM new_sql_type THEN
            PERFORM cms.apply_scalar_field_storage(NEW.post_type_id, NEW.id, new_sql_type, true);
        END IF;
        RETURN NULL;
    END IF;

    IF old_sql_type IS NOT NULL THEN
        PERFORM cms.apply_scalar_field_storage(OLD.post_type_id, OLD.id, NULL, TG_OP = 'UPDATE');
    END IF;
    IF new_sql_type IS NOT NULL THEN
        PERFORM cms.apply_scalar_field_storage(NEW.post_type_id, NEW.id, new_sql_type, true);
    END IF;

    RETURN NULL;
END;
$$;

DO $$
DECLARE
    field record;
BEGIN
    FOR field IN
        SELECT post_type_id, id, cms.optional_scalar_field_sql_type(type, is_nullable, is_multiple) AS sql_type
        FROM public.meta_fields
        WHERE post_type_id IS NOT NULL AND type <> 15
        ORDER BY post_type_id, id
    LOOP
        IF field.sql_type IS NOT NULL THEN
            PERFORM cms.apply_scalar_field_storage(field.post_type_id, field.id, field.sql_type, true);
        END IF;
    END LOOP;
END;
$$;
