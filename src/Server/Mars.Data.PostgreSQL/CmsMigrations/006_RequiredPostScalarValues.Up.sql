LOCK TABLE cms.posts, public.meta_fields, cms.post_meta_values IN SHARE ROW EXCLUSIVE MODE;

ALTER TABLE cms.post_type_field_storage ADD COLUMN is_required boolean NOT NULL DEFAULT false;

ALTER FUNCTION cms.sync_post_scalar_value(uuid, uuid) RENAME TO sync_optional_post_scalar_value;

CREATE FUNCTION cms.sync_post_scalar_value(target_post uuid, target_field uuid) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM 1 FROM cms.posts AS post
    JOIN cms.post_type_storage AS storage USING (post_type_id)
    WHERE post.id = target_post FOR SHARE OF storage;
    IF NOT EXISTS (
        SELECT 1 FROM cms.posts AS post
        JOIN cms.post_type_field_storage AS field USING (post_type_id)
        WHERE post.id = target_post AND field.is_required
    ) THEN
        PERFORM cms.sync_optional_post_scalar_value(target_post, target_field);
    END IF;
END;
$$;

CREATE FUNCTION cms.lock_post_scalar_schema() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM 1 FROM cms.post_type_storage WHERE post_type_id = NEW.post_type_id FOR SHARE;
    RETURN NEW;
END;
$$;

CREATE TRIGGER lock_post_scalar_schema
BEFORE INSERT OR UPDATE OF post_type_id ON cms.posts
FOR EACH ROW EXECUTE FUNCTION cms.lock_post_scalar_schema();

CREATE FUNCTION cms.refresh_required_post_values(target_post uuid) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    owner_type uuid;
    storage_table name;
    columns_sql text;
    values_sql text;
    updates_sql text;
    changed_sql text;
    missing_field text;
BEGIN
    SELECT post.post_type_id, storage.table_name INTO owner_type, storage_table
    FROM cms.posts AS post
    JOIN cms.post_type_storage AS storage ON storage.post_type_id = post.post_type_id
    WHERE post.id = target_post AND EXISTS (
        SELECT 1 FROM cms.post_type_field_storage AS field
        WHERE field.post_type_id = post.post_type_id AND field.is_required
    )
    FOR NO KEY UPDATE OF post;
    IF NOT FOUND THEN RETURN; END IF;

    SELECT string_agg(format('%I', catalog.column_name), ', ' ORDER BY catalog.field_id),
        string_agg(format(
            '(SELECT value.%I FROM cms.post_meta_values AS value WHERE value.post_id = $1
                AND value.meta_field_id = %L ORDER BY value.index, value.id LIMIT 1)',
            cms.scalar_eav_column(field.type), catalog.field_id
        ), ', ' ORDER BY catalog.field_id),
        string_agg(format('%1$I = EXCLUDED.%1$I', catalog.column_name), ', ' ORDER BY catalog.field_id),
        string_agg(format('extension.%1$I IS DISTINCT FROM EXCLUDED.%1$I', catalog.column_name), ' OR ' ORDER BY catalog.field_id)
    INTO columns_sql, values_sql, updates_sql, changed_sql
    FROM cms.post_type_field_storage AS catalog
    JOIN public.meta_fields AS field ON field.id = catalog.field_id
    WHERE catalog.post_type_id = owner_type;

    BEGIN
        EXECUTE format(
            'INSERT INTO cms.%I AS extension (post_id, %s) VALUES ($1, %s)
             ON CONFLICT (post_id) DO UPDATE SET %s WHERE %s',
            storage_table, columns_sql, values_sql, updates_sql, changed_sql
        ) USING target_post;
    EXCEPTION WHEN not_null_violation THEN
        GET STACKED DIAGNOSTICS missing_field = COLUMN_NAME;
        SELECT field.key INTO missing_field
        FROM cms.post_type_field_storage AS catalog
        JOIN public.meta_fields AS field ON field.id = catalog.field_id
        WHERE catalog.post_type_id = owner_type AND catalog.column_name::text = missing_field;
        RAISE EXCEPTION 'Required field "%" has no value for post %', missing_field, target_post
            USING ERRCODE = '23514', CONSTRAINT = 'cms_required_scalar_value', COLUMN = missing_field;
    END;
END;
$$;

ALTER FUNCTION cms.backfill_post_scalar_field(uuid) RENAME TO backfill_optional_post_scalar_field;

