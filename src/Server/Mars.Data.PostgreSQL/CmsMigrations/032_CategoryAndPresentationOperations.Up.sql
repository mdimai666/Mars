CREATE FUNCTION cms.update_post_type_presentation(type_id uuid, template text, grid jsonb, form jsonb)
RETURNS boolean LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    UPDATE cms.post_types AS t
    SET options = nullif((CASE WHEN jsonb_typeof(t.options) = 'object' THEN t.options ELSE '{}'::jsonb END - 'form') ||
            CASE WHEN form IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('form', form) END, '{}'::jsonb),
        modified_at = statement_timestamp()
    WHERE t.id = type_id;
    IF NOT FOUND THEN RETURN false; END IF;

    INSERT INTO cms.post_type_presentations (post_type_id, list_view_template_source_uri, grid_settings)
    VALUES (type_id, template, grid)
    ON CONFLICT (post_type_id) DO UPDATE
    SET list_view_template_source_uri = EXCLUDED.list_view_template_source_uri, grid_settings = EXCLUDED.grid_settings;
    RETURN true;
END;
$$;

CREATE FUNCTION cms.read_post_categories(category_ids uuid[], category_type text, post_type text, slug_pattern text, search text)
RETURNS SETOF cms.post_categories LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT c.* FROM cms.post_categories AS c
    JOIN cms.post_category_types AS ct ON ct.id = c.post_category_type_id
    JOIN cms.post_types AS pt ON pt.id = c.post_type_id
    WHERE (category_ids IS NULL OR c.id = ANY(category_ids))
      AND (category_type IS NULL OR ct.type_name = category_type)
      AND (post_type IS NULL OR pt.type_name = post_type)
      AND (slug_pattern IS NULL OR c.slug ILIKE slug_pattern)
      AND (search IS NULL OR c.id::text ILIKE search OR c.slug ILIKE '%' || search || '%' OR c.title ILIKE '%' || search || '%')
$$;

CREATE FUNCTION cms.read_post_category_detail(category_id uuid)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT jsonb_build_object('type', ct.type_name, 'post_type', pt.type_name, 'meta_values',
        coalesce((SELECT jsonb_agg(to_jsonb(v) || jsonb_build_object('meta_field', to_jsonb(f)) ORDER BY v."index", v.id)
                  FROM cms.post_category_meta_values AS v
                  JOIN public.meta_fields AS f ON f.id = v.meta_field_id
                  WHERE v.post_category_id = c.id), '[]'::jsonb))
    FROM cms.post_categories AS c
    JOIN cms.post_category_types AS ct ON ct.id = c.post_category_type_id
    JOIN cms.post_types AS pt ON pt.id = c.post_type_id
    WHERE c.id = category_id
$$;

CREATE FUNCTION cms.rebuild_post_category_paths(category_type_id uuid, category_id uuid)
RETURNS integer LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    changed integer;
BEGIN
    PERFORM pg_advisory_xact_lock(hashtext('cms.post_categories.hierarchy'));
    WITH RECURSIVE tree(id, path_ids, slug_path) AS (
        SELECT c.id, ARRAY[c.id], '/' || c.slug
        FROM cms.post_categories AS c WHERE c.parent_id IS NULL
        UNION ALL
        SELECT child.id, parent.path_ids || child.id, parent.slug_path || '/' || child.slug
        FROM tree AS parent JOIN cms.post_categories AS child ON child.parent_id = parent.id
        WHERE child.id <> ALL(parent.path_ids)
    )
    UPDATE cms.post_categories AS c
    SET path_ids = tree.path_ids, slug_path = tree.slug_path, root_id = tree.path_ids[1],
        path = '/' || array_to_string(tree.path_ids, '/'), levels_count = cardinality(tree.path_ids)
    FROM tree WHERE c.id = tree.id
        AND (category_type_id IS NULL OR c.post_category_type_id = category_type_id)
        AND (category_id IS NULL OR category_id = ANY(tree.path_ids))
        AND (c.path_ids, c.slug_path, c.root_id, c.path, c.levels_count) IS DISTINCT FROM
            (tree.path_ids, tree.slug_path, tree.path_ids[1], '/' || array_to_string(tree.path_ids, '/'), cardinality(tree.path_ids));
    GET DIAGNOSTICS changed = ROW_COUNT;
    RETURN changed;
