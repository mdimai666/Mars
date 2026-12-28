CREATE FUNCTION cms.update_post(
    target_post uuid, expected_version xid, type_name text, post_title text, post_slug text, post_tags text[],
    status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid;
    previous_type_id uuid;
    updated_at timestamptz := statement_timestamp();
    written_values integer;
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
            DELETE FROM cms.post_meta_values AS stored
            USING public.meta_fields AS field
            WHERE stored.post_id = target_post AND field.id = stored.meta_field_id
              AND field.post_type_id IS DISTINCT FROM type_id;
        END IF;
        RETURN target_post;
    END IF;

    IF previous_type_id <> type_id AND EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS value(meta_field_id uuid)
        LEFT JOIN public.meta_fields AS field ON field.id = value.meta_field_id
        WHERE field.post_type_id IS DISTINCT FROM type_id
    ) THEN
        RAISE EXCEPTION 'При смене типа все метаполя должны принадлежать новому типу.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    DELETE FROM cms.post_meta_values AS stored
    WHERE stored.post_id = target_post AND NOT EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS value(id uuid) WHERE value.id = stored.id
    );

    INSERT INTO cms.post_meta_values AS stored (
        id, post_id, meta_field_id, type, "index", "bool", "int", "long", "float", "decimal", date_time,
        string_short, string_text, variant_id, variants_ids, model_id, created_at
    )
    SELECT value.id, target_post, value.meta_field_id, value.type, value."index",
        value."bool", value."int", value."long", value."float", value."decimal", value.date_time,
        CASE WHEN value.type = 30 THEN left(selected_variant.key, 256) ELSE value.string_short END,
        value.string_text, value.variant_id, value.variants_ids, value.model_id, updated_at
    FROM jsonb_to_recordset(meta_values) AS value(
        id uuid, meta_field_id uuid, type integer, "index" integer,
        "bool" boolean, "int" integer, "long" bigint, "float" double precision, "decimal" numeric,
        date_time timestamp without time zone, string_short text, string_text text,
        variant_id uuid, variants_ids uuid[], model_id uuid
    )
    LEFT JOIN LATERAL (
        SELECT variant->>'Key' AS key
        FROM public.meta_fields AS field
        CROSS JOIN LATERAL jsonb_array_elements(field.variants) AS variant
        WHERE value.type = 30 AND field.id = value.meta_field_id AND field.type = 30
          AND (variant->>'Id')::uuid = value.variant_id
        LIMIT 1
    ) AS selected_variant ON true
    ON CONFLICT (id) DO UPDATE SET
        meta_field_id = CASE WHEN previous_type_id <> type_id THEN EXCLUDED.meta_field_id ELSE stored.meta_field_id END,
        type = EXCLUDED.type, "index" = EXCLUDED."index", "bool" = EXCLUDED."bool", "int" = EXCLUDED."int",
        "long" = EXCLUDED."long", "float" = EXCLUDED."float", "decimal" = EXCLUDED."decimal",
        date_time = EXCLUDED.date_time, string_short = EXCLUDED.string_short, string_text = EXCLUDED.string_text,
        variant_id = EXCLUDED.variant_id, variants_ids = EXCLUDED.variants_ids, model_id = EXCLUDED.model_id,
        modified_at = updated_at
    WHERE stored.post_id = target_post;

    GET DIAGNOSTICS written_values = ROW_COUNT;
    IF written_values <> jsonb_array_length(meta_values) THEN
        RAISE EXCEPTION 'Значение метаполя принадлежит другому посту.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    RETURN target_post;
END;
$$;