CREATE FUNCTION cms.backfill_post_scalar_field(target_field uuid) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    owner_type uuid;
    target_post uuid;
BEGIN
    SELECT post_type_id INTO owner_type FROM public.meta_fields WHERE id = target_field FOR NO KEY UPDATE;
    IF EXISTS (SELECT 1 FROM cms.post_type_field_storage WHERE post_type_id = owner_type AND is_required) THEN
        FOR target_post IN SELECT id FROM cms.posts WHERE post_type_id = owner_type ORDER BY id LOOP
            PERFORM cms.refresh_required_post_values(target_post);
        END LOOP;
    ELSE
        PERFORM cms.backfill_optional_post_scalar_field(target_field);
    END IF;
END;
$$;

CREATE FUNCTION cms.refresh_required_post_values_after_write() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF TG_TABLE_NAME = 'posts' THEN
        PERFORM cms.refresh_required_post_values(NEW.id);
    ELSIF TG_OP = 'DELETE' THEN
        PERFORM cms.refresh_required_post_values(OLD.post_id);
    ELSE
        IF TG_OP = 'UPDATE' AND OLD.post_id IS DISTINCT FROM NEW.post_id THEN
            PERFORM cms.refresh_required_post_values(OLD.post_id);
        END IF;
        PERFORM cms.refresh_required_post_values(NEW.post_id);
    END IF;
    RETURN NULL;
END;
$$;

CREATE CONSTRAINT TRIGGER refresh_required_values_after_post_write
AFTER INSERT OR UPDATE OF post_type_id ON cms.posts
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
EXECUTE FUNCTION cms.refresh_required_post_values_after_write();

CREATE CONSTRAINT TRIGGER refresh_required_values_after_eav_write
AFTER INSERT OR DELETE OR UPDATE OF post_id, meta_field_id, "index", "bool", "int", "long", "float", "decimal",
    date_time, string_short, string_text ON cms.post_meta_values
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
EXECUTE FUNCTION cms.refresh_required_post_values_after_write();

CREATE FUNCTION cms.try_activate_required_post_scalar(target_field uuid, use_default boolean) RETURNS boolean
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field public.meta_fields;
    source_column name;
    storage_table name;
    storage_column name;
    storage_type text;
    default_key text;
    default_value text;
    default_measure numeric;
    missing_values boolean;
    target_post uuid;
