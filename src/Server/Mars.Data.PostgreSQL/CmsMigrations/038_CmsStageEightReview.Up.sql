ALTER FUNCTION cms.upsert_generated_post_meta_values(jsonb, jsonb) RENAME TO regenerate_post_meta_values;

CREATE OR REPLACE FUNCTION cms.regenerate_post_meta_values(actor jsonb, meta_values jsonb)
RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    written_count integer := 0;
    value cms.post_field_value;
    stored_id uuid;
    stored_index integer;
    locked_types uuid[];
    sequences jsonb := coalesce(meta_values->'sequences', '[]');
    targets jsonb;
    sequence_item record;
    number_text text;
    generated cms.post_field_value[] := '{}';
BEGIN
    PERFORM cms.require_user(actor);
    meta_values := coalesce(meta_values->'values', '[]');
    targets := meta_values || sequences;
    locked_types := ARRAY(
        SELECT post_type.id FROM cms.post_types AS post_type
        WHERE post_type.id IN (
            SELECT post.post_type_id FROM cms.posts AS post
            JOIN jsonb_to_recordset(targets) AS requested(post_id uuid) ON requested.post_id = post.id
        )
        ORDER BY post_type.id FOR SHARE
    );

    PERFORM post.id FROM cms.posts AS post
    WHERE post.id IN (SELECT requested.post_id FROM jsonb_to_recordset(targets) AS requested(post_id uuid))
    ORDER BY post.id FOR NO KEY UPDATE;

    IF EXISTS (
        SELECT 1 FROM jsonb_to_recordset(targets) AS requested(post_id uuid, meta_field_id uuid)
        LEFT JOIN cms.posts AS post ON post.id = requested.post_id
        LEFT JOIN cms.meta_fields AS field ON field.id = requested.meta_field_id AND field.post_type_id = post.post_type_id
        WHERE field.id IS NULL
    ) THEN
        RAISE EXCEPTION 'Пост или его метаполе не найдено.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_generated_post_meta_owner';
    END IF;

    IF EXISTS (
        SELECT FROM jsonb_to_recordset(targets) AS requested(post_id uuid)
        JOIN cms.posts AS post ON post.id = requested.post_id
        JOIN cms.post_types AS post_type ON post_type.id = post.post_type_id
        WHERE post_type.disabled OR NOT (post_type.id = ANY(locked_types))
    ) THEN
        RAISE EXCEPTION 'Тип поста отключён или изменился.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_writable_post_type';
    END IF;

    -- Lock counters in the same order across batches, preserving post order within each scope.
    FOR sequence_item IN
        SELECT item.*, field.type
        FROM jsonb_array_elements(sequences) WITH ORDINALITY AS entry(data, position)
        CROSS JOIN LATERAL jsonb_to_record(entry.data) AS item(
            post_id uuid, meta_field_id uuid, scope text, prefix text, padding_width integer, reset_value bigint)
        JOIN cms.meta_fields AS field ON field.id = item.meta_field_id
        ORDER BY item.meta_field_id, item.scope COLLATE "C", entry.position
    LOOP
        IF sequence_item.type NOT IN (18, 28) THEN
            RAISE EXCEPTION 'A CMS sequence requires a string field'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
        END IF;

        -- Another regeneration may have filled this post after the caller loaded it.
        IF sequence_item.reset_value IS NULL AND EXISTS (
            SELECT FROM cms.read_post_meta_values(ARRAY[sequence_item.post_id], ARRAY[sequence_item.meta_field_id], true) AS existing
            WHERE coalesce(existing.string_short, existing.string_text, '') <> ''
        ) THEN
            CONTINUE;
        END IF;

        number_text := cms.write_meta_sequence(actor, sequence_item.meta_field_id,
            sequence_item.scope, sequence_item.reset_value)::text;
        value := NULL;
        value.id := gen_random_uuid();
        value.post_id := sequence_item.post_id;
        value.meta_field_id := sequence_item.meta_field_id;
        value.type := sequence_item.type;
        value."index" := 0;
        IF value.type = 18 THEN
            value.string_short := left(sequence_item.prefix ||
                lpad(number_text, least(255, greatest(length(number_text), sequence_item.padding_width)), '0'), 255);
        ELSE
            value.string_text := sequence_item.prefix ||
                lpad(number_text, greatest(length(number_text), sequence_item.padding_width), '0');
        END IF;
        generated := array_append(generated, value);
    END LOOP;

    meta_values := meta_values || to_jsonb(generated);
    FOR value IN SELECT * FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) LOOP
        IF EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = value.meta_field_id) THEN
            PERFORM cms.write_post_scalar_columns(value.post_id, jsonb_build_array(to_jsonb(value)), false);
            written_count := written_count + 1;
            CONTINUE;
        END IF;

        SELECT existing.id, existing."index" INTO stored_id, stored_index
        FROM cms.read_post_collections(ARRAY[value.post_id], ARRAY[value.meta_field_id]) AS existing
        WHERE existing.post_id = value.post_id AND existing.meta_field_id = value.meta_field_id
        ORDER BY existing."index", existing.id LIMIT 1;

        value.id := coalesce(stored_id, value.id);
        value."index" := coalesce(stored_index, 0);
        value.modified_at := statement_timestamp();
        PERFORM cms.write_post_field_value(value, false);
        written_count := written_count + 1;
    END LOOP;
    UPDATE cms.posts AS post SET modified_at = statement_timestamp()
    WHERE post.id IN (SELECT requested.post_id FROM jsonb_to_recordset(meta_values) AS requested(post_id uuid));

    RETURN written_count;
