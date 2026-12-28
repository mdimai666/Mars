CREATE FUNCTION cms.read_post_collections(target_posts uuid[], target_fields uuid[])
RETURNS SETOF cms.post_field_value
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        stored."bool", stored."int", stored."long", stored."float", stored."decimal",
        stored.date_time, stored.string_short, stored.string_text, NULL::uuid, ARRAY[]::uuid[], NULL::uuid
    FROM cms.post_scalar_list_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL,
        left(variant.key, 256)::varchar(256), NULL, stored.variant_id, stored.variants_ids, NULL
    FROM cms.post_choice_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    LEFT JOIN LATERAL (
        SELECT item->>'Key' AS key
        FROM jsonb_array_elements(field.variants) AS item
        WHERE (item->>'Id')::uuid = stored.variant_id
        LIMIT 1
    ) AS variant ON stored.variant_id IS NOT NULL
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], stored.target_post_id
    FROM cms.post_reference_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], stored.file_id
    FROM cms.post_media_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], coalesce(stored.file_id, stored.user_id, stored.feedback_id, stored.nav_menu_id)
    FROM cms.post_builtin_reference_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], stored.target_id
    FROM cms.post_external_reference_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
$$;

-- Internal references can only point at existing rows. External IDs are resolved by providers.
CREATE OR REPLACE FUNCTION cms.read_post_meta_values(target_posts uuid[], target_fields uuid[], retain_unresolved boolean)
RETURNS TABLE (
    id uuid, post_id uuid, meta_field_id uuid, created_at timestamptz, modified_at timestamptz,
    type integer, "index" integer, "bool" boolean, "int" integer, "long" bigint, "float" double precision,
    "decimal" numeric, date_time timestamp without time zone, string_short varchar(256), string_text text,
    variant_id uuid, variants_ids uuid[], model_id uuid
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT * FROM cms.read_post_collections(target_posts, target_fields)
    UNION ALL
    SELECT * FROM cms.read_post_single_values(target_posts, target_fields)
$$;

DROP FUNCTION cms.read_post_meta_values_before_builtin(uuid[], uuid[], boolean);
