CREATE OR REPLACE FUNCTION cms.context_user_id(actor jsonb) RETURNS uuid
LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT CASE WHEN jsonb_typeof(actor) = 'object'
        AND jsonb_typeof(actor->'roles') = 'array'
        AND NOT jsonb_path_exists(actor, '$.roles[*] ? (@.type() != "string")')
        AND jsonb_typeof(actor->'user_id') = 'string'
        AND (actor->>'user_id') ~ '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
        THEN nullif((actor->>'user_id')::uuid, '00000000-0000-0000-0000-000000000000'::uuid) END
$$;

CREATE OR REPLACE FUNCTION cms.context_is_admin(actor jsonb) RETURNS boolean
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT coalesce((actor->'roles') ? 'Admin', false)
        AND EXISTS (SELECT FROM core.users AS account WHERE account.id = cms.context_user_id(actor))
$$;

CREATE OR REPLACE FUNCTION cms.require_admin(actor jsonb) RETURNS void
LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF NOT cms.context_is_admin(actor) THEN
        RAISE EXCEPTION 'CMS administrator required' USING ERRCODE = '42501', CONSTRAINT = 'cms_access';
    END IF;
END;
$$;

CREATE FUNCTION cms.require_user(actor jsonb) RETURNS uuid
LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    user_id uuid := cms.context_user_id(actor);
BEGIN
    IF NOT EXISTS (SELECT FROM core.users AS account WHERE account.id = user_id) THEN
        RAISE EXCEPTION 'CMS authentication required' USING ERRCODE = '42501', CONSTRAINT = 'cms_access';
    END IF;
    RETURN user_id;
END;
$$;


DROP FUNCTION cms.create_post(uuid, text, uuid, text, text, text[], text, text, text, text, uuid[], jsonb);

DROP FUNCTION cms.update_post(uuid, bigint, text, text, text, text[], text, text, text, text, uuid[], jsonb);

DROP FUNCTION cms.delete_posts(uuid[], bigint[]);

DROP FUNCTION cms.upsert_generated_post_meta_values(jsonb);

DROP FUNCTION cms.save_post_category(uuid, boolean, text, text, text[], uuid, uuid, uuid, boolean, jsonb);

DROP FUNCTION cms.delete_post_categories(uuid[]);

DROP FUNCTION cms.rebuild_post_category_paths(uuid, uuid);

DROP FUNCTION cms.save_post_type_definition(uuid, xid, jsonb, boolean);

DROP FUNCTION cms.delete_post_type_definitions(uuid[], xid[]);

DROP FUNCTION cms.update_post_type_presentation(uuid, text, jsonb, jsonb);

DROP FUNCTION cms.save_post_category_type(uuid, boolean, text, text, text[], jsonb);

DROP FUNCTION cms.delete_post_category_types(uuid[]);

DROP FUNCTION cms.save_nav_menu(uuid, boolean, text, text, boolean, text[], jsonb, text, text, text[], boolean);

DROP FUNCTION cms.delete_nav_menus(uuid[]);

DROP FUNCTION cms.write_meta_sequence(uuid, text, bigint);

DROP FUNCTION cms.read_post_types();

DROP FUNCTION cms.read_post_type_definitions(uuid, text);

DROP FUNCTION cms.read_post(uuid, text, text, boolean, boolean);

DROP FUNCTION cms.read_post_form(uuid);

DROP FUNCTION cms.list_posts(jsonb);

DROP FUNCTION cms.read_post_grid(jsonb);

DROP FUNCTION cms.post_slug_occupied(text, text, uuid);

DROP FUNCTION cms.count_posts_by_type(uuid);

DROP FUNCTION cms.read_nav_menus(uuid[], text);

DROP FUNCTION cms.read_active_nav_menus(uuid[]);

DROP FUNCTION cms.read_post_categories(uuid[], text, text, text, text);

DROP FUNCTION cms.read_post_category_detail(uuid);

DROP FUNCTION cms.read_post_category_types(uuid[], text, text);

DROP FUNCTION cms.read_post_category_type_fields(uuid);

DROP FUNCTION cms.read_posts_for_query(text, uuid[], boolean);

DROP FUNCTION cms.read_post_back_references(uuid, uuid[]);

DROP FUNCTION cms.post_or_category_value_occupied(boolean, uuid, integer, jsonb, uuid);

DROP FUNCTION cms.count_posts(text);

DROP FUNCTION cms.count_post_categories(text);

DROP FUNCTION cms.count_post_type_fields();

DROP FUNCTION cms.count_post_values();

DROP FUNCTION cms.read_metadata_for_query(text);

CREATE FUNCTION cms.create_post(
    actor jsonb, post_id uuid, type_name text, post_title text, post_slug text, post_tags text[],
    status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb
) RETURNS uuid
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    author_id uuid := cms.require_user(actor);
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

CREATE FUNCTION cms.update_post(
    actor jsonb, target_post uuid, expected_version bigint, type_name text, post_title text, post_slug text, post_tags text[],
    status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb
) RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid;
    resolved_status uuid;
    previous_type_id uuid;
    updated_at timestamptz := statement_timestamp();
    value cms.post_field_value;
    saved_version bigint;
