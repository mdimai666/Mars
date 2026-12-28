CREATE OR REPLACE FUNCTION cms.list_posts(actor jsonb, query jsonb DEFAULT '{}'::jsonb) RETURNS jsonb
    LANGUAGE plpgsql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    admin boolean := cms.context_is_admin(actor);
    requested_type text := query->>'type';
    type_id uuid;
    sort text := query->>'sort';
    descending boolean := coalesce(left(sort, 1) = '-', false);
    sort_key text := ltrim(sort, '-');
    sort_expression text;
    extension_table name;
    extension_column name;
    joins text := '';
    field_definition cms.meta_fields;
    filter_table name;
    filter_column name;
    range_type text;
    range_value text;
    range_values text[] := '{}';
    choice text;
    relation_ids uuid[];
    relation_fields uuid[] := '{}';
    relation_targets uuid[] := '{}';
    relation_start integer;
    filter record;
    created_limit timestamptz;
    created_limits timestamptz[] := '{}';
    conditions text := '';
    filter_ctes text := '';
    match_set text;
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
            SELECT definition.* INTO field_definition FROM cms.meta_fields AS definition
            WHERE definition.post_type_id = type_id AND definition.key = filter.key;
            IF NOT FOUND THEN
                CONTINUE;
            END IF;

            range_type := CASE field_definition.type
                WHEN 9 THEN 'integer' WHEN 11 THEN 'bigint' WHEN 13 THEN 'double precision'
                WHEN 15 THEN 'numeric' WHEN 16 THEN 'timestamp without time zone'
            END;
            IF filter.op IN ('gte', 'lte') AND range_type IS NOT NULL AND NOT field_definition.is_multiple THEN
                SELECT storage.table_name, physical.column_name INTO filter_table, filter_column
                FROM cms.post_type_field_storage AS physical JOIN cms.post_type_storage AS storage USING (post_type_id)
                WHERE physical.field_id = field_definition.id;
                IF FOUND THEN
                    -- A post has at most one extension row, so its bounds can share one join.
                    -- Each bound on a list still matches independently through the collection path.
                    range_value := nullif(regexp_replace(filter.raw, '^\s+|\s+$', '', 'g'), '');
                    IF field_definition.type = 15 THEN
                        range_value := replace(range_value, ',', '');
                    END IF;
                    BEGIN
                        EXECUTE format('SELECT $1::%s', range_type) USING range_value;
                    EXCEPTION WHEN data_exception THEN
                        conditions := conditions || ' AND false';
                        CONTINUE;
                    END;
                    IF range_value IS NULL THEN
                        conditions := conditions || ' AND false';
                        CONTINUE;
                    END IF;
                    IF joins = '' THEN
                        joins := format(' LEFT JOIN cms.%I AS extension ON extension.post_id = post.id ', filter_table);
                    END IF;
                    range_values := array_append(range_values, range_value);
                    conditions := conditions || format(' AND extension.%I %s $9[%s]::%s', filter_column,
                        CASE filter.op WHEN 'gte' THEN '>=' ELSE '<=' END, cardinality(range_values), range_type);
                    CONTINUE;
                END IF;
            END IF;

            IF filter.op = 'in' AND field_definition.type = 100
                AND (field_definition.model_name = 'Post' OR field_definition.model_name LIKE 'Post.%') THEN
                relation_ids := '{}';
                FOR choice IN
                    SELECT jsonb_array_elements_text(nullif(column_filters->(filter.ordinal::integer - 1)->'values', 'null'))
                LOOP
                    BEGIN
                        relation_ids := array_append(relation_ids, choice::uuid);
                    EXCEPTION WHEN invalid_text_representation THEN
                        CONTINUE;
                    END;
                END LOOP;

                -- Validate the requested targets once, before scanning references to them.
                SELECT array_agg(target.id) INTO relation_ids
                FROM cms.post_read_candidates AS target
                WHERE target.id = ANY(relation_ids)
                    AND cms.can_read_post(target.is_active, target.is_public, admin, (query->>'public_only')::boolean);
                IF relation_ids IS NULL THEN
                    conditions := conditions || ' AND false';
                    CONTINUE;
                END IF;

                relation_fields := array_append(relation_fields, field_definition.id);
                relation_start := cardinality(relation_targets) + 1;
                relation_targets := relation_targets || relation_ids;
                conditions := conditions || format(
                    ' AND post.id IN (SELECT stored.post_id FROM cms.post_reference_values AS stored
                        WHERE stored.field_id = $7[%s] AND stored.target_post_id = ANY ($8[%s:%s]))',
                    cardinality(relation_fields), relation_start, cardinality(relation_targets));
                CONTINUE;
            END IF;

            match_set := 'filter_' || filter.ordinal;
            filter_ctes := filter_ctes || format(
                '%I AS MATERIALIZED (SELECT matches.post_id
                    FROM cms.meta_fields AS field
                    CROSS JOIN LATERAL cms.read_post_filter_matches(field, $1->''filters''->%s->>''op'',
                        $1->''filters''->%s->>''value'', ARRAY(
                            SELECT jsonb_array_elements_text(nullif($1->''filters''->%s->''values'', ''null''))), $6, ($1->>''public_only'')::boolean) AS matches
                    WHERE field.post_type_id = $5 AND field.key = $1->''filters''->%s->>''key''), ',
                match_set, filter.ordinal - 1, filter.ordinal - 1, filter.ordinal - 1, filter.ordinal - 1);
            conditions := conditions || format(' AND post.id %s IN (SELECT post_id FROM %I)',
                CASE filter.op WHEN 'empty' THEN 'NOT' ELSE '' END, match_set);
        END IF;
    END LOOP;

    -- A page with a count shares one eligible set, including past the last row.
    -- Only the page (plus one lookahead ID) is transferred to the payload builder.
    EXECUTE format($sql$
        WITH %s eligible AS %sMATERIALIZED (
            SELECT post.id, %s AS sort_value
            FROM cms.post_read_candidates AS post
            JOIN core.users AS author ON author.id = post.user_id
            LEFT JOIN cms.post_statuses AS status ON status.id = post.status_id
            %s
            WHERE ($1->>'type' IS NULL OR post.type_name = $1->>'type')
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
              AND cms.can_read_post(post.is_active, post.is_public, $6, ($1->>'public_only')::boolean)
              %s
        )
        SELECT ARRAY(SELECT id FROM eligible ORDER BY sort_value %s NULLS LAST, id OFFSET $2 LIMIT $3),
            %s
        $sql$, filter_ctes, CASE WHEN include_total THEN '' ELSE 'NOT ' END,
        coalesce(sort_expression, 'post.created_at'), joins, conditions,
        CASE WHEN sort_expression IS NULL OR descending THEN 'DESC' ELSE 'ASC' END,
        CASE WHEN include_total THEN '(SELECT count(*)::int FROM eligible)' ELSE 'NULL::int' END)
    INTO ids, total USING query, page_offset, page_size::bigint + 1, created_limits, type_id, admin,
        relation_fields, relation_targets, range_values;

    RETURN jsonb_build_object(
        'items', cms.read_post_rows(actor, CASE WHEN page_size IS NULL THEN ids ELSE ids[1:page_size] END,
            coalesce((query->>'include_detail')::boolean, false),
            coalesce((query->>'include_detail')::boolean, false)
                OR coalesce((query->>'include_category')::boolean, false) OR query->>'category_id' IS NOT NULL,
            ARRAY(SELECT jsonb_array_elements_text(nullif(query->'meta_fields', 'null'))), (query->>'public_only')::boolean),
        'total', total, 'has_more', coalesce(cardinality(ids) > page_size, false)
    );
