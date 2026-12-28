LOCK TABLE cms.posts, public.meta_fields, cms.post_meta_values IN SHARE ROW EXCLUSIVE MODE;

CREATE FUNCTION cms.scalar_eav_column(field_type integer) RETURNS name
LANGUAGE sql IMMUTABLE STRICT
SET search_path = pg_catalog, pg_temp
AS $$
    SELECT CASE field_type
        WHEN 3 THEN 'bool'
        WHEN 9 THEN 'int'
        WHEN 11 THEN 'long'
        WHEN 13 THEN 'float'
        WHEN 15 THEN 'decimal'
        WHEN 16 THEN 'date_time'
        WHEN 18 THEN 'string_short'
        WHEN 28 THEN 'string_text'
    END::name;
$$;

CREATE FUNCTION cms.sync_post_scalar_value(target_post uuid, target_field uuid) RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    owner_type uuid;
    source_column name;
    storage_table name;
    storage_column name;
BEGIN
    SELECT post_type_id, CASE WHEN is_nullable AND NOT is_multiple THEN cms.scalar_eav_column(type) END
    INTO owner_type, source_column
    FROM public.meta_fields
    WHERE id = target_field
    FOR SHARE;

    IF owner_type IS NULL OR source_column IS NULL THEN
        RETURN;
    END IF;

    PERFORM 1 FROM cms.posts WHERE id = target_post AND post_type_id = owner_type FOR NO KEY UPDATE;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    SELECT storage.table_name, field.column_name INTO STRICT storage_table, storage_column
    FROM cms.post_type_field_storage AS field
    JOIN cms.post_type_storage AS storage USING (post_type_id)
    WHERE field.field_id = target_field AND field.post_type_id = owner_type;

    EXECUTE format(
        'INSERT INTO cms.%I (post_id, %I)
         VALUES ($1, (SELECT value.%I FROM cms.post_meta_values AS value
            WHERE value.post_id = $1 AND value.meta_field_id = $2
            ORDER BY value.index, value.id LIMIT 1))
         ON CONFLICT (post_id) DO UPDATE SET %I = EXCLUDED.%I',
        storage_table, storage_column, source_column, storage_column, storage_column
    ) USING target_post, target_field;
END;
$$;

CREATE FUNCTION cms.sync_post_scalar_values_from_eav() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        PERFORM cms.sync_post_scalar_value(OLD.post_id, OLD.meta_field_id);
    ELSE
        IF TG_OP = 'UPDATE' AND (OLD.post_id, OLD.meta_field_id) IS DISTINCT FROM (NEW.post_id, NEW.meta_field_id) THEN
            PERFORM cms.sync_post_scalar_value(OLD.post_id, OLD.meta_field_id);
        END IF;
        PERFORM cms.sync_post_scalar_value(NEW.post_id, NEW.meta_field_id);
    END IF;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.backfill_post_scalar_field(target_field uuid) RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    owner_type uuid;
    source_column name;
    storage_table name;
    storage_column name;
BEGIN
    SELECT post_type_id, CASE WHEN is_nullable AND NOT is_multiple THEN cms.scalar_eav_column(type) END
    INTO owner_type, source_column
    FROM public.meta_fields
    WHERE id = target_field
    FOR NO KEY UPDATE;
    IF owner_type IS NULL OR source_column IS NULL THEN
        RETURN;
    END IF;

    SELECT storage.table_name, field.column_name INTO STRICT storage_table, storage_column
    FROM cms.post_type_field_storage AS field
    JOIN cms.post_type_storage AS storage USING (post_type_id)
    WHERE field.field_id = target_field AND field.post_type_id = owner_type;

    EXECUTE format(
        'INSERT INTO cms.%I AS extension (post_id, %I)
         SELECT DISTINCT ON (value.post_id) value.post_id, value.%I
         FROM cms.post_meta_values AS value
         JOIN cms.posts AS post ON post.id = value.post_id
         WHERE value.meta_field_id = $1 AND post.post_type_id = $2
         ORDER BY value.post_id, value.index, value.id
         ON CONFLICT (post_id) DO UPDATE SET %I = EXCLUDED.%I
         WHERE extension.%I IS DISTINCT FROM EXCLUDED.%I',
        storage_table, storage_column, source_column, storage_column, storage_column, storage_column, storage_column
    ) USING target_field, owner_type;
END;
$$;

CREATE FUNCTION cms.sync_post_type_scalar_field_values() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF NEW.post_type_id IS NOT NULL AND NEW.is_nullable AND NOT NEW.is_multiple
        AND cms.scalar_eav_column(NEW.type) IS NOT NULL
        AND (TG_OP = 'INSERT' OR (OLD.post_type_id, OLD.type, OLD.is_nullable, OLD.is_multiple)
            IS DISTINCT FROM (NEW.post_type_id, NEW.type, NEW.is_nullable, NEW.is_multiple)) THEN
        PERFORM cms.backfill_post_scalar_field(NEW.id);
    END IF;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.move_post_scalar_values() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    storage_table name;
    target_field uuid;
    scalar_columns text[];
