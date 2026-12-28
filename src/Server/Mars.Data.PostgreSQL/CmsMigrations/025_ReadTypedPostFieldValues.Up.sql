CREATE OR REPLACE FUNCTION cms.read_post_meta_values_before_builtin(
    target_posts uuid[], target_fields uuid[], retain_unresolved boolean
)
RETURNS TABLE (
    id uuid, post_id uuid, meta_field_id uuid, created_at timestamptz, modified_at timestamptz,
    type integer, "index" integer, "bool" boolean, "int" integer, "long" bigint, "float" double precision,
    "decimal" numeric, date_time timestamp without time zone, string_short varchar(256), string_text text,
    variant_id uuid, variants_ids uuid[], model_id uuid
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    WITH entries AS MATERIALIZED (
        SELECT entry.*, post.post_type_id, field.type AS field_type, field.variants,
            field.post_type_id = post.post_type_id AND catalog.field_id IS NOT NULL AS mapped_scalar,
            field.post_type_id = post.post_type_id AND field.is_multiple
                AND cms.scalar_eav_column(field.type) IS NOT NULL AS mapped_list,
            field.post_type_id = post.post_type_id AND field.type IN (30, 31) AS mapped_choice,
            field.post_type_id = post.post_type_id AND (
                field.type IN (101, 102)
                OR (field.type = 100 AND (field.model_name = 'Post' OR field.model_name LIKE 'Post.%'))
            ) AS mapped_reference,
            row_number() OVER (PARTITION BY entry.post_id, entry.meta_field_id ORDER BY entry."index", entry.id) = 1
                AS first_value
        FROM cms.post_field_entries AS entry
        JOIN cms.posts AS post ON post.id = entry.post_id
        JOIN public.meta_fields AS field ON field.id = entry.meta_field_id
        LEFT JOIN cms.post_type_field_storage AS catalog ON catalog.field_id = field.id
        WHERE entry.post_id = ANY(target_posts) AND (target_fields IS NULL OR entry.meta_field_id = ANY(target_fields))
    ), scalar_groups AS (
        SELECT entry.post_type_id, array_agg(DISTINCT entry.meta_field_id) AS fields,
            array_agg(DISTINCT entry.post_id) AS posts
        FROM entries AS entry WHERE entry.mapped_scalar
        GROUP BY entry.post_type_id
    ), scalars AS MATERIALIZED (
        SELECT scalar.*
        FROM scalar_groups AS requested
        CROSS JOIN LATERAL cms.read_post_scalar_values(requested.post_type_id, requested.fields, requested.posts) AS scalar
    )
    SELECT entry.id, entry.post_id, entry.meta_field_id, entry.created_at, entry.modified_at,
        CASE WHEN entry.mapped_list OR entry.mapped_choice THEN entry.field_type ELSE entry.type END,
        CASE WHEN entry.mapped_list THEN authored."index" WHEN entry.mapped_choice THEN choice."index" ELSE entry."index" END,
        CASE WHEN entry.mapped_scalar AND entry.first_value THEN scalar."bool" ELSE authored."bool" END,
        CASE WHEN entry.mapped_scalar AND entry.first_value THEN scalar."int" ELSE authored."int" END,
        CASE WHEN entry.mapped_scalar AND entry.first_value THEN scalar."long" ELSE authored."long" END,
        CASE WHEN entry.mapped_scalar AND entry.first_value THEN scalar."float" ELSE authored."float" END,
        CASE WHEN entry.mapped_scalar AND entry.first_value THEN scalar."decimal" ELSE authored."decimal" END,
        CASE WHEN entry.mapped_scalar AND entry.first_value THEN scalar.date_time ELSE authored.date_time END,
        CASE WHEN entry.mapped_scalar AND entry.first_value THEN scalar.string_short
             ELSE coalesce(authored.string_short, selected_variant.key) END::varchar(256),
        CASE WHEN entry.mapped_scalar AND entry.first_value THEN scalar.string_text ELSE authored.string_text END,
        choice.variant_id, coalesce(choice.variants_ids, ARRAY[]::uuid[]),
        CASE WHEN entry.mapped_reference AND NOT retain_unresolved THEN coalesce(reference.target_post_id, media.file_id)
             WHEN entry.mapped_reference THEN coalesce(reference.target_post_id, media.file_id, entry.model_id)
             ELSE entry.model_id END
    FROM entries AS entry
    LEFT JOIN scalars AS scalar ON scalar.post_id = entry.post_id AND scalar.field_id = entry.meta_field_id
    LEFT JOIN cms.post_scalar_list_values AS authored ON authored.value_id = entry.id
    LEFT JOIN cms.post_choice_values AS choice ON choice.value_id = entry.id
    LEFT JOIN cms.post_reference_values AS reference ON entry.mapped_reference AND reference.value_id = entry.id
    LEFT JOIN cms.post_media_values AS media ON entry.mapped_reference AND media.value_id = entry.id
    LEFT JOIN LATERAL (
        SELECT variant->>'Key' AS key
        FROM jsonb_array_elements(entry.variants) AS variant
        WHERE (variant->>'Id')::uuid = choice.variant_id
        LIMIT 1
    ) AS selected_variant ON choice.variant_id IS NOT NULL
    WHERE (NOT coalesce(entry.mapped_list, false) OR authored.value_id IS NOT NULL)
      AND (NOT coalesce(entry.mapped_choice, false) OR choice.value_id IS NOT NULL)
$$;

CREATE OR REPLACE FUNCTION cms.read_post_scalar_values(target_type uuid, target_fields uuid[], target_posts uuid[])
RETURNS TABLE (
    post_id uuid, field_id uuid, "bool" boolean, "int" integer, "long" bigint, "float" double precision,
    "decimal" numeric, date_time timestamp without time zone, string_short text, string_text text
)
LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field record;
BEGIN
    RETURN QUERY SELECT * FROM cms.read_optional_post_scalar_values(target_type, target_fields, target_posts);
    FOR field IN
        SELECT definition.id, storage.table_name, catalog.column_name, cms.scalar_eav_column(definition.type) AS source_column
        FROM cms.post_type_field_storage AS catalog
        JOIN cms.post_type_storage AS storage USING (post_type_id)
        JOIN public.meta_fields AS definition ON definition.id = catalog.field_id
        WHERE catalog.post_type_id = target_type AND catalog.is_required AND catalog.field_id = ANY(target_fields)
    LOOP
        RETURN QUERY EXECUTE format(
            'SELECT extension.post_id, $1, value.bool, value.int, value.long, value.float,
                value.decimal, value.date_time, value.string_short::text, value.string_text
             FROM cms.%I AS extension
             CROSS JOIN LATERAL jsonb_populate_record(NULL::cms.post_field_value,
                 jsonb_build_object($3, extension.%I)) AS value
             WHERE $2 IS NULL OR extension.post_id = ANY($2)',
            field.table_name, field.column_name
        ) USING field.id, target_posts, field.source_column;
    END LOOP;
END;
$$;
