-- Keep card lookup and metadata reads selective with parameterized calls.
-- Replacing the functions preserves their ownership and existing EXECUTE grants.
CREATE OR REPLACE FUNCTION cms.read_post(actor jsonb, post_id uuid DEFAULT NULL::uuid, type_name text DEFAULT NULL::text, slug text DEFAULT NULL::text, include_detail boolean DEFAULT true, public_only boolean DEFAULT false) RETURNS jsonb
    LANGUAGE plpgsql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $function$
DECLARE
    selected_id uuid;
BEGIN
    EXECUTE '
        SELECT post.id
        FROM cms.post_read_candidates AS post
        WHERE cms.can_read_post(post.is_active, post.is_public, (SELECT cms.context_is_admin($1)), $5)'
        || CASE WHEN post_id IS NULL THEN '' ELSE ' AND post.id = $2' END
        || CASE WHEN type_name IS NULL THEN '' ELSE ' AND post.type_name = $3' END
        || CASE WHEN slug IS NULL THEN '' ELSE ' AND lower(post.slug) = lower($4)' END
        || ' ORDER BY post.created_at, post.id LIMIT 1'
    INTO selected_id USING actor, post_id, type_name, slug, public_only;

    IF selected_id IS NULL THEN
        RETURN NULL;
    END IF;
    RETURN cms.read_post_rows(actor, ARRAY[selected_id], include_detail, include_detail, NULL, public_only)->0;
END;
$function$;

CREATE OR REPLACE FUNCTION cms.read_post_collections(target_posts uuid[], target_fields uuid[]) RETURNS SETOF cms.post_field_value
    LANGUAGE plpgsql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $function$
BEGIN
    -- Omit optional predicates before planning, so a concrete ID array can use
    -- each storage index instead of a generic plan for an unrestricted read.
    RETURN QUERY EXECUTE format($query$
    SELECT (value::cms.post_field_value).* FROM (
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        stored."bool", stored."int", stored."long", stored."float", stored."decimal",
        stored.date_time, stored.string_short, stored.string_text, NULL::uuid, ARRAY[]::uuid[], NULL::uuid
    FROM cms.post_scalar_list_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE %1$s
      AND %2$s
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
    WHERE %1$s
      AND %2$s
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], stored.target_post_id
    FROM cms.post_reference_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE %1$s
      AND %2$s
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], stored.file_id
    FROM cms.post_media_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE %1$s
      AND %2$s
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], coalesce(stored.file_id, stored.user_id, stored.feedback_id, stored.nav_menu_id)
    FROM cms.post_builtin_reference_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE %1$s
      AND %2$s
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], stored.target_id
    FROM cms.post_external_reference_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE %1$s
      AND %2$s
    ) AS value
$query$,
        CASE WHEN target_posts IS NULL THEN 'true' ELSE 'stored.post_id = ANY($1)' END,
        CASE WHEN target_fields IS NULL THEN 'true' ELSE 'stored.field_id = ANY($2)' END
    ) USING target_posts, target_fields;
END;
$function$;

CREATE OR REPLACE FUNCTION cms.read_post_single_values(target_posts uuid[], target_fields uuid[]) RETURNS TABLE(id uuid, post_id uuid, meta_field_id uuid, created_at timestamp with time zone, modified_at timestamp with time zone, type integer, index integer, bool boolean, "int" integer, long bigint, "float" double precision, "decimal" numeric, date_time timestamp without time zone, string_short character varying, string_text text, variant_id uuid, variants_ids uuid[], model_id uuid)
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    WITH requested_types AS (
        SELECT DISTINCT post.post_type_id FROM cms.posts AS post
        WHERE target_posts IS NULL
        UNION
        SELECT DISTINCT post.post_type_id FROM cms.posts AS post
        WHERE post.id = ANY(target_posts)
    )
    SELECT md5('cms.single:' || scalar.post_id::text || ':' || scalar.field_id::text)::uuid,
        scalar.post_id, scalar.field_id, post.created_at, post.modified_at, field.type, 0,
        scalar."bool", scalar."int", scalar."long", scalar."float", scalar."decimal", scalar.date_time,
        scalar.string_short::varchar(256), scalar.string_text, NULL::uuid, ARRAY[]::uuid[], NULL::uuid
    FROM requested_types
    CROSS JOIN LATERAL cms.read_post_scalar_values(requested_types.post_type_id, target_fields, target_posts) AS scalar
    JOIN cms.posts AS post ON post.id = scalar.post_id
    JOIN cms.meta_fields AS field ON field.id = scalar.field_id
$$;
