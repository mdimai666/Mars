CREATE OR REPLACE FUNCTION cms.write_post_field_value(
    value cms.post_field_value, insert_only boolean, allow_field_change boolean
) RETURNS boolean
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field_id uuid;
    field_type integer;
BEGIN
    INSERT INTO cms.post_field_entries AS stored (
        id, post_id, meta_field_id, created_at, modified_at, type, "index", model_id
    ) VALUES (
        value.id, value.post_id, value.meta_field_id, coalesce(value.created_at, statement_timestamp()),
        value.modified_at, value.type, value."index", value.model_id
    )
    ON CONFLICT (id) DO UPDATE SET
        meta_field_id = CASE WHEN allow_field_change THEN EXCLUDED.meta_field_id ELSE stored.meta_field_id END,
        type = EXCLUDED.type, "index" = EXCLUDED."index", modified_at = EXCLUDED.modified_at, model_id = EXCLUDED.model_id
    WHERE NOT insert_only AND stored.post_id = value.post_id
    RETURNING stored.meta_field_id INTO field_id;

    IF NOT FOUND THEN
        IF insert_only THEN
            RAISE unique_violation USING CONSTRAINT = 'pk_post_meta_values',
                MESSAGE = format('Post field value %s already exists', value.id);
        END IF;
        RETURN false;
    END IF;

    SELECT field.type INTO STRICT field_type FROM cms.meta_fields AS field WHERE field.id = field_id FOR SHARE;

    IF cms.scalar_eav_column(field_type) IS NOT NULL THEN
        INSERT INTO cms.post_scalar_list_values (
            value_id, post_id, field_id, "index", "bool", "int", "long", "float", "decimal",
            date_time, string_short, string_text
        ) VALUES (
            value.id, value.post_id, field_id, value."index",
            CASE WHEN field_type = 3 THEN value."bool" END,
            CASE WHEN field_type = 9 THEN value."int" END,
            CASE WHEN field_type = 11 THEN value."long" END,
            CASE WHEN field_type = 13 THEN value."float" END,
            CASE WHEN field_type = 15 THEN value."decimal" END,
            CASE WHEN field_type = 16 THEN value.date_time END,
            CASE WHEN field_type = 18 THEN value.string_short END,
            CASE WHEN field_type = 28 THEN value.string_text END
        ) ON CONFLICT (value_id) DO UPDATE SET
            post_id = EXCLUDED.post_id, field_id = EXCLUDED.field_id, "index" = EXCLUDED."index",
            "bool" = EXCLUDED."bool", "int" = EXCLUDED."int", "long" = EXCLUDED."long", "float" = EXCLUDED."float",
            "decimal" = EXCLUDED."decimal", date_time = EXCLUDED.date_time, string_short = EXCLUDED.string_short,
            string_text = EXCLUDED.string_text;
    ELSE
        DELETE FROM cms.post_scalar_list_values WHERE value_id = value.id;
    END IF;

    IF field_type IN (30, 31) THEN
        INSERT INTO cms.post_choice_values (value_id, post_id, field_id, "index", variant_id, variants_ids)
        VALUES (value.id, value.post_id, field_id, value."index",
                CASE WHEN field_type = 30 THEN value.variant_id END,
                CASE WHEN field_type = 31 THEN value.variants_ids ELSE ARRAY[]::uuid[] END)
        ON CONFLICT (value_id) DO UPDATE SET
            post_id = EXCLUDED.post_id, field_id = EXCLUDED.field_id, "index" = EXCLUDED."index",
            variant_id = EXCLUDED.variant_id, variants_ids = EXCLUDED.variants_ids;
    ELSE
        DELETE FROM cms.post_choice_values WHERE value_id = value.id;
    END IF;
    RETURN true;
END;
$$;