BEGIN
    SELECT * INTO STRICT field FROM public.meta_fields WHERE id = target_field FOR NO KEY UPDATE;
    source_column := cms.scalar_eav_column(field.type);
    storage_type := cms.optional_scalar_field_sql_type(field.type, true, field.is_multiple);
    IF field.post_type_id IS NULL OR field.is_nullable OR field.disabled OR storage_type IS NULL THEN RETURN false; END IF;

    -- Serialize activation with other changes to this table.
    SELECT table_name INTO STRICT storage_table
    FROM cms.post_type_storage WHERE post_type_id = field.post_type_id FOR UPDATE;
    IF EXISTS (SELECT 1 FROM cms.post_type_field_storage WHERE field_id = field.id AND is_required) THEN
        RETURN true;
    END IF;

    EXECUTE format(
        'SELECT EXISTS (
            SELECT 1 FROM cms.posts AS post
            WHERE post.post_type_id = $1 AND (SELECT value.%I FROM cms.post_meta_values AS value
                WHERE value.post_id = post.id AND value.meta_field_id = $2
                ORDER BY value.index, value.id LIMIT 1) IS NULL
        )', source_column
    ) INTO missing_values USING field.post_type_id, field.id;

    IF missing_values THEN
        -- Defaults with application validators or generators need to be filled through the application.
        IF NOT use_default OR field.options ? 'generator'
            OR (jsonb_typeof(field.options->'validators') = 'array' AND field.options->'validators' <> '[]'::jsonb) THEN
            RETURN false;
        END IF;
        default_key := CASE field.type
            WHEN 3 THEN 'Bool' WHEN 9 THEN 'Int' WHEN 11 THEN 'Long' WHEN 13 THEN 'Float'
            WHEN 15 THEN 'Decimal' WHEN 16 THEN 'DateTime' WHEN 18 THEN 'StringShort' WHEN 28 THEN 'StringText'
        END;
        default_value := field."default"->>default_key;
        IF default_value IS NULL OR (field.type = 18 AND length(default_value) > 256) THEN RETURN false; END IF;

        default_measure := CASE
            WHEN field.type IN (9, 11, 13, 15) THEN default_value::numeric
            WHEN field.type IN (18, 28) THEN length(default_value)
        END;
        IF default_measure < field.min_value OR default_measure > field.max_value THEN RETURN false; END IF;

        EXECUTE format(
            'WITH missing AS MATERIALIZED (
                SELECT post.id AS post_id, current_value.id AS value_id
                FROM cms.posts AS post
                LEFT JOIN LATERAL (
                    SELECT value.id, value.%1$I FROM cms.post_meta_values AS value
                    WHERE value.post_id = post.id AND value.meta_field_id = $2
                    ORDER BY value.index, value.id LIMIT 1
                ) AS current_value ON true
                WHERE post.post_type_id = $1 AND current_value.%1$I IS NULL
            ), filled AS (
                UPDATE cms.post_meta_values AS value
                SET %1$I = $4::%2$s, modified_at = statement_timestamp()
                FROM missing WHERE missing.value_id = value.id
            )
            INSERT INTO cms.post_meta_values (id, post_id, meta_field_id, type, "index", variants_ids, %1$I)
            SELECT gen_random_uuid(), post_id, $2, $3, 0, ARRAY[]::uuid[], $4::%2$s
            FROM missing WHERE value_id IS NULL', source_column, storage_type
        ) USING field.post_type_id, field.id, field.type, default_value;
    END IF;

    IF NOT EXISTS (SELECT 1 FROM cms.post_type_field_storage WHERE field_id = field.id) THEN
        PERFORM cms.apply_scalar_field_storage(field.post_type_id, field.id, storage_type, true);
    END IF;
    UPDATE cms.post_type_field_storage SET is_required = true WHERE field_id = field.id
    RETURNING column_name INTO STRICT storage_column;

    FOR target_post IN
        SELECT id FROM cms.posts WHERE post_type_id = field.post_type_id ORDER BY id
    LOOP
        PERFORM cms.refresh_required_post_values(target_post);
    END LOOP;

    EXECUTE format('ALTER TABLE cms.%I ALTER COLUMN %I SET NOT NULL', storage_table, storage_column);
    UPDATE cms.post_type_storage SET applied_version = applied_version + 1 WHERE post_type_id = field.post_type_id;
    RETURN true;
END;
$$;

CREATE FUNCTION cms.sync_post_scalar_field_storage_required() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    old_type text;
    new_type text;
    old_required boolean;
    new_required boolean := false;
    same_field boolean := false;
    storage_table name;
    storage_column name;
BEGIN
    IF TG_OP <> 'INSERT' AND OLD.post_type_id IS NOT NULL THEN
        old_type := cms.optional_scalar_field_sql_type(OLD.type, true, OLD.is_multiple);
        SELECT catalog.is_required, catalog.column_name, storage.table_name
        INTO old_required, storage_column, storage_table
        FROM cms.post_type_field_storage AS catalog
        JOIN cms.post_type_storage AS storage USING (post_type_id)
        WHERE catalog.field_id = OLD.id;
        IF NOT FOUND THEN old_type := NULL; END IF;
    END IF;

    IF TG_OP <> 'DELETE' AND NEW.post_type_id IS NOT NULL THEN
        new_type := cms.optional_scalar_field_sql_type(NEW.type, true, NEW.is_multiple);
        IF NOT NEW.is_nullable AND NEW.disabled THEN new_type := NULL; END IF;
        new_required := new_type IS NOT NULL AND NOT NEW.is_nullable;
    END IF;
    IF TG_OP = 'UPDATE' THEN
        same_field := OLD.post_type_id = NEW.post_type_id AND OLD.id = NEW.id;
    END IF;

    IF same_field AND old_type = new_type THEN
        IF old_required AND NOT new_required THEN
            PERFORM 1 FROM cms.post_type_storage WHERE post_type_id = OLD.post_type_id FOR UPDATE;
            EXECUTE format('ALTER TABLE cms.%I ALTER COLUMN %I DROP NOT NULL', storage_table, storage_column);
            UPDATE cms.post_type_field_storage SET is_required = false WHERE field_id = OLD.id;
            UPDATE cms.post_type_storage SET applied_version = applied_version + 1 WHERE post_type_id = OLD.post_type_id;
        END IF;
    ELSIF same_field AND old_type IS NOT NULL AND new_type IS NOT NULL THEN
        IF old_required THEN
            PERFORM 1 FROM cms.post_type_storage WHERE post_type_id = OLD.post_type_id FOR UPDATE;
            EXECUTE format('ALTER TABLE cms.%I ALTER COLUMN %I DROP NOT NULL', storage_table, storage_column);
            UPDATE cms.post_type_field_storage SET is_required = false WHERE field_id = OLD.id;
        END IF;
        PERFORM cms.apply_scalar_field_storage(NEW.post_type_id, NEW.id, new_type, true);
    ELSE
        IF old_type IS NOT NULL THEN
            -- Disabling a required field keeps its EAV values and releases the physical requirement.
            PERFORM cms.apply_scalar_field_storage(OLD.post_type_id, OLD.id, NULL,
                TG_OP = 'UPDATE' AND NOT (same_field AND old_required AND NEW.disabled AND NEW.type = OLD.type));
        END IF;
        IF new_type IS NOT NULL AND NOT new_required THEN
            PERFORM cms.apply_scalar_field_storage(NEW.post_type_id, NEW.id, new_type, true);
        END IF;
    END IF;

    IF new_required AND NOT cms.try_activate_required_post_scalar(NEW.id, true) THEN
        -- An unmaterialized field stays in EAV. Keep a mapped column intact if it cannot be made required.
        IF old_type IS NOT NULL THEN
            RAISE EXCEPTION 'Required field "%" needs values for existing posts or a usable default', NEW.key
                USING ERRCODE = '23514', CONSTRAINT = 'cms_required_scalar_value', COLUMN = NEW.key;
        END IF;
    END IF;
    RETURN NULL;