BEGIN
    PERFORM cms.require_user(actor);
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

CREATE FUNCTION cms.delete_posts(actor jsonb, post_ids uuid[], expected_versions bigint[]) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    deleted_count integer;
BEGIN
    PERFORM cms.require_user(actor);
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

CREATE FUNCTION cms.upsert_generated_post_meta_values(actor jsonb, meta_values jsonb) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    written_count integer := 0;
    value cms.post_field_value;
    stored_id uuid;
    stored_index integer;
    locked_types uuid[];
BEGIN
    PERFORM cms.require_user(actor);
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

CREATE FUNCTION cms.save_post_category(
    actor jsonb, category_id uuid, creating boolean, category_title text, category_slug text, category_tags text[],
    category_type uuid, post_type uuid, parent_category uuid, category_disabled boolean, meta_values jsonb
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    updated_at timestamptz := statement_timestamp();
    written_count integer;
BEGIN
    PERFORM cms.require_user(actor);
    IF creating THEN
        INSERT INTO cms.post_categories (
            id, title, slug, tags, post_category_type_id, post_type_id, parent_id, disabled,
            path, slug_path, root_id, path_ids, levels_count
        )
        VALUES (
            category_id, category_title, category_slug, category_tags, category_type, post_type, parent_category,
            category_disabled, '', '', category_id, ARRAY[category_id], 1
        );
    ELSE
        UPDATE cms.post_categories SET
            title = category_title, slug = category_slug, tags = category_tags, post_category_type_id = category_type,
            post_type_id = post_type, parent_id = parent_category, disabled = category_disabled, modified_at = updated_at
        WHERE id = category_id;
        IF NOT FOUND THEN RETURN NULL; END IF;
    END IF;

    IF meta_values IS NULL THEN RETURN category_id; END IF;

    DELETE FROM cms.post_category_meta_values AS stored
    WHERE stored.post_category_id = category_id AND NOT EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS value(id uuid) WHERE value.id = stored.id
    );

    INSERT INTO cms.post_category_meta_values AS stored (
        id, post_category_id, meta_field_id, type, "index", "bool", "int", "long", "float", "decimal", date_time,
        string_short, string_text, variant_id, variants_ids, model_id, created_at
    )
    SELECT value.id, category_id, value.meta_field_id, value.type, value."index",
        value."bool", value."int", value."long", value."float", value."decimal", value.date_time,
        CASE WHEN NOT creating AND value.type = 30 THEN left(selected_variant.key, 256) ELSE value.string_short END,
        value.string_text, value.variant_id, value.variants_ids, value.model_id, updated_at
    FROM jsonb_to_recordset(meta_values) AS value(
        id uuid, meta_field_id uuid, type integer, "index" integer, "bool" boolean, "int" integer, "long" bigint,
        "float" double precision, "decimal" numeric, date_time timestamp without time zone, string_short text,
        string_text text, variant_id uuid, variants_ids uuid[], model_id uuid
    )
    LEFT JOIN LATERAL (
        SELECT variant->>'Key' AS key
        FROM public.meta_fields AS field
        CROSS JOIN LATERAL jsonb_array_elements(field.variants) AS variant
        WHERE value.type = 30 AND field.id = value.meta_field_id AND field.type = 30
          AND (variant->>'Id')::uuid = value.variant_id
        LIMIT 1
    ) AS selected_variant ON NOT creating
    ON CONFLICT (id) DO UPDATE SET
        type = EXCLUDED.type, "index" = EXCLUDED."index", "bool" = EXCLUDED."bool", "int" = EXCLUDED."int",
        "long" = EXCLUDED."long", "float" = EXCLUDED."float", "decimal" = EXCLUDED."decimal",
        date_time = EXCLUDED.date_time, string_short = EXCLUDED.string_short, string_text = EXCLUDED.string_text,
        variant_id = EXCLUDED.variant_id, variants_ids = EXCLUDED.variants_ids, model_id = EXCLUDED.model_id,
        modified_at = updated_at
    WHERE NOT creating AND stored.post_category_id = category_id;

    GET DIAGNOSTICS written_count = ROW_COUNT;
    IF written_count <> jsonb_array_length(meta_values) THEN
        RAISE EXCEPTION 'Значение метаполя уже используется.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_category_meta_owner';
    END IF;
    RETURN category_id;
END;
$$;

CREATE FUNCTION cms.delete_post_categories(actor jsonb, category_ids uuid[]) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    removed integer;
BEGIN
    PERFORM cms.require_user(actor);
    DELETE FROM cms.post_categories WHERE id = ANY(category_ids);
    GET DIAGNOSTICS removed = ROW_COUNT;
    RETURN removed;
END;
$$;