CREATE OR REPLACE FUNCTION cms.write_post_field_value_view() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    value cms.post_field_value;
    replace_entry boolean := false;
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = OLD.meta_field_id) THEN
            PERFORM cms.write_post_scalar_columns(OLD.post_id,
                jsonb_build_array(jsonb_build_object('meta_field_id', OLD.meta_field_id)), false);
        ELSE
            DELETE FROM cms.post_field_entries WHERE id = OLD.id;
        END IF;
        RETURN OLD;
    END IF;
    IF TG_OP = 'UPDATE' AND (OLD.id, OLD.post_id, OLD.meta_field_id)
        IS DISTINCT FROM (NEW.id, NEW.post_id, NEW.meta_field_id) THEN
        IF EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = OLD.meta_field_id) THEN
            PERFORM cms.write_post_scalar_columns(OLD.post_id,
                jsonb_build_array(jsonb_build_object('meta_field_id', OLD.meta_field_id)), false);
        ELSE
            DELETE FROM cms.post_field_entries WHERE id = OLD.id;
        END IF;
        replace_entry := true;
    END IF;

    NEW.created_at := coalesce(NEW.created_at, statement_timestamp());
    IF EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = NEW.meta_field_id) THEN
        PERFORM cms.write_post_scalar_columns(NEW.post_id, jsonb_build_array(to_jsonb(NEW)), false);
        NEW.id := md5('cms.single:' || NEW.post_id::text || ':' || NEW.meta_field_id::text)::uuid;
    ELSE
        value := NEW;
        PERFORM cms.write_post_field_value(value, TG_OP = 'INSERT' OR replace_entry, true);
    END IF;
    RETURN NEW;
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

    PERFORM cms.write_post_scalar_columns(create_post.post_id, meta_values, true);
    FOR value IN
        SELECT requested.* FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) AS requested
        WHERE NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = requested.meta_field_id)
    LOOP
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

    IF meta_values IS NOT NULL OR previous_type_id <> type_id THEN
        PERFORM cms.write_post_scalar_columns(target_post, meta_values, true);
    END IF;

    IF meta_values IS NULL THEN
        IF previous_type_id <> type_id THEN
            DELETE FROM cms.post_field_entries AS stored
            USING cms.meta_fields AS field
            WHERE stored.post_id = target_post AND field.id = stored.meta_field_id
              AND field.post_type_id IS DISTINCT FROM type_id;
        END IF;
        RETURN target_post;
    END IF;

    IF previous_type_id <> type_id AND EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(meta_field_id uuid)
        LEFT JOIN cms.meta_fields AS field ON field.id = requested.meta_field_id
        WHERE field.post_type_id IS DISTINCT FROM type_id
    ) THEN
        RAISE EXCEPTION 'При смене типа все метаполя должны принадлежать новому типу.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    DELETE FROM cms.post_field_entries AS stored
    WHERE stored.post_id = target_post AND NOT EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(id uuid) WHERE requested.id = stored.id
    );

    IF EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(id uuid, meta_field_id uuid)
        WHERE NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = requested.meta_field_id)
        GROUP BY requested.id HAVING count(*) > 1
    ) THEN
        RAISE cardinality_violation USING MESSAGE = 'A post field value was specified more than once.';
    END IF;

    FOR value IN
        SELECT requested.* FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) AS requested
        WHERE NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = requested.meta_field_id)
    LOOP
        value.post_id := target_post;
        value.created_at := updated_at;
        IF EXISTS (SELECT 1 FROM cms.post_field_entries AS existing WHERE existing.id = value.id) THEN
            value.modified_at := updated_at;
        END IF;
        IF value.type = 30 THEN
            SELECT left(variant->>'Key', 256) INTO value.string_short
            FROM cms.meta_fields AS field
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
        LEFT JOIN cms.meta_fields AS field ON field.id = requested.meta_field_id AND field.post_type_id = post.post_type_id
        WHERE field.id IS NULL
    ) THEN
        RAISE EXCEPTION 'Пост или его метаполе не найдено.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_generated_post_meta_owner';
    END IF;

    FOR value IN SELECT * FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) LOOP
        IF EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = value.meta_field_id) THEN
            PERFORM cms.write_post_scalar_columns(value.post_id, jsonb_build_array(to_jsonb(value)), false);
            written_count := written_count + 1;
            CONTINUE;
        END IF;

        SELECT existing.id, existing."index" INTO stored_id, stored_index
        FROM cms.post_field_entries AS existing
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

DROP VIEW cms.post_field_entry_index;
