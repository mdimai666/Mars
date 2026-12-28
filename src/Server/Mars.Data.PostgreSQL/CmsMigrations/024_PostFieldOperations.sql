CREATE OR REPLACE FUNCTION cms.create_post(
    post_id uuid, type_name text, author_id uuid, post_title text, post_slug text, post_tags text[],
    status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid;
    value cms.post_field_value;
BEGIN
    SELECT post_type.id INTO type_id
    FROM cms.post_types AS post_type
    WHERE post_type.type_name = create_post.type_name
    FOR KEY SHARE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Тип поста "%" не найден.', type_name
            USING ERRCODE = '23514', CONSTRAINT = 'cms_create_post_type';
    END IF;

    INSERT INTO cms.posts (id, post_type_id, user_id, title, slug, tags, status_id, content, excerpt, lang_code)
    VALUES (
        post_id, type_id, author_id, post_title, post_slug, post_tags,
        (SELECT status.id FROM cms.post_statuses AS status
         WHERE status.post_type_id = type_id AND status.slug = NULLIF(status_slug, '')),
        post_content, post_excerpt, post_lang_code
    );

    INSERT INTO cms.post_post_categories_entity (post_id, post_category_id)
    SELECT create_post.post_id, category_id FROM unnest(categories) AS category(category_id);

    FOR value IN SELECT * FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) LOOP
        value.post_id := create_post.post_id;
        PERFORM cms.write_post_field_value(value, true, false);
    END LOOP;

    RETURN post_id;
END;
$$;

CREATE OR REPLACE FUNCTION cms.update_post(
    target_post uuid, expected_version xid, type_name text, post_title text, post_slug text, post_tags text[],
    status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid;
    previous_type_id uuid;
    updated_at timestamptz := statement_timestamp();
    value cms.post_field_value;
BEGIN
    SELECT post_type.id INTO type_id
    FROM cms.post_types AS post_type
    WHERE post_type.type_name = update_post.type_name
    FOR KEY SHARE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Тип поста "%" не найден.', type_name
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_type';
    END IF;

    SELECT post.post_type_id INTO previous_type_id
    FROM cms.posts AS post WHERE post.id = target_post AND post.xmin = expected_version;

    UPDATE cms.posts AS post
    SET post_type_id = type_id, title = post_title, slug = post_slug, tags = post_tags,
        status_id = (SELECT status.id FROM cms.post_statuses AS status
                     WHERE status.post_type_id = type_id AND status.slug = NULLIF(status_slug, '')),
        content = post_content, excerpt = post_excerpt, lang_code = post_lang_code, modified_at = updated_at
    WHERE post.id = target_post AND post.xmin = expected_version;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Версия поста изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_version';
    END IF;

    DELETE FROM cms.post_post_categories_entity AS category
    WHERE category.post_id = target_post AND category.post_category_id <> ALL(categories);

    INSERT INTO cms.post_post_categories_entity (post_id, post_category_id)
    SELECT target_post, category_id FROM unnest(categories) AS requested(category_id)
    ON CONFLICT (post_id, post_category_id) DO NOTHING;

    IF meta_values IS NULL THEN
        IF previous_type_id <> type_id THEN
            DELETE FROM cms.post_field_entry_index AS stored
            USING public.meta_fields AS field
            WHERE stored.post_id = target_post AND field.id = stored.meta_field_id
              AND field.post_type_id IS DISTINCT FROM type_id;
        END IF;
        RETURN target_post;
    END IF;

    IF previous_type_id <> type_id AND EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(meta_field_id uuid)
        LEFT JOIN public.meta_fields AS field ON field.id = requested.meta_field_id
        WHERE field.post_type_id IS DISTINCT FROM type_id
    ) THEN
        RAISE EXCEPTION 'При смене типа все метаполя должны принадлежать новому типу.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    DELETE FROM cms.post_field_entry_index AS stored
    WHERE stored.post_id = target_post AND NOT EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(id uuid) WHERE requested.id = stored.id
    );

    IF EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(id uuid)
        GROUP BY requested.id HAVING count(*) > 1
    ) THEN
        RAISE cardinality_violation USING MESSAGE = 'A post field value was specified more than once.';
    END IF;

    FOR value IN SELECT * FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) LOOP
        value.post_id := target_post;
        value.created_at := updated_at;
        IF EXISTS (SELECT 1 FROM cms.post_field_entry_index AS existing WHERE existing.id = value.id) THEN
            value.modified_at := updated_at;
        END IF;
        IF value.type = 30 THEN
            SELECT left(variant->>'Key', 256) INTO value.string_short
            FROM public.meta_fields AS field
            CROSS JOIN LATERAL jsonb_array_elements(field.variants) AS variant
            WHERE field.id = value.meta_field_id AND field.type = 30 AND (variant->>'Id')::uuid = value.variant_id
            LIMIT 1;
        END IF;
        IF NOT cms.write_post_field_value(value, false, previous_type_id <> type_id) THEN
            RAISE EXCEPTION 'Значение метаполя принадлежит другому посту.'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
        END IF;
    END LOOP;

    RETURN target_post;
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
BEGIN
    PERFORM post.id FROM cms.posts AS post
    WHERE post.id IN (SELECT requested.post_id FROM jsonb_to_recordset(meta_values) AS requested(post_id uuid))
    ORDER BY post.id FOR NO KEY UPDATE;

    IF EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(post_id uuid, meta_field_id uuid)
        LEFT JOIN cms.posts AS post ON post.id = requested.post_id
        LEFT JOIN public.meta_fields AS field ON field.id = requested.meta_field_id AND field.post_type_id = post.post_type_id
        WHERE field.id IS NULL
    ) THEN
        RAISE EXCEPTION 'Пост или его метаполе не найдено.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_generated_post_meta_owner';
    END IF;

    FOR value IN SELECT * FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) LOOP
        SELECT existing.id, existing."index" INTO stored_id, stored_index
        FROM cms.post_field_entry_index AS existing
        WHERE existing.post_id = value.post_id AND existing.meta_field_id = value.meta_field_id
        ORDER BY existing."index", existing.id LIMIT 1;

        value.id := coalesce(stored_id, value.id);
        value."index" := coalesce(stored_index, 0);
        value.modified_at := statement_timestamp();
        IF cms.write_post_field_value(value, false, false) THEN
            written_count := written_count + 1;
        ELSE
            RAISE unique_violation USING CONSTRAINT = 'pk_post_meta_values',
                MESSAGE = format('Post field value %s already exists', value.id);
        END IF;
    END LOOP;
    RETURN written_count;
END;
$$;
