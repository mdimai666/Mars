CREATE OR REPLACE VIEW cms.post_read_candidates AS
SELECT post.*, definition.type_name, cms.post_is_visible(post, definition, true) AS is_public,
    NOT definition.disabled AND post.deleted_at IS NULL AS is_active
FROM cms.posts AS post
JOIN cms.post_types AS definition ON definition.id = post.post_type_id;

-- Active component rows are available to ordinary readers, including embedded models.
-- public_only limits every actor to active posts of public types.
CREATE FUNCTION cms.can_read_post(is_active boolean, is_public boolean, admin boolean, public_only boolean)
RETURNS boolean LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT CASE WHEN coalesce(public_only, false) THEN is_public ELSE is_active OR admin END
$$;

CREATE FUNCTION cms.can_read_public_menu(disabled boolean, tags varchar[])
RETURNS boolean LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT NOT disabled AND NOT ('system' = ANY(tags))
$$;

CREATE FUNCTION cms.can_read_relation(target uuid, field_type integer, model text, admin boolean, public_only boolean)
RETURNS boolean LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT CASE
        WHEN target IS NULL OR field_type <> 100 THEN true
        WHEN model = 'Post' OR model LIKE 'Post.%' THEN EXISTS (
            SELECT FROM cms.post_read_candidates AS post WHERE post.id = target
                AND cms.can_read_post(post.is_active, post.is_public, admin, public_only)
        )
        WHEN model = 'Feedback' THEN admin AND NOT coalesce(public_only, false)
        WHEN model = 'NavMenu' THEN (admin AND NOT coalesce(public_only, false)) OR EXISTS (
            SELECT FROM cms.nav_menus AS menu WHERE menu.id = target AND cms.can_read_public_menu(menu.disabled, menu.tags)
        )
        ELSE true
    END
$$;

CREATE FUNCTION cms.read_post_rows(
    actor jsonb, post_ids uuid[], include_detail boolean, include_categories boolean,
    grid_fields text[], public_only boolean DEFAULT false)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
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

CREATE FUNCTION cms.read_post_filter_matches(field cms.meta_fields, filter_op text, raw text, choices text[], admin boolean, public_only boolean)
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
        RETURN QUERY EXECUTE 'SELECT DISTINCT v.post_id FROM (' || source_sql || ') AS v WHERE (' || predicate ||
            ') AND cms.can_read_relation(v.model_id, $7, $8, $9, $10)'
            USING field.post_type_id, field.id, raw, choices, relation_ids, field.variants,
                  field.type, field.model_name, admin, public_only;
    END IF;
EXCEPTION WHEN data_exception THEN
    RETURN;
END;
$$;