BEGIN
    IF TG_WHEN = 'BEFORE' THEN
        SELECT table_name INTO STRICT storage_table FROM cms.post_type_storage WHERE post_type_id = OLD.post_type_id;
        SELECT ARRAY['post_id', 'post_type_id'] || COALESCE(array_agg(catalog.column_name::text), ARRAY[]::text[])
        INTO scalar_columns
        FROM cms.post_type_field_storage AS catalog
        JOIN public.meta_fields AS field ON field.id = catalog.field_id
        WHERE catalog.post_type_id = OLD.post_type_id AND field.is_nullable AND NOT field.is_multiple
          AND cms.scalar_eav_column(field.type) IS NOT NULL;

        EXECUTE format(
            'DELETE FROM cms.%I AS extension WHERE post_id = $1
             AND jsonb_strip_nulls(to_jsonb(extension) - $2) = ''{}''::jsonb',
            storage_table
        ) USING OLD.id, scalar_columns;
        RETURN NEW;
    END IF;

    FOR target_field IN
        SELECT DISTINCT value.meta_field_id FROM cms.post_meta_values AS value
        JOIN public.meta_fields AS field ON field.id = value.meta_field_id
        WHERE value.post_id = NEW.id AND field.post_type_id = NEW.post_type_id
          AND field.is_nullable AND NOT field.is_multiple AND cms.scalar_eav_column(field.type) IS NOT NULL
        ORDER BY value.meta_field_id
    LOOP
        PERFORM cms.sync_post_scalar_value(NEW.id, target_field);
    END LOOP;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.read_post_scalar_values(target_type uuid, target_fields uuid[], target_posts uuid[])
RETURNS TABLE (
    post_id uuid, field_id uuid, "bool" boolean, "int" integer, "long" bigint, "float" double precision,
    "decimal" numeric, date_time timestamp without time zone, string_short text, string_text text
)
LANGUAGE plpgsql STABLE
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field record;
    columns_sql text;
BEGIN
    FOR field IN
        SELECT definition.id, definition.type, storage.table_name, column_storage.column_name
        FROM cms.post_type_field_storage AS column_storage
        JOIN cms.post_type_storage AS storage USING (post_type_id)
        JOIN public.meta_fields AS definition ON definition.id = column_storage.field_id
        WHERE storage.post_type_id = target_type AND definition.id = ANY(target_fields)
          AND definition.is_nullable AND NOT definition.is_multiple
          AND cms.scalar_eav_column(definition.type) IS NOT NULL
    LOOP
        SELECT string_agg(
            CASE WHEN output.field_type = field.type THEN format('extension.%I::%s', field.column_name, output.sql_type)
                 ELSE 'NULL::' || output.sql_type END,
            ', ' ORDER BY output.position
        ) INTO columns_sql
        FROM (VALUES
            (1, 3, 'boolean'), (2, 9, 'integer'), (3, 11, 'bigint'), (4, 13, 'double precision'),
            (5, 15, 'numeric'), (6, 16, 'timestamp without time zone'), (7, 18, 'text'), (8, 28, 'text')
        ) AS output(position, field_type, sql_type);

        RETURN QUERY EXECUTE format(
            'SELECT extension.post_id, $1, %s FROM cms.%I AS extension
             WHERE ($2 IS NULL OR extension.post_id = ANY($2)) AND extension.%I IS NOT NULL',
            columns_sql, field.table_name, field.column_name
        ) USING field.id, target_posts;
    END LOOP;
END;
$$;

REVOKE EXECUTE ON FUNCTION cms.sync_post_scalar_value(uuid, uuid) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.sync_post_scalar_values_from_eav() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.backfill_post_scalar_field(uuid) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.sync_post_type_scalar_field_values() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.move_post_scalar_values() FROM PUBLIC;

DROP TRIGGER sync_post_decimal_values ON cms.post_meta_values;
DROP TRIGGER sync_post_type_field_values ON public.meta_fields;
DROP TRIGGER clear_decimal_values_before_post_type_change ON cms.posts;
DROP TRIGGER copy_decimal_values_after_post_type_change ON cms.posts;

CREATE TRIGGER sync_post_scalar_values
AFTER INSERT OR DELETE OR UPDATE OF post_id, meta_field_id, "index", "bool", "int", "long", "float", "decimal", date_time,
    string_short, string_text ON cms.post_meta_values
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_scalar_values_from_eav();

CREATE TRIGGER sync_post_type_field_values
AFTER INSERT OR UPDATE OF post_type_id, type, is_nullable, is_multiple ON public.meta_fields
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_type_scalar_field_values();

CREATE TRIGGER clear_scalar_values_before_post_type_change
BEFORE UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.move_post_scalar_values();

CREATE TRIGGER copy_scalar_values_after_post_type_change
AFTER UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.move_post_scalar_values();

DO $$
DECLARE
    target_field uuid;
BEGIN
    FOR target_field IN
        SELECT id FROM public.meta_fields
        WHERE post_type_id IS NOT NULL AND is_nullable AND NOT is_multiple AND type <> 15
          AND cms.scalar_eav_column(type) IS NOT NULL
        ORDER BY id
    LOOP
        PERFORM cms.backfill_post_scalar_field(target_field);
    END LOOP;
END;
$$;