END;
$$;

CREATE OR REPLACE FUNCTION cms.runtime_operation_signatures()
RETURNS SETOF regprocedure LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT operation.oid::regprocedure
    FROM pg_proc AS operation
    WHERE operation.pronamespace = 'cms'::regnamespace AND operation.proargtypes[0] = 'jsonb'::regtype
      AND operation.proname IN (
        'create_post', 'update_post', 'delete_posts', 'regenerate_post_meta_values',
        'read_post', 'read_post_form', 'list_posts', 'read_post_grid', 'post_slug_occupied',
        'count_posts', 'count_posts_by_type', 'count_post_categories', 'count_post_type_fields', 'count_post_values',
        'save_post_type_definition', 'delete_post_type_definitions', 'update_post_type_presentation',
        'read_post_types', 'read_post_type_definitions',
        'save_post_category', 'delete_post_categories', 'rebuild_post_category_paths', 'read_post_categories',
        'save_post_category_type', 'delete_post_category_types', 'read_post_category_types',
        'read_post_category_detail', 'read_post_category_type_fields',
        'post_or_category_value_occupied', 'read_post_back_references', 'read_posts_for_query', 'query_content',
        'save_nav_menu', 'delete_nav_menus', 'read_nav_menus', 'read_active_nav_menus',
        'create_feedback', 'update_feedback_type', 'mark_feedback_read', 'delete_feedbacks', 'read_feedbacks', 'count_feedbacks',
        'write_meta_sequence'
      )
      AND (operation.proname <> 'read_posts_for_query' OR operation.pronargs = 4)
$$;

CREATE OR REPLACE FUNCTION cms.post_slug_occupied(actor jsonb, type_name text, slug text, except_id uuid DEFAULT NULL)
RETURNS boolean LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    admin boolean := cms.context_is_admin(actor);
BEGIN
    PERFORM cms.require_user(actor);
    RETURN EXISTS (
        SELECT FROM cms.post_read_candidates AS post
        JOIN cms.post_types AS definition ON definition.id = post.post_type_id
        WHERE definition.type_name = post_slug_occupied.type_name
          AND (NOT definition.disabled OR admin)
          AND lower(post.slug) = lower(post_slug_occupied.slug)
          AND NOT (post.id IS NOT DISTINCT FROM except_id
                   AND cms.can_read_post(post.is_active, post.is_public, admin, false))
    );
END;
$$;

CREATE OR REPLACE FUNCTION cms.post_or_category_value_occupied(
    actor jsonb, category boolean, field_id uuid, field_type integer, expected jsonb, exclude_owner uuid
) RETURNS boolean LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    admin boolean := cms.context_is_admin(actor);
BEGIN
    PERFORM cms.require_user(actor);
    RETURN (WITH candidates AS (
        SELECT v.post_category_id AS owner_id, to_jsonb(v) AS data,
            (NOT definition.disabled OR admin) AS can_exclude
        FROM cms.post_category_meta_values AS v
        JOIN public.meta_fields AS field ON field.id = v.meta_field_id
        JOIN cms.post_categories AS owner ON owner.id = v.post_category_id
        JOIN cms.post_types AS definition ON definition.id = owner.post_type_id
        WHERE category AND v.meta_field_id = field_id AND field.type = field_type
        UNION ALL
        SELECT v.post_id, to_jsonb(v), cms.can_read_post(post.is_active, post.is_public, admin, false)
        FROM cms.read_post_meta_values(
            ARRAY(SELECT p.id FROM cms.posts AS p
                  JOIN cms.meta_fields AS field ON field.post_type_id = p.post_type_id
                  JOIN cms.post_types AS definition ON definition.id = p.post_type_id
                  WHERE NOT category AND field.id = field_id AND field.type = field_type
                    AND (NOT definition.disabled OR admin)),
            ARRAY[field_id], true
        ) AS v JOIN cms.post_read_candidates AS post ON post.id = v.post_id
        WHERE NOT category
    )
    SELECT EXISTS (
        SELECT 1 FROM candidates WHERE (owner_id IS DISTINCT FROM exclude_owner OR NOT can_exclude)
        AND CASE WHEN field_type = 16 THEN (data->>'date_time')::timestamp = (expected #>> '{}')::timestamp
        ELSE (data->CASE field_type
            WHEN 18 THEN 'string_short' WHEN 28 THEN 'string_text' WHEN 9 THEN 'int'
            WHEN 11 THEN 'long' WHEN 13 THEN 'float' WHEN 15 THEN 'decimal' WHEN 16 THEN 'date_time'
        END) = expected END
    ));
END;
$$;