END;
$$;

CREATE FUNCTION cms.read_post_category_types(type_ids uuid[], type_key text, search_pattern text)
RETURNS SETOF cms.post_category_types LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT t.* FROM cms.post_category_types AS t
    WHERE (type_ids IS NULL OR t.id = ANY(type_ids))
      AND (type_key IS NULL OR t.type_name = type_key)
      AND (search_pattern IS NULL OR t.type_name ILIKE search_pattern OR t.title ILIKE search_pattern)
$$;

CREATE FUNCTION cms.read_post_category_type_fields(type_id uuid)
RETURNS jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT coalesce(jsonb_agg(to_jsonb(f) ORDER BY f."order", f.id), '[]'::jsonb)
    FROM public.meta_fields AS f WHERE f.post_category_type_id = type_id
$$;

CREATE FUNCTION cms.convert_category_meta_value(raw text, field_type integer)
RETURNS jsonb LANGUAGE plpgsql IMMUTABLE SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    RETURN CASE field_type
        WHEN 18 THEN to_jsonb(left(raw, 256))
        WHEN 28 THEN to_jsonb(raw)
        WHEN 3 THEN CASE WHEN lower(btrim(raw)) IN ('true', 'false') THEN to_jsonb(raw::boolean) END
        WHEN 9 THEN to_jsonb(raw::integer)
        WHEN 11 THEN to_jsonb(raw::bigint)
        WHEN 13 THEN to_jsonb(raw::double precision)
        WHEN 15 THEN to_jsonb(raw::numeric)
        WHEN 16 THEN to_jsonb(raw::timestamp)
        ELSE NULL
    END;
EXCEPTION WHEN data_exception THEN
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.save_post_category_type(type_id uuid, creating boolean, title text, type_key text,
    tags text[], fields jsonb)
RETURNS uuid LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field record;
    previous_type integer;
    change_time timestamptz := statement_timestamp();