CREATE FUNCTION cms.rebuild_post_category_paths(actor jsonb, category_type_id uuid, category_id uuid)
RETURNS integer LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    changed integer;
BEGIN
    PERFORM cms.require_user(actor);
    PERFORM pg_advisory_xact_lock(hashtext('cms.post_categories.hierarchy'));
    WITH RECURSIVE tree(id, path_ids, slug_path) AS (
        SELECT c.id, ARRAY[c.id], '/' || c.slug
        FROM cms.post_categories AS c WHERE c.parent_id IS NULL
        UNION ALL
        SELECT child.id, parent.path_ids || child.id, parent.slug_path || '/' || child.slug
        FROM tree AS parent JOIN cms.post_categories AS child ON child.parent_id = parent.id
        WHERE child.id <> ALL(parent.path_ids)
    )
    UPDATE cms.post_categories AS c
    SET path_ids = tree.path_ids, slug_path = tree.slug_path, root_id = tree.path_ids[1],
        path = '/' || array_to_string(tree.path_ids, '/'), levels_count = cardinality(tree.path_ids)
    FROM tree WHERE c.id = tree.id
        AND (category_type_id IS NULL OR c.post_category_type_id = category_type_id)
        AND (category_id IS NULL OR category_id = ANY(tree.path_ids))
        AND (c.path_ids, c.slug_path, c.root_id, c.path, c.levels_count) IS DISTINCT FROM
            (tree.path_ids, tree.slug_path, tree.path_ids[1], '/' || array_to_string(tree.path_ids, '/'), cardinality(tree.path_ids));
    GET DIAGNOSTICS changed = ROW_COUNT;
    RETURN changed;
END;
$$;

CREATE FUNCTION cms.save_post_type_definition(actor jsonb, target_type uuid, expected_version xid, definition jsonb, create_type boolean)
RETURNS uuid
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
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
    PERFORM cms.require_admin(actor);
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

CREATE FUNCTION cms.delete_post_type_definitions(actor jsonb, target_types uuid[], expected_versions xid[]) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    deleted integer;
BEGIN
    PERFORM cms.require_admin(actor);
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

CREATE FUNCTION cms.update_post_type_presentation(actor jsonb, type_id uuid, template text, grid jsonb, form jsonb)
RETURNS boolean LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM cms.require_admin(actor);
    UPDATE cms.post_types AS t
    SET options = nullif((CASE WHEN jsonb_typeof(t.options) = 'object' THEN t.options ELSE '{}'::jsonb END - 'form') ||
            CASE WHEN form IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('form', form) END, '{}'::jsonb),
        modified_at = statement_timestamp()
    WHERE t.id = type_id;
    IF NOT FOUND THEN RETURN false; END IF;

    INSERT INTO cms.post_type_presentations (post_type_id, list_view_template_source_uri, grid_settings)
    VALUES (type_id, template, grid)
    ON CONFLICT (post_type_id) DO UPDATE
    SET list_view_template_source_uri = EXCLUDED.list_view_template_source_uri, grid_settings = EXCLUDED.grid_settings;
    RETURN true;
END;
$$;

CREATE FUNCTION cms.save_post_category_type(actor jsonb, type_id uuid, creating boolean, title text, type_key text,
    tags text[], fields jsonb)
RETURNS uuid LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field record;
    previous_type integer;
    change_time timestamptz := statement_timestamp();
BEGIN
    PERFORM cms.require_admin(actor);
    IF creating THEN
        INSERT INTO cms.post_category_types (id, title, type_name, tags) VALUES (type_id, title, type_key, tags);
    ELSE
        UPDATE cms.post_category_types AS t SET title = save_post_category_type.title, type_name = type_key,
            tags = save_post_category_type.tags, modified_at = change_time WHERE t.id = type_id;
        IF NOT FOUND THEN RETURN NULL; END IF;
    END IF;

    DELETE FROM public.meta_fields AS f WHERE f.post_category_type_id = type_id AND NOT EXISTS (
        SELECT 1 FROM jsonb_to_recordset(fields) AS requested(id uuid) WHERE requested.id = f.id
    );

    FOR field IN SELECT * FROM jsonb_to_recordset(fields) AS f(
        id uuid, key text, title text, description text, type integer, tags text[], "order" integer,
        model_name text, min_value numeric, max_value numeric, hidden boolean, disabled boolean,
        is_nullable boolean, is_multiple boolean, variants jsonb, "default" jsonb, options jsonb
    ) LOOP
        SELECT f.type INTO previous_type FROM public.meta_fields AS f
        WHERE f.id = field.id AND f.post_category_type_id = type_id;
        IF FOUND AND previous_type <> field.type THEN
            WITH converted AS (
                SELECT v.id, cms.convert_category_meta_value(CASE previous_type
                    WHEN 18 THEN v.string_short WHEN 28 THEN v.string_text
                    WHEN 3 THEN CASE v."bool" WHEN true THEN 'True' WHEN false THEN 'False' END
                    WHEN 9 THEN v."int"::text WHEN 11 THEN v."long"::text WHEN 13 THEN v."float"::text
                    WHEN 15 THEN v."decimal"::text WHEN 16 THEN to_char(v.date_time, 'YYYY-MM-DD"T"HH24:MI:SS.US')
                    END, field.type) #>> '{}' AS value
                FROM cms.post_category_meta_values AS v WHERE v.meta_field_id = field.id
            )
            UPDATE cms.post_category_meta_values AS v SET type = field.type, modified_at = change_time,
                string_short = CASE WHEN field.type = 18 THEN converted.value END,
                string_text = CASE WHEN field.type = 28 THEN converted.value END,
                "bool" = CASE WHEN field.type = 3 THEN converted.value::boolean END,
                "int" = CASE WHEN field.type = 9 THEN converted.value::integer END,
                "long" = CASE WHEN field.type = 11 THEN converted.value::bigint END,
                "float" = CASE WHEN field.type = 13 THEN converted.value::double precision END,
                "decimal" = CASE WHEN field.type = 15 THEN converted.value::numeric END,
                date_time = CASE WHEN field.type = 16 THEN converted.value::timestamp END,
                variant_id = NULL, variants_ids = '{}', model_id = NULL
            FROM converted WHERE v.id = converted.id;
        END IF;

        INSERT INTO public.meta_fields AS stored (
            id, post_category_type_id, key, title, description, type, tags, "order", model_name,
            min_value, max_value, hidden, disabled, is_nullable, is_multiple, variants, "default", options, created_at
        ) VALUES (
            field.id, type_id, field.key, field.title, field.description, field.type, field.tags, field."order",
            field.model_name, field.min_value, field.max_value, field.hidden, field.disabled, field.is_nullable,
            field.is_multiple, field.variants, field."default", field.options, change_time
        )
        ON CONFLICT (id) DO UPDATE SET key = EXCLUDED.key, title = EXCLUDED.title,
            description = EXCLUDED.description, type = EXCLUDED.type, tags = EXCLUDED.tags, "order" = EXCLUDED."order",
            model_name = EXCLUDED.model_name, min_value = EXCLUDED.min_value, max_value = EXCLUDED.max_value,
            hidden = EXCLUDED.hidden, disabled = EXCLUDED.disabled, is_nullable = EXCLUDED.is_nullable,
            is_multiple = EXCLUDED.is_multiple, variants = EXCLUDED.variants, "default" = EXCLUDED."default",
            options = EXCLUDED.options, modified_at = change_time
        WHERE NOT creating AND stored.post_category_type_id = type_id;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Metadata field belongs to another definition'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_category_type_field_owner';
        END IF;
    END LOOP;
    RETURN type_id;
