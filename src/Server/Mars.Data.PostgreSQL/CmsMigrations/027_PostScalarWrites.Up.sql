CREATE FUNCTION cms.write_post_scalar_columns(target_post uuid, meta_values jsonb, replace_values boolean)
RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid;
    storage_table name;
    column_values jsonb;
    column_names text;
    column_selection text;
    updated_count integer;
    row_exists boolean;
    field_key text;
    failed_column text;
BEGIN
    SELECT post.post_type_id, storage.table_name INTO type_id, storage_table
    FROM cms.posts AS post JOIN cms.post_type_storage AS storage USING (post_type_id)
    WHERE post.id = target_post FOR NO KEY UPDATE OF post FOR SHARE OF storage;
    IF NOT FOUND THEN RETURN; END IF;

    IF EXISTS (
        SELECT FROM jsonb_to_recordset(meta_values) AS requested(meta_field_id uuid)
        JOIN cms.post_type_field_storage AS field ON field.field_id = requested.meta_field_id
        WHERE field.post_type_id <> type_id
    ) THEN
        RAISE EXCEPTION 'Scalar field belongs to a different post type'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;
    IF EXISTS (
        SELECT FROM jsonb_to_recordset(meta_values) AS requested(meta_field_id uuid)
        JOIN cms.post_type_field_storage AS field ON field.field_id = requested.meta_field_id
        GROUP BY requested.meta_field_id HAVING count(*) > 1
    ) THEN
        RAISE EXCEPTION 'A single field was specified more than once.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    SELECT jsonb_object_agg(catalog.column_name, requested.value->cms.scalar_eav_column(field.type)::text),
        string_agg(format('%I', catalog.column_name), ', ' ORDER BY catalog.column_name),
        string_agg(format('value.%I', catalog.column_name), ', ' ORDER BY catalog.column_name)
    INTO column_values, column_names, column_selection
    FROM cms.post_type_field_storage AS catalog
    JOIN cms.meta_fields AS field ON field.id = catalog.field_id
    LEFT JOIN jsonb_array_elements(meta_values) AS requested(value)
        ON (requested.value->>'meta_field_id')::uuid = catalog.field_id
    WHERE catalog.post_type_id = type_id AND (replace_values OR requested.value IS NOT NULL);

    IF column_names IS NOT NULL THEN
        EXECUTE format(
            'UPDATE cms.%1$I SET (%2$s) = (SELECT %3$s FROM jsonb_populate_record(NULL::cms.%1$I, $2) AS value)
             WHERE post_id = $1', storage_table, column_names, column_selection
        ) USING target_post, column_values;
        GET DIAGNOSTICS updated_count = ROW_COUNT;
        IF updated_count <> 0 THEN RETURN; END IF;
    ELSE
        EXECUTE format('SELECT EXISTS (SELECT FROM cms.%I WHERE post_id = $1)', storage_table)
        INTO row_exists USING target_post;
        IF row_exists THEN RETURN; END IF;
    END IF;

    EXECUTE format(
        'INSERT INTO cms.%1$I SELECT * FROM jsonb_populate_record(NULL::cms.%1$I, $1)',
        storage_table
    ) USING coalesce(column_values, '{}'::jsonb) || jsonb_build_object('post_id', target_post, 'post_type_id', type_id);
EXCEPTION WHEN not_null_violation THEN
    GET STACKED DIAGNOSTICS failed_column = COLUMN_NAME;
    SELECT field.key INTO field_key
    FROM cms.post_type_field_storage AS catalog
    JOIN cms.meta_fields AS field ON field.id = catalog.field_id
    WHERE catalog.post_type_id = type_id AND catalog.column_name = failed_column;
    IF NOT FOUND THEN RAISE; END IF;
    RAISE EXCEPTION 'Required field "%" has no value', field_key
        USING ERRCODE = '23514', CONSTRAINT = 'cms_required_scalar_value', COLUMN = field_key;
END;
$$;

CREATE FUNCTION cms.ensure_post_extension_after_write() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM cms.write_post_scalar_columns(NEW.id, NULL, false);
    RETURN NULL;
END;
$$;

-- Named operations insert the row with all required columns before returning. This also covers
-- post inserts during installation, where the seed uses the posts table directly.
CREATE CONSTRAINT TRIGGER ensure_post_extension_after_insert
AFTER INSERT ON cms.posts DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION cms.ensure_post_extension_after_write();

CREATE CONSTRAINT TRIGGER ensure_post_extension_after_type_change
AFTER UPDATE OF post_type_id ON cms.posts DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.ensure_post_extension_after_write();

DO $$
DECLARE
    post_id uuid;
BEGIN
    FOR post_id IN SELECT id FROM cms.posts ORDER BY id LOOP
        PERFORM cms.write_post_scalar_columns(post_id, NULL, false);
    END LOOP;
END;
$$;

CREATE FUNCTION cms.reject_single_scalar_entry() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    target_field uuid := (to_jsonb(NEW)->>TG_ARGV[0])::uuid;
BEGIN
    IF EXISTS (
        SELECT FROM cms.meta_fields AS field WHERE field.id = target_field
        AND cms.scalar_eav_column(field.type) IS NOT NULL AND NOT field.is_multiple
    ) THEN
        RAISE EXCEPTION 'Single scalar fields are stored in the post extension'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_single_scalar_storage';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER reject_single_scalar_entry
BEFORE INSERT OR UPDATE OF meta_field_id ON cms.post_field_entries
FOR EACH ROW EXECUTE FUNCTION cms.reject_single_scalar_entry('meta_field_id');

CREATE TRIGGER reject_single_scalar_list_value
BEFORE INSERT OR UPDATE OF field_id ON cms.post_scalar_list_values
FOR EACH ROW EXECUTE FUNCTION cms.reject_single_scalar_entry('field_id');
