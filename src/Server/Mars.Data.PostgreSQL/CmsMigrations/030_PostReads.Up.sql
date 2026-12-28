-- The existing CMS API includes component and disabled types. Public-only consumers can
-- request the narrower scope explicitly. Role-based authorization belongs to stage 8.
CREATE FUNCTION cms.post_is_visible(post cms.posts, definition cms.post_types, public_only boolean)
RETURNS boolean LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT NOT coalesce(public_only, false)
        OR (definition.visibility = 0 AND NOT definition.disabled AND post.deleted_at IS NULL)
$$;

-- Build payloads only for the selected IDs. Fetch typed metadata once for the whole page.
CREATE FUNCTION cms.read_post_rows(
    post_ids uuid[], include_detail boolean, include_categories boolean,
    grid_fields text[], retain_unresolved boolean DEFAULT false)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    WITH requested AS MATERIALIZED (
        SELECT post.*, page.ordinal
        FROM unnest(post_ids) WITH ORDINALITY AS page(id, ordinal)
        JOIN cms.posts AS post USING (id)
    ), fields AS MATERIALIZED (
        SELECT field.*
        FROM cms.meta_fields AS field
        WHERE field.post_type_id IN (SELECT post_type_id FROM requested)
          AND (include_detail OR (field.key = ANY(grid_fields) AND field.type <> 110))
    ), stored AS MATERIALIZED (
        SELECT value.*
        FROM cms.read_post_meta_values(post_ids, ARRAY(SELECT id FROM fields), retain_unresolved) AS value
    ), details AS (
        SELECT value.post_id, jsonb_agg(
            to_jsonb(value) || jsonb_build_object('meta_field', to_jsonb(field))
            ORDER BY value."index", value.id
        ) AS values
        FROM stored AS value JOIN fields AS field ON field.id = value.meta_field_id
        WHERE include_detail
        GROUP BY value.post_id
    ), cells AS (
        SELECT value.post_id, value.meta_field_id,
            jsonb_agg(to_jsonb(value) ORDER BY value."index", value.id) AS values,
            string_agg(target.title, ', ' ORDER BY value."index", value.id) AS post_titles
        FROM stored AS value
        JOIN fields AS field ON field.id = value.meta_field_id
        LEFT JOIN cms.posts AS target ON target.id = value.model_id AND field.type = 100
            AND (field.model_name = 'Post' OR field.model_name LIKE 'Post.%')
        WHERE field.key = ANY(grid_fields) AND field.type <> 110
        GROUP BY value.post_id, value.meta_field_id
    ), grid AS (
        SELECT post.id, jsonb_agg(jsonb_build_object(
            'field', to_jsonb(field), 'values', coalesce(cells.values, '[]'::jsonb),
            'post_titles', cells.post_titles
        ) ORDER BY field.key) AS columns
        FROM requested AS post JOIN fields AS field ON field.post_type_id = post.post_type_id
        LEFT JOIN cells ON cells.post_id = post.id AND cells.meta_field_id = field.id
        WHERE field.key = ANY(grid_fields) AND field.type <> 110
        GROUP BY post.id
    ), categories AS (
        SELECT link.post_id, jsonb_agg(to_jsonb(category) ORDER BY category.id) AS items
        FROM requested AS post
        JOIN cms.post_post_categories_entity AS link ON link.post_id = post.id
        JOIN cms.post_categories AS category ON category.id = link.post_category_id
        WHERE include_categories
        GROUP BY link.post_id
    )
    SELECT coalesce(jsonb_agg(
        jsonb_build_object(
            'id', post.id, 'title', post.title, 'slug', post.slug, 'tags', post.tags,
            'created_at', post.created_at, 'modified_at', post.modified_at, 'version', post.version,
            'post_type_id', post.post_type_id,
            'post_type', jsonb_build_object('type_name', definition.type_name, 'enabled_features', definition.enabled_features),
            'post_status', CASE WHEN status.id IS NOT NULL THEN jsonb_build_object('slug', status.slug, 'title', status.title) END,
            'user', jsonb_build_object('id', author.id, 'user_name', author.user_name, 'first_name', author.first_name, 'last_name', author.last_name),
            'categories', CASE WHEN include_categories THEN coalesce(categories.items, '[]'::jsonb) END,
            'grid_columns', grid.columns
        ) || CASE WHEN include_detail THEN jsonb_build_object(
            'content', post.content, 'excerpt', post.excerpt, 'lang_code', post.lang_code,
            'meta_values', coalesce(details.values, '[]'::jsonb)
        ) ELSE '{}'::jsonb END
        ORDER BY post.ordinal
    ), '[]'::jsonb)
    FROM requested AS post
    JOIN cms.post_types AS definition ON definition.id = post.post_type_id
    JOIN core.users AS author ON author.id = post.user_id
    LEFT JOIN cms.post_statuses AS status ON status.id = post.status_id
    LEFT JOIN details ON details.post_id = post.id
    LEFT JOIN grid ON grid.id = post.id
    LEFT JOIN categories ON categories.post_id = post.id
