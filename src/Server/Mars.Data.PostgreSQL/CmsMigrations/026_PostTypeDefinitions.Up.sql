CREATE UNIQUE INDEX uq_post_types_type_name ON cms.post_types(type_name);

CREATE FUNCTION cms.read_post_types()
RETURNS TABLE (
    id uuid, created_at timestamptz, modified_at timestamptz, disabled boolean, enabled_features jsonb,
    image_field_key varchar, options jsonb, tags varchar[], title text, type_name varchar, visibility integer, xmin xid
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT post_type.id, post_type.created_at, post_type.modified_at, post_type.disabled, post_type.enabled_features,
        post_type.image_field_key, post_type.options, post_type.tags, post_type.title, post_type.type_name,
        post_type.visibility, post_type.xmin
    FROM cms.post_types AS post_type;
$$;

CREATE FUNCTION cms.read_post_type_definitions(target_type uuid, target_name text)
RETURNS SETOF jsonb
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT jsonb_build_object(
        'type', to_jsonb(post_type) || jsonb_build_object('version', post_type.xmin::text::bigint),
        'fields', coalesce((SELECT jsonb_agg(to_jsonb(field) ORDER BY field."order", field.id)
                            FROM cms.meta_fields AS field WHERE field.post_type_id = post_type.id), '[]'::jsonb),
        'statuses', coalesce((SELECT jsonb_agg(to_jsonb(status) ORDER BY status."order", status.id)
                              FROM cms.post_statuses AS status WHERE status.post_type_id = post_type.id), '[]'::jsonb),
        'presentation', (SELECT to_jsonb(presentation)
                         FROM cms.post_type_presentations AS presentation WHERE presentation.post_type_id = post_type.id)
    )
    FROM cms.post_types AS post_type
    WHERE (target_type IS NULL OR post_type.id = target_type)
      AND (target_name IS NULL OR post_type.type_name = target_name)
    ORDER BY post_type.created_at DESC, post_type.id;
$$;

CREATE FUNCTION cms.save_post_type_definition(target_type uuid, expected_version xid, definition jsonb, create_type boolean)
RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    previous_name text;
    current_version xid;
    requested cms.post_types;
    field cms.meta_fields;
    status cms.post_statuses;
    timestamp_now timestamptz := statement_timestamp();
    relation_before text;
    relation_after text;
    missing_required_key text;
BEGIN
    requested := jsonb_populate_record(NULL::cms.post_types, definition);
    IF create_type THEN
        INSERT INTO cms.post_types (
            id, type_name, title, tags, enabled_features, disabled, visibility, image_field_key, options
        )
        VALUES (target_type, requested.type_name, requested.title, requested.tags, requested.enabled_features,
            requested.disabled, requested.visibility, requested.image_field_key, requested.options);
    ELSE
        IF expected_version IS NULL THEN
            RAISE EXCEPTION 'A version is required to edit the post type'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_edit_version';
        END IF;
        SELECT post_type.type_name, post_type.xmin INTO previous_name, current_version
        FROM cms.post_types AS post_type WHERE post_type.id = target_type FOR UPDATE;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Post type % does not exist', target_type
                USING ERRCODE = 'P0002', CONSTRAINT = 'cms_post_type_not_found';
        END IF;
        IF current_version <> expected_version THEN
            RAISE EXCEPTION 'The post type definition has changed'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_edit_version';
        END IF;
        UPDATE cms.post_types AS post_type SET
            type_name = requested.type_name, title = requested.title, tags = requested.tags,
            enabled_features = requested.enabled_features, disabled = requested.disabled,
            visibility = requested.visibility, image_field_key = requested.image_field_key,
            options = CASE WHEN definition ? 'options' THEN
                nullif((coalesce(post_type.options, '{}'::jsonb) - 'systemFields') ||
                       coalesce(requested.options, '{}'::jsonb), '{}'::jsonb)
                ELSE post_type.options END,
            modified_at = timestamp_now
        WHERE post_type.id = target_type;
    END IF;

    IF jsonb_typeof(definition->'fields') IS DISTINCT FROM 'array'
       OR jsonb_typeof(definition->'statuses') IS DISTINCT FROM 'array' THEN
        RAISE EXCEPTION 'Fields and statuses must be arrays'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_definition';
    END IF;
    IF EXISTS (
        SELECT FROM jsonb_to_recordset(definition->'fields') AS item(id uuid)
        GROUP BY id HAVING id IS NULL OR count(*) > 1
    ) OR EXISTS (
        SELECT FROM jsonb_to_recordset(definition->'statuses') AS item(id uuid)
        GROUP BY id HAVING id IS NULL OR count(*) > 1
    ) THEN
        RAISE EXCEPTION 'Field and status IDs must be present and unique'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_definition';
    END IF;

    relation_before := 'Post.' || previous_name;
    relation_after := 'Post.' || requested.type_name;
    IF relation_before IS NOT NULL AND relation_before <> relation_after THEN
        UPDATE public.meta_fields SET model_name = relation_after WHERE model_name = relation_before;
        WITH retargeted AS (
            UPDATE cms.meta_fields SET model_name = relation_after, modified_at = timestamp_now
            WHERE model_name = relation_before AND post_type_id <> target_type
            RETURNING post_type_id
        )
        UPDATE cms.post_types SET modified_at = timestamp_now
        WHERE id IN (SELECT post_type_id FROM retargeted);
    END IF;

    DELETE FROM cms.meta_fields AS stored
    WHERE stored.post_type_id = target_type AND NOT EXISTS (
        SELECT FROM jsonb_to_recordset(definition->'fields') AS item(id uuid) WHERE item.id = stored.id);
    FOR field IN SELECT * FROM jsonb_populate_recordset(NULL::cms.meta_fields, definition->'fields') LOOP
        IF field.model_name = relation_before THEN field.model_name := relation_after; END IF;
        IF field.key !~ '^[a-z_][a-z0-9_]*$' OR jsonb_typeof(field.variants) IS DISTINCT FROM 'array'
            OR EXISTS (
                SELECT FROM jsonb_to_recordset(field.variants) AS variant("Id" uuid, "Key" text)
                GROUP BY "Id" HAVING "Id" IS NULL OR count(*) > 1
            ) OR EXISTS (
                SELECT FROM jsonb_to_recordset(field.variants) AS variant("Key" text)
                GROUP BY "Key" HAVING "Key" IS NULL OR "Key" !~ '^[a-z_][a-z0-9_]*$' OR count(*) > 1
            ) THEN
            RAISE EXCEPTION 'Invalid field or variant definition for "%"', field.key
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_definition';
        END IF;
        INSERT INTO cms.meta_fields AS stored (
            id, post_type_id, key, title, description, type, tags, "order", model_name,
            min_value, max_value, hidden, disabled, is_nullable, is_multiple, variants, "default", options
        )
        VALUES (field.id, target_type, field.key, field.title, field.description, field.type, field.tags,
            field."order", field.model_name, field.min_value, field.max_value, field.hidden, field.disabled,
            field.is_nullable, field.is_multiple, field.variants, field."default", field.options)
        ON CONFLICT (id) DO UPDATE SET
            key = EXCLUDED.key, title = EXCLUDED.title, description = EXCLUDED.description, type = EXCLUDED.type,
            tags = EXCLUDED.tags, "order" = EXCLUDED."order", model_name = EXCLUDED.model_name,
            min_value = EXCLUDED.min_value, max_value = EXCLUDED.max_value, hidden = EXCLUDED.hidden,
            disabled = EXCLUDED.disabled, is_nullable = EXCLUDED.is_nullable, is_multiple = EXCLUDED.is_multiple,
            variants = EXCLUDED.variants, "default" = EXCLUDED."default", options = EXCLUDED.options,
            modified_at = timestamp_now
        WHERE stored.post_type_id = target_type;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Field % belongs to a different post type', field.id
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_definition';
        END IF;
    END LOOP;

    SELECT stored.key INTO missing_required_key
    FROM cms.meta_fields AS stored
    WHERE stored.post_type_id = target_type AND NOT stored.disabled AND NOT stored.is_nullable
      AND cms.optional_scalar_field_sql_type(stored.type, true, stored.is_multiple) IS NOT NULL
      AND NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = stored.id AND is_required)
    LIMIT 1;
    IF FOUND THEN
        RAISE EXCEPTION 'Required field "%" needs values for existing posts or a usable default', missing_required_key
            USING ERRCODE = '23514', CONSTRAINT = 'cms_required_scalar_value', COLUMN = missing_required_key;
    END IF;

    DELETE FROM cms.post_statuses AS stored
    WHERE stored.post_type_id = target_type AND NOT EXISTS (
        SELECT FROM jsonb_to_recordset(definition->'statuses') AS item(id uuid) WHERE item.id = stored.id);
    FOR status IN SELECT * FROM jsonb_populate_recordset(NULL::cms.post_statuses, definition->'statuses') LOOP
        INSERT INTO cms.post_statuses AS stored (id, post_type_id, slug, title, color, "order")
        VALUES (status.id, target_type, status.slug, status.title, status.color, status."order")
        ON CONFLICT (id) DO UPDATE SET slug = EXCLUDED.slug, title = EXCLUDED.title, color = EXCLUDED.color,
            "order" = EXCLUDED."order", modified_at = timestamp_now
        WHERE stored.post_type_id = target_type;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Status % belongs to a different post type', status.id
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_definition';
        END IF;
    END LOOP;
    RETURN target_type;
END;
$$;

CREATE FUNCTION cms.delete_post_type_definitions(target_types uuid[]) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    deleted integer;
BEGIN
    PERFORM id FROM cms.post_types WHERE id = ANY(target_types) ORDER BY id FOR UPDATE;
    DELETE FROM cms.post_types WHERE id = ANY(target_types);
    GET DIAGNOSTICS deleted = ROW_COUNT;
    RETURN deleted;
END;
$$;
