CREATE FUNCTION cms.save_post_category(
    category_id uuid, creating boolean, category_title text, category_slug text, category_tags text[],
    category_type uuid, post_type uuid, parent_category uuid, category_disabled boolean, meta_values jsonb
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    updated_at timestamptz := statement_timestamp();
    written_count integer;
BEGIN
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

CREATE FUNCTION cms.delete_post_categories(category_ids uuid[]) RETURNS integer
LANGUAGE sql SET search_path = pg_catalog, pg_temp
AS $$
    WITH deleted AS (DELETE FROM cms.post_categories WHERE id = ANY(category_ids) RETURNING id)
    SELECT count(*)::integer FROM deleted
$$;