END;
$_$;

CREATE OR REPLACE FUNCTION cms.read_post_rows(actor jsonb, post_ids uuid[], include_detail boolean, include_categories boolean, grid_fields text[], public_only boolean DEFAULT false) RETURNS jsonb
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    WITH access AS MATERIALIZED (SELECT cms.context_is_admin(actor) AS admin),
    requested AS MATERIALIZED (
        SELECT post.*, page.ordinal
        FROM unnest(post_ids) WITH ORDINALITY AS page(id, ordinal)
        JOIN cms.post_read_candidates AS post USING (id)
        CROSS JOIN access
        WHERE cms.can_read_post(post.is_active, post.is_public, access.admin, public_only)
    ), fields AS MATERIALIZED (
        SELECT field.*
        FROM cms.meta_fields AS field
        WHERE field.post_type_id IN (SELECT post_type_id FROM requested)
          AND (include_detail OR (field.key = ANY(grid_fields) AND field.type <> 110))
    ), stored AS MATERIALIZED (
        SELECT value.*
        FROM cms.read_post_meta_values(post_ids, ARRAY(SELECT id FROM fields), false) AS value
        JOIN fields AS field ON field.id = value.meta_field_id
        CROSS JOIN access
        WHERE cms.can_read_relation(value.model_id, field.type, field.model_name, access.admin, public_only)
    ), details AS (
        SELECT value.post_id, jsonb_agg(
            to_jsonb(value) || jsonb_build_object('meta_field', to_jsonb(field))
            ORDER BY value."index", value.id
        ) AS values
        FROM stored AS value JOIN fields AS field ON field.id = value.meta_field_id
        WHERE include_detail
        GROUP BY value.post_id
    ), cells AS MATERIALIZED (
        -- Aggregate each cell before joining to the requested posts and fields.
        SELECT value.post_id, value.meta_field_id,
            jsonb_agg(to_jsonb(value) ORDER BY value."index", value.id) AS values,
            string_agg(target.title, ', ' ORDER BY value."index", value.id) AS post_titles
        FROM stored AS value
        JOIN fields AS field ON field.id = value.meta_field_id
        LEFT JOIN cms.posts AS target ON target.id = value.model_id AND field.type = 100
            AND (field.model_name = 'Post' OR field.model_name LIKE 'Post.%')
        WHERE field.key = ANY(grid_fields) AND field.type <> 110
        GROUP BY value.post_id, value.meta_field_id
    ), grid AS MATERIALIZED (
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
