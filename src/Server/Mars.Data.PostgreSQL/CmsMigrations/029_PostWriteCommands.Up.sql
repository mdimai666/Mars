CREATE SEQUENCE cms.post_version_seq AS bigint;
ALTER TABLE cms.posts ADD COLUMN version bigint NOT NULL DEFAULT nextval('cms.post_version_seq'::regclass);
ALTER SEQUENCE cms.post_version_seq OWNED BY cms.posts.version;
ALTER TABLE cms.posts ALTER COLUMN version DROP DEFAULT;

CREATE FUNCTION cms.assign_post_version() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    NEW.version := nextval('cms.post_version_seq'::regclass);
    RETURN NEW;
END;
$$;

CREATE TRIGGER assign_post_version BEFORE INSERT OR UPDATE ON cms.posts
FOR EACH ROW EXECUTE FUNCTION cms.assign_post_version();

DROP FUNCTION cms.lock_writable_post_type(text);

CREATE FUNCTION cms.resolve_post_write_target(
    requested_type text, status_slug text, categories uuid[], existing_type uuid DEFAULT NULL
) RETURNS TABLE (type_id uuid, status_id uuid)
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    target cms.post_types;
BEGIN
    -- Catalog changes and post writes lock types before posts, in the same order.
    PERFORM post_type.id FROM cms.post_types AS post_type
    WHERE post_type.id = existing_type OR post_type.type_name = requested_type
    ORDER BY post_type.id FOR NO KEY UPDATE;

    SELECT * INTO target FROM cms.post_types
    WHERE type_name = requested_type AND NOT disabled FOR NO KEY UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Тип поста "%" отключён или отсутствует.', requested_type
            USING ERRCODE = '23514', CONSTRAINT = 'cms_writable_post_type';
    END IF;

    IF target.enabled_features ? 'Single' AND target.id IS DISTINCT FROM existing_type
       AND EXISTS (SELECT FROM cms.posts WHERE post_type_id = target.id) THEN
        RAISE EXCEPTION 'Тип поста "%" допускает только одну запись.', requested_type
            USING ERRCODE = '23514', CONSTRAINT = 'cms_single_post_type';
    END IF;

    IF NULLIF(status_slug, '') IS NOT NULL THEN
        IF target.enabled_features ? 'Status' THEN
            SELECT status.id INTO status_id FROM cms.post_statuses AS status
            WHERE status.post_type_id = target.id AND status.slug = status_slug;
        END IF;
        IF status_id IS NULL THEN
            RAISE EXCEPTION 'Статус "%" недопустим для типа "%".', status_slug, requested_type
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_status';
        END IF;
    END IF;

    IF cardinality(categories) > 0 AND NOT (target.enabled_features ? 'Category') THEN
        RAISE EXCEPTION 'Категории отключены для типа "%".', requested_type
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_categories';
    END IF;

    type_id := target.id;
    RETURN NEXT;
END;
$$;

CREATE OR REPLACE FUNCTION cms.write_post_scalar_columns(target_post uuid, meta_values jsonb, replace_values boolean)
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

    IF EXISTS (
        SELECT FROM jsonb_to_recordset(meta_values) AS requested(meta_field_id uuid, type integer)
        JOIN cms.post_type_field_storage AS catalog ON catalog.field_id = requested.meta_field_id
        JOIN cms.meta_fields AS field ON field.id = catalog.field_id
        WHERE requested.type NOT IN (0, field.type)
          AND (requested.type, field.type) NOT IN ((9, 11), (9, 15), (11, 15), (18, 28))
    ) THEN
        RAISE EXCEPTION 'The scalar field type has changed'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    SELECT jsonb_object_agg(catalog.column_name,
        CASE field.type
            WHEN 11 THEN coalesce(NULLIF(requested.value->'long', 'null'::jsonb), requested.value->'int')
            WHEN 15 THEN coalesce(NULLIF(requested.value->'decimal', 'null'::jsonb),
                                  NULLIF(requested.value->'long', 'null'::jsonb), requested.value->'int')
            WHEN 28 THEN coalesce(NULLIF(requested.value->'string_text', 'null'::jsonb), requested.value->'string_short')
            ELSE requested.value->cms.scalar_eav_column(field.type)::text
        END),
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

CREATE OR REPLACE FUNCTION cms.create_post(
    post_id uuid, type_name text, author_id uuid, post_title text, post_slug text, post_tags text[],
    status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid;
    resolved_status uuid;
    value cms.post_field_value;
BEGIN
    SELECT target.type_id, target.status_id INTO type_id, resolved_status
    FROM cms.resolve_post_write_target(type_name, status_slug, categories) AS target;

    INSERT INTO cms.posts (id, post_type_id, user_id, title, slug, tags, status_id, content, excerpt, lang_code)
    VALUES (
        post_id, type_id, author_id, post_title, post_slug, post_tags,
        resolved_status,
        post_content, post_excerpt, post_lang_code
    );

    INSERT INTO cms.post_post_categories_entity (post_id, post_category_id)
    SELECT create_post.post_id, category_id FROM unnest(categories) AS category(category_id);

    PERFORM cms.write_post_scalar_columns(create_post.post_id, meta_values, true);
    FOR value IN
        SELECT requested.* FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) AS requested
        WHERE NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = requested.meta_field_id)
    LOOP
        value.post_id := create_post.post_id;
        PERFORM cms.write_post_field_value(value, true);
    END LOOP;

    RETURN post_id;
