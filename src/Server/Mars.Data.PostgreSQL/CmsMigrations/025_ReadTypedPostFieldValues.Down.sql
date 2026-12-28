CREATE OR REPLACE FUNCTION cms.read_post_meta_values_before_builtin(target_posts uuid[], target_fields uuid[], retain_unresolved boolean)
RETURNS TABLE (
    id uuid, post_id uuid, meta_field_id uuid, created_at timestamptz, modified_at timestamptz,
    type integer, "index" integer, "bool" boolean, "int" integer, "long" bigint, "float" double precision,
    "decimal" numeric, date_time timestamp without time zone, string_short varchar(256), string_text text,
    variant_id uuid, variants_ids uuid[], model_id uuid
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    WITH source_values AS MATERIALIZED (
        SELECT value.*, post.post_type_id, field.type AS field_type, field.variants,
            field.post_type_id = post.post_type_id AND catalog.field_id IS NOT NULL AS mapped_scalar,
            field.post_type_id = post.post_type_id AND field.is_multiple
                AND cms.scalar_eav_column(field.type) IS NOT NULL AS mapped_list,
            field.post_type_id = post.post_type_id AND field.type IN (30, 31) AS mapped_choice,
            field.post_type_id = post.post_type_id AND (
                field.type IN (101, 102)
                OR (field.type = 100 AND (field.model_name = 'Post' OR field.model_name LIKE 'Post.%'))
            ) AS mapped_reference,
            row_number() OVER (PARTITION BY value.post_id, value.meta_field_id ORDER BY value."index", value.id) = 1
                AS first_value
        FROM cms.post_meta_values AS value
        JOIN cms.posts AS post ON post.id = value.post_id
        JOIN public.meta_fields AS field ON field.id = value.meta_field_id
        LEFT JOIN cms.post_type_field_storage AS catalog ON catalog.field_id = field.id
        WHERE value.post_id = ANY(target_posts) AND (target_fields IS NULL OR value.meta_field_id = ANY(target_fields))
    ), scalar_groups AS (
        SELECT source.post_type_id, array_agg(DISTINCT source.meta_field_id) AS field_ids,
            array_agg(DISTINCT source.post_id) AS post_ids
        FROM source_values AS source WHERE source.mapped_scalar
        GROUP BY source.post_type_id
    ), scalar_values AS MATERIALIZED (
        SELECT scalar.*
        FROM scalar_groups AS requested
        CROSS JOIN LATERAL cms.read_post_scalar_values(requested.post_type_id, requested.field_ids, requested.post_ids) AS scalar
    )
    SELECT source.id, source.post_id, source.meta_field_id, source.created_at, source.modified_at,
        CASE WHEN source.mapped_list OR source.mapped_choice THEN source.field_type ELSE source.type END,
        CASE WHEN source.mapped_list THEN items."index" WHEN source.mapped_choice THEN choice."index" ELSE source."index" END,
        CASE WHEN source.mapped_list THEN items."bool" WHEN source.mapped_scalar AND source.first_value THEN scalar."bool" ELSE source."bool" END,
        CASE WHEN source.mapped_list THEN items."int" WHEN source.mapped_scalar AND source.first_value THEN scalar."int" ELSE source."int" END,
        CASE WHEN source.mapped_list THEN items."long" WHEN source.mapped_scalar AND source.first_value THEN scalar."long" ELSE source."long" END,
        CASE WHEN source.mapped_list THEN items."float" WHEN source.mapped_scalar AND source.first_value THEN scalar."float" ELSE source."float" END,
        CASE WHEN source.mapped_list THEN items."decimal" WHEN source.mapped_scalar AND source.first_value THEN scalar."decimal" ELSE source."decimal" END,
        CASE WHEN source.mapped_list THEN items.date_time WHEN source.mapped_scalar AND source.first_value THEN scalar.date_time ELSE source.date_time END,
        CASE WHEN source.mapped_list THEN items.string_short WHEN source.mapped_scalar AND source.first_value THEN scalar.string_short
            WHEN source.mapped_choice THEN selected_variant.key ELSE source.string_short END::varchar(256),
        CASE WHEN source.mapped_list THEN items.string_text WHEN source.mapped_scalar AND source.first_value THEN scalar.string_text ELSE source.string_text END,
        CASE WHEN source.mapped_choice THEN choice.variant_id ELSE source.variant_id END,
        CASE WHEN source.mapped_choice THEN choice.variants_ids ELSE source.variants_ids END,
        CASE WHEN source.mapped_reference AND NOT retain_unresolved THEN coalesce(reference.target_post_id, media.file_id)
             WHEN source.mapped_reference THEN coalesce(reference.target_post_id, media.file_id, source.model_id)
             ELSE source.model_id END
    FROM source_values AS source
    LEFT JOIN scalar_values AS scalar ON scalar.post_id = source.post_id AND scalar.field_id = source.meta_field_id
    LEFT JOIN cms.post_scalar_list_values AS items ON source.mapped_list AND items.value_id = source.id
    LEFT JOIN cms.post_choice_values AS choice ON source.mapped_choice AND choice.value_id = source.id
    LEFT JOIN cms.post_reference_values AS reference ON source.mapped_reference AND reference.value_id = source.id
    LEFT JOIN cms.post_media_values AS media ON source.mapped_reference AND media.value_id = source.id
    LEFT JOIN LATERAL (
        SELECT variant->>'Key' AS key
        FROM jsonb_array_elements(source.variants) AS variant
        WHERE (variant->>'Id')::uuid = choice.variant_id
        LIMIT 1
    ) AS selected_variant ON choice.variant_id IS NOT NULL
    WHERE (NOT coalesce(source.mapped_list, false) OR items.value_id IS NOT NULL)
      AND (NOT coalesce(source.mapped_choice, false) OR choice.value_id IS NOT NULL)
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
             CROSS JOIN LATERAL jsonb_populate_record(NULL::cms.post_meta_values,
                 jsonb_build_object($3, extension.%I)) AS value
             WHERE $2 IS NULL OR extension.post_id = ANY($2)',
            field.table_name, field.column_name
        ) USING field.id, target_posts, field.source_column;
    END LOOP;
END;
$$;
