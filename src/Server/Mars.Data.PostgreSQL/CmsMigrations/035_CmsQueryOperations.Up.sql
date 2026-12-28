-- Share the post candidates and public visibility rule with the existing grid.
CREATE VIEW cms.post_read_candidates AS
SELECT post.*, definition.type_name, cms.post_is_visible(post, definition, true) AS is_public
FROM cms.posts AS post
JOIN cms.post_types AS definition ON definition.id = post.post_type_id;

CREATE OR REPLACE FUNCTION cms.list_posts(actor jsonb, query jsonb DEFAULT '{}')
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
              AND (NOT coalesce(($1->>'public_only')::boolean, false) OR post.is_public)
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

-- Field names and operators are part of the QueryLang contract. Only identifiers
-- resolved from that contract or the CMS storage catalog enter the SQL statement.
CREATE FUNCTION cms.query_content(actor jsonb, source_key text, target_type uuid, query jsonb)
RETURNS SETOF jsonb
LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    allowed_fields text;
    source_sql text;
    key_column text := 'row.id';
    conditions text := ' WHERE true';
    extension_table name;
    extension_column name;
    extension_join text := '';
    field_name text;
    field_type text;
    column_sql text;
    value_sql text;
    comparison text;
    filter record;
    sort_sql text;
    request_sort text := query->>'sort';
    result_kind text := query->>'result';
    page_offset integer := coalesce((query->>'skip')::integer, 0);
    page_size integer := coalesce((query->>'take')::integer, 20);
    page_sql text;
    ids uuid[];