END;
$$;

DROP FUNCTION cms.update_post(uuid, xid, text, text, text, text[], text, text, text, text, uuid[], jsonb);

CREATE FUNCTION cms.update_post(
    target_post uuid, expected_version bigint, type_name text, post_title text, post_slug text, post_tags text[],
    status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb
) RETURNS bigint
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid;
    resolved_status uuid;
    previous_type_id uuid;
    updated_at timestamptz := statement_timestamp();
    value cms.post_field_value;
    saved_version bigint;
BEGIN
    SELECT post.post_type_id INTO previous_type_id
    FROM cms.posts AS post WHERE post.id = target_post AND post.version = expected_version;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Версия поста изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_version';
    END IF;

    SELECT target.type_id, target.status_id INTO type_id, resolved_status
    FROM cms.resolve_post_write_target(type_name, status_slug, categories, previous_type_id) AS target;

    IF previous_type_id <> type_id AND EXISTS (
        SELECT FROM cms.post_types WHERE id = previous_type_id AND enabled_features ? 'Single'
    ) THEN
        RAISE EXCEPTION 'Нельзя сменить тип единственной записи.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_single_post_type';
    END IF;

    UPDATE cms.posts AS post
    SET post_type_id = type_id, title = post_title, slug = post_slug, tags = post_tags,
        status_id = resolved_status,
        content = post_content, excerpt = post_excerpt, lang_code = post_lang_code, modified_at = updated_at
    WHERE post.id = target_post AND post.version = expected_version
    RETURNING post.version INTO saved_version;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Версия поста изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_version';
    END IF;

    DELETE FROM cms.post_post_categories_entity AS category
    WHERE category.post_id = target_post AND category.post_category_id <> ALL(categories);

    INSERT INTO cms.post_post_categories_entity (post_id, post_category_id)
    SELECT target_post, category_id FROM unnest(categories) AS requested(category_id)
    ON CONFLICT (post_id, post_category_id) DO NOTHING;

    IF meta_values IS NOT NULL OR previous_type_id <> type_id THEN
        PERFORM cms.write_post_scalar_columns(target_post, meta_values, true);
    END IF;

    IF meta_values IS NULL THEN RETURN saved_version; END IF;

    IF previous_type_id <> type_id AND EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(meta_field_id uuid)
        LEFT JOIN cms.meta_fields AS field ON field.id = requested.meta_field_id
        WHERE field.post_type_id IS DISTINCT FROM type_id
    ) THEN
        RAISE EXCEPTION 'При смене типа все метаполя должны принадлежать новому типу.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    PERFORM cms.clear_post_collections(target_post, ARRAY(
        SELECT requested.id FROM jsonb_to_recordset(meta_values) AS requested(id uuid)
        WHERE requested.id IS NOT NULL
    ));

    IF EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(id uuid, meta_field_id uuid)
        WHERE NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = requested.meta_field_id)
        GROUP BY requested.id HAVING count(*) > 1
    ) THEN
        RAISE EXCEPTION 'A post field value was specified more than once.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    FOR value IN
        SELECT requested.* FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) AS requested
        WHERE NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = requested.meta_field_id)
    LOOP
        value.post_id := target_post;
        value.created_at := updated_at;
        PERFORM cms.write_post_field_value(value, false);
    END LOOP;

    RETURN saved_version;
END;
$$;

CREATE OR REPLACE FUNCTION cms.upsert_generated_post_meta_values(meta_values jsonb) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    written_count integer := 0;
    value cms.post_field_value;
    stored_id uuid;
    stored_index integer;
    locked_types uuid[];
