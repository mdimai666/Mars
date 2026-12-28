CREATE FUNCTION cms.upsert_generated_post_meta_values(meta_values jsonb) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    written_count integer;
BEGIN
    PERFORM post.id FROM cms.posts AS post
    WHERE post.id IN (SELECT value.post_id FROM jsonb_to_recordset(meta_values) AS value(post_id uuid))
    ORDER BY post.id FOR NO KEY UPDATE;

    IF EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS value(post_id uuid, meta_field_id uuid)
        LEFT JOIN cms.posts AS post ON post.id = value.post_id
        LEFT JOIN public.meta_fields AS field ON field.id = value.meta_field_id AND field.post_type_id = post.post_type_id
        WHERE field.id IS NULL
    ) THEN
        RAISE EXCEPTION 'Пост или его метаполе не найдено.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_generated_post_meta_owner';
    END IF;

    INSERT INTO cms.post_meta_values (
        id, post_id, meta_field_id, type, "index", "bool", "int", "long", "float", "decimal", date_time,
        string_short, string_text, variant_id, variants_ids, model_id, modified_at
    )
    SELECT coalesce(stored.id, value.id), value.post_id, value.meta_field_id, value.type, coalesce(stored."index", 0),
        value."bool", value."int", value."long", value."float", value."decimal", value.date_time,
        value.string_short, value.string_text, value.variant_id, value.variants_ids, value.model_id, statement_timestamp()
    FROM jsonb_to_recordset(meta_values) AS value(
        id uuid, post_id uuid, meta_field_id uuid, type integer,
        "bool" boolean, "int" integer, "long" bigint, "float" double precision, "decimal" numeric,
        date_time timestamp without time zone, string_short text, string_text text,
        variant_id uuid, variants_ids uuid[], model_id uuid
    )
    LEFT JOIN LATERAL (
        SELECT current.id, current."index" FROM cms.post_meta_values AS current
        WHERE current.post_id = value.post_id AND current.meta_field_id = value.meta_field_id
        ORDER BY current."index", current.id LIMIT 1
    ) AS stored ON true
    ON CONFLICT (id) DO UPDATE SET
        type = EXCLUDED.type, "bool" = EXCLUDED."bool", "int" = EXCLUDED."int", "long" = EXCLUDED."long",
        "float" = EXCLUDED."float", "decimal" = EXCLUDED."decimal", date_time = EXCLUDED.date_time,
        string_short = EXCLUDED.string_short, string_text = EXCLUDED.string_text,
        variant_id = EXCLUDED.variant_id, variants_ids = EXCLUDED.variants_ids, model_id = EXCLUDED.model_id,
        modified_at = EXCLUDED.modified_at;

    GET DIAGNOSTICS written_count = ROW_COUNT;
    RETURN written_count;
END;
$$;