CREATE OR REPLACE FUNCTION cms.read_post_types(actor jsonb)
RETURNS TABLE (
    id uuid, created_at timestamptz, modified_at timestamptz, disabled boolean, enabled_features jsonb,
    image_field_key varchar, options jsonb, tags varchar[], title text, type_name varchar, visibility integer, xmin xid
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT post_type.id, post_type.created_at, post_type.modified_at, post_type.disabled, post_type.enabled_features,
        post_type.image_field_key, post_type.options, post_type.tags, post_type.title, post_type.type_name,
        post_type.visibility, post_type.xmin
    FROM cms.post_types AS post_type
    WHERE NOT post_type.disabled OR (SELECT cms.context_is_admin(actor));
$$;

CREATE OR REPLACE FUNCTION cms.read_post_type_definitions(actor jsonb, target_type uuid, target_name text)
RETURNS SETOF jsonb
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT jsonb_build_object(
        'type', to_jsonb(post_type) || jsonb_build_object('version', post_type.xmin::text::bigint),
        'fields', coalesce((SELECT jsonb_agg(to_jsonb(field) ORDER BY field."order", field.id)
                            FROM cms.meta_fields AS field WHERE field.post_type_id = post_type.id), '[]'::jsonb),
        'statuses', coalesce((SELECT jsonb_agg(to_jsonb(status) ORDER BY status."order", status.id)
                              FROM cms.post_statuses AS status WHERE status.post_type_id = post_type.id), '[]'::jsonb),
        'presentation', (SELECT to_jsonb(presentation)
                         FROM cms.post_type_presentations AS presentation WHERE presentation.post_type_id = post_type.id)
    )
    FROM cms.post_types AS post_type
    WHERE (NOT post_type.disabled OR (SELECT cms.context_is_admin(actor)))
      AND (target_type IS NULL OR post_type.id = target_type)
      AND (target_name IS NULL OR post_type.type_name = target_name)
    ORDER BY post_type.created_at DESC, post_type.id;
$$;

CREATE OR REPLACE FUNCTION cms.read_post(
    actor jsonb, post_id uuid DEFAULT NULL, type_name text DEFAULT NULL, slug text DEFAULT NULL,
    include_detail boolean DEFAULT true, public_only boolean DEFAULT false)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT cms.read_post_rows(actor, ARRAY(
        SELECT post.id
        FROM cms.post_read_candidates AS post
        WHERE (post_id IS NULL OR post.id = post_id)
          AND (read_post.type_name IS NULL OR post.type_name = read_post.type_name)
          AND (read_post.slug IS NULL OR lower(post.slug) = lower(read_post.slug))
          AND cms.can_read_post(post.is_active, post.is_public, (SELECT cms.context_is_admin(actor)), public_only)
        ORDER BY post.created_at, post.id
        LIMIT 1
    ), include_detail, include_detail, NULL, public_only)->0
$$;

CREATE OR REPLACE FUNCTION cms.read_post_form(actor jsonb, post_id uuid)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT (cms.read_post_rows(actor, ARRAY[post.id], true, true, NULL)->0)
        || jsonb_build_object('type_definition', definition)
    FROM cms.post_read_candidates AS post
    CROSS JOIN LATERAL cms.read_post_type_definitions(actor, post.post_type_id, NULL) AS definition
    WHERE post.id = post_id
        AND cms.can_read_post(post.is_active, post.is_public, (SELECT cms.context_is_admin(actor)), false)
$$;

CREATE OR REPLACE FUNCTION cms.list_posts(actor jsonb, query jsonb DEFAULT '{}')
RETURNS jsonb LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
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
                                SELECT jsonb_array_elements_text(nullif($1->''filters''->%s->''values'', ''null''))), $6, ($1->>''public_only'')::boolean) AS matches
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
              AND cms.can_read_post(post.is_active, post.is_public, $6, ($1->>'public_only')::boolean)
              %s
        )
        SELECT ARRAY(SELECT id FROM eligible ORDER BY sort_value %s NULLS LAST, id OFFSET $2 LIMIT $3),
            %s
        $sql$, coalesce(sort_expression, 'post.created_at'), joins, conditions,
        CASE WHEN sort_expression IS NULL OR descending THEN 'DESC' ELSE 'ASC' END,
        CASE WHEN include_total THEN '(SELECT count(*)::int FROM eligible)' ELSE 'NULL::int' END)
    INTO ids, total USING query, page_offset, page_size::bigint + 1, created_limits, type_id, admin;

    RETURN jsonb_build_object(
        'items', cms.read_post_rows(actor, CASE WHEN page_size IS NULL THEN ids ELSE ids[1:page_size] END,
            coalesce((query->>'include_detail')::boolean, false),
            coalesce((query->>'include_detail')::boolean, false)
                OR coalesce((query->>'include_category')::boolean, false) OR query->>'category_id' IS NOT NULL,
            ARRAY(SELECT jsonb_array_elements_text(nullif(query->'meta_fields', 'null'))), (query->>'public_only')::boolean),
        'total', total, 'has_more', coalesce(cardinality(ids) > page_size, false)
    );
END;
$$;