END;
$$;

CREATE FUNCTION cms.delete_post_category_types(actor jsonb, type_ids uuid[])
RETURNS integer LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    removed integer;
BEGIN
    PERFORM cms.require_admin(actor);
    DELETE FROM cms.post_category_types WHERE id = ANY(type_ids);
    GET DIAGNOSTICS removed = ROW_COUNT;
    RETURN removed;
END;
$$;

CREATE FUNCTION cms.save_nav_menu(
    actor jsonb, menu_id uuid, creating boolean, menu_title text, menu_slug text, menu_disabled boolean, menu_tags text[],
    item_list jsonb, menu_class text, menu_style text, menu_roles text[], invert_roles boolean
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM cms.require_admin(actor);
    IF creating THEN
        INSERT INTO cms.nav_menus (id, title, slug, disabled, tags, menu_items, class, style, roles, roles_inverse)
        VALUES (menu_id, menu_title, menu_slug, menu_disabled, menu_tags, item_list, menu_class, menu_style, menu_roles, invert_roles);
    ELSE
        UPDATE cms.nav_menus
        SET title = menu_title, slug = menu_slug, disabled = menu_disabled, tags = menu_tags, menu_items = item_list,
            class = menu_class, style = menu_style, roles = menu_roles, roles_inverse = invert_roles, modified_at = statement_timestamp()
        WHERE id = menu_id;
        IF NOT FOUND THEN RETURN NULL; END IF;
    END IF;
    RETURN menu_id;
END;
$$;

CREATE FUNCTION cms.delete_nav_menus(actor jsonb, menu_ids uuid[]) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    removed integer;
BEGIN
    PERFORM cms.require_admin(actor);
    DELETE FROM cms.nav_menus WHERE id = ANY(menu_ids);
    GET DIAGNOSTICS removed = ROW_COUNT;
    RETURN removed;
END;
$$;

CREATE FUNCTION cms.write_meta_sequence(actor jsonb, target_field uuid, target_scope text, requested_value bigint)
RETURNS bigint
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    stored_value bigint;
BEGIN
    PERFORM cms.require_user(actor);
    IF EXISTS (SELECT FROM cms.meta_fields WHERE id = target_field) THEN
        INSERT INTO cms.meta_sequences AS sequence (id, meta_field_id, scope_key, last_value)
        VALUES (gen_random_uuid(), target_field, target_scope, coalesce(requested_value, 1))
        ON CONFLICT (meta_field_id, scope_key) DO UPDATE
        SET last_value = coalesce(requested_value, sequence.last_value + 1), modified_at = statement_timestamp()
        RETURNING last_value INTO stored_value;
    ELSE
        INSERT INTO public.meta_sequences AS sequence (id, meta_field_id, scope_key, last_value)
        VALUES (gen_random_uuid(), target_field, target_scope, coalesce(requested_value, 1))
        ON CONFLICT (meta_field_id, scope_key) DO UPDATE
        SET last_value = coalesce(requested_value, sequence.last_value + 1), modified_at = statement_timestamp()
        RETURNING last_value INTO stored_value;
    END IF;
    RETURN stored_value;
END;
$$;

CREATE FUNCTION cms.read_post_types(actor jsonb)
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

CREATE FUNCTION cms.read_post_type_definitions(actor jsonb, target_type uuid, target_name text)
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

CREATE FUNCTION cms.read_post(
    actor jsonb, post_id uuid DEFAULT NULL, type_name text DEFAULT NULL, slug text DEFAULT NULL,
    include_detail boolean DEFAULT true, public_only boolean DEFAULT false)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT cms.read_post_rows(ARRAY(
        SELECT post.id
        FROM cms.posts AS post JOIN cms.post_types AS definition ON definition.id = post.post_type_id
        WHERE (post_id IS NULL OR post.id = post_id)
          AND (read_post.type_name IS NULL OR definition.type_name = read_post.type_name)
          AND (read_post.slug IS NULL OR lower(post.slug) = lower(read_post.slug))
          AND cms.post_is_visible(post, definition, public_only)
        ORDER BY post.created_at, post.id
        LIMIT 1
    ), include_detail, include_detail, NULL)->0
$$;

CREATE FUNCTION cms.read_post_form(actor jsonb, post_id uuid)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT (cms.read_post_rows(ARRAY[post.id], true, true, NULL, true)->0)
        || jsonb_build_object('type_definition', definition)
    FROM cms.posts AS post
    CROSS JOIN LATERAL cms.read_post_type_definitions(actor, post.post_type_id, NULL) AS definition
    WHERE post.id = post_id
$$;

CREATE FUNCTION cms.list_posts(actor jsonb, query jsonb DEFAULT '{}')
RETURNS jsonb LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    requested_type text := query->>'type';
    type_id uuid;
    sort text := query->>'sort';
    descending boolean := coalesce(left(sort, 1) = '-', false);
    sort_key text := ltrim(sort, '-');
    sort_expression text;
    extension_table name;
    extension_column name;
    joins text := '';
    filter record;
    created_limit timestamptz;
    created_limits timestamptz[] := '{}';
    conditions text := '';
    column_filters jsonb := coalesce(nullif(query->'filters', 'null'), '[]');
    include_total boolean := coalesce((query->>'include_total_count')::boolean, true);
    page_offset integer := greatest((query->>'skip')::integer, 0);
    page_size integer := (query->>'take')::integer;
    ids uuid[];
    total integer;
BEGIN
    SELECT definition.id INTO type_id FROM cms.post_types AS definition WHERE definition.type_name = requested_type;

    IF left(sort_key, 5) = 'meta.' THEN
        SELECT storage.table_name, physical.column_name INTO extension_table, extension_column
        FROM cms.post_type_storage AS storage
        JOIN cms.post_type_field_storage AS physical USING (post_type_id)
        JOIN cms.meta_fields AS definition ON definition.id = physical.field_id
        WHERE storage.post_type_id = type_id AND definition.key = substr(sort_key, 6);
        IF FOUND THEN
            joins := format(' LEFT JOIN cms.%I AS extension ON extension.post_id = post.id ', extension_table);
            sort_expression := format('extension.%I', extension_column);
        END IF;
    ELSE
        sort_expression := CASE lower(sort_key)
            WHEN 'id' THEN 'post.id'
            WHEN 'createdat' THEN 'post.created_at'
            WHEN 'modifiedat' THEN 'post.modified_at'
            WHEN 'slug' THEN 'post.slug'
            WHEN 'title' THEN 'post.title'
            WHEN 'tags' THEN 'post.tags'
            WHEN 'author' THEN 'author.user_name'
            WHEN 'status' THEN 'status.slug'
            WHEN 'categories' THEN '(SELECT category.slug FROM cms.post_post_categories_entity AS link
                JOIN cms.post_categories AS category ON category.id = link.post_category_id
                WHERE link.post_id = post.id ORDER BY category.id LIMIT 1)'
        END;
    END IF;

    FOR filter IN
        SELECT item.ordinal, item.value->>'key' AS key, item.value->>'op' AS op, item.value->>'value' AS raw
        FROM jsonb_array_elements(column_filters) WITH ORDINALITY AS item(value, ordinal)
    LOOP
        IF nullif(filter.key, '') IS NULL OR nullif(filter.op, '') IS NULL THEN
            CONTINUE;
        END IF;

        IF filter.key IN ('title', 'author') AND filter.op = 'contains' AND filter.raw ~ '\S' THEN
            conditions := conditions || format(
                ' AND %s ILIKE ''%%'' || regexp_replace($1->''filters''->%s->>''value'', ''^\s+|\s+$'', '''', ''g'') || ''%%''',
                CASE filter.key WHEN 'title' THEN 'post.title' ELSE 'author.user_name' END, filter.ordinal - 1);
        ELSIF filter.key = 'created_at' AND filter.op IN ('gte', 'lte') THEN
            BEGIN
                created_limit := nullif(filter.raw, '')::timestamptz;
                IF created_limit IS NOT NULL THEN
                    created_limits := array_append(created_limits, created_limit);
                    conditions := conditions || format(' AND post.created_at %s $4[%s]',
                        CASE filter.op WHEN 'gte' THEN '>=' ELSE '<=' END, cardinality(created_limits));
                END IF;
            EXCEPTION WHEN data_exception THEN
                NULL;
            END;
        ELSIF filter.key = 'status' AND filter.op = 'in'
            AND jsonb_typeof(column_filters->(filter.ordinal::integer - 1)->'values') = 'array'
            AND jsonb_array_length(column_filters->(filter.ordinal::integer - 1)->'values') > 0 THEN
            conditions := conditions || format(
                ' AND status.slug IN (SELECT jsonb_array_elements_text($1->''filters''->%s->''values''))', filter.ordinal - 1);
        ELSIF filter.key NOT IN ('title', 'author', 'created_at', 'status', 'categories') THEN
            IF EXISTS (SELECT FROM cms.meta_fields AS definition
                WHERE definition.post_type_id = type_id AND definition.key = filter.key) THEN
                conditions := conditions || format(
                    ' AND post.id %s IN (SELECT matches.post_id
                        FROM cms.meta_fields AS field
                        CROSS JOIN LATERAL cms.read_post_filter_matches(field, $1->''filters''->%s->>''op'',
                            $1->''filters''->%s->>''value'', ARRAY(
                                SELECT jsonb_array_elements_text(nullif($1->''filters''->%s->''values'', ''null'')))) AS matches
                        WHERE field.post_type_id = $5 AND field.key = $1->''filters''->%s->>''key'')',
                    CASE filter.op WHEN 'empty' THEN 'NOT' ELSE '' END,
                    filter.ordinal - 1, filter.ordinal - 1, filter.ordinal - 1, filter.ordinal - 1);
            END IF;
        END IF;
    END LOOP;

    -- Count and page use the same filter and statement snapshot, even past the last row.
    -- Only the page (plus one lookahead ID) is transferred to the payload builder.
    EXECUTE format($sql$
        WITH eligible AS NOT MATERIALIZED (
            SELECT post.id, %s AS sort_value
            FROM cms.posts AS post
            JOIN cms.post_types AS definition ON definition.id = post.post_type_id
            JOIN core.users AS author ON author.id = post.user_id
            LEFT JOIN cms.post_statuses AS status ON status.id = post.status_id
            %s
            WHERE ($1->>'type' IS NULL OR definition.type_name = $1->>'type')
              AND ($1->>'ids' IS NULL OR post.id IN (SELECT jsonb_array_elements_text(nullif($1->'ids', 'null'))::uuid))
              AND ($1->>'search' IS NULL OR post.id::text ILIKE $1->>'search'
                   OR post.slug ILIKE '%%' || ($1->>'search') || '%%'
                   OR post.title ILIKE '%%' || ($1->>'search') || '%%')
              AND ($1->>'category_id' IS NULL OR EXISTS (
                  SELECT FROM cms.post_post_categories_entity AS link
                  JOIN cms.post_categories AS category ON category.id = link.post_category_id
                  WHERE link.post_id = post.id AND (
                      category.id = ($1->>'category_id')::uuid OR
                      (coalesce(($1->>'filter_include_descendants_categories')::boolean, false)
                       AND ($1->>'category_id')::uuid = ANY(category.path_ids))
                  )
              ))
              AND cms.post_is_visible(post, definition, ($1->>'public_only')::boolean)
              %s
        )
        SELECT ARRAY(SELECT id FROM eligible ORDER BY sort_value %s NULLS LAST, id OFFSET $2 LIMIT $3),
            %s
        $sql$, coalesce(sort_expression, 'post.created_at'), joins, conditions,
        CASE WHEN sort_expression IS NULL OR descending THEN 'DESC' ELSE 'ASC' END,
        CASE WHEN include_total THEN '(SELECT count(*)::int FROM eligible)' ELSE 'NULL::int' END)
    INTO ids, total USING query, page_offset, page_size::bigint + 1, created_limits, type_id;

    RETURN jsonb_build_object(
        'items', cms.read_post_rows(CASE WHEN page_size IS NULL THEN ids ELSE ids[1:page_size] END,
            coalesce((query->>'include_detail')::boolean, false),
            coalesce((query->>'include_detail')::boolean, false)
                OR coalesce((query->>'include_category')::boolean, false) OR query->>'category_id' IS NOT NULL,
            ARRAY(SELECT jsonb_array_elements_text(nullif(query->'meta_fields', 'null')))),
        'total', total, 'has_more', coalesce(cardinality(ids) > page_size, false)
    );