BEGIN
    IF result_kind IS NULL OR result_kind NOT IN ('List', 'First', 'Count', 'Any')
        OR page_offset < 0 OR page_size NOT BETWEEN 0 AND 100
        OR (result_kind IN ('Count', 'Any') AND page_offset <> 0) THEN
        RAISE EXCEPTION 'Unsupported CMS QueryLang result or page.' USING ERRCODE = '0A000';
    END IF;

    SELECT source.relation, source.fields INTO source_sql, allowed_fields
    FROM (VALUES
        ('post', 'cms.post_read_candidates AS row',
            'Id CreatedAt ModifiedAt DeletedAt Slug Title Content Excerpt LangCode UserId PostTypeId StatusId Version PostType.TypeName'),
        ('post_type', 'cms.post_types AS row', 'Id TypeName Title Disabled Visibility CreatedAt ModifiedAt'),
        ('post_category', 'cms.read_post_categories($2, NULL, NULL, NULL, NULL, NULL) AS row',
            'Id Slug Title CreatedAt ModifiedAt'),
        ('post_category_type', 'cms.read_post_category_types($2, NULL, NULL, NULL) AS row',
            'Id TypeName Title CreatedAt ModifiedAt'),
        ('nav_menu', 'cms.read_nav_menus($2, NULL, NULL) AS row', 'Id Slug Title Disabled CreatedAt ModifiedAt'),
        ('feedback', 'cms.read_feedbacks($2, NULL, NULL, NULL, false) AS row',
            'Id Title Content Email Phone IsRead CreatedAt ModifiedAt'),
        ('post_status', 'cms.post_statuses AS row', 'Id PostTypeId Title Slug'),
        ('post_type_presentation', 'cms.post_type_presentations AS row', 'PostTypeId'),
        ('post_field', 'cms.meta_fields AS row', 'Id PostTypeId Key Title'),
        ('non_post_field', 'public.meta_fields AS row', 'Id Key Title'),
        ('post_category_value', 'cms.post_category_meta_values AS row', 'Id PostCategoryId MetaFieldId'),
        ('meta_sequence', '(SELECT * FROM public.meta_sequences UNION ALL SELECT * FROM cms.meta_sequences) AS row',
            'Id MetaFieldId ScopeKey LastValue'),
        ('post_value', 'cms.post_read_candidates AS post
             CROSS JOIN LATERAL cms.read_post_meta_values(ARRAY[post.id], NULL, true) AS row',
            'Id PostId MetaFieldId')
    ) AS source(key, relation, fields)
    WHERE source.key = source_key;

    IF NOT FOUND OR (target_type IS NOT NULL AND source_key <> 'post') THEN
        RAISE EXCEPTION 'Unsupported CMS QueryLang source: %.', source_key USING ERRCODE = '0A000';
    END IF;

    IF source_key = 'post_type_presentation' THEN
        key_column := 'row.post_type_id';
    END IF;
    IF source_key = 'post' THEN
        conditions := conditions || ' AND ($3 IS NULL OR row.post_type_id = $3)
            AND (NOT coalesce(($1->>''public_only'')::boolean, false) OR row.is_public)';
    END IF;

    FOR filter IN
        SELECT item.value->>'field' AS field, item.value->>'op' AS op,
            item.value->'value' AS value, (item.ordinal - 1)::integer AS position
        FROM jsonb_array_elements(coalesce(query->'filters', '[]')) WITH ORDINALITY AS item(value, ordinal)
        UNION ALL
        SELECT request_sort, NULL, NULL, NULL WHERE request_sort IS NOT NULL
    LOOP
        field_name := filter.field;
        IF field_name = ANY(string_to_array(allowed_fields, ' ')) THEN
            column_sql := CASE field_name
                WHEN 'PostType.TypeName' THEN 'row.type_name'
                ELSE format('row.%I', lower(regexp_replace(field_name, '([a-z])([A-Z])', '\1_\2', 'g')))
            END;
            field_type := CASE field_name
                WHEN 'Id' THEN 'uuid'
                WHEN 'UserId' THEN 'uuid'
                WHEN 'PostTypeId' THEN 'uuid'
                WHEN 'StatusId' THEN 'uuid'
                WHEN 'PostId' THEN 'uuid'
                WHEN 'PostCategoryId' THEN 'uuid'
                WHEN 'MetaFieldId' THEN 'uuid'
                WHEN 'Visibility' THEN 'integer'
                WHEN 'Version' THEN 'bigint'
                WHEN 'LastValue' THEN 'bigint'
                WHEN 'CreatedAt' THEN 'timestamptz'
                WHEN 'ModifiedAt' THEN 'timestamptz'
                WHEN 'DeletedAt' THEN 'timestamptz'
                WHEN 'Disabled' THEN 'boolean'
                WHEN 'IsRead' THEN 'boolean'
                ELSE 'text'
            END;
        ELSE
            SELECT storage.table_name, physical.column_name, format_type(attribute.atttypid, NULL)
            INTO extension_table, extension_column, field_type
            FROM cms.post_type_storage AS storage
            JOIN cms.post_type_field_storage AS physical USING (post_type_id)
            JOIN cms.meta_fields AS definition ON definition.id = physical.field_id
            JOIN pg_attribute AS attribute
                ON attribute.attrelid = to_regclass(format('cms.%I', storage.table_name))
                AND attribute.attname = physical.column_name AND NOT attribute.attisdropped
            WHERE storage.post_type_id = target_type AND definition.key = field_name;
            IF field_type IS NULL THEN
                RAISE EXCEPTION 'Unsupported CMS QueryLang field: %.', field_name USING ERRCODE = '0A000';
            END IF;
            extension_join := format(' LEFT JOIN cms.%I AS extension ON extension.post_id = row.id', extension_table);
            column_sql := format('extension.%I', extension_column);
            IF field_type = 'character varying' THEN
                field_type := 'text';
            END IF;
        END IF;

        IF filter.position IS NULL THEN
            sort_sql := format('%s %s NULLS LAST, %s', column_sql,
                CASE WHEN (query->>'descending')::boolean THEN 'DESC' ELSE 'ASC' END, key_column);
            CONTINUE;
        END IF;

        value_sql := format('(($1->''filters''->%s->>''value'')::%s)', filter.position, field_type);
        IF source_key = 'post' AND field_name = 'Slug' AND filter.op IN ('==', '!=') THEN
            column_sql := 'lower(' || column_sql || ')';
            value_sql := 'lower(' || value_sql || ')';
        END IF;
        comparison := CASE filter.op
            WHEN '==' THEN '='
            WHEN '!=' THEN 'IS DISTINCT FROM'
            WHEN '>' THEN '>'
            WHEN '>=' THEN '>='
            WHEN '<' THEN '<'
            WHEN '<=' THEN '<='
        END;
        IF filter.value = 'null'::jsonb AND filter.op IN ('==', '!=') THEN
            conditions := conditions || CASE filter.op
                WHEN '==' THEN format(' AND %s IS NULL', column_sql)
                WHEN '!=' THEN format(' AND %s IS NOT NULL', column_sql)
            END;
        ELSIF comparison IS NOT NULL AND filter.value <> 'null'::jsonb THEN
            conditions := conditions || format(' AND %s %s %s', column_sql, comparison, value_sql);
        ELSIF filter.op = 'Contains' AND field_type = 'text' AND jsonb_typeof(filter.value) = 'string' THEN
            conditions := conditions || format(' AND strpos(%s, %s) > 0', column_sql, value_sql);
        ELSE
            RAISE EXCEPTION 'Unsupported CMS QueryLang comparison % for %.', filter.op, field_name USING ERRCODE = '0A000';
        END IF;
    END LOOP;

    source_sql := ' FROM ' || source_sql || extension_join || conditions;
    IF result_kind = 'Count' THEN
        RETURN QUERY EXECUTE 'SELECT to_jsonb(count(*)::integer)' || source_sql USING query, actor, target_type;
        RETURN;
    ELSIF result_kind = 'Any' THEN
        RETURN QUERY EXECUTE 'SELECT to_jsonb(EXISTS (SELECT 1' || source_sql || '))' USING query, actor, target_type;
        RETURN;
    END IF;

    IF result_kind = 'First' THEN
        page_size := least(page_size, 1);
    END IF;
    page_sql := source_sql || format(' ORDER BY %s OFFSET $4 LIMIT $5', coalesce(sort_sql, key_column));

    CASE source_key
        WHEN 'post' THEN
            EXECUTE 'SELECT ARRAY(SELECT row.id' || page_sql || ')'
                INTO ids USING query, actor, target_type, page_offset, page_size;
            IF cardinality(ids) > 0 THEN
                RETURN QUERY SELECT value
                    FROM cms.read_posts_for_query(actor, NULL, ids, target_type IS NOT NULL) AS value
                    ORDER BY array_position(ids, (value->>'id')::uuid);
            END IF;
        WHEN 'post_type' THEN
            EXECUTE 'SELECT ARRAY(SELECT row.id' || page_sql || ')'
                INTO ids USING query, actor, target_type, page_offset, page_size;
            RETURN QUERY SELECT value
                FROM unnest(ids) WITH ORDINALITY AS page(id, ordinal)
                CROSS JOIN LATERAL cms.read_post_type_definitions(actor, page.id, NULL) AS value
                ORDER BY page.ordinal;
        WHEN 'post_category', 'post_category_type', 'nav_menu', 'feedback' THEN
            RETURN QUERY EXECUTE 'SELECT to_jsonb(row.id)' || page_sql
                USING query, actor, target_type, page_offset, page_size;
        ELSE
            -- Apply the page before building metadata payloads, including the field definition.
            column_sql := 'to_jsonb(row)';
            IF source_key IN ('post_value', 'post_category_value') THEN
                column_sql := column_sql || format(' || jsonb_build_object(''meta_field'',
                    (SELECT to_jsonb(field) FROM %I.meta_fields AS field WHERE field.id = row.meta_field_id))',
                    CASE source_key WHEN 'post_value' THEN 'cms' ELSE 'public' END);
            END IF;
            RETURN QUERY EXECUTE 'SELECT ' || column_sql || page_sql
                USING query, actor, target_type, page_offset, page_size;
    END CASE;
END;
$$;

DROP FUNCTION cms.read_metadata_for_query(jsonb, text);
