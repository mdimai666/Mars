CREATE FUNCTION cms.create_post(
    post_id uuid, type_name text, author_id uuid, post_title text, post_slug text, post_tags text[],
    status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid;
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

    -- Legacy readers and updates still share these rows. Existing triggers write the typed storage.
    INSERT INTO cms.post_meta_values (
        id, post_id, meta_field_id, type, "index", "bool", "int", "long", "float", "decimal", date_time,
        string_short, string_text, variant_id, variants_ids, model_id
    )
    SELECT value.id, create_post.post_id, value.meta_field_id, value.type, value."index",
        value."bool", value."int", value."long", value."float", value."decimal", value.date_time,
        value.string_short, value.string_text, value.variant_id, value.variants_ids, value.model_id
    FROM jsonb_to_recordset(meta_values) AS value(
        id uuid, meta_field_id uuid, type integer, "index" integer,
        "bool" boolean, "int" integer, "long" bigint, "float" double precision, "decimal" numeric,
        date_time timestamp without time zone, string_short text, string_text text,
        variant_id uuid, variants_ids uuid[], model_id uuid
    );

    RETURN post_id;
END;
$$;
