CREATE OR REPLACE FUNCTION cms.read_post_scalar_values(target_type uuid, target_fields uuid[], target_posts uuid[])
RETURNS TABLE (
    post_id uuid, field_id uuid, "bool" boolean, "int" integer, "long" bigint, "float" double precision,
    "decimal" numeric, date_time timestamp without time zone, string_short text, string_text text
)
LANGUAGE plpgsql STABLE
SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field record;
    columns_sql text;
BEGIN
    FOR field IN
        SELECT definition.id, definition.type, storage.table_name, column_storage.column_name
        FROM cms.post_type_field_storage AS column_storage
        JOIN cms.post_type_storage AS storage USING (post_type_id)
        JOIN cms.meta_fields AS definition ON definition.id = column_storage.field_id
        WHERE storage.post_type_id = target_type AND (target_fields IS NULL OR definition.id = ANY(target_fields))
    LOOP
        SELECT string_agg(
            CASE WHEN output.field_type = field.type THEN format('extension.%I::%s', field.column_name, output.sql_type)
                 ELSE 'NULL::' || output.sql_type END,
            ', ' ORDER BY output.position
        ) INTO columns_sql
        FROM (VALUES
            (1, 3, 'boolean'), (2, 9, 'integer'), (3, 11, 'bigint'), (4, 13, 'double precision'),
            (5, 15, 'numeric'), (6, 16, 'timestamp without time zone'), (7, 18, 'text'), (8, 28, 'text')
        ) AS output(position, field_type, sql_type);

        RETURN QUERY EXECUTE format(
            'SELECT extension.post_id, $1, %s FROM cms.%I AS extension
             WHERE ($2 IS NULL OR extension.post_id = ANY($2)) AND extension.%I IS NOT NULL',
            columns_sql, field.table_name, field.column_name
        ) USING field.id, target_posts;
    END LOOP;
END;
$$;

-- The value ID is a stable projection of its post and field. No scalar metadata is persisted.
CREATE FUNCTION cms.read_post_single_values(target_posts uuid[], target_fields uuid[])
RETURNS TABLE (
    id uuid, post_id uuid, meta_field_id uuid, created_at timestamptz, modified_at timestamptz,
    type integer, "index" integer, "bool" boolean, "int" integer, "long" bigint, "float" double precision,
    "decimal" numeric, date_time timestamp without time zone, string_short varchar(256), string_text text,
    variant_id uuid, variants_ids uuid[], model_id uuid
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    WITH requested_types AS (
        SELECT DISTINCT post.post_type_id FROM cms.posts AS post
        WHERE target_posts IS NULL OR post.id = ANY(target_posts)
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
            field.post_type_id = post.post_type_id AND field.is_multiple
                AND cms.scalar_eav_column(field.type) IS NOT NULL AS mapped_list,
            field.post_type_id = post.post_type_id AND field.type IN (30, 31) AS mapped_choice,
            field.post_type_id = post.post_type_id AND (
                field.type IN (101, 102)
                OR (field.type = 100 AND (field.model_name = 'Post' OR field.model_name LIKE 'Post.%'))
            ) AS mapped_reference
        FROM cms.post_field_entries AS entry
        JOIN cms.posts AS post ON post.id = entry.post_id
        JOIN cms.meta_fields AS field ON field.id = entry.meta_field_id
        WHERE entry.post_id = ANY(target_posts) AND (target_fields IS NULL OR entry.meta_field_id = ANY(target_fields))
    )
    SELECT entry.id, entry.post_id, entry.meta_field_id, entry.created_at, entry.modified_at,
        CASE WHEN entry.mapped_list OR entry.mapped_choice THEN entry.field_type ELSE entry.type END,
        CASE WHEN entry.mapped_list THEN authored."index" WHEN entry.mapped_choice THEN choice."index" ELSE entry."index" END,
        authored."bool", authored."int", authored."long", authored."float", authored."decimal", authored.date_time,
        coalesce(authored.string_short, selected_variant.key)::varchar(256), authored.string_text,
        choice.variant_id, coalesce(choice.variants_ids, ARRAY[]::uuid[]),
        CASE WHEN entry.mapped_reference AND NOT retain_unresolved THEN coalesce(reference.target_post_id, media.file_id)
             WHEN entry.mapped_reference THEN coalesce(reference.target_post_id, media.file_id, entry.model_id)
             ELSE entry.model_id END
    FROM entries AS entry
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
    UNION ALL
    SELECT * FROM cms.read_post_single_values(target_posts, target_fields)
$$;

CREATE OR REPLACE VIEW cms.post_meta_values AS
SELECT entry.id, entry.post_id, entry.meta_field_id, entry.created_at, entry.modified_at, entry.type, entry."index",
    scalar."bool", scalar."int", scalar."long", scalar."float", scalar."decimal", scalar.date_time,
    coalesce(scalar.string_short, selected_variant.key)::varchar(256) AS string_short,
    scalar.string_text, choice.variant_id, coalesce(choice.variants_ids, ARRAY[]::uuid[]) AS variants_ids, entry.model_id
FROM cms.post_field_entries AS entry
LEFT JOIN cms.post_scalar_list_values AS scalar ON scalar.value_id = entry.id
LEFT JOIN cms.post_choice_values AS choice ON choice.value_id = entry.id
LEFT JOIN cms.meta_fields AS field ON field.id = entry.meta_field_id AND choice.variant_id IS NOT NULL
LEFT JOIN LATERAL (
    SELECT variant->>'Key' AS key
    FROM jsonb_array_elements(field.variants) AS variant
    WHERE (variant->>'Id')::uuid = choice.variant_id
    LIMIT 1
) AS selected_variant ON choice.variant_id IS NOT NULL
UNION ALL
SELECT id, post_id, meta_field_id, created_at, modified_at, type, "index", "bool", "int", "long", "float",
    "decimal", date_time, string_short::varchar(256), string_text, variant_id, variants_ids, model_id
FROM cms.read_post_single_values(NULL, NULL);

DROP FUNCTION cms.read_optional_post_scalar_values(uuid, uuid[], uuid[]);