END;
$$;

DROP TRIGGER sync_post_type_field_storage ON public.meta_fields;
CREATE TRIGGER sync_post_type_field_storage
AFTER INSERT OR UPDATE OR DELETE ON public.meta_fields
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_scalar_field_storage_required();

ALTER FUNCTION cms.read_post_scalar_values(uuid, uuid[], uuid[]) RENAME TO read_optional_post_scalar_values;

CREATE FUNCTION cms.read_post_scalar_values(target_type uuid, target_fields uuid[], target_posts uuid[])
RETURNS TABLE (
    post_id uuid, field_id uuid, "bool" boolean, "int" integer, "long" bigint, "float" double precision,
    "decimal" numeric, date_time timestamp without time zone, string_short text, string_text text
)
LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field record;
BEGIN
    RETURN QUERY SELECT * FROM cms.read_optional_post_scalar_values(target_type, target_fields, target_posts);
    FOR field IN
        SELECT definition.id, storage.table_name, catalog.column_name, cms.scalar_eav_column(definition.type) AS source_column
        FROM cms.post_type_field_storage AS catalog
        JOIN cms.post_type_storage AS storage USING (post_type_id)
        JOIN public.meta_fields AS definition ON definition.id = catalog.field_id
        WHERE catalog.post_type_id = target_type AND catalog.is_required AND catalog.field_id = ANY(target_fields)
    LOOP
        RETURN QUERY EXECUTE format(
            'SELECT extension.post_id, $1, value.bool, value.int, value.long, value.float,
                value.decimal, value.date_time, value.string_short::text, value.string_text
             FROM cms.%I AS extension
             CROSS JOIN LATERAL jsonb_populate_record(NULL::cms.post_meta_values,
                 jsonb_build_object($3, extension.%I)) AS value
             WHERE $2 IS NULL OR extension.post_id = ANY($2)',
            field.table_name, field.column_name
        ) USING field.id, target_posts, field.source_column;
    END LOOP;
END;
$$;

REVOKE EXECUTE ON FUNCTION cms.sync_post_scalar_value(uuid, uuid) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.backfill_post_scalar_field(uuid) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.refresh_required_post_values(uuid) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.lock_post_scalar_schema() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.refresh_required_post_values_after_write() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.try_activate_required_post_scalar(uuid, boolean) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.sync_post_scalar_field_storage_required() FROM PUBLIC;

DO $$
DECLARE
    field_id uuid;
BEGIN
    FOR field_id IN
        SELECT id FROM public.meta_fields
        WHERE post_type_id IS NOT NULL AND NOT is_nullable AND NOT is_multiple AND NOT disabled
          AND cms.scalar_eav_column(type) IS NOT NULL
        ORDER BY post_type_id, id
    LOOP
        PERFORM cms.try_activate_required_post_scalar(field_id, false);
    END LOOP;
END;
$$;