BEGIN
    locked_types := ARRAY(
        SELECT post_type.id FROM cms.post_types AS post_type
        WHERE post_type.id IN (
            SELECT post.post_type_id FROM cms.posts AS post
            JOIN jsonb_to_recordset(meta_values) AS requested(post_id uuid) ON requested.post_id = post.id
        )
        ORDER BY post_type.id FOR SHARE
    );

    PERFORM post.id FROM cms.posts AS post
    WHERE post.id IN (SELECT requested.post_id FROM jsonb_to_recordset(meta_values) AS requested(post_id uuid))
    ORDER BY post.id FOR NO KEY UPDATE;

    IF EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(post_id uuid, meta_field_id uuid)
        LEFT JOIN cms.posts AS post ON post.id = requested.post_id
        LEFT JOIN cms.meta_fields AS field ON field.id = requested.meta_field_id AND field.post_type_id = post.post_type_id
        WHERE field.id IS NULL
    ) THEN
        RAISE EXCEPTION 'Пост или его метаполе не найдено.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_generated_post_meta_owner';
    END IF;

    IF EXISTS (
        SELECT FROM jsonb_to_recordset(meta_values) AS requested(post_id uuid)
        JOIN cms.posts AS post ON post.id = requested.post_id
        JOIN cms.post_types AS post_type ON post_type.id = post.post_type_id
        WHERE post_type.disabled OR NOT (post_type.id = ANY(locked_types))
    ) THEN
        RAISE EXCEPTION 'Тип поста отключён или изменился.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_writable_post_type';
    END IF;

    FOR value IN SELECT * FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) LOOP
        IF EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = value.meta_field_id) THEN
            PERFORM cms.write_post_scalar_columns(value.post_id, jsonb_build_array(to_jsonb(value)), false);
            written_count := written_count + 1;
            CONTINUE;
        END IF;

        SELECT existing.id, existing."index" INTO stored_id, stored_index
        FROM cms.read_post_collections(ARRAY[value.post_id], ARRAY[value.meta_field_id]) AS existing
        WHERE existing.post_id = value.post_id AND existing.meta_field_id = value.meta_field_id
        ORDER BY existing."index", existing.id LIMIT 1;

        value.id := coalesce(stored_id, value.id);
        value."index" := coalesce(stored_index, 0);
        value.modified_at := statement_timestamp();
        PERFORM cms.write_post_field_value(value, false);
        written_count := written_count + 1;
    END LOOP;
    UPDATE cms.posts AS post SET modified_at = statement_timestamp()
    WHERE post.id IN (SELECT requested.post_id FROM jsonb_to_recordset(meta_values) AS requested(post_id uuid));

    RETURN written_count;
END;
$$;

DROP FUNCTION cms.delete_posts(uuid[], xid);

CREATE FUNCTION cms.delete_posts(post_ids uuid[], expected_versions bigint[]) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    deleted_count integer;
BEGIN
    PERFORM post_type.id FROM cms.post_types AS post_type
    WHERE post_type.id IN (SELECT post_type_id FROM cms.posts WHERE id = ANY(post_ids))
    ORDER BY post_type.id FOR SHARE;

    PERFORM post.id FROM cms.posts AS post WHERE post.id = ANY(post_ids) ORDER BY post.id FOR UPDATE;
    IF cardinality(post_ids) IS DISTINCT FROM cardinality(expected_versions) OR EXISTS (
        SELECT FROM unnest(post_ids, expected_versions) AS requested(id, version)
        LEFT JOIN cms.posts AS post ON post.id = requested.id
        WHERE post.version IS NULL OR post.version IS DISTINCT FROM requested.version
    ) THEN
        RAISE EXCEPTION 'Версия поста изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_delete_post_version';
    END IF;

    IF EXISTS (
        SELECT FROM cms.posts AS post JOIN cms.post_types AS post_type ON post_type.id = post.post_type_id
        WHERE post.id = ANY(post_ids) AND post_type.enabled_features ? 'Single'
    ) THEN
        RAISE EXCEPTION 'Удаление единственной записи запрещено.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_single_post_delete';
    END IF;

    DELETE FROM cms.posts AS post
    USING unnest(post_ids, expected_versions) AS requested(id, version)
    WHERE post.id = requested.id AND post.version = requested.version;

    GET DIAGNOSTICS deleted_count = ROW_COUNT;
    IF deleted_count <> coalesce(cardinality(post_ids), 0) THEN
        RAISE EXCEPTION 'Версия поста изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_delete_post_version';
    END IF;
    RETURN deleted_count;
END;
$$;

DROP FUNCTION cms.delete_post_type_definitions(uuid[]);

CREATE FUNCTION cms.delete_post_type_definitions(target_types uuid[], expected_versions xid[]) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    deleted integer;
BEGIN
    PERFORM id FROM cms.post_types WHERE id = ANY(target_types) ORDER BY id FOR UPDATE;

    IF cardinality(target_types) IS DISTINCT FROM cardinality(expected_versions) OR EXISTS (
        SELECT FROM unnest(target_types, expected_versions) AS requested(id, version)
        LEFT JOIN cms.post_types AS post_type ON post_type.id = requested.id
        WHERE post_type.xmin IS NULL OR post_type.xmin IS DISTINCT FROM requested.version
    ) THEN
        RAISE EXCEPTION 'The post type definition has changed'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_edit_version';
    END IF;

    IF EXISTS (SELECT FROM cms.post_types WHERE id = ANY(target_types) AND type_name IN ('post', 'block', 'page')) THEN
        RAISE EXCEPTION 'Встроенный тип поста нельзя удалить.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_internal_post_type';
    END IF;

    DELETE FROM cms.post_types AS post_type
    USING unnest(target_types, expected_versions) AS requested(id, version)
    WHERE post_type.id = requested.id AND post_type.xmin = requested.version;

    GET DIAGNOSTICS deleted = ROW_COUNT;
    IF deleted <> coalesce(cardinality(target_types), 0) THEN
        RAISE EXCEPTION 'The post type definition has changed'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_edit_version';
    END IF;
    RETURN deleted;
END;
$$;