BEGIN
    IF creating THEN
        INSERT INTO cms.post_category_types (id, title, type_name, tags) VALUES (type_id, title, type_key, tags);
    ELSE
        UPDATE cms.post_category_types AS t SET title = save_post_category_type.title, type_name = type_key,
            tags = save_post_category_type.tags, modified_at = change_time WHERE t.id = type_id;
        IF NOT FOUND THEN RETURN NULL; END IF;
    END IF;

    DELETE FROM public.meta_fields AS f WHERE f.post_category_type_id = type_id AND NOT EXISTS (
        SELECT 1 FROM jsonb_to_recordset(fields) AS requested(id uuid) WHERE requested.id = f.id
    );

    FOR field IN SELECT * FROM jsonb_to_recordset(fields) AS f(
        id uuid, key text, title text, description text, type integer, tags text[], "order" integer,
        model_name text, min_value numeric, max_value numeric, hidden boolean, disabled boolean,
        is_nullable boolean, is_multiple boolean, variants jsonb, "default" jsonb, options jsonb
    ) LOOP
        SELECT f.type INTO previous_type FROM public.meta_fields AS f
        WHERE f.id = field.id AND f.post_category_type_id = type_id;
        IF FOUND AND previous_type <> field.type THEN
            WITH converted AS (
                SELECT v.id, cms.convert_category_meta_value(CASE previous_type
                    WHEN 18 THEN v.string_short WHEN 28 THEN v.string_text
                    WHEN 3 THEN CASE v."bool" WHEN true THEN 'True' WHEN false THEN 'False' END
                    WHEN 9 THEN v."int"::text WHEN 11 THEN v."long"::text WHEN 13 THEN v."float"::text
                    WHEN 15 THEN v."decimal"::text WHEN 16 THEN to_char(v.date_time, 'YYYY-MM-DD"T"HH24:MI:SS.US')
                    END, field.type) #>> '{}' AS value
                FROM cms.post_category_meta_values AS v WHERE v.meta_field_id = field.id
            )
            UPDATE cms.post_category_meta_values AS v SET type = field.type, modified_at = change_time,
                string_short = CASE WHEN field.type = 18 THEN converted.value END,
                string_text = CASE WHEN field.type = 28 THEN converted.value END,
                "bool" = CASE WHEN field.type = 3 THEN converted.value::boolean END,
                "int" = CASE WHEN field.type = 9 THEN converted.value::integer END,
                "long" = CASE WHEN field.type = 11 THEN converted.value::bigint END,
                "float" = CASE WHEN field.type = 13 THEN converted.value::double precision END,
                "decimal" = CASE WHEN field.type = 15 THEN converted.value::numeric END,
                date_time = CASE WHEN field.type = 16 THEN converted.value::timestamp END,
                variant_id = NULL, variants_ids = '{}', model_id = NULL
            FROM converted WHERE v.id = converted.id;
        END IF;

        INSERT INTO public.meta_fields AS stored (
            id, post_category_type_id, key, title, description, type, tags, "order", model_name,
            min_value, max_value, hidden, disabled, is_nullable, is_multiple, variants, "default", options, created_at
        ) VALUES (
            field.id, type_id, field.key, field.title, field.description, field.type, field.tags, field."order",
            field.model_name, field.min_value, field.max_value, field.hidden, field.disabled, field.is_nullable,
            field.is_multiple, field.variants, field."default", field.options, change_time
        )
        ON CONFLICT (id) DO UPDATE SET key = EXCLUDED.key, title = EXCLUDED.title,
            description = EXCLUDED.description, type = EXCLUDED.type, tags = EXCLUDED.tags, "order" = EXCLUDED."order",
            model_name = EXCLUDED.model_name, min_value = EXCLUDED.min_value, max_value = EXCLUDED.max_value,
            hidden = EXCLUDED.hidden, disabled = EXCLUDED.disabled, is_nullable = EXCLUDED.is_nullable,
            is_multiple = EXCLUDED.is_multiple, variants = EXCLUDED.variants, "default" = EXCLUDED."default",
            options = EXCLUDED.options, modified_at = change_time
        WHERE NOT creating AND stored.post_category_type_id = type_id;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Metadata field belongs to another definition'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_category_type_field_owner';
        END IF;
    END LOOP;
    RETURN type_id;
END;
$$;

CREATE FUNCTION cms.delete_post_category_types(type_ids uuid[])
RETURNS integer LANGUAGE sql SET search_path = pg_catalog, pg_temp
AS $$
    WITH deleted AS (DELETE FROM cms.post_category_types WHERE id = ANY(type_ids) RETURNING id)
    SELECT count(*)::integer FROM deleted
$$;

CREATE FUNCTION cms.read_posts_for_query(type_key text, post_ids uuid[], include_meta boolean)
RETURNS SETOF jsonb LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    WITH requested AS MATERIALIZED (
        SELECT p.id, p.user_id, p.deleted_at, p.content, p.excerpt, p.lang_code, to_jsonb(status) AS status,
            to_jsonb(t) || jsonb_build_object('version', t.xmin::text::bigint) AS type
        FROM cms.posts AS p JOIN cms.post_types AS t ON t.id = p.post_type_id
        LEFT JOIN cms.post_statuses AS status ON status.id = p.status_id
        WHERE (type_key IS NULL OR t.type_name = type_key) AND (post_ids IS NULL OR p.id = ANY(post_ids))
    )
    SELECT data.value || jsonb_build_object(
        'user_id', p.user_id, 'deleted_at', p.deleted_at, 'post_type', p.type,
        'post_status', p.status, 'status_id', p.status->'id',
        'content', p.content, 'excerpt', p.excerpt, 'lang_code', p.lang_code
    )
    FROM jsonb_array_elements(cms.read_post_rows(ARRAY(SELECT id FROM requested), include_meta, true, NULL)) AS data(value)
    JOIN requested AS p ON p.id = (data.value->>'id')::uuid
$$;