$$;

CREATE FUNCTION cms.read_post(
    post_id uuid DEFAULT NULL, type_name text DEFAULT NULL, slug text DEFAULT NULL,
    include_detail boolean DEFAULT true, public_only boolean DEFAULT false)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT cms.read_post_rows(ARRAY(
        SELECT post.id
        FROM cms.posts AS post JOIN cms.post_types AS definition ON definition.id = post.post_type_id
        WHERE (post_id IS NULL OR post.id = post_id)
          AND (read_post.type_name IS NULL OR definition.type_name = read_post.type_name)
          AND (read_post.slug IS NULL OR lower(post.slug) = lower(read_post.slug))
          AND cms.post_is_visible(post, definition, public_only)
        ORDER BY post.created_at, post.id
        LIMIT 1
    ), include_detail, include_detail, NULL)->0
$$;

CREATE FUNCTION cms.read_post_form(post_id uuid)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT (cms.read_post_rows(ARRAY[post.id], true, true, NULL, true)->0)
        || jsonb_build_object('type_definition', definition)
    FROM cms.posts AS post
    CROSS JOIN LATERAL cms.read_post_type_definitions(post.post_type_id, NULL) AS definition
    WHERE post.id = post_id
$$;

-- Filter parameters are parsed once per filter. Invalid meta comparisons match no rows.
CREATE FUNCTION cms.read_post_filter_matches(field cms.meta_fields, filter_op text, raw text, choices text[])
RETURNS TABLE(post_id uuid) LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    comparison text;
    operand text;
    predicate text;
    relation_ids uuid[] := '{}';
    choice text;
    source_sql text;