CREATE OR REPLACE FUNCTION cms.read_nav_menus(actor jsonb, menu_ids uuid[], search_pattern text)
RETURNS TABLE (
    id uuid, created_at timestamptz, modified_at timestamptz, title varchar, slug varchar, disabled boolean,
    tags varchar[], menu_items jsonb, class varchar, style varchar, roles varchar[], roles_inverse boolean
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT menu.id, menu.created_at, menu.modified_at, menu.title, menu.slug, menu.disabled,
        menu.tags,
        CASE WHEN access.admin THEN menu.menu_items ELSE coalesce((
            SELECT jsonb_agg(entry.item ORDER BY entry.position)
            FROM jsonb_array_elements(menu.menu_items) WITH ORDINALITY AS entry(item, position)
            WHERE NOT coalesce((entry.item->>'Disabled')::boolean, false)
        ), '[]'::jsonb) END, menu.class, menu.style, menu.roles, menu.roles_inverse
    FROM cms.nav_menus AS menu
    CROSS JOIN (SELECT cms.context_is_admin(actor) AS admin) AS access
    WHERE (access.admin OR cms.can_read_public_menu(menu.disabled, menu.tags))
      AND (menu_ids IS NULL OR menu.id = ANY(menu_ids))
      AND (search_pattern IS NULL OR menu.slug ILIKE search_pattern OR menu.title ILIKE search_pattern)
$$;

CREATE OR REPLACE FUNCTION cms.read_active_nav_menus(actor jsonb, menu_ids uuid[])
RETURNS TABLE (
    id uuid, created_at timestamptz, modified_at timestamptz, title varchar, slug varchar, disabled boolean,
    tags varchar[], menu_items jsonb, class varchar, style varchar, roles varchar[], roles_inverse boolean
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT menu.id, menu.created_at, menu.modified_at, menu.title, menu.slug, menu.disabled, menu.tags,
        coalesce((
            SELECT jsonb_agg(entry.item ORDER BY entry.position)
            FROM jsonb_array_elements(menu.menu_items) WITH ORDINALITY AS entry(item, position)
            WHERE NOT coalesce((entry.item->>'Disabled')::boolean, false)
        ), '[]'::jsonb),
        menu.class, menu.style, menu.roles, menu.roles_inverse
    FROM cms.nav_menus AS menu WHERE cms.can_read_public_menu(menu.disabled, menu.tags) AND (menu_ids IS NULL OR menu.id = ANY(menu_ids))
$$;

CREATE OR REPLACE FUNCTION cms.read_post_categories(actor jsonb, category_ids uuid[], category_type text, post_type text, slug_pattern text, search text)
RETURNS SETOF cms.post_categories LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT c.* FROM cms.post_categories AS c
    JOIN cms.post_category_types AS ct ON ct.id = c.post_category_type_id
    JOIN cms.post_types AS pt ON pt.id = c.post_type_id
    WHERE (NOT pt.disabled OR (SELECT cms.context_is_admin(actor)))
      AND (category_ids IS NULL OR c.id = ANY(category_ids))
      AND (category_type IS NULL OR ct.type_name = category_type)
      AND (post_type IS NULL OR pt.type_name = post_type)
      AND (slug_pattern IS NULL OR c.slug ILIKE slug_pattern)
      AND (search IS NULL OR c.id::text ILIKE search OR c.slug ILIKE '%' || search || '%' OR c.title ILIKE '%' || search || '%')
$$;

CREATE OR REPLACE FUNCTION cms.read_post_category_detail(actor jsonb, category_id uuid)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT jsonb_build_object('type', ct.type_name, 'post_type', pt.type_name, 'meta_values',
        coalesce((SELECT jsonb_agg(to_jsonb(v) || jsonb_build_object('meta_field', to_jsonb(f)) ORDER BY v."index", v.id)
                  FROM cms.post_category_meta_values AS v
                  JOIN public.meta_fields AS f ON f.id = v.meta_field_id
                  WHERE v.post_category_id = c.id
                    AND cms.can_read_relation(v.model_id, f.type, f.model_name, access.admin, false)), '[]'::jsonb))
    FROM cms.post_categories AS c
    JOIN cms.post_category_types AS ct ON ct.id = c.post_category_type_id
    JOIN cms.post_types AS pt ON pt.id = c.post_type_id
    CROSS JOIN (SELECT cms.context_is_admin(actor) AS admin) AS access
    WHERE c.id = category_id AND (NOT pt.disabled OR access.admin)
$$;

CREATE FUNCTION cms.read_posts_for_query(actor jsonb, type_key text, post_ids uuid[], include_meta boolean, public_only boolean)
RETURNS SETOF jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    WITH requested AS MATERIALIZED (
        SELECT p.id, p.user_id, p.deleted_at, p.content, p.excerpt, p.lang_code, to_jsonb(status) AS status,
            to_jsonb(t) || jsonb_build_object('version', t.xmin::text::bigint) AS type
        FROM cms.post_read_candidates AS p JOIN cms.post_types AS t ON t.id = p.post_type_id
        LEFT JOIN cms.post_statuses AS status ON status.id = p.status_id
        WHERE (type_key IS NULL OR t.type_name = type_key) AND (post_ids IS NULL OR p.id = ANY(post_ids))
          AND cms.can_read_post(p.is_active, p.is_public, (SELECT cms.context_is_admin(actor)), public_only)
    )
    SELECT data.value || jsonb_build_object(
        'user_id', p.user_id, 'deleted_at', p.deleted_at, 'post_type', p.type,
        'post_status', p.status, 'status_id', p.status->'id',
        'content', p.content, 'excerpt', p.excerpt, 'lang_code', p.lang_code
    )
    FROM jsonb_array_elements(cms.read_post_rows(actor, ARRAY(SELECT id FROM requested), include_meta, true, NULL, public_only)) AS data(value)
    JOIN requested AS p ON p.id = (data.value->>'id')::uuid
$$;

CREATE OR REPLACE FUNCTION cms.read_posts_for_query(actor jsonb, type_key text, post_ids uuid[], include_meta boolean)
RETURNS SETOF jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT cms.read_posts_for_query(actor, type_key, post_ids, include_meta, false)
$$;

CREATE OR REPLACE FUNCTION cms.read_post_back_references(actor jsonb, field_id uuid, target_ids uuid[])
RETURNS TABLE (post_id uuid, target_id uuid) LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT v.post_id, v.target_post_id
    FROM cms.post_reference_values AS v
    JOIN cms.post_read_candidates AS source ON source.id = v.post_id
    JOIN cms.post_read_candidates AS target ON target.id = v.target_post_id
    CROSS JOIN (SELECT cms.context_is_admin(actor) AS admin) AS access
    WHERE cms.can_read_post(source.is_active, source.is_public, access.admin, false)
      AND cms.can_read_post(target.is_active, target.is_public, access.admin, false)
      AND v.field_id = read_post_back_references.field_id AND v.target_post_id = ANY(target_ids)
    ORDER BY v.post_id, v."index", v.value_id
$$;

CREATE OR REPLACE FUNCTION cms.count_posts(actor jsonb, type_key text)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.post_read_candidates AS p
    WHERE (type_key IS NULL OR p.type_name = type_key)
      AND cms.can_read_post(p.is_active, p.is_public, (SELECT cms.context_is_admin(actor)), false)
$$;

CREATE OR REPLACE FUNCTION cms.count_posts_by_type(actor jsonb, type_id uuid)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.post_read_candidates AS p WHERE p.post_type_id = type_id
      AND cms.can_read_post(p.is_active, p.is_public, (SELECT cms.context_is_admin(actor)), false)
$$;

CREATE OR REPLACE FUNCTION cms.count_post_type_fields(actor jsonb)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.meta_fields AS f WHERE f.post_type_id IS NOT NULL AND (SELECT cms.context_is_admin(actor))
$$;

CREATE OR REPLACE FUNCTION cms.count_post_values(actor jsonb)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT CASE WHEN cms.context_is_admin(actor) THEN
        (SELECT count(*)::integer FROM cms.read_post_meta_values(ARRAY(SELECT id FROM cms.posts), NULL, true))
        ELSE 0 END
$$;

CREATE OR REPLACE FUNCTION cms.query_content(actor jsonb, source_key text, target_type uuid, query jsonb)
RETURNS SETOF jsonb
LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    admin boolean := cms.context_is_admin(actor);
    public_only boolean := coalesce((query->>'public_only')::boolean, false);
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
        ('post_type', 'cms.read_post_types($2) AS row', 'Id TypeName Title Disabled Visibility CreatedAt ModifiedAt'),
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

    IF NOT admin AND source_key IN ('post_status', 'post_type_presentation', 'post_field', 'non_post_field',
            'post_category_value', 'meta_sequence', 'post_value') THEN
        CASE result_kind
            WHEN 'Count' THEN RETURN NEXT to_jsonb(0);
            WHEN 'Any' THEN RETURN NEXT to_jsonb(false);
            ELSE NULL;
        END CASE;
        RETURN;
    END IF;

    IF source_key = 'post_type_presentation' THEN
        key_column := 'row.post_type_id';
    END IF;
    IF source_key = 'post' THEN
        conditions := conditions || ' AND ($3 IS NULL OR row.post_type_id = $3)
            AND cms.can_read_post(row.is_active, row.is_public, $6, ($1->>''public_only'')::boolean)';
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
        RETURN QUERY EXECUTE 'SELECT to_jsonb(count(*)::integer)' || source_sql USING query, actor, target_type, page_offset, page_size, admin;
        RETURN;
    ELSIF result_kind = 'Any' THEN
        RETURN QUERY EXECUTE 'SELECT to_jsonb(EXISTS (SELECT 1' || source_sql || '))' USING query, actor, target_type, page_offset, page_size, admin;
        RETURN;
    END IF;

    IF result_kind = 'First' THEN
        page_size := least(page_size, 1);
    END IF;
    page_sql := source_sql || format(' ORDER BY %s OFFSET $4 LIMIT $5', coalesce(sort_sql, key_column));

    CASE source_key
        WHEN 'post' THEN
            EXECUTE 'SELECT ARRAY(SELECT row.id' || page_sql || ')'
                INTO ids USING query, actor, target_type, page_offset, page_size, admin;
            IF cardinality(ids) > 0 THEN
                RETURN QUERY SELECT value
                    FROM cms.read_posts_for_query(actor, NULL, ids, target_type IS NOT NULL, public_only) AS value
                    ORDER BY array_position(ids, (value->>'id')::uuid);
            END IF;
        WHEN 'post_type' THEN
            EXECUTE 'SELECT ARRAY(SELECT row.id' || page_sql || ')'
                INTO ids USING query, actor, target_type, page_offset, page_size, admin;
            RETURN QUERY SELECT CASE WHEN admin THEN value
                    ELSE jsonb_build_object('type', (value->'type') - 'options',
                        'fields', '[]'::jsonb, 'statuses', '[]'::jsonb, 'presentation', NULL) END
                FROM unnest(ids) WITH ORDINALITY AS page(id, ordinal)
                CROSS JOIN LATERAL cms.read_post_type_definitions(actor, page.id, NULL) AS value
                ORDER BY page.ordinal;
        WHEN 'post_category', 'post_category_type', 'nav_menu', 'feedback' THEN
            RETURN QUERY EXECUTE 'SELECT to_jsonb(row.id)' || page_sql
                USING query, actor, target_type, page_offset, page_size, admin;
        ELSE
            -- Apply the page before building metadata payloads, including the field definition.
            column_sql := 'to_jsonb(row)';
            IF source_key IN ('post_value', 'post_category_value') THEN
                column_sql := column_sql || format(' || jsonb_build_object(''meta_field'',
                    (SELECT to_jsonb(field) FROM %I.meta_fields AS field WHERE field.id = row.meta_field_id))',
                    CASE source_key WHEN 'post_value' THEN 'cms' ELSE 'public' END);
            END IF;
            RETURN QUERY EXECUTE 'SELECT ' || column_sql || page_sql
                USING query, actor, target_type, page_offset, page_size, admin;
    END CASE;
END;
$$;

DROP FUNCTION cms.read_post_rows(uuid[], boolean, boolean, text[], boolean);
DROP FUNCTION cms.read_post_filter_matches(cms.meta_fields, text, text, text[]);