CREATE FUNCTION cms.read_post_back_references(field_id uuid, target_ids uuid[])
RETURNS TABLE (post_id uuid, target_id uuid) LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT v.post_id, v.target_post_id
    FROM cms.post_reference_values AS v
    WHERE v.field_id = read_post_back_references.field_id AND v.target_post_id = ANY(target_ids)
    ORDER BY v.post_id, v."index", v.value_id
$$;

CREATE FUNCTION cms.post_or_category_value_occupied(
    category boolean, field_id uuid, field_type integer, expected jsonb, exclude_owner uuid
) RETURNS boolean LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    WITH candidates AS (
        SELECT v.post_category_id AS owner_id, to_jsonb(v) AS data
        FROM cms.post_category_meta_values AS v
        WHERE category AND v.meta_field_id = field_id
        UNION ALL
        SELECT v.post_id, to_jsonb(v)
        FROM cms.read_post_meta_values(
            ARRAY(SELECT p.id FROM cms.posts AS p JOIN cms.meta_fields AS f ON f.post_type_id = p.post_type_id
                  WHERE NOT category AND f.id = field_id),
            ARRAY[field_id], true
        ) AS v WHERE NOT category
    )
    SELECT EXISTS (
        SELECT 1 FROM candidates WHERE owner_id IS DISTINCT FROM exclude_owner
        AND CASE WHEN field_type = 16 THEN (data->>'date_time')::timestamp = (expected #>> '{}')::timestamp
        ELSE (data->CASE field_type
            WHEN 18 THEN 'string_short' WHEN 28 THEN 'string_text' WHEN 9 THEN 'int'
            WHEN 11 THEN 'long' WHEN 13 THEN 'float' WHEN 15 THEN 'decimal' WHEN 16 THEN 'date_time'
        END) = expected END
    )
$$;

CREATE FUNCTION cms.count_posts(type_key text)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.posts AS p
    JOIN cms.post_types AS t ON t.id = p.post_type_id
    WHERE type_key IS NULL OR t.type_name = type_key
$$;

CREATE FUNCTION cms.count_post_categories(type_key text)
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.read_post_categories(NULL, NULL, type_key, NULL, NULL)
$$;

CREATE FUNCTION cms.count_post_type_fields()
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.meta_fields AS f WHERE f.post_type_id IS NOT NULL
$$;

CREATE FUNCTION cms.count_post_values()
RETURNS integer LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.read_post_meta_values(ARRAY(SELECT id FROM cms.posts), NULL, true)
$$;

CREATE FUNCTION cms.read_metadata_for_query(source_key text)
RETURNS SETOF jsonb LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    CASE source_key
        WHEN 'post_status' THEN RETURN QUERY SELECT to_jsonb(s) FROM cms.post_statuses AS s;
        WHEN 'post_type_presentation' THEN RETURN QUERY SELECT to_jsonb(p) FROM cms.post_type_presentations AS p;
        WHEN 'post_field' THEN RETURN QUERY SELECT to_jsonb(f) FROM cms.meta_fields AS f;
        WHEN 'non_post_field' THEN RETURN QUERY SELECT to_jsonb(f) FROM public.meta_fields AS f;
        WHEN 'post_value' THEN RETURN QUERY
            SELECT to_jsonb(v) || jsonb_build_object('meta_field', to_jsonb(f))
            FROM cms.read_post_meta_values(ARRAY(SELECT id FROM cms.posts), NULL, true) AS v
            JOIN cms.meta_fields AS f ON f.id = v.meta_field_id;
        WHEN 'post_category_value' THEN RETURN QUERY
            SELECT to_jsonb(v) || jsonb_build_object('meta_field', to_jsonb(f))
            FROM cms.post_category_meta_values AS v JOIN public.meta_fields AS f ON f.id = v.meta_field_id;
        WHEN 'meta_sequence' THEN RETURN QUERY
            SELECT to_jsonb(s) FROM public.meta_sequences AS s
            UNION ALL SELECT to_jsonb(s) FROM cms.meta_sequences AS s;
        ELSE RAISE EXCEPTION 'Unknown CMS query source %', source_key USING ERRCODE = '22023';
    END CASE;
END;
$$;