END;
$$;

CREATE FUNCTION cms.read_post_grid(actor jsonb, query jsonb)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT cms.list_posts(actor, query)
$$;

CREATE FUNCTION cms.post_slug_occupied(actor jsonb, type_name text, slug text, except_id uuid DEFAULT NULL)
RETURNS boolean LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT EXISTS (
        SELECT FROM cms.posts AS post JOIN cms.post_types AS definition ON definition.id = post.post_type_id
        WHERE definition.type_name = post_slug_occupied.type_name AND lower(post.slug) = lower(post_slug_occupied.slug)
          AND (except_id IS NULL OR post.id <> except_id)
    )
$$;

CREATE FUNCTION cms.count_posts_by_type(actor jsonb, type_id uuid)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.posts WHERE post_type_id = type_id
$$;

CREATE FUNCTION cms.read_nav_menus(actor jsonb, menu_ids uuid[], search_pattern text)
RETURNS TABLE (
    id uuid, created_at timestamptz, modified_at timestamptz, title varchar, slug varchar, disabled boolean,
    tags varchar[], menu_items jsonb, class varchar, style varchar, roles varchar[], roles_inverse boolean
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT menu.id, menu.created_at, menu.modified_at, menu.title, menu.slug, menu.disabled,
        menu.tags, menu.menu_items, menu.class, menu.style, menu.roles, menu.roles_inverse
    FROM cms.nav_menus AS menu
    WHERE (menu_ids IS NULL OR menu.id = ANY(menu_ids))
      AND (search_pattern IS NULL OR menu.slug ILIKE search_pattern OR menu.title ILIKE search_pattern)
$$;

CREATE FUNCTION cms.read_active_nav_menus(actor jsonb, menu_ids uuid[])
RETURNS TABLE (
    id uuid, created_at timestamptz, modified_at timestamptz, title varchar, slug varchar, disabled boolean,
    tags varchar[], menu_items jsonb, class varchar, style varchar, roles varchar[], roles_inverse boolean
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT menu.id, menu.created_at, menu.modified_at, menu.title, menu.slug, menu.disabled, menu.tags,
        coalesce((
            SELECT jsonb_agg(entry.item ORDER BY entry.position)
            FROM jsonb_array_elements(menu.menu_items) WITH ORDINALITY AS entry(item, position)
            WHERE NOT coalesce((entry.item->>'Disabled')::boolean, false)
        ), '[]'::jsonb),
        menu.class, menu.style, menu.roles, menu.roles_inverse
    FROM cms.nav_menus AS menu WHERE NOT menu.disabled AND (menu_ids IS NULL OR menu.id = ANY(menu_ids))
$$;

CREATE FUNCTION cms.read_post_categories(actor jsonb, category_ids uuid[], category_type text, post_type text, slug_pattern text, search text)
RETURNS SETOF cms.post_categories LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT c.* FROM cms.post_categories AS c
    JOIN cms.post_category_types AS ct ON ct.id = c.post_category_type_id
    JOIN cms.post_types AS pt ON pt.id = c.post_type_id
    WHERE (category_ids IS NULL OR c.id = ANY(category_ids))
      AND (category_type IS NULL OR ct.type_name = category_type)
      AND (post_type IS NULL OR pt.type_name = post_type)
      AND (slug_pattern IS NULL OR c.slug ILIKE slug_pattern)
      AND (search IS NULL OR c.id::text ILIKE search OR c.slug ILIKE '%' || search || '%' OR c.title ILIKE '%' || search || '%')
$$;

CREATE FUNCTION cms.read_post_category_detail(actor jsonb, category_id uuid)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT jsonb_build_object('type', ct.type_name, 'post_type', pt.type_name, 'meta_values',
        coalesce((SELECT jsonb_agg(to_jsonb(v) || jsonb_build_object('meta_field', to_jsonb(f)) ORDER BY v."index", v.id)
                  FROM cms.post_category_meta_values AS v
                  JOIN public.meta_fields AS f ON f.id = v.meta_field_id
                  WHERE v.post_category_id = c.id), '[]'::jsonb))
    FROM cms.post_categories AS c
    JOIN cms.post_category_types AS ct ON ct.id = c.post_category_type_id
    JOIN cms.post_types AS pt ON pt.id = c.post_type_id
    WHERE c.id = category_id
$$;

CREATE FUNCTION cms.read_post_category_types(actor jsonb, type_ids uuid[], type_key text, search_pattern text)
RETURNS SETOF cms.post_category_types LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT t.* FROM cms.post_category_types AS t
    WHERE (type_ids IS NULL OR t.id = ANY(type_ids))
      AND (type_key IS NULL OR t.type_name = type_key)
      AND (search_pattern IS NULL OR t.type_name ILIKE search_pattern OR t.title ILIKE search_pattern)
$$;

CREATE FUNCTION cms.read_post_category_type_fields(actor jsonb, type_id uuid)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT coalesce(jsonb_agg(to_jsonb(f) ORDER BY f."order", f.id), '[]'::jsonb)
    FROM public.meta_fields AS f WHERE f.post_category_type_id = type_id
$$;

CREATE FUNCTION cms.read_posts_for_query(actor jsonb, type_key text, post_ids uuid[], include_meta boolean)
RETURNS SETOF jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    WITH requested AS MATERIALIZED (
        SELECT p.id, p.user_id, p.deleted_at, p.content, p.excerpt, p.lang_code, to_jsonb(status) AS status,
            to_jsonb(t) || jsonb_build_object('version', t.xmin::text::bigint) AS type
        FROM cms.posts AS p JOIN cms.post_types AS t ON t.id = p.post_type_id
        LEFT JOIN cms.post_statuses AS status ON status.id = p.status_id
        WHERE (type_key IS NULL OR t.type_name = type_key) AND (post_ids IS NULL OR p.id = ANY(post_ids))
    )
    SELECT data.value || jsonb_build_object(
        'user_id', p.user_id, 'deleted_at', p.deleted_at, 'post_type', p.type,
        'post_status', p.status, 'status_id', p.status->'id',
        'content', p.content, 'excerpt', p.excerpt, 'lang_code', p.lang_code
    )
    FROM jsonb_array_elements(cms.read_post_rows(ARRAY(SELECT id FROM requested), include_meta, true, NULL)) AS data(value)
    JOIN requested AS p ON p.id = (data.value->>'id')::uuid
$$;

CREATE FUNCTION cms.read_post_back_references(actor jsonb, field_id uuid, target_ids uuid[])
RETURNS TABLE (post_id uuid, target_id uuid) LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT v.post_id, v.target_post_id
    FROM cms.post_reference_values AS v
    WHERE v.field_id = read_post_back_references.field_id AND v.target_post_id = ANY(target_ids)
    ORDER BY v.post_id, v."index", v.value_id
$$;

CREATE FUNCTION cms.post_or_category_value_occupied(
    actor jsonb, category boolean, field_id uuid, field_type integer, expected jsonb, exclude_owner uuid
) RETURNS boolean LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    WITH candidates AS (
        SELECT v.post_category_id AS owner_id, to_jsonb(v) AS data
        FROM cms.post_category_meta_values AS v
        WHERE category AND v.meta_field_id = field_id
        UNION ALL
        SELECT v.post_id, to_jsonb(v)
        FROM cms.read_post_meta_values(
            ARRAY(SELECT p.id FROM cms.posts AS p JOIN cms.meta_fields AS f ON f.post_type_id = p.post_type_id
                  WHERE NOT category AND f.id = field_id),
            ARRAY[field_id], true
        ) AS v WHERE NOT category
    )
    SELECT EXISTS (
        SELECT 1 FROM candidates WHERE owner_id IS DISTINCT FROM exclude_owner
        AND CASE WHEN field_type = 16 THEN (data->>'date_time')::timestamp = (expected #>> '{}')::timestamp
        ELSE (data->CASE field_type
            WHEN 18 THEN 'string_short' WHEN 28 THEN 'string_text' WHEN 9 THEN 'int'
            WHEN 11 THEN 'long' WHEN 13 THEN 'float' WHEN 15 THEN 'decimal' WHEN 16 THEN 'date_time'
        END) = expected END
    )
$$;

CREATE FUNCTION cms.count_posts(actor jsonb, type_key text)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.posts AS p
    JOIN cms.post_types AS t ON t.id = p.post_type_id
    WHERE type_key IS NULL OR t.type_name = type_key
$$;

CREATE FUNCTION cms.count_post_categories(actor jsonb, type_key text)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.read_post_categories(actor, NULL, NULL, type_key, NULL, NULL)
$$;

CREATE FUNCTION cms.count_post_type_fields(actor jsonb)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.meta_fields AS f WHERE f.post_type_id IS NOT NULL
$$;

CREATE FUNCTION cms.count_post_values(actor jsonb)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.read_post_meta_values(ARRAY(SELECT id FROM cms.posts), NULL, true)
$$;

CREATE FUNCTION cms.read_metadata_for_query(actor jsonb, source_key text)
RETURNS SETOF jsonb LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    CASE source_key
        WHEN 'post_status' THEN RETURN QUERY SELECT to_jsonb(s) FROM cms.post_statuses AS s;
        WHEN 'post_type_presentation' THEN RETURN QUERY SELECT to_jsonb(p) FROM cms.post_type_presentations AS p;
        WHEN 'post_field' THEN RETURN QUERY SELECT to_jsonb(f) FROM cms.meta_fields AS f;
        WHEN 'non_post_field' THEN RETURN QUERY SELECT to_jsonb(f) FROM public.meta_fields AS f;
        WHEN 'post_value' THEN RETURN QUERY
            SELECT to_jsonb(v) || jsonb_build_object('meta_field', to_jsonb(f))
            FROM cms.read_post_meta_values(ARRAY(SELECT id FROM cms.posts), NULL, true) AS v
            JOIN cms.meta_fields AS f ON f.id = v.meta_field_id;
        WHEN 'post_category_value' THEN RETURN QUERY
            SELECT to_jsonb(v) || jsonb_build_object('meta_field', to_jsonb(f))
            FROM cms.post_category_meta_values AS v JOIN public.meta_fields AS f ON f.id = v.meta_field_id;
        WHEN 'meta_sequence' THEN RETURN QUERY
            SELECT to_jsonb(s) FROM public.meta_sequences AS s
            UNION ALL SELECT to_jsonb(s) FROM cms.meta_sequences AS s;
        ELSE RAISE EXCEPTION 'Unknown CMS query source %', source_key USING ERRCODE = '22023';
    END CASE;
END;
$$;

-- These helpers mutate storage and are reached through guarded commands or row triggers.
REVOKE EXECUTE ON FUNCTION cms.write_post_scalar_columns(uuid, jsonb, boolean),
    cms.write_post_field_value(cms.post_field_value, boolean),
    cms.clear_post_collections(uuid, uuid[]) FROM PUBLIC;

ALTER FUNCTION cms.ensure_post_extension_after_write() SECURITY DEFINER;
ALTER FUNCTION cms.clear_post_collections_before_type_change() SECURITY DEFINER;