BEGIN
    raw := nullif(regexp_replace(raw, '^\s+|\s+$', '', 'g'), '');
    IF field.type IN (30, 31, 100, 101, 102) AND filter_op = 'in' THEN
        FOREACH choice IN ARRAY coalesce(choices, '{}'::text[]) LOOP
            BEGIN
                relation_ids := array_append(relation_ids, choice::uuid);
            EXCEPTION WHEN invalid_text_representation THEN
                CONTINUE;
            END;
        END LOOP;
    END IF;

    IF NOT field.is_multiple AND field.type IN (3, 9, 11, 13, 15, 16, 18, 28) THEN
        source_sql := 'SELECT post_id, "bool", "int", "long", "float", "decimal", date_time,
            string_short, string_text, NULL::uuid AS variant_id, ARRAY[]::uuid[] AS variants_ids,
            NULL::uuid AS model_id FROM cms.read_post_scalar_values($1, ARRAY[$2], NULL)';
    ELSE
        source_sql := 'SELECT * FROM cms.read_post_collections(NULL, ARRAY[$2])';
    END IF;

    IF filter_op IN ('empty', 'notEmpty') THEN
        predicate := CASE field.type
            WHEN 3 THEN 'v."bool" IS NOT NULL'
            WHEN 9 THEN 'v."int" IS NOT NULL'
            WHEN 11 THEN 'v."long" IS NOT NULL'
            WHEN 13 THEN 'v."float" IS NOT NULL'
            WHEN 15 THEN 'v."decimal" IS NOT NULL'
            WHEN 16 THEN 'v.date_time IS NOT NULL'
            WHEN 18 THEN 'v.string_short IS NOT NULL'
            WHEN 28 THEN 'v.string_text IS NOT NULL'
            WHEN 30 THEN 'v.variant_id IS NOT NULL'
            WHEN 31 THEN 'cardinality(v.variants_ids) > 0'
            WHEN 100 THEN 'v.model_id IS NOT NULL'
            WHEN 101 THEN 'v.model_id IS NOT NULL'
            WHEN 102 THEN 'v.model_id IS NOT NULL'
        END;
    ELSIF filter_op = 'in' THEN
        predicate := CASE field.type
            WHEN 30 THEN 'v.variant_id = ANY($5)'
            WHEN 31 THEN 'v.variants_ids && $5'
            WHEN 100 THEN 'v.model_id = ANY($5)'
            WHEN 101 THEN 'v.model_id = ANY($5)'
            WHEN 102 THEN 'v.model_id = ANY($5)'
            WHEN 18 THEN 'v.string_short = ANY($4)'
        END;
    ELSIF filter_op IN ('eq', 'contains') AND raw IS NOT NULL THEN
        operand := CASE field.type
            WHEN 18 THEN 'v.string_short'
            WHEN 28 THEN 'v.string_text'
            WHEN 30 THEN '(SELECT variant->>''Key'' FROM jsonb_array_elements($6) AS variant WHERE (variant->>''Id'')::uuid = v.variant_id)'
        END;
        IF operand IS NOT NULL THEN
            predicate := operand || CASE filter_op WHEN 'eq' THEN ' = $3' ELSE ' ILIKE ''%'' || $3 || ''%''' END;
        END IF;
    ELSIF filter_op IN ('gte', 'lte') AND raw IS NOT NULL THEN
        comparison := CASE filter_op WHEN 'gte' THEN ' >= ' ELSE ' <= ' END;
        predicate := CASE field.type
            WHEN 9 THEN 'v."int"' || comparison || '$3::integer'
            WHEN 11 THEN 'v."long"' || comparison || '$3::bigint'
            WHEN 13 THEN 'v."float"' || comparison || '$3::double precision'
            WHEN 15 THEN 'v."decimal"' || comparison || 'replace($3, '','', '''')::numeric'
            WHEN 16 THEN 'v.date_time' || comparison || '$3::timestamp'
        END;
    END IF;

    IF predicate IS NOT NULL THEN
        RETURN QUERY EXECUTE 'SELECT DISTINCT v.post_id FROM (' || source_sql || ') AS v WHERE ' || predicate
            USING field.post_type_id, field.id, raw, choices, relation_ids, field.variants;
    END IF;
EXCEPTION WHEN data_exception THEN
    RETURN;
END;
$$;

CREATE FUNCTION cms.list_posts(query jsonb DEFAULT '{}')
RETURNS jsonb LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    requested_type text := query->>'type';
    type_id uuid;
    sort text := query->>'sort';
    descending boolean := coalesce(left(sort, 1) = '-', false);
    sort_key text := ltrim(sort, '-');
    sort_expression text;
    extension_table name;
    extension_column name;
    joins text := '';
    filter record;
    created_limit timestamptz;
    created_limits timestamptz[] := '{}';
    conditions text := '';
    column_filters jsonb := coalesce(nullif(query->'filters', 'null'), '[]');
    include_total boolean := coalesce((query->>'include_total_count')::boolean, true);
    page_offset integer := greatest((query->>'skip')::integer, 0);
    page_size integer := (query->>'take')::integer;
    ids uuid[];
    total integer;
BEGIN
    SELECT definition.id INTO type_id FROM cms.post_types AS definition WHERE definition.type_name = requested_type;

    IF left(sort_key, 5) = 'meta.' THEN
        SELECT storage.table_name, physical.column_name INTO extension_table, extension_column
        FROM cms.post_type_storage AS storage
        JOIN cms.post_type_field_storage AS physical USING (post_type_id)
        JOIN cms.meta_fields AS definition ON definition.id = physical.field_id
        WHERE storage.post_type_id = type_id AND definition.key = substr(sort_key, 6);
        IF FOUND THEN
            joins := format(' LEFT JOIN cms.%I AS extension ON extension.post_id = post.id ', extension_table);
            sort_expression := format('extension.%I', extension_column);
        END IF;
    ELSE
        sort_expression := CASE lower(sort_key)
            WHEN 'id' THEN 'post.id'
            WHEN 'createdat' THEN 'post.created_at'
            WHEN 'modifiedat' THEN 'post.modified_at'
            WHEN 'slug' THEN 'post.slug'
            WHEN 'title' THEN 'post.title'
            WHEN 'tags' THEN 'post.tags'
            WHEN 'author' THEN 'author.user_name'
            WHEN 'status' THEN 'status.slug'
            WHEN 'categories' THEN '(SELECT category.slug FROM cms.post_post_categories_entity AS link
                JOIN cms.post_categories AS category ON category.id = link.post_category_id
                WHERE link.post_id = post.id ORDER BY category.id LIMIT 1)'
        END;
    END IF;

    FOR filter IN
        SELECT item.ordinal, item.value->>'key' AS key, item.value->>'op' AS op, item.value->>'value' AS raw
        FROM jsonb_array_elements(column_filters) WITH ORDINALITY AS item(value, ordinal)
    LOOP
        IF nullif(filter.key, '') IS NULL OR nullif(filter.op, '') IS NULL THEN
            CONTINUE;
        END IF;

        IF filter.key IN ('title', 'author') AND filter.op = 'contains' AND filter.raw ~ '\S' THEN
            conditions := conditions || format(
                ' AND %s ILIKE ''%%'' || regexp_replace($1->''filters''->%s->>''value'', ''^\s+|\s+$'', '''', ''g'') || ''%%''',
                CASE filter.key WHEN 'title' THEN 'post.title' ELSE 'author.user_name' END, filter.ordinal - 1);
        ELSIF filter.key = 'created_at' AND filter.op IN ('gte', 'lte') THEN
            BEGIN
                created_limit := nullif(filter.raw, '')::timestamptz;
                IF created_limit IS NOT NULL THEN
                    created_limits := array_append(created_limits, created_limit);
                    conditions := conditions || format(' AND post.created_at %s $4[%s]',
                        CASE filter.op WHEN 'gte' THEN '>=' ELSE '<=' END, cardinality(created_limits));
                END IF;
            EXCEPTION WHEN data_exception THEN
                NULL;
            END;
        ELSIF filter.key = 'status' AND filter.op = 'in'
            AND jsonb_typeof(column_filters->(filter.ordinal::integer - 1)->'values') = 'array'
            AND jsonb_array_length(column_filters->(filter.ordinal::integer - 1)->'values') > 0 THEN
            conditions := conditions || format(
                ' AND status.slug IN (SELECT jsonb_array_elements_text($1->''filters''->%s->''values''))', filter.ordinal - 1);
        ELSIF filter.key NOT IN ('title', 'author', 'created_at', 'status', 'categories') THEN
            IF EXISTS (SELECT FROM cms.meta_fields AS definition
                WHERE definition.post_type_id = type_id AND definition.key = filter.key) THEN
                conditions := conditions || format(
                    ' AND post.id %s IN (SELECT matches.post_id
                        FROM cms.meta_fields AS field
                        CROSS JOIN LATERAL cms.read_post_filter_matches(field, $1->''filters''->%s->>''op'',
                            $1->''filters''->%s->>''value'', ARRAY(
                                SELECT jsonb_array_elements_text(nullif($1->''filters''->%s->''values'', ''null'')))) AS matches
                        WHERE field.post_type_id = $5 AND field.key = $1->''filters''->%s->>''key'')',
                    CASE filter.op WHEN 'empty' THEN 'NOT' ELSE '' END,
                    filter.ordinal - 1, filter.ordinal - 1, filter.ordinal - 1, filter.ordinal - 1);
            END IF;
        END IF;
    END LOOP;

    -- Count and page use the same filter and statement snapshot, even past the last row.
    -- Only the page (plus one lookahead ID) is transferred to the payload builder.
    EXECUTE format($sql$
        WITH eligible AS NOT MATERIALIZED (
            SELECT post.id, %s AS sort_value
            FROM cms.posts AS post
            JOIN cms.post_types AS definition ON definition.id = post.post_type_id
            JOIN core.users AS author ON author.id = post.user_id
            LEFT JOIN cms.post_statuses AS status ON status.id = post.status_id
            %s
            WHERE ($1->>'type' IS NULL OR definition.type_name = $1->>'type')
              AND ($1->>'ids' IS NULL OR post.id IN (SELECT jsonb_array_elements_text(nullif($1->'ids', 'null'))::uuid))
              AND ($1->>'search' IS NULL OR post.id::text ILIKE $1->>'search'
                   OR post.slug ILIKE '%%' || ($1->>'search') || '%%'
                   OR post.title ILIKE '%%' || ($1->>'search') || '%%')
              AND ($1->>'category_id' IS NULL OR EXISTS (
                  SELECT FROM cms.post_post_categories_entity AS link
                  JOIN cms.post_categories AS category ON category.id = link.post_category_id
                  WHERE link.post_id = post.id AND (
                      category.id = ($1->>'category_id')::uuid OR
                      (coalesce(($1->>'filter_include_descendants_categories')::boolean, false)
                       AND ($1->>'category_id')::uuid = ANY(category.path_ids))
                  )
              ))
              AND cms.post_is_visible(post, definition, ($1->>'public_only')::boolean)
              %s
        )
        SELECT ARRAY(SELECT id FROM eligible ORDER BY sort_value %s NULLS LAST, id OFFSET $2 LIMIT $3),
            %s
        $sql$, coalesce(sort_expression, 'post.created_at'), joins, conditions,
        CASE WHEN sort_expression IS NULL OR descending THEN 'DESC' ELSE 'ASC' END,
        CASE WHEN include_total THEN '(SELECT count(*)::int FROM eligible)' ELSE 'NULL::int' END)
    INTO ids, total USING query, page_offset, page_size::bigint + 1, created_limits, type_id;

    RETURN jsonb_build_object(
        'items', cms.read_post_rows(CASE WHEN page_size IS NULL THEN ids ELSE ids[1:page_size] END,
            coalesce((query->>'include_detail')::boolean, false),
            coalesce((query->>'include_detail')::boolean, false)
                OR coalesce((query->>'include_category')::boolean, false) OR query->>'category_id' IS NOT NULL,
            ARRAY(SELECT jsonb_array_elements_text(nullif(query->'meta_fields', 'null')))),
        'total', total, 'has_more', coalesce(cardinality(ids) > page_size, false)
    );
END;
$$;

CREATE FUNCTION cms.read_post_grid(query jsonb)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT cms.list_posts(query)
$$;

CREATE FUNCTION cms.post_slug_occupied(type_name text, slug text, except_id uuid DEFAULT NULL)
RETURNS boolean LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT EXISTS (
        SELECT FROM cms.posts AS post JOIN cms.post_types AS definition ON definition.id = post.post_type_id
        WHERE definition.type_name = post_slug_occupied.type_name AND lower(post.slug) = lower(post_slug_occupied.slug)
          AND (except_id IS NULL OR post.id <> except_id)
    )
$$;

CREATE FUNCTION cms.count_posts_by_type(type_id uuid)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.posts WHERE post_type_id = type_id
$$;
