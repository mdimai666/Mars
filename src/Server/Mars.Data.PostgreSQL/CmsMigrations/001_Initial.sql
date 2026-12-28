-- SQL and PL/pgSQL bodies use forward references between catalog and read operations.

SET LOCAL check_function_bodies = false;
SET LOCAL search_path = pg_catalog, pg_temp;
ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

ALTER TABLE public.meta_fields ADD CONSTRAINT ck_meta_fields_owner CHECK (num_nonnulls(user_type_id, post_category_type_id) = 1);

CREATE TYPE cms.post_field_value AS (
    id uuid,
    post_id uuid,
    meta_field_id uuid,
    created_at timestamp with time zone,
    modified_at timestamp with time zone,
    type integer,
    index integer,
    bool boolean,
    "int" integer,
    long bigint,
    "float" double precision,
    "decimal" numeric,
    date_time timestamp without time zone,
    string_short character varying(256),
    string_text text,
    variant_id uuid,
    variants_ids uuid[],
    model_id uuid
);

CREATE FUNCTION cms.assign_post_version() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    NEW.version := nextval('cms.post_version_seq'::regclass);
    RETURN NEW;
END;
$$;

CREATE FUNCTION cms.can_read_post(is_active boolean, is_public boolean, admin boolean, public_only boolean) RETURNS boolean
    LANGUAGE sql IMMUTABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT CASE WHEN coalesce(public_only, false) THEN is_public ELSE is_active OR admin END
$$;

CREATE FUNCTION cms.can_read_public_menu(disabled boolean, tags character varying[]) RETURNS boolean
    LANGUAGE sql IMMUTABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT NOT disabled AND NOT ('system' = ANY(tags))
$$;

CREATE FUNCTION cms.can_read_relation(target uuid, field_type integer, model text, admin boolean, public_only boolean) RETURNS boolean
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.check_required_post_collection(target_post uuid, target_field uuid) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    field_key text;
BEGIN
    SELECT field.key INTO field_key
    FROM cms.posts AS post JOIN cms.meta_fields AS field ON field.post_type_id = post.post_type_id
    WHERE post.id = target_post AND (target_field IS NULL OR field.id = target_field)
      AND NOT field.disabled AND NOT field.is_nullable
      AND cms.post_collection_table(field.type, field.is_multiple, field.model_name) IS NOT NULL
      AND NOT EXISTS (SELECT FROM cms.read_post_collections(ARRAY[post.id], ARRAY[field.id]));
    IF FOUND THEN
        RAISE EXCEPTION 'Required field "%" has no value', field_key
            USING ERRCODE = '23514', CONSTRAINT = 'cms_required_post_collection', COLUMN = field_key;
    END IF;
END;
$$;

CREATE FUNCTION cms.check_required_post_collection_after_change() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    IF TG_TABLE_NAME = 'posts' THEN
        PERFORM cms.check_required_post_collection(NEW.id, NULL);
    ELSE
        PERFORM cms.check_required_post_collection(OLD.post_id, OLD.field_id);
    END IF;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.clear_post_collections(target_post uuid, retained_ids uuid[]) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    store name;
BEGIN
    FOREACH store IN ARRAY cms.post_collection_tables() LOOP
        EXECUTE format('DELETE FROM cms.%I WHERE post_id = $1 AND value_id <> ALL($2)', store)
        USING target_post, retained_ids;
    END LOOP;
END;
$_$;

CREATE FUNCTION cms.clear_post_collections_before_type_change() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    PERFORM cms.clear_post_collections(OLD.id, ARRAY[]::uuid[]);
    RETURN NEW;
END;
$$;

CREATE FUNCTION cms.clear_post_extension_before_type_change() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    storage_table name;
BEGIN
    SELECT table_name INTO STRICT storage_table FROM cms.post_type_storage WHERE post_type_id = OLD.post_type_id;
    EXECUTE format('DELETE FROM cms.%I WHERE post_id = $1', storage_table) USING OLD.id;
    RETURN NEW;
END;
$_$;

CREATE FUNCTION cms.context_is_admin(actor jsonb) RETURNS boolean
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT coalesce((actor->'roles') ? 'Admin', false)
        AND EXISTS (SELECT FROM core.users AS account WHERE account.id = cms.context_user_id(actor))
$$;

CREATE FUNCTION cms.context_user_id(actor jsonb) RETURNS uuid
    LANGUAGE sql IMMUTABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
    SELECT CASE WHEN jsonb_typeof(actor) = 'object'
        AND jsonb_typeof(actor->'roles') = 'array'
        AND NOT jsonb_path_exists(actor, '$.roles[*] ? (@.type() != "string")')
        AND jsonb_typeof(actor->'user_id') = 'string'
        AND (actor->>'user_id') ~ '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
        THEN nullif((actor->>'user_id')::uuid, '00000000-0000-0000-0000-000000000000'::uuid) END
$_$;

CREATE FUNCTION cms.convert_category_meta_value(raw text, field_type integer) RETURNS jsonb
    LANGUAGE plpgsql IMMUTABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.count_feedbacks(actor jsonb, read_filter boolean, created_since timestamp with time zone) RETURNS integer
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT count(*)::integer FROM cms.feedbacks AS feedback
    WHERE cms.context_is_admin(actor)
      AND (read_filter IS NULL OR feedback.is_read = read_filter)
      AND (created_since IS NULL OR feedback.created_at >= created_since)
$$;

CREATE FUNCTION cms.count_post_categories(actor jsonb, type_key text) RETURNS integer
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT count(*)::integer FROM cms.read_post_categories(actor, NULL, NULL, type_key, NULL, NULL)
$$;

CREATE FUNCTION cms.count_post_type_fields(actor jsonb) RETURNS integer
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT count(*)::integer FROM cms.meta_fields AS f WHERE f.post_type_id IS NOT NULL AND (SELECT cms.context_is_admin(actor))
$$;

CREATE FUNCTION cms.count_post_values(actor jsonb) RETURNS integer
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT CASE WHEN cms.context_is_admin(actor) THEN
        (SELECT count(*)::integer FROM cms.read_post_meta_values(ARRAY(SELECT id FROM cms.posts), NULL, true))
        ELSE 0 END
$$;

CREATE FUNCTION cms.count_posts(actor jsonb, type_key text) RETURNS integer
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT count(*)::integer FROM cms.post_read_candidates AS p
    WHERE (type_key IS NULL OR p.type_name = type_key)
      AND cms.can_read_post(p.is_active, p.is_public, (SELECT cms.context_is_admin(actor)), false)
$$;

CREATE FUNCTION cms.count_posts_by_type(actor jsonb, type_id uuid) RETURNS integer
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT count(*)::integer FROM cms.post_read_candidates AS p WHERE p.post_type_id = type_id
      AND cms.can_read_post(p.is_active, p.is_public, (SELECT cms.context_is_admin(actor)), false)
$$;

CREATE FUNCTION cms.create_feedback(actor jsonb, feedback_id uuid, feedback_title text, kind integer, body text, contact_email text, contact_phone text, contact_name text) RETURNS TABLE(id uuid, created_at timestamp with time zone, title text, feedback_type integer, content text, email character varying, phone character varying, filled_username character varying, is_authorized_user boolean, is_read boolean)
    LANGUAGE sql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    WITH created AS (
        INSERT INTO cms.feedbacks (id, title, feedback_type, content, email, phone, filled_username, authorized_user_id, is_read)
        VALUES (feedback_id, feedback_title, kind, body, contact_email, contact_phone, contact_name, cms.context_user_id(actor), false)
        RETURNING *
    )
    SELECT created.id, created.created_at, created.title, created.feedback_type, created.content,
        coalesce(created.email, author.email), coalesce(created.phone, author.phone_number)::varchar,
        coalesce(created.filled_username, concat_ws(' ', author.last_name, author.first_name, author.middle_name))::varchar,
        created.authorized_user_id IS NOT NULL, created.is_read
    FROM created LEFT JOIN core.users AS author ON author.id = created.authorized_user_id
$$;

CREATE FUNCTION cms.create_post(actor jsonb, post_id uuid, type_name text, post_title text, post_slug text, post_tags text[], status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb) RETURNS uuid
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    author_id uuid := cms.require_user(actor);
    type_id uuid;
    resolved_status uuid;
    value cms.post_field_value;
BEGIN
    SELECT target.type_id, target.status_id INTO type_id, resolved_status
    FROM cms.resolve_post_write_target(type_name, status_slug, categories) AS target;

    INSERT INTO cms.posts (id, post_type_id, user_id, title, slug, tags, status_id, content, excerpt, lang_code)
    VALUES (
        post_id, type_id, author_id, post_title, post_slug, post_tags,
        resolved_status,
        post_content, post_excerpt, post_lang_code
    );

    INSERT INTO cms.post_post_categories_entity (post_id, post_category_id)
    SELECT create_post.post_id, category_id FROM unnest(categories) AS category(category_id);

    PERFORM cms.write_post_scalar_columns(create_post.post_id, meta_values, true);
    FOR value IN
        SELECT requested.* FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) AS requested
        WHERE NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = requested.meta_field_id)
    LOOP
        value.post_id := create_post.post_id;
        PERFORM cms.write_post_field_value(value, true);
    END LOOP;

    RETURN post_id;
END;
$$;

CREATE FUNCTION cms.create_post_type_storage(type_id uuid) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    storage_table name := 'post_type_' || replace(type_id::text, '-', '');
BEGIN
    INSERT INTO cms.post_type_storage (post_type_id, table_name)
    VALUES (type_id, storage_table);

    EXECUTE format(
        'CREATE TABLE cms.%I (
            post_id uuid PRIMARY KEY,
            post_type_id uuid NOT NULL DEFAULT %L CHECK (post_type_id = %L),
            FOREIGN KEY (post_id, post_type_id) REFERENCES cms.posts (id, post_type_id) ON DELETE CASCADE
        )',
        storage_table, type_id, type_id
    );
END;
$$;

CREATE FUNCTION cms.create_post_type_storage_after_insert() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    PERFORM cms.create_post_type_storage(NEW.id);
    RETURN NEW;
END;
$$;

CREATE FUNCTION cms.delete_feedbacks(actor jsonb, feedback_ids uuid[]) RETURNS integer
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    removed integer;
BEGIN
    PERFORM cms.require_admin(actor);
    DELETE FROM cms.feedbacks WHERE id = ANY(feedback_ids);
    GET DIAGNOSTICS removed = ROW_COUNT;
    RETURN removed;
END;
$$;

CREATE FUNCTION cms.delete_nav_menus(actor jsonb, menu_ids uuid[]) RETURNS integer
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    removed integer;
BEGIN
    PERFORM cms.require_admin(actor);
    DELETE FROM cms.nav_menus WHERE id = ANY(menu_ids);
    GET DIAGNOSTICS removed = ROW_COUNT;
    RETURN removed;
END;
$$;

CREATE FUNCTION cms.delete_post_categories(actor jsonb, category_ids uuid[]) RETURNS integer
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    removed integer;
BEGIN
    PERFORM cms.require_user(actor);
    DELETE FROM cms.post_categories WHERE id = ANY(category_ids);
    GET DIAGNOSTICS removed = ROW_COUNT;
    RETURN removed;
END;
$$;

CREATE FUNCTION cms.delete_post_category_types(actor jsonb, type_ids uuid[]) RETURNS integer
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    removed integer;
BEGIN
    PERFORM cms.require_admin(actor);
    DELETE FROM cms.post_category_types WHERE id = ANY(type_ids);
    GET DIAGNOSTICS removed = ROW_COUNT;
    RETURN removed;
END;
$$;

CREATE FUNCTION cms.delete_post_type_definitions(actor jsonb, target_types uuid[], expected_versions xid[]) RETURNS integer
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    deleted integer;
BEGIN
    PERFORM cms.require_admin(actor);
    PERFORM id FROM cms.post_types WHERE id = ANY(target_types) ORDER BY id FOR UPDATE;

    IF cardinality(target_types) IS DISTINCT FROM cardinality(expected_versions) OR EXISTS (
        SELECT FROM unnest(target_types, expected_versions) AS requested(id, version)
        LEFT JOIN cms.post_types AS post_type ON post_type.id = requested.id
        WHERE post_type.xmin IS NULL OR post_type.xmin IS DISTINCT FROM requested.version
    ) THEN
        RAISE EXCEPTION 'The post type definition has changed'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_edit_version';
    END IF;

    IF EXISTS (SELECT FROM cms.post_types WHERE id = ANY(target_types) AND type_name IN ('post', 'block', 'page')) THEN
        RAISE EXCEPTION 'Встроенный тип поста нельзя удалить.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_internal_post_type';
    END IF;

    DELETE FROM cms.post_types AS post_type
    USING unnest(target_types, expected_versions) AS requested(id, version)
    WHERE post_type.id = requested.id AND post_type.xmin = requested.version;

    GET DIAGNOSTICS deleted = ROW_COUNT;
    IF deleted <> coalesce(cardinality(target_types), 0) THEN
        RAISE EXCEPTION 'The post type definition has changed'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_edit_version';
    END IF;
    RETURN deleted;
END;
$$;

CREATE FUNCTION cms.delete_posts(actor jsonb, post_ids uuid[], expected_versions bigint[]) RETURNS integer
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    deleted_count integer;
BEGIN
    PERFORM cms.require_user(actor);
    PERFORM post_type.id FROM cms.post_types AS post_type
    WHERE post_type.id IN (SELECT post_type_id FROM cms.posts WHERE id = ANY(post_ids))
    ORDER BY post_type.id FOR SHARE;

    PERFORM post.id FROM cms.posts AS post WHERE post.id = ANY(post_ids) ORDER BY post.id FOR UPDATE;
    IF cardinality(post_ids) IS DISTINCT FROM cardinality(expected_versions) OR EXISTS (
        SELECT FROM unnest(post_ids, expected_versions) AS requested(id, version)
        LEFT JOIN cms.posts AS post ON post.id = requested.id
        WHERE post.version IS NULL OR post.version IS DISTINCT FROM requested.version
    ) THEN
        RAISE EXCEPTION 'Версия поста изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_delete_post_version';
    END IF;

    IF EXISTS (
        SELECT FROM cms.posts AS post JOIN cms.post_types AS post_type ON post_type.id = post.post_type_id
        WHERE post.id = ANY(post_ids) AND post_type.enabled_features ? 'Single'
    ) THEN
        RAISE EXCEPTION 'Удаление единственной записи запрещено.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_single_post_delete';
    END IF;

    DELETE FROM cms.posts AS post
    USING unnest(post_ids, expected_versions) AS requested(id, version)
    WHERE post.id = requested.id AND post.version = requested.version;

    GET DIAGNOSTICS deleted_count = ROW_COUNT;
    IF deleted_count <> coalesce(cardinality(post_ids), 0) THEN
        RAISE EXCEPTION 'Версия поста изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_delete_post_version';
    END IF;
    RETURN deleted_count;
END;
$$;

CREATE FUNCTION cms.drop_post_type_storage_before_delete() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    storage_table name;
BEGIN
    SELECT table_name INTO STRICT storage_table
    FROM cms.post_type_storage
    WHERE post_type_id = OLD.id;

    EXECUTE format('DROP TABLE cms.%I', storage_table);
    RETURN OLD;
END;
$$;

CREATE FUNCTION cms.ensure_post_extension_after_write() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    PERFORM cms.write_post_scalar_columns(NEW.id, NULL, false);
    RETURN NULL;
END;
$$;

CREATE PROCEDURE cms.grant_runtime_access(IN runtime_role name)
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    owner_role name;
    operation regprocedure;
BEGIN
    SELECT pg_get_userbyid(nspowner) INTO owner_role FROM pg_namespace WHERE oid = 'cms'::regnamespace;
    IF current_user <> owner_role OR pg_has_role(runtime_role, owner_role, 'MEMBER') OR EXISTS (
        SELECT FROM pg_roles AS role
        WHERE role.rolname = runtime_role
          AND (role.rolsuper OR role.rolcreaterole OR role.rolcreatedb OR role.rolreplication OR role.rolbypassrls)
    ) THEN
        RAISE EXCEPTION 'CMS privileges must be granted by the schema owner to a separate runtime role'
            USING ERRCODE = '42501';
    END IF;

    EXECUTE format('REVOKE ALL ON SCHEMA cms FROM %I', runtime_role);
    EXECUTE format('REVOKE ALL ON ALL TABLES IN SCHEMA cms FROM %I', runtime_role);
    EXECUTE format('REVOKE ALL ON ALL SEQUENCES IN SCHEMA cms FROM %I', runtime_role);
    EXECUTE format('REVOKE ALL ON ALL ROUTINES IN SCHEMA cms FROM %I', runtime_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES IN SCHEMA cms REVOKE ALL ON TABLES FROM %I', runtime_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES IN SCHEMA cms REVOKE ALL ON SEQUENCES FROM %I', runtime_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES IN SCHEMA cms REVOKE ALL ON FUNCTIONS FROM %I', runtime_role);
    EXECUTE format('GRANT USAGE ON SCHEMA cms, core, public TO %I', runtime_role);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA core TO %I', runtime_role);
    EXECUTE format('GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA core TO %I', runtime_role);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON public.files, public.media_folders,
        public.meta_fields, public.meta_sequences TO %I', runtime_role);

    FOR operation IN SELECT cms.runtime_operation_signatures() LOOP
        EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO %I', operation, runtime_role);
    END LOOP;

    IF has_schema_privilege(runtime_role, 'cms', 'CREATE') OR EXISTS (
        SELECT FROM pg_class AS relation
        WHERE relation.relnamespace = 'cms'::regnamespace
          AND CASE
              WHEN relation.relkind = 'S' THEN has_sequence_privilege(runtime_role, relation.oid, 'USAGE,SELECT,UPDATE')
              WHEN relation.relkind IN ('r', 'p', 'v', 'm', 'f') THEN
                  has_table_privilege(runtime_role, relation.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                  OR has_any_column_privilege(runtime_role, relation.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
              ELSE false
          END
    ) OR EXISTS (
        SELECT FROM pg_proc AS routine
        WHERE routine.pronamespace = 'cms'::regnamespace
          AND routine.oid NOT IN (SELECT cms.runtime_operation_signatures()::oid)
          AND has_function_privilege(runtime_role, routine.oid, 'EXECUTE')
    ) THEN
        RAISE EXCEPTION 'CMS runtime role still inherits schema, storage, or internal routine privileges'
            USING ERRCODE = '42501';
    END IF;
END;
$$;

CREATE FUNCTION cms.list_posts(actor jsonb, query jsonb DEFAULT '{}'::jsonb) RETURNS jsonb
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
$_$;

CREATE FUNCTION cms.lock_post_category_hierarchy() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    PERFORM pg_advisory_xact_lock(hashtext('cms.post_categories.hierarchy'));
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.lock_post_scalar_schema() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    PERFORM 1 FROM cms.post_type_storage WHERE post_type_id = NEW.post_type_id FOR SHARE;
    RETURN NEW;
END;
$$;

CREATE FUNCTION cms.mark_feedback_read(actor jsonb, feedback_id uuid) RETURNS boolean
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    already_read boolean;
BEGIN
    PERFORM cms.require_admin(actor);
    SELECT is_read INTO already_read FROM cms.feedbacks WHERE id = feedback_id FOR UPDATE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    IF already_read THEN RETURN false; END IF;
    UPDATE cms.feedbacks SET is_read = true, modified_at = statement_timestamp() WHERE id = feedback_id;
    RETURN true;
END;
$$;

CREATE FUNCTION cms.optional_scalar_field_sql_type(field_type integer, nullable boolean, multiple boolean) RETURNS text
    LANGUAGE sql IMMUTABLE STRICT
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    -- EMetaFieldType uses System.TypeCode for primitives and 28 for Text.
    SELECT CASE WHEN nullable AND NOT multiple THEN
        CASE field_type
            WHEN 3 THEN 'boolean'
            WHEN 9 THEN 'integer'
            WHEN 11 THEN 'bigint'
            WHEN 13 THEN 'double precision'
            WHEN 15 THEN 'numeric'
            WHEN 16 THEN 'timestamp without time zone'
            WHEN 18 THEN 'character varying(256)'
            WHEN 28 THEN 'text'
        END
    END;
$$;

CREATE FUNCTION cms.scalar_eav_column(field_type integer) RETURNS name
    LANGUAGE sql IMMUTABLE STRICT
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT CASE field_type
        WHEN 3 THEN 'bool'
        WHEN 9 THEN 'int'
        WHEN 11 THEN 'long'
        WHEN 13 THEN 'float'
        WHEN 15 THEN 'decimal'
        WHEN 16 THEN 'date_time'
        WHEN 18 THEN 'string_short'
        WHEN 28 THEN 'string_text'
    END::name;
$$;

CREATE FUNCTION cms.post_collection_table(field_type integer, multiple boolean, model text) RETURNS name
    LANGUAGE sql IMMUTABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    RETURN (CASE WHEN (multiple AND (cms.scalar_eav_column(field_type) IS NOT NULL)) THEN 'post_scalar_list_values'::text WHEN (field_type = ANY (ARRAY[30, 31])) THEN 'post_choice_values'::text WHEN (field_type = ANY (ARRAY[101, 102])) THEN 'post_media_values'::text WHEN (field_type = 100) THEN CASE WHEN ((model = 'Post'::text) OR (model ~~ 'Post.%'::text)) THEN 'post_reference_values'::text WHEN (model = ANY (ARRAY['File'::text, 'User'::text, 'Feedback'::text, 'NavMenu'::text])) THEN 'post_builtin_reference_values'::text ELSE 'post_external_reference_values'::text END ELSE NULL::text END)::name;

CREATE FUNCTION cms.post_collection_tables() RETURNS name[]
    LANGUAGE sql IMMUTABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    RETURN ARRAY['post_scalar_list_values'::name, 'post_choice_values'::name, 'post_reference_values'::name, 'post_media_values'::name, 'post_builtin_reference_values'::name, 'post_external_reference_values'::name];

CREATE TABLE cms.post_types (
    id uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    modified_at timestamp with time zone,
    title text NOT NULL,
    type_name character varying(128) NOT NULL,
    enabled_features jsonb NOT NULL,
    disabled boolean NOT NULL,
    tags character varying(128)[] NOT NULL,
    visibility integer DEFAULT 0 NOT NULL,
    image_field_key character varying(100),
    options jsonb
);

COMMENT ON COLUMN cms.post_types.id IS 'ИД';

COMMENT ON COLUMN cms.post_types.created_at IS 'Создан';

COMMENT ON COLUMN cms.post_types.modified_at IS 'Изменен';

COMMENT ON COLUMN cms.post_types.title IS 'Название';

COMMENT ON COLUMN cms.post_types.type_name IS 'Тип';

COMMENT ON COLUMN cms.post_types.enabled_features IS 'Функции';

COMMENT ON COLUMN cms.post_types.disabled IS 'Отключен';

COMMENT ON COLUMN cms.post_types.tags IS 'Теги';

COMMENT ON COLUMN cms.post_types.visibility IS 'Видимость: публичный тип или встроенный компонент';

COMMENT ON COLUMN cms.post_types.image_field_key IS 'Ключ мета-поля — картинки типа (указатель превью)';

COMMENT ON COLUMN cms.post_types.options IS 'Опции (точка расширения)';

CREATE TABLE cms.posts (
    id uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    modified_at timestamp with time zone,
    deleted_at timestamp with time zone,
    slug character varying(256) NOT NULL,
    tags character varying(128)[] NOT NULL,
    title text NOT NULL,
    content text,
    excerpt text,
    lang_code character varying(10) NOT NULL,
    user_id uuid DEFAULT '00000000-0000-0000-0000-000000000000'::uuid NOT NULL,
    post_type_id uuid DEFAULT '00000000-0000-0000-0000-000000000000'::uuid NOT NULL,
    status_id uuid,
    version bigint NOT NULL
);

COMMENT ON COLUMN cms.posts.id IS 'ИД';

COMMENT ON COLUMN cms.posts.created_at IS 'Создан';

COMMENT ON COLUMN cms.posts.modified_at IS 'Изменен';

COMMENT ON COLUMN cms.posts.deleted_at IS 'Удален в';

COMMENT ON COLUMN cms.posts.slug IS 'slug';

COMMENT ON COLUMN cms.posts.tags IS 'Теги';

COMMENT ON COLUMN cms.posts.title IS 'Название';

COMMENT ON COLUMN cms.posts.content IS 'Текст';

COMMENT ON COLUMN cms.posts.excerpt IS 'Отрывок';

COMMENT ON COLUMN cms.posts.lang_code IS 'Язык';

COMMENT ON COLUMN cms.posts.user_id IS 'ИД пользователя';

COMMENT ON COLUMN cms.posts.status_id IS 'ИД статуса';

CREATE FUNCTION cms.post_is_visible(post cms.posts, definition cms.post_types, public_only boolean) RETURNS boolean
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT NOT coalesce(public_only, false)
        OR (definition.visibility = 0 AND NOT definition.disabled AND post.deleted_at IS NULL)
$$;

CREATE FUNCTION cms.post_or_category_value_occupied(actor jsonb, category boolean, field_id uuid, field_type integer, expected jsonb, exclude_owner uuid) RETURNS boolean
    LANGUAGE plpgsql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.post_slug_occupied(actor jsonb, type_name text, slug text, except_id uuid DEFAULT NULL::uuid) RETURNS boolean
    LANGUAGE plpgsql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.query_content(actor jsonb, source_key text, target_type uuid, query jsonb) RETURNS SETOF jsonb
    LANGUAGE plpgsql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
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
$_$;

CREATE FUNCTION cms.read_active_nav_menus(actor jsonb, menu_ids uuid[]) RETURNS TABLE(id uuid, created_at timestamp with time zone, modified_at timestamp with time zone, title character varying, slug character varying, disabled boolean, tags character varying[], menu_items jsonb, class character varying, style character varying, roles character varying[], roles_inverse boolean)
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.read_feedbacks(actor jsonb, feedback_ids uuid[], read_filter boolean, search_pattern text, include_author boolean) RETURNS TABLE(id uuid, created_at timestamp with time zone, modified_at timestamp with time zone, title text, feedback_type integer, content text, email character varying, phone character varying, filled_username character varying, is_read boolean, authorized_user_id uuid, author_email character varying, author_phone text, author_name text)
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT feedback.id, feedback.created_at, feedback.modified_at, feedback.title, feedback.feedback_type,
        feedback.content, feedback.email, feedback.phone, feedback.filled_username, feedback.is_read,
        feedback.authorized_user_id, author.email, author.phone_number,
        CASE WHEN author.id IS NOT NULL THEN concat_ws(' ', author.last_name, author.first_name, author.middle_name) END
    FROM cms.feedbacks AS feedback
    LEFT JOIN core.users AS author ON include_author AND author.id = feedback.authorized_user_id
    WHERE (feedback_ids IS NULL OR feedback.id = ANY(feedback_ids))
      AND cms.context_is_admin(actor)
      AND (read_filter IS NULL OR feedback.is_read = read_filter)
      AND (search_pattern IS NULL OR feedback.email ILIKE search_pattern OR feedback.title ILIKE search_pattern)
$$;

CREATE FUNCTION cms.read_nav_menus(actor jsonb, menu_ids uuid[], search_pattern text) RETURNS TABLE(id uuid, created_at timestamp with time zone, modified_at timestamp with time zone, title character varying, slug character varying, disabled boolean, tags character varying[], menu_items jsonb, class character varying, style character varying, roles character varying[], roles_inverse boolean)
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.read_post(actor jsonb, post_id uuid DEFAULT NULL::uuid, type_name text DEFAULT NULL::text, slug text DEFAULT NULL::text, include_detail boolean DEFAULT true, public_only boolean DEFAULT false) RETURNS jsonb
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.read_post_back_references(actor jsonb, field_id uuid, target_ids uuid[]) RETURNS TABLE(post_id uuid, target_id uuid)
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE TABLE cms.post_categories (
    id uuid NOT NULL,
    post_type_id uuid NOT NULL,
    root_id uuid NOT NULL,
    parent_id uuid,
    post_category_type_id uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    modified_at timestamp with time zone,
    slug character varying(256) NOT NULL,
    tags character varying(128)[] NOT NULL,
    title character varying(512) NOT NULL,
    path character varying(2048) NOT NULL,
    slug_path character varying(2048) NOT NULL,
    path_ids uuid[] NOT NULL,
    levels_count integer NOT NULL,
    disabled boolean NOT NULL
);

COMMENT ON COLUMN cms.post_categories.id IS 'ИД';

COMMENT ON COLUMN cms.post_categories.created_at IS 'Создан';

COMMENT ON COLUMN cms.post_categories.modified_at IS 'Изменен';

COMMENT ON COLUMN cms.post_categories.slug IS 'slug';

COMMENT ON COLUMN cms.post_categories.tags IS 'Теги';

COMMENT ON COLUMN cms.post_categories.title IS 'Название';

COMMENT ON COLUMN cms.post_categories.disabled IS 'Отключен';

CREATE FUNCTION cms.read_post_categories(actor jsonb, category_ids uuid[], category_type text, post_type text, slug_pattern text, search text) RETURNS SETOF cms.post_categories
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.read_post_category_detail(actor jsonb, category_id uuid) RETURNS jsonb
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.read_post_category_type_fields(actor jsonb, type_id uuid) RETURNS jsonb
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT coalesce(jsonb_agg(to_jsonb(f) ORDER BY f."order", f.id), '[]'::jsonb)
    FROM public.meta_fields AS f WHERE f.post_category_type_id = type_id
$$;

CREATE TABLE cms.post_category_types (
    id uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    modified_at timestamp with time zone,
    title character varying(256) NOT NULL,
    type_name character varying(128) NOT NULL,
    tags character varying(128)[] NOT NULL
);

COMMENT ON COLUMN cms.post_category_types.id IS 'ИД';

COMMENT ON COLUMN cms.post_category_types.created_at IS 'Создан';

COMMENT ON COLUMN cms.post_category_types.modified_at IS 'Изменен';

COMMENT ON COLUMN cms.post_category_types.title IS 'Название';

COMMENT ON COLUMN cms.post_category_types.type_name IS 'Тип';

COMMENT ON COLUMN cms.post_category_types.tags IS 'Теги';

CREATE FUNCTION cms.read_post_category_types(actor jsonb, type_ids uuid[], type_key text, search_pattern text) RETURNS SETOF cms.post_category_types
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT t.* FROM cms.post_category_types AS t
    WHERE (type_ids IS NULL OR t.id = ANY(type_ids))
      AND (type_key IS NULL OR t.type_name = type_key)
      AND (search_pattern IS NULL OR t.type_name ILIKE search_pattern OR t.title ILIKE search_pattern)
$$;

CREATE FUNCTION cms.read_post_collections(target_posts uuid[], target_fields uuid[]) RETURNS SETOF cms.post_field_value
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        stored."bool", stored."int", stored."long", stored."float", stored."decimal",
        stored.date_time, stored.string_short, stored.string_text, NULL::uuid, ARRAY[]::uuid[], NULL::uuid
    FROM cms.post_scalar_list_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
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
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], stored.target_post_id
    FROM cms.post_reference_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], stored.file_id
    FROM cms.post_media_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], coalesce(stored.file_id, stored.user_id, stored.feedback_id, stored.nav_menu_id)
    FROM cms.post_builtin_reference_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
    UNION ALL
    SELECT stored.value_id, stored.post_id, stored.field_id, stored.created_at, stored.modified_at,
        field.type, stored."index",
        NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, ARRAY[]::uuid[], stored.target_id
    FROM cms.post_external_reference_values AS stored
    JOIN cms.meta_fields AS field ON field.id = stored.field_id
    WHERE (target_posts IS NULL OR stored.post_id = ANY(target_posts))
      AND (target_fields IS NULL OR stored.field_id = ANY(target_fields))
$$;

CREATE FUNCTION cms.read_post_decimal_values(target_type uuid, target_fields uuid[], target_posts uuid[]) RETURNS TABLE(post_id uuid, field_id uuid, decimal_value numeric)
    LANGUAGE plpgsql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    field record;
BEGIN
    FOR field IN
        SELECT definition.id, storage.table_name, column_storage.column_name
        FROM cms.post_type_field_storage AS column_storage
        JOIN cms.post_type_storage AS storage USING (post_type_id)
        JOIN cms.meta_fields AS definition ON definition.id = column_storage.field_id
        WHERE storage.post_type_id = target_type AND definition.id = ANY(target_fields)
          AND definition.type = 15 AND definition.is_nullable AND NOT definition.is_multiple
    LOOP
        RETURN QUERY EXECUTE format(
            'SELECT extension.post_id, $1, extension.%I FROM cms.%I AS extension
             WHERE ($2 IS NULL OR extension.post_id = ANY($2)) AND extension.%I IS NOT NULL',
            field.column_name, field.table_name, field.column_name
        ) USING field.id, target_posts;
    END LOOP;
END;
$_$;

CREATE TABLE cms.meta_fields (
    id uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    modified_at timestamp with time zone,
    title character varying(128) NOT NULL,
    key character varying(128) NOT NULL,
    type integer NOT NULL,
    variants jsonb,
    max_value numeric,
    min_value numeric,
    description text NOT NULL,
    is_nullable boolean NOT NULL,
    "order" integer NOT NULL,
    tags character varying(128)[] NOT NULL,
    hidden boolean NOT NULL,
    disabled boolean NOT NULL,
    model_name character varying(128),
    "default" jsonb,
    options jsonb,
    post_type_id uuid NOT NULL,
    is_multiple boolean DEFAULT false NOT NULL
);

COMMENT ON COLUMN cms.meta_fields.id IS 'ИД';

COMMENT ON COLUMN cms.meta_fields.created_at IS 'Создан';

COMMENT ON COLUMN cms.meta_fields.modified_at IS 'Изменен';

COMMENT ON COLUMN cms.meta_fields.title IS 'Название';

COMMENT ON COLUMN cms.meta_fields.key IS 'Key';

COMMENT ON COLUMN cms.meta_fields.type IS 'Тип';

COMMENT ON COLUMN cms.meta_fields.max_value IS 'Максимальное';

COMMENT ON COLUMN cms.meta_fields.min_value IS 'Минимальное';

COMMENT ON COLUMN cms.meta_fields.description IS 'Описание';

COMMENT ON COLUMN cms.meta_fields.is_nullable IS 'IsNullable';

COMMENT ON COLUMN cms.meta_fields."order" IS 'Порядок';

COMMENT ON COLUMN cms.meta_fields.tags IS 'Теги';

COMMENT ON COLUMN cms.meta_fields.hidden IS 'Скрытое: хранится и отдаётся в API, но скрыт в формах';

COMMENT ON COLUMN cms.meta_fields.disabled IS 'Отключен: исключён из генерации/форм, значения сохраняются';

COMMENT ON COLUMN cms.meta_fields.model_name IS 'Модель';

COMMENT ON COLUMN cms.meta_fields.options IS 'Опции (точка расширения)';

COMMENT ON COLUMN cms.meta_fields.is_multiple IS 'Множественное: поле допускает несколько значений';

CREATE FUNCTION cms.read_post_filter_matches(field cms.meta_fields, filter_op text, raw text, choices text[], admin boolean, public_only boolean) RETURNS TABLE(post_id uuid)
    LANGUAGE plpgsql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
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
$_$;

CREATE FUNCTION cms.read_post_form(actor jsonb, post_id uuid) RETURNS jsonb
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT (cms.read_post_rows(actor, ARRAY[post.id], true, true, NULL)->0)
        || jsonb_build_object('type_definition', definition)
    FROM cms.post_read_candidates AS post
    CROSS JOIN LATERAL cms.read_post_type_definitions(actor, post.post_type_id, NULL) AS definition
    WHERE post.id = post_id
        AND cms.can_read_post(post.is_active, post.is_public, (SELECT cms.context_is_admin(actor)), false)
$$;

CREATE FUNCTION cms.read_post_grid(actor jsonb, query jsonb) RETURNS jsonb
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT cms.list_posts(actor, query)
$$;

CREATE FUNCTION cms.read_post_meta_values(target_posts uuid[], target_fields uuid[], retain_unresolved boolean) RETURNS TABLE(id uuid, post_id uuid, meta_field_id uuid, created_at timestamp with time zone, modified_at timestamp with time zone, type integer, index integer, bool boolean, "int" integer, long bigint, "float" double precision, "decimal" numeric, date_time timestamp without time zone, string_short character varying, string_text text, variant_id uuid, variants_ids uuid[], model_id uuid)
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT * FROM cms.read_post_collections(target_posts, target_fields)
    UNION ALL
    SELECT * FROM cms.read_post_single_values(target_posts, target_fields)
$$;

CREATE FUNCTION cms.read_post_rows(actor jsonb, post_ids uuid[], include_detail boolean, include_categories boolean, grid_fields text[], public_only boolean DEFAULT false) RETURNS jsonb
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

CREATE FUNCTION cms.read_post_scalar_values(target_type uuid, target_fields uuid[], target_posts uuid[]) RETURNS TABLE(post_id uuid, field_id uuid, bool boolean, "int" integer, long bigint, "float" double precision, "decimal" numeric, date_time timestamp without time zone, string_short text, string_text text)
    LANGUAGE plpgsql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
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
$_$;

CREATE FUNCTION cms.read_post_single_values(target_posts uuid[], target_fields uuid[]) RETURNS TABLE(id uuid, post_id uuid, meta_field_id uuid, created_at timestamp with time zone, modified_at timestamp with time zone, type integer, index integer, bool boolean, "int" integer, long bigint, "float" double precision, "decimal" numeric, date_time timestamp without time zone, string_short character varying, string_text text, variant_id uuid, variants_ids uuid[], model_id uuid)
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.read_post_type_definitions(actor jsonb, target_type uuid, target_name text) RETURNS SETOF jsonb
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.read_post_types(actor jsonb) RETURNS TABLE(id uuid, created_at timestamp with time zone, modified_at timestamp with time zone, disabled boolean, enabled_features jsonb, image_field_key character varying, options jsonb, tags character varying[], title text, type_name character varying, visibility integer, xmin xid)
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT post_type.id, post_type.created_at, post_type.modified_at, post_type.disabled, post_type.enabled_features,
        post_type.image_field_key, post_type.options, post_type.tags, post_type.title, post_type.type_name,
        post_type.visibility, post_type.xmin
    FROM cms.post_types AS post_type
    WHERE NOT post_type.disabled OR (SELECT cms.context_is_admin(actor));
$$;

CREATE FUNCTION cms.read_posts_for_query(actor jsonb, type_key text, post_ids uuid[], include_meta boolean) RETURNS SETOF jsonb
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT cms.read_posts_for_query(actor, type_key, post_ids, include_meta, false)
$$;

CREATE FUNCTION cms.read_posts_for_query(actor jsonb, type_key text, post_ids uuid[], include_meta boolean, public_only boolean) RETURNS SETOF jsonb
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.rebuild_post_category_paths(actor jsonb, category_type_id uuid, category_id uuid) RETURNS integer
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    changed integer;
BEGIN
    PERFORM cms.require_user(actor);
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

CREATE FUNCTION cms.refresh_post_category_descendants() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    WITH RECURSIVE descendants(id, path_ids, slug_path) AS (
        SELECT NEW.id, NEW.path_ids, NEW.slug_path::text
        UNION ALL
        SELECT child.id, parent.path_ids || child.id, parent.slug_path || '/' || child.slug
        FROM descendants AS parent
        JOIN cms.post_categories AS child ON child.parent_id = parent.id
        WHERE child.id <> ALL(parent.path_ids)
    )
    UPDATE cms.post_categories AS child
    SET path_ids = tree.path_ids, slug_path = tree.slug_path, root_id = tree.path_ids[1],
        path = '/' || array_to_string(tree.path_ids, '/'), levels_count = cardinality(tree.path_ids)
    FROM descendants AS tree WHERE child.id = tree.id AND child.id <> NEW.id;

    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.regenerate_post_meta_values(actor jsonb, meta_values jsonb) RETURNS integer
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.require_admin(actor jsonb) RETURNS void
    LANGUAGE plpgsql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    IF NOT cms.context_is_admin(actor) THEN
        RAISE EXCEPTION 'CMS administrator required' USING ERRCODE = '42501', CONSTRAINT = 'cms_access';
    END IF;
END;
$$;

CREATE FUNCTION cms.require_user(actor jsonb) RETURNS uuid
    LANGUAGE plpgsql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    user_id uuid := cms.context_user_id(actor);
BEGIN
    IF NOT EXISTS (SELECT FROM core.users AS account WHERE account.id = user_id) THEN
        RAISE EXCEPTION 'CMS authentication required' USING ERRCODE = '42501', CONSTRAINT = 'cms_access';
    END IF;
    RETURN user_id;
END;
$$;

CREATE FUNCTION cms.resolve_post_write_target(requested_type text, status_slug text, categories uuid[], existing_type uuid DEFAULT NULL::uuid) RETURNS TABLE(type_id uuid, status_id uuid)
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    target cms.post_types;
BEGIN
    -- Catalog changes and post writes lock types before posts, in the same order.
    PERFORM post_type.id FROM cms.post_types AS post_type
    WHERE post_type.id = existing_type OR post_type.type_name = requested_type
    ORDER BY post_type.id FOR NO KEY UPDATE;

    SELECT * INTO target FROM cms.post_types
    WHERE type_name = requested_type AND NOT disabled FOR NO KEY UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Тип поста "%" отключён или отсутствует.', requested_type
            USING ERRCODE = '23514', CONSTRAINT = 'cms_writable_post_type';
    END IF;

    IF target.enabled_features ? 'Single' AND target.id IS DISTINCT FROM existing_type
       AND EXISTS (SELECT FROM cms.posts WHERE post_type_id = target.id) THEN
        RAISE EXCEPTION 'Тип поста "%" допускает только одну запись.', requested_type
            USING ERRCODE = '23514', CONSTRAINT = 'cms_single_post_type';
    END IF;

    IF NULLIF(status_slug, '') IS NOT NULL THEN
        IF target.enabled_features ? 'Status' THEN
            SELECT status.id INTO status_id FROM cms.post_statuses AS status
            WHERE status.post_type_id = target.id AND status.slug = status_slug;
        END IF;
        IF status_id IS NULL THEN
            RAISE EXCEPTION 'Статус "%" недопустим для типа "%".', status_slug, requested_type
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_status';
        END IF;
    END IF;

    IF cardinality(categories) > 0 AND NOT (target.enabled_features ? 'Category') THEN
        RAISE EXCEPTION 'Категории отключены для типа "%".', requested_type
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_categories';
    END IF;

    type_id := target.id;
    RETURN NEXT;
END;
$$;

CREATE FUNCTION cms.revalidate_post_collection_definition() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    store name := cms.post_collection_table(NEW.type, NEW.is_multiple, NEW.model_name);
    post_id uuid;
BEGIN
    IF store IS NULL THEN RETURN NULL; END IF;
    IF TG_OP = 'UPDATE' THEN
        -- Recheck variant membership, owner, cardinality and typed targets against the new definition.
        EXECUTE format('UPDATE cms.%I SET "index" = "index" WHERE field_id = $1', store) USING NEW.id;
    END IF;
    IF NOT NEW.disabled AND NOT NEW.is_nullable THEN
        FOR post_id IN SELECT id FROM cms.posts WHERE post_type_id = NEW.post_type_id LOOP
            PERFORM cms.check_required_post_collection(post_id, NEW.id);
        END LOOP;
    END IF;
    RETURN NULL;
END;
$_$;

CREATE FUNCTION cms.runtime_operation_signatures() RETURNS SETOF regprocedure
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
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

CREATE FUNCTION cms.save_nav_menu(actor jsonb, menu_id uuid, creating boolean, menu_title text, menu_slug text, menu_disabled boolean, menu_tags text[], item_list jsonb, menu_class text, menu_style text, menu_roles text[], invert_roles boolean) RETURNS uuid
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    PERFORM cms.require_admin(actor);
    IF creating THEN
        INSERT INTO cms.nav_menus (id, title, slug, disabled, tags, menu_items, class, style, roles, roles_inverse)
        VALUES (menu_id, menu_title, menu_slug, menu_disabled, menu_tags, item_list, menu_class, menu_style, menu_roles, invert_roles);
    ELSE
        UPDATE cms.nav_menus
        SET title = menu_title, slug = menu_slug, disabled = menu_disabled, tags = menu_tags, menu_items = item_list,
            class = menu_class, style = menu_style, roles = menu_roles, roles_inverse = invert_roles, modified_at = statement_timestamp()
        WHERE id = menu_id;
        IF NOT FOUND THEN RETURN NULL; END IF;
    END IF;
    RETURN menu_id;
END;
$$;

CREATE FUNCTION cms.save_post_category(actor jsonb, category_id uuid, creating boolean, category_title text, category_slug text, category_tags text[], category_type uuid, post_type uuid, parent_category uuid, category_disabled boolean, meta_values jsonb) RETURNS uuid
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    updated_at timestamptz := statement_timestamp();
    written_count integer;
BEGIN
    PERFORM cms.require_user(actor);
    IF creating THEN
        INSERT INTO cms.post_categories (
            id, title, slug, tags, post_category_type_id, post_type_id, parent_id, disabled,
            path, slug_path, root_id, path_ids, levels_count
        )
        VALUES (
            category_id, category_title, category_slug, category_tags, category_type, post_type, parent_category,
            category_disabled, '', '', category_id, ARRAY[category_id], 1
        );
    ELSE
        UPDATE cms.post_categories SET
            title = category_title, slug = category_slug, tags = category_tags, post_category_type_id = category_type,
            post_type_id = post_type, parent_id = parent_category, disabled = category_disabled, modified_at = updated_at
        WHERE id = category_id;
        IF NOT FOUND THEN RETURN NULL; END IF;
    END IF;

    IF meta_values IS NULL THEN RETURN category_id; END IF;

    DELETE FROM cms.post_category_meta_values AS stored
    WHERE stored.post_category_id = category_id AND NOT EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS value(id uuid) WHERE value.id = stored.id
    );

    INSERT INTO cms.post_category_meta_values AS stored (
        id, post_category_id, meta_field_id, type, "index", "bool", "int", "long", "float", "decimal", date_time,
        string_short, string_text, variant_id, variants_ids, model_id, created_at
    )
    SELECT value.id, category_id, value.meta_field_id, value.type, value."index",
        value."bool", value."int", value."long", value."float", value."decimal", value.date_time,
        CASE WHEN NOT creating AND value.type = 30 THEN left(selected_variant.key, 256) ELSE value.string_short END,
        value.string_text, value.variant_id, value.variants_ids, value.model_id, updated_at
    FROM jsonb_to_recordset(meta_values) AS value(
        id uuid, meta_field_id uuid, type integer, "index" integer, "bool" boolean, "int" integer, "long" bigint,
        "float" double precision, "decimal" numeric, date_time timestamp without time zone, string_short text,
        string_text text, variant_id uuid, variants_ids uuid[], model_id uuid
    )
    LEFT JOIN LATERAL (
        SELECT variant->>'Key' AS key
        FROM public.meta_fields AS field
        CROSS JOIN LATERAL jsonb_array_elements(field.variants) AS variant
        WHERE value.type = 30 AND field.id = value.meta_field_id AND field.type = 30
          AND (variant->>'Id')::uuid = value.variant_id
        LIMIT 1
    ) AS selected_variant ON NOT creating
    ON CONFLICT (id) DO UPDATE SET
        type = EXCLUDED.type, "index" = EXCLUDED."index", "bool" = EXCLUDED."bool", "int" = EXCLUDED."int",
        "long" = EXCLUDED."long", "float" = EXCLUDED."float", "decimal" = EXCLUDED."decimal",
        date_time = EXCLUDED.date_time, string_short = EXCLUDED.string_short, string_text = EXCLUDED.string_text,
        variant_id = EXCLUDED.variant_id, variants_ids = EXCLUDED.variants_ids, model_id = EXCLUDED.model_id,
        modified_at = updated_at
    WHERE NOT creating AND stored.post_category_id = category_id;

    GET DIAGNOSTICS written_count = ROW_COUNT;
    IF written_count <> jsonb_array_length(meta_values) THEN
        RAISE EXCEPTION 'Значение метаполя уже используется.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_category_meta_owner';
    END IF;
    RETURN category_id;
END;
$$;

CREATE FUNCTION cms.save_post_category_type(actor jsonb, type_id uuid, creating boolean, title text, type_key text, tags text[], fields jsonb) RETURNS uuid
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    field record;
    previous_type integer;
    change_time timestamptz := statement_timestamp();
BEGIN
    PERFORM cms.require_admin(actor);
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

CREATE FUNCTION cms.save_post_type_definition(actor jsonb, target_type uuid, expected_version xid, definition jsonb, create_type boolean) RETURNS uuid
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    previous_name text;
    current_version xid;
    requested cms.post_types;
    field cms.meta_fields;
    status cms.post_statuses;
    timestamp_now timestamptz := statement_timestamp();
    relation_before text;
    relation_after text;
    missing_required_key text;
BEGIN
    PERFORM cms.require_admin(actor);
    requested := jsonb_populate_record(NULL::cms.post_types, definition);
    IF create_type THEN
        INSERT INTO cms.post_types (
            id, type_name, title, tags, enabled_features, disabled, visibility, image_field_key, options
        )
        VALUES (target_type, requested.type_name, requested.title, requested.tags, requested.enabled_features,
            requested.disabled, requested.visibility, requested.image_field_key, requested.options);
    ELSE
        IF expected_version IS NULL THEN
            RAISE EXCEPTION 'A version is required to edit the post type'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_edit_version';
        END IF;
        SELECT post_type.type_name, post_type.xmin INTO previous_name, current_version
        FROM cms.post_types AS post_type WHERE post_type.id = target_type FOR UPDATE;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Post type % does not exist', target_type
                USING ERRCODE = 'P0002', CONSTRAINT = 'cms_post_type_not_found';
        END IF;
        IF current_version <> expected_version THEN
            RAISE EXCEPTION 'The post type definition has changed'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_edit_version';
        END IF;
        UPDATE cms.post_types AS post_type SET
            type_name = requested.type_name, title = requested.title, tags = requested.tags,
            enabled_features = requested.enabled_features, disabled = requested.disabled,
            visibility = requested.visibility, image_field_key = requested.image_field_key,
            options = CASE WHEN definition ? 'options' THEN
                nullif((coalesce(post_type.options, '{}'::jsonb) - 'systemFields') ||
                       coalesce(requested.options, '{}'::jsonb), '{}'::jsonb)
                ELSE post_type.options END,
            modified_at = timestamp_now
        WHERE post_type.id = target_type;
    END IF;

    IF jsonb_typeof(definition->'fields') IS DISTINCT FROM 'array'
       OR jsonb_typeof(definition->'statuses') IS DISTINCT FROM 'array' THEN
        RAISE EXCEPTION 'Fields and statuses must be arrays'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_definition';
    END IF;
    IF EXISTS (
        SELECT FROM jsonb_to_recordset(definition->'fields') AS item(id uuid)
        GROUP BY id HAVING id IS NULL OR count(*) > 1
    ) OR EXISTS (
        SELECT FROM jsonb_to_recordset(definition->'statuses') AS item(id uuid)
        GROUP BY id HAVING id IS NULL OR count(*) > 1
    ) THEN
        RAISE EXCEPTION 'Field and status IDs must be present and unique'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_definition';
    END IF;

    relation_before := 'Post.' || previous_name;
    relation_after := 'Post.' || requested.type_name;
    IF relation_before IS NOT NULL AND relation_before <> relation_after THEN
        UPDATE public.meta_fields SET model_name = relation_after WHERE model_name = relation_before;
        WITH retargeted AS (
            UPDATE cms.meta_fields SET model_name = relation_after, modified_at = timestamp_now
            WHERE model_name = relation_before AND post_type_id <> target_type
            RETURNING post_type_id
        )
        UPDATE cms.post_types SET modified_at = timestamp_now
        WHERE id IN (SELECT post_type_id FROM retargeted);
    END IF;

    DELETE FROM cms.meta_fields AS stored
    WHERE stored.post_type_id = target_type AND NOT EXISTS (
        SELECT FROM jsonb_to_recordset(definition->'fields') AS item(id uuid) WHERE item.id = stored.id);
    FOR field IN SELECT * FROM jsonb_populate_recordset(NULL::cms.meta_fields, definition->'fields') LOOP
        IF field.model_name = relation_before THEN field.model_name := relation_after; END IF;
        IF field.key !~ '^[a-z_][a-z0-9_]*$' OR jsonb_typeof(field.variants) IS DISTINCT FROM 'array'
            OR EXISTS (
                SELECT FROM jsonb_to_recordset(field.variants) AS variant("Id" uuid, "Key" text)
                GROUP BY "Id" HAVING "Id" IS NULL OR count(*) > 1
            ) OR EXISTS (
                SELECT FROM jsonb_to_recordset(field.variants) AS variant("Key" text)
                GROUP BY "Key" HAVING "Key" IS NULL OR "Key" !~ '^[a-z_][a-z0-9_]*$' OR count(*) > 1
            ) THEN
            RAISE EXCEPTION 'Invalid field or variant definition for "%"', field.key
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_definition';
        END IF;
        INSERT INTO cms.meta_fields AS stored (
            id, post_type_id, key, title, description, type, tags, "order", model_name,
            min_value, max_value, hidden, disabled, is_nullable, is_multiple, variants, "default", options
        )
        VALUES (field.id, target_type, field.key, field.title, field.description, field.type, field.tags,
            field."order", field.model_name, field.min_value, field.max_value, field.hidden, field.disabled,
            field.is_nullable, field.is_multiple, field.variants, field."default", field.options)
        ON CONFLICT (id) DO UPDATE SET
            key = EXCLUDED.key, title = EXCLUDED.title, description = EXCLUDED.description, type = EXCLUDED.type,
            tags = EXCLUDED.tags, "order" = EXCLUDED."order", model_name = EXCLUDED.model_name,
            min_value = EXCLUDED.min_value, max_value = EXCLUDED.max_value, hidden = EXCLUDED.hidden,
            disabled = EXCLUDED.disabled, is_nullable = EXCLUDED.is_nullable, is_multiple = EXCLUDED.is_multiple,
            variants = EXCLUDED.variants, "default" = EXCLUDED."default", options = EXCLUDED.options,
            modified_at = timestamp_now
        WHERE stored.post_type_id = target_type;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Field % belongs to a different post type', field.id
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_definition';
        END IF;
    END LOOP;

    SELECT stored.key INTO missing_required_key
    FROM cms.meta_fields AS stored
    WHERE stored.post_type_id = target_type AND NOT stored.disabled AND NOT stored.is_nullable
      AND cms.optional_scalar_field_sql_type(stored.type, true, stored.is_multiple) IS NOT NULL
      AND NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = stored.id AND is_required)
    LIMIT 1;
    IF FOUND THEN
        RAISE EXCEPTION 'Required field "%" needs values for existing posts or a usable default', missing_required_key
            USING ERRCODE = '23514', CONSTRAINT = 'cms_required_scalar_value', COLUMN = missing_required_key;
    END IF;

    DELETE FROM cms.post_statuses AS stored
    WHERE stored.post_type_id = target_type AND NOT EXISTS (
        SELECT FROM jsonb_to_recordset(definition->'statuses') AS item(id uuid) WHERE item.id = stored.id);
    FOR status IN SELECT * FROM jsonb_populate_recordset(NULL::cms.post_statuses, definition->'statuses') LOOP
        INSERT INTO cms.post_statuses AS stored (id, post_type_id, slug, title, color, "order")
        VALUES (status.id, target_type, status.slug, status.title, status.color, status."order")
        ON CONFLICT (id) DO UPDATE SET slug = EXCLUDED.slug, title = EXCLUDED.title, color = EXCLUDED.color,
            "order" = EXCLUDED."order", modified_at = timestamp_now
        WHERE stored.post_type_id = target_type;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Status % belongs to a different post type', status.id
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_definition';
        END IF;
    END LOOP;
    RETURN target_type;
END;
$_$;

CREATE FUNCTION cms.set_post_category_path() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    parent cms.post_categories;
BEGIN
    IF NEW.parent_id IS NULL THEN
        NEW.path_ids := ARRAY[NEW.id];
        NEW.slug_path := '/' || NEW.slug;
    ELSE
        SELECT * INTO parent FROM cms.post_categories AS category WHERE category.id = NEW.parent_id;
        IF NOT FOUND OR NEW.id = NEW.parent_id OR NEW.id = ANY(parent.path_ids) THEN
            RAISE EXCEPTION 'Недопустимая родительская категория.'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_category_parent';
        END IF;
        NEW.path_ids := parent.path_ids || NEW.id;
        NEW.slug_path := parent.slug_path || '/' || NEW.slug;
    END IF;
    NEW.path := '/' || array_to_string(NEW.path_ids, '/');
    NEW.root_id := NEW.path_ids[1];
    NEW.levels_count := cardinality(NEW.path_ids);
    RETURN NEW;
END;
$$;

CREATE FUNCTION cms.sync_post_scalar_field_storage_required() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    type_id uuid := CASE WHEN TG_OP = 'DELETE' THEN OLD.post_type_id ELSE NEW.post_type_id END;
    target_field_id uuid := CASE WHEN TG_OP = 'DELETE' THEN OLD.id ELSE NEW.id END;
    storage_table name;
    storage_column name;
    old_type text;
    new_type text;
    old_required boolean;
    new_required boolean;
    has_values boolean;
    default_key text;
    default_value text;
    default_measure numeric;
BEGIN
    IF TG_OP = 'UPDATE' AND (OLD.type, OLD.is_multiple, OLD.is_nullable, OLD.disabled)
         IS NOT DISTINCT FROM (NEW.type, NEW.is_multiple, NEW.is_nullable, NEW.disabled) THEN
        RETURN NULL;
    END IF;
    IF TG_OP <> 'DELETE' THEN
        new_type := cms.optional_scalar_field_sql_type(NEW.type, true, NEW.is_multiple);
        new_required := new_type IS NOT NULL AND NOT NEW.is_nullable AND NOT NEW.disabled;
    END IF;

    SELECT storage.table_name, catalog.column_name, catalog.is_required
    INTO storage_table, storage_column, old_required
    FROM cms.post_type_storage AS storage
    LEFT JOIN cms.post_type_field_storage AS catalog ON catalog.field_id = target_field_id
    WHERE storage.post_type_id = type_id
    FOR UPDATE OF storage;
    IF NOT FOUND OR (storage_column IS NULL AND new_type IS NULL) THEN RETURN NULL; END IF;

    IF storage_column IS NOT NULL THEN
        old_type := cms.optional_scalar_field_sql_type(OLD.type, true, OLD.is_multiple);
        IF new_type IS DISTINCT FROM old_type THEN
            IF (old_type = 'integer' AND new_type IN ('bigint', 'numeric'))
                OR (old_type = 'bigint' AND new_type = 'numeric')
                OR (old_type = 'character varying(256)' AND new_type = 'text') THEN
                EXECUTE format('ALTER TABLE cms.%I ALTER COLUMN %I TYPE %s USING %I::%s',
                    storage_table, storage_column, new_type, storage_column, new_type);
            ELSE
                IF TG_OP = 'UPDATE' THEN
                    EXECUTE format('SELECT EXISTS (SELECT FROM cms.%I WHERE %I IS NOT NULL)',
                        storage_table, storage_column) INTO has_values;
                    IF has_values THEN
                        RAISE EXCEPTION 'Нельзя преобразовать заполненное поле "%" в новый тип.', OLD.key
                            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_field_conversion', COLUMN = OLD.key;
                    END IF;
                END IF;
                EXECUTE format('ALTER TABLE cms.%I DROP COLUMN %I', storage_table, storage_column);
                DELETE FROM cms.post_type_field_storage AS catalog WHERE catalog.field_id = target_field_id;
                storage_column := NULL;
                old_required := false;
            END IF;
        END IF;
    END IF;

    IF new_type IS NOT NULL THEN
        IF storage_column IS NULL THEN
            storage_column := 'field_' || replace(target_field_id::text, '-', '');
            EXECUTE format('ALTER TABLE cms.%I ADD COLUMN %I %s', storage_table, storage_column, new_type);
            INSERT INTO cms.post_type_field_storage (field_id, post_type_id, column_name)
            VALUES (target_field_id, type_id, storage_column);
            old_required := false;
        END IF;

        IF new_required AND NOT old_required THEN
            EXECUTE format('SELECT EXISTS (SELECT FROM cms.%I WHERE %I IS NULL)',
                storage_table, storage_column) INTO has_values;
            IF has_values THEN
                default_key := CASE NEW.type
                    WHEN 3 THEN 'Bool' WHEN 9 THEN 'Int' WHEN 11 THEN 'Long' WHEN 13 THEN 'Float'
                    WHEN 15 THEN 'Decimal' WHEN 16 THEN 'DateTime' WHEN 18 THEN 'StringShort' WHEN 28 THEN 'StringText'
                END;
                default_value := NEW."default"->>default_key;
                IF default_value IS NOT NULL THEN
                    default_measure := CASE
                        WHEN NEW.type IN (9, 11, 13, 15) THEN default_value::numeric
                        WHEN NEW.type IN (18, 28) THEN length(default_value)
                    END;
                END IF;
                IF default_value IS NULL OR (NEW.type = 18 AND length(default_value) > 256)
                    OR NEW.options ? 'generator'
                    OR (jsonb_typeof(NEW.options->'validators') = 'array' AND NEW.options->'validators' <> '[]'::jsonb)
                    OR default_measure < NEW.min_value OR default_measure > NEW.max_value THEN
                    RAISE EXCEPTION 'Required field "%" needs values for existing posts or a usable default', NEW.key
                        USING ERRCODE = '23514', CONSTRAINT = 'cms_required_scalar_value', COLUMN = NEW.key;
                END IF;
                EXECUTE format('UPDATE cms.%I SET %I = $1::%s WHERE %I IS NULL',
                    storage_table, storage_column, new_type, storage_column) USING default_value;
            END IF;
            EXECUTE format('ALTER TABLE cms.%I ALTER COLUMN %I SET NOT NULL', storage_table, storage_column);
        ELSIF old_required AND NOT new_required THEN
            EXECUTE format('ALTER TABLE cms.%I ALTER COLUMN %I DROP NOT NULL', storage_table, storage_column);
        END IF;
        IF old_required <> new_required THEN
            UPDATE cms.post_type_field_storage AS catalog SET is_required = new_required
            WHERE catalog.field_id = target_field_id;
        END IF;
    END IF;
    IF old_type IS DISTINCT FROM new_type OR old_required IS DISTINCT FROM new_required THEN
        UPDATE cms.post_type_storage SET applied_version = applied_version + 1 WHERE post_type_id = type_id;
    END IF;
    RETURN NULL;
END;
$_$;

CREATE FUNCTION cms.update_feedback_type(actor jsonb, feedback_id uuid, kind integer) RETURNS boolean
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    PERFORM cms.require_admin(actor);
    UPDATE cms.feedbacks SET feedback_type = kind, modified_at = statement_timestamp() WHERE id = feedback_id;
    RETURN FOUND;
END;
$$;

CREATE FUNCTION cms.update_post(actor jsonb, target_post uuid, expected_version bigint, type_name text, post_title text, post_slug text, post_tags text[], status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb) RETURNS bigint
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    type_id uuid;
    resolved_status uuid;
    previous_type_id uuid;
    updated_at timestamptz := statement_timestamp();
    value cms.post_field_value;
    saved_version bigint;
BEGIN
    PERFORM cms.require_user(actor);
    SELECT post.post_type_id INTO previous_type_id
    FROM cms.posts AS post WHERE post.id = target_post AND post.version = expected_version;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Версия поста изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_version';
    END IF;

    SELECT target.type_id, target.status_id INTO type_id, resolved_status
    FROM cms.resolve_post_write_target(type_name, status_slug, categories, previous_type_id) AS target;

    IF previous_type_id <> type_id AND EXISTS (
        SELECT FROM cms.post_types WHERE id = previous_type_id AND enabled_features ? 'Single'
    ) THEN
        RAISE EXCEPTION 'Нельзя сменить тип единственной записи.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_single_post_type';
    END IF;

    UPDATE cms.posts AS post
    SET post_type_id = type_id, title = post_title, slug = post_slug, tags = post_tags,
        status_id = resolved_status,
        content = post_content, excerpt = post_excerpt, lang_code = post_lang_code, modified_at = updated_at
    WHERE post.id = target_post AND post.version = expected_version
    RETURNING post.version INTO saved_version;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Версия поста изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_version';
    END IF;

    DELETE FROM cms.post_post_categories_entity AS category
    WHERE category.post_id = target_post AND category.post_category_id <> ALL(categories);

    INSERT INTO cms.post_post_categories_entity (post_id, post_category_id)
    SELECT target_post, category_id FROM unnest(categories) AS requested(category_id)
    ON CONFLICT (post_id, post_category_id) DO NOTHING;

    IF meta_values IS NOT NULL OR previous_type_id <> type_id THEN
        PERFORM cms.write_post_scalar_columns(target_post, meta_values, true);
    END IF;

    IF meta_values IS NULL THEN RETURN saved_version; END IF;

    IF previous_type_id <> type_id AND EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(meta_field_id uuid)
        LEFT JOIN cms.meta_fields AS field ON field.id = requested.meta_field_id
        WHERE field.post_type_id IS DISTINCT FROM type_id
    ) THEN
        RAISE EXCEPTION 'При смене типа все метаполя должны принадлежать новому типу.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    PERFORM cms.clear_post_collections(target_post, ARRAY(
        SELECT requested.id FROM jsonb_to_recordset(meta_values) AS requested(id uuid)
        WHERE requested.id IS NOT NULL
    ));

    IF EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(id uuid, meta_field_id uuid)
        WHERE NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = requested.meta_field_id)
        GROUP BY requested.id HAVING count(*) > 1
    ) THEN
        RAISE EXCEPTION 'A post field value was specified more than once.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    FOR value IN
        SELECT requested.* FROM jsonb_populate_recordset(NULL::cms.post_field_value, meta_values) AS requested
        WHERE NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = requested.meta_field_id)
    LOOP
        value.post_id := target_post;
        value.created_at := updated_at;
        PERFORM cms.write_post_field_value(value, false);
    END LOOP;

    RETURN saved_version;
END;
$$;

CREATE FUNCTION cms.update_post_type_presentation(actor jsonb, type_id uuid, template text, grid jsonb, form jsonb) RETURNS boolean
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
BEGIN
    PERFORM cms.require_admin(actor);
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

CREATE FUNCTION cms.validate_post_collection_item() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    field cms.meta_fields;
    owner_type uuid;
    target_type uuid;
    target_name text;
    payload jsonb := to_jsonb(NEW);
    scalar_column name;
    populated boolean;
    other_store name;
    duplicate_id boolean;
BEGIN
    -- Serialize writes of a post's values, including rows removed by a target FK.
    SELECT post_type_id INTO owner_type FROM cms.posts
    WHERE id = CASE WHEN TG_OP = 'DELETE' THEN OLD.post_id ELSE NEW.post_id END
    FOR NO KEY UPDATE;
    IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;

    IF TG_OP = 'UPDATE' AND (NEW.value_id, NEW.post_id, NEW.field_id)
        IS DISTINCT FROM (OLD.value_id, OLD.post_id, OLD.field_id) THEN
        RAISE EXCEPTION 'Cannot move a collection item to another post or field'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    SELECT * INTO field FROM cms.meta_fields WHERE id = NEW.field_id FOR SHARE;
    IF field.post_type_id IS NULL OR field.post_type_id IS DISTINCT FROM owner_type
       OR cms.post_collection_table(field.type, field.is_multiple, field.model_name) IS DISTINCT FROM TG_TABLE_NAME::name THEN
        RAISE EXCEPTION 'Collection value does not match its post field'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;
    IF NOT field.is_multiple AND NEW."index" <> 0 THEN
        RAISE EXCEPTION 'Field "%" only accepts one value', field.key
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_collection_cardinality', COLUMN = field.key;
    END IF;

    CASE TG_TABLE_NAME
    WHEN 'post_scalar_list_values' THEN
        scalar_column := cms.scalar_eav_column(field.type);
        populated := payload->>scalar_column::text IS NOT NULL;
        IF NOT populated AND num_nonnulls(NEW."bool", NEW."int", NEW."long", NEW."float", NEW."decimal",
            NEW.date_time, NEW.string_short, NEW.string_text) <> 0 THEN
            RAISE EXCEPTION 'List item has the wrong scalar type'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
        END IF;
    WHEN 'post_choice_values' THEN
        IF (field.type = 30 AND cardinality(NEW.variants_ids) <> 0)
           OR (field.type = 31 AND NEW.variant_id IS NOT NULL)
           OR EXISTS (
                SELECT FROM unnest(NEW.variants_ids || CASE WHEN NEW.variant_id IS NULL THEN ARRAY[]::uuid[]
                                                            ELSE ARRAY[NEW.variant_id] END) AS selected(id)
                WHERE NOT EXISTS (SELECT FROM jsonb_array_elements(field.variants) AS item
                                  WHERE (item->>'Id')::uuid = selected.id)
           ) THEN
            RAISE EXCEPTION 'Field "%" contains an invalid variant', field.key
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_choice_variant', COLUMN = field.key;
        END IF;
        populated := NEW.variant_id IS NOT NULL OR cardinality(NEW.variants_ids) > 0;
    WHEN 'post_reference_values' THEN
        populated := NEW.target_post_id IS NOT NULL;
        NEW.target_type_id := NULL;
        IF populated THEN
            SELECT post.post_type_id, type.type_name INTO target_type, target_name
            FROM cms.posts AS post JOIN cms.post_types AS type ON type.id = post.post_type_id
            WHERE post.id = NEW.target_post_id FOR KEY SHARE OF post;
            IF NOT FOUND OR (field.model_name <> 'Post' AND field.model_name <> 'Post.' || target_name) THEN
                RAISE EXCEPTION 'Field "%" must reference an existing %', field.key, field.model_name
                    USING ERRCODE = '23514', CONSTRAINT = 'cms_post_reference_model', COLUMN = field.key;
            END IF;
            IF field.model_name <> 'Post' THEN NEW.target_type_id := target_type; END IF;
        END IF;
    WHEN 'post_media_values' THEN
        populated := NEW.file_id IS NOT NULL;
    WHEN 'post_builtin_reference_values' THEN
        populated := num_nonnulls(NEW.file_id, NEW.user_id, NEW.feedback_id, NEW.nav_menu_id) > 0;
        IF populated AND (payload->>(CASE field.model_name WHEN 'File' THEN 'file_id' WHEN 'User' THEN 'user_id'
                           WHEN 'Feedback' THEN 'feedback_id' WHEN 'NavMenu' THEN 'nav_menu_id' END)) IS NULL THEN
            RAISE EXCEPTION 'Field "%" must reference a %', field.key, field.model_name
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_builtin_reference_target', COLUMN = field.key;
        END IF;
    ELSE
        populated := NEW.target_id IS NOT NULL;
    END CASE;

    IF NOT field.is_nullable AND NOT field.disabled AND NOT populated THEN
        RAISE EXCEPTION 'Required field "%" has no value', field.key
            USING ERRCODE = '23514', CONSTRAINT = 'cms_required_post_collection', COLUMN = field.key;
    END IF;
    IF TG_OP = 'INSERT' THEN
        -- The value ID remains unique across the stores without a shared identity table.
        PERFORM pg_advisory_xact_lock(hashtextextended(NEW.value_id::text, 0));
        FOREACH other_store IN ARRAY cms.post_collection_tables() LOOP
            IF other_store = TG_TABLE_NAME THEN CONTINUE; END IF;
            EXECUTE format('SELECT EXISTS (SELECT FROM cms.%I WHERE value_id = $1)', other_store)
            INTO duplicate_id USING NEW.value_id;
            IF duplicate_id THEN
                RAISE EXCEPTION 'Collection item ID % already exists', NEW.value_id
                    USING ERRCODE = '23505', CONSTRAINT = 'cms_post_collection_value_id';
            END IF;
        END LOOP;
    END IF;
    RETURN NEW;
END;
$_$;

CREATE FUNCTION cms.validate_post_field_type_change() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    old_store name := cms.post_collection_table(OLD.type, OLD.is_multiple, OLD.model_name);
    new_store name := cms.post_collection_table(NEW.type, NEW.is_multiple, NEW.model_name);
BEGIN
    IF old_store IS NULL OR (old_store = new_store AND OLD.type = NEW.type) THEN RETURN NEW; END IF;

    IF EXISTS (
        SELECT FROM cms.read_post_collections(NULL, ARRAY[OLD.id]) AS value
        WHERE num_nonnulls(value."bool", value."int", value."long", value."float", value."decimal",
              value.date_time, value.string_short, value.string_text, value.variant_id, value.model_id) > 0
              OR cardinality(value.variants_ids) > 0
    ) THEN
        RAISE EXCEPTION 'Cannot convert populated field "%"', OLD.key
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_field_conversion', COLUMN = OLD.key;
    END IF;
    EXECUTE format('DELETE FROM cms.%I WHERE field_id = $1', old_store) USING OLD.id;
    RETURN NEW;
END;
$_$;

CREATE FUNCTION cms.write_meta_sequence(actor jsonb, target_field uuid, target_scope text, requested_value bigint) RETURNS bigint
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
DECLARE
    stored_value bigint;
BEGIN
    PERFORM cms.require_user(actor);
    IF EXISTS (SELECT FROM cms.meta_fields WHERE id = target_field) THEN
        INSERT INTO cms.meta_sequences AS sequence (id, meta_field_id, scope_key, last_value)
        VALUES (gen_random_uuid(), target_field, target_scope, coalesce(requested_value, 1))
        ON CONFLICT (meta_field_id, scope_key) DO UPDATE
        SET last_value = coalesce(requested_value, sequence.last_value + 1), modified_at = statement_timestamp()
        RETURNING last_value INTO stored_value;
    ELSE
        INSERT INTO public.meta_sequences AS sequence (id, meta_field_id, scope_key, last_value)
        VALUES (gen_random_uuid(), target_field, target_scope, coalesce(requested_value, 1))
        ON CONFLICT (meta_field_id, scope_key) DO UPDATE
        SET last_value = coalesce(requested_value, sequence.last_value + 1), modified_at = statement_timestamp()
        RETURNING last_value INTO stored_value;
    END IF;
    RETURN stored_value;
END;
$$;

CREATE FUNCTION cms.write_post_field_value(value cms.post_field_value, insert_only boolean) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    field cms.meta_fields;
    store name;
    payload jsonb;
BEGIN
    SELECT * INTO field FROM cms.meta_fields WHERE id = value.meta_field_id FOR SHARE;
    store := cms.post_collection_table(field.type, field.is_multiple, field.model_name);
    IF store IS NULL OR (value.type IS NOT NULL AND value.type NOT IN (0, field.type)) THEN
        RAISE EXCEPTION 'Value does not match a stored collection field'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;
    payload := to_jsonb(value) || jsonb_build_object(
        'value_id', value.id, 'field_id', field.id,
        'created_at', coalesce(value.created_at, statement_timestamp()),
        'variants_ids', coalesce(value.variants_ids, ARRAY[]::uuid[]),
        'target_post_id', value.model_id, 'target_id', value.model_id,
        'file_id', CASE WHEN field.type IN (101, 102) OR field.model_name = 'File' THEN value.model_id END,
        'user_id', CASE WHEN field.model_name = 'User' THEN value.model_id END,
        'feedback_id', CASE WHEN field.model_name = 'Feedback' THEN value.model_id END,
        'nav_menu_id', CASE WHEN field.model_name = 'NavMenu' THEN value.model_id END
    );

    IF NOT insert_only THEN
        -- Keep the original creation date. Updating by replacement also allows items to be reordered.
        EXECUTE format(
            'DELETE FROM cms.%I WHERE value_id = $1 AND post_id = $2 AND field_id = $3 RETURNING created_at',
            store
        ) INTO value.created_at USING value.id, value.post_id, field.id;
        IF value.created_at IS NOT NULL THEN
            payload := payload || jsonb_build_object('created_at', value.created_at, 'modified_at', statement_timestamp());
        END IF;
    END IF;

    EXECUTE format('INSERT INTO cms.%1$I SELECT * FROM jsonb_populate_record(NULL::cms.%1$I, $1)', store) USING payload;
END;
$_$;

CREATE FUNCTION cms.write_post_scalar_columns(target_post uuid, meta_values jsonb, replace_values boolean) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $_$
DECLARE
    type_id uuid;
    storage_table name;
    column_values jsonb;
    column_names text;
    column_selection text;
    updated_count integer;
    row_exists boolean;
    field_key text;
    failed_column text;
BEGIN
    SELECT post.post_type_id, storage.table_name INTO type_id, storage_table
    FROM cms.posts AS post JOIN cms.post_type_storage AS storage USING (post_type_id)
    WHERE post.id = target_post FOR NO KEY UPDATE OF post FOR SHARE OF storage;
    IF NOT FOUND THEN RETURN; END IF;

    IF EXISTS (
        SELECT FROM jsonb_to_recordset(meta_values) AS requested(meta_field_id uuid)
        JOIN cms.post_type_field_storage AS field ON field.field_id = requested.meta_field_id
        WHERE field.post_type_id <> type_id
    ) THEN
        RAISE EXCEPTION 'Scalar field belongs to a different post type'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;
    IF EXISTS (
        SELECT FROM jsonb_to_recordset(meta_values) AS requested(meta_field_id uuid)
        JOIN cms.post_type_field_storage AS field ON field.field_id = requested.meta_field_id
        GROUP BY requested.meta_field_id HAVING count(*) > 1
    ) THEN
        RAISE EXCEPTION 'A single field was specified more than once.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    IF EXISTS (
        SELECT FROM jsonb_to_recordset(meta_values) AS requested(meta_field_id uuid, type integer)
        JOIN cms.post_type_field_storage AS catalog ON catalog.field_id = requested.meta_field_id
        JOIN cms.meta_fields AS field ON field.id = catalog.field_id
        WHERE requested.type NOT IN (0, field.type)
          AND (requested.type, field.type) NOT IN ((9, 11), (9, 15), (11, 15), (18, 28))
    ) THEN
        RAISE EXCEPTION 'The scalar field type has changed'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_fields';
    END IF;

    SELECT jsonb_object_agg(catalog.column_name,
        CASE field.type
            WHEN 11 THEN coalesce(NULLIF(requested.value->'long', 'null'::jsonb), requested.value->'int')
            WHEN 15 THEN coalesce(NULLIF(requested.value->'decimal', 'null'::jsonb),
                                  NULLIF(requested.value->'long', 'null'::jsonb), requested.value->'int')
            WHEN 28 THEN coalesce(NULLIF(requested.value->'string_text', 'null'::jsonb), requested.value->'string_short')
            ELSE requested.value->cms.scalar_eav_column(field.type)::text
        END),
        string_agg(format('%I', catalog.column_name), ', ' ORDER BY catalog.column_name),
        string_agg(format('value.%I', catalog.column_name), ', ' ORDER BY catalog.column_name)
    INTO column_values, column_names, column_selection
    FROM cms.post_type_field_storage AS catalog
    JOIN cms.meta_fields AS field ON field.id = catalog.field_id
    LEFT JOIN jsonb_array_elements(meta_values) AS requested(value)
        ON (requested.value->>'meta_field_id')::uuid = catalog.field_id
    WHERE catalog.post_type_id = type_id AND (replace_values OR requested.value IS NOT NULL);

    IF column_names IS NOT NULL THEN
        EXECUTE format(
            'UPDATE cms.%1$I SET (%2$s) = (SELECT %3$s FROM jsonb_populate_record(NULL::cms.%1$I, $2) AS value)
             WHERE post_id = $1', storage_table, column_names, column_selection
        ) USING target_post, column_values;
        GET DIAGNOSTICS updated_count = ROW_COUNT;
        IF updated_count <> 0 THEN RETURN; END IF;
    ELSE
        EXECUTE format('SELECT EXISTS (SELECT FROM cms.%I WHERE post_id = $1)', storage_table)
        INTO row_exists USING target_post;
        IF row_exists THEN RETURN; END IF;
    END IF;

    EXECUTE format(
        'INSERT INTO cms.%1$I SELECT * FROM jsonb_populate_record(NULL::cms.%1$I, $1)',
        storage_table
    ) USING coalesce(column_values, '{}'::jsonb) || jsonb_build_object('post_id', target_post, 'post_type_id', type_id);
EXCEPTION WHEN not_null_violation THEN
    GET STACKED DIAGNOSTICS failed_column = COLUMN_NAME;
    SELECT field.key INTO field_key
    FROM cms.post_type_field_storage AS catalog
    JOIN cms.meta_fields AS field ON field.id = catalog.field_id
    WHERE catalog.post_type_id = type_id AND catalog.column_name = failed_column;
    IF NOT FOUND THEN RAISE; END IF;
    RAISE EXCEPTION 'Required field "%" has no value', field_key
        USING ERRCODE = '23514', CONSTRAINT = 'cms_required_scalar_value', COLUMN = field_key;
END;
$_$;

CREATE TABLE cms.feedbacks (
    id uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    modified_at timestamp with time zone,
    title text NOT NULL,
    content text,
    phone character varying(256),
    filled_username character varying(256),
    email character varying(256),
    feedback_type integer NOT NULL,
    authorized_user_id uuid,
    is_read boolean NOT NULL
);

COMMENT ON TABLE cms.feedbacks IS 'Обратная связь';

COMMENT ON COLUMN cms.feedbacks.id IS 'ИД';

COMMENT ON COLUMN cms.feedbacks.created_at IS 'Создан';

COMMENT ON COLUMN cms.feedbacks.modified_at IS 'Изменен';

COMMENT ON COLUMN cms.feedbacks.title IS 'Название';

COMMENT ON COLUMN cms.feedbacks.content IS 'Текст';

COMMENT ON COLUMN cms.feedbacks.phone IS 'Телефон';

COMMENT ON COLUMN cms.feedbacks.filled_username IS 'Заполненное имя';

COMMENT ON COLUMN cms.feedbacks.email IS 'Email';

COMMENT ON COLUMN cms.feedbacks.feedback_type IS 'Тип обратной связи';

COMMENT ON COLUMN cms.feedbacks.is_read IS 'Прочитано';

CREATE TABLE cms.meta_sequences (
    id uuid NOT NULL,
    meta_field_id uuid NOT NULL,
    scope_key character varying(255) NOT NULL,
    last_value bigint NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    modified_at timestamp with time zone
);

COMMENT ON COLUMN cms.meta_sequences.id IS 'ИД';

COMMENT ON COLUMN cms.meta_sequences.meta_field_id IS 'Мета-поле';

COMMENT ON COLUMN cms.meta_sequences.scope_key IS 'Скоуп счётчика (префикс, опционально + дата)';

COMMENT ON COLUMN cms.meta_sequences.last_value IS 'Последний выданный номер';

COMMENT ON COLUMN cms.meta_sequences.created_at IS 'Создан';

COMMENT ON COLUMN cms.meta_sequences.modified_at IS 'Изменен';

CREATE TABLE cms.nav_menus (
    id uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    modified_at timestamp with time zone,
    title character varying(256) NOT NULL,
    slug character varying(256) NOT NULL,
    menu_items jsonb,
    class character varying(256) NOT NULL,
    style character varying(256) NOT NULL,
    roles character varying(128)[] NOT NULL,
    roles_inverse boolean NOT NULL,
    disabled boolean NOT NULL,
    tags character varying(128)[] NOT NULL
);

COMMENT ON COLUMN cms.nav_menus.id IS 'ИД';

COMMENT ON COLUMN cms.nav_menus.created_at IS 'Создан';

COMMENT ON COLUMN cms.nav_menus.modified_at IS 'Изменен';

COMMENT ON COLUMN cms.nav_menus.title IS 'Название';

COMMENT ON COLUMN cms.nav_menus.slug IS 'slug';

COMMENT ON COLUMN cms.nav_menus.class IS 'Class';

COMMENT ON COLUMN cms.nav_menus.style IS 'Style';

COMMENT ON COLUMN cms.nav_menus.roles IS 'Роли';

COMMENT ON COLUMN cms.nav_menus.roles_inverse IS 'Не для ролей';

COMMENT ON COLUMN cms.nav_menus.disabled IS 'Отключен';

COMMENT ON COLUMN cms.nav_menus.tags IS 'Теги';

CREATE TABLE cms.post_builtin_reference_values (
    value_id uuid NOT NULL,
    post_id uuid NOT NULL,
    field_id uuid NOT NULL,
    index integer NOT NULL,
    file_id uuid,
    user_id uuid,
    feedback_id uuid,
    nav_menu_id uuid,
    created_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    modified_at timestamp with time zone,
    CONSTRAINT post_builtin_reference_values_check CHECK ((num_nonnulls(file_id, user_id, feedback_id, nav_menu_id) <= 1)),
    CONSTRAINT post_builtin_reference_values_index_check CHECK ((index >= 0))
);

CREATE TABLE cms.post_category_meta_values (
    post_category_id uuid NOT NULL,
    meta_field_id uuid NOT NULL,
    id uuid DEFAULT '00000000-0000-0000-0000-000000000000'::uuid NOT NULL,
    bool boolean,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    date_time timestamp without time zone,
    "decimal" numeric,
    "float" double precision,
    index integer DEFAULT 0 NOT NULL,
    "int" integer,
    long bigint,
    model_id uuid,
    modified_at timestamp with time zone,
    string_short character varying(256),
    string_text text,
    type integer DEFAULT 0 NOT NULL,
    variant_id uuid,
    variants_ids uuid[] DEFAULT ARRAY[]::uuid[] NOT NULL
);

COMMENT ON COLUMN cms.post_category_meta_values.id IS 'ИД';

COMMENT ON COLUMN cms.post_category_meta_values.created_at IS 'Создан';

COMMENT ON COLUMN cms.post_category_meta_values.modified_at IS 'Изменен';

CREATE TABLE cms.post_choice_values (
    value_id uuid NOT NULL,
    post_id uuid NOT NULL,
    field_id uuid NOT NULL,
    index integer NOT NULL,
    variant_id uuid,
    variants_ids uuid[] NOT NULL,
    created_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    modified_at timestamp with time zone,
    CONSTRAINT post_choice_values_check CHECK (((variant_id IS NULL) OR (cardinality(variants_ids) = 0))),
    CONSTRAINT post_choice_values_index_check CHECK ((index >= 0))
);

CREATE TABLE cms.post_external_reference_values (
    value_id uuid NOT NULL,
    post_id uuid NOT NULL,
    field_id uuid NOT NULL,
    index integer NOT NULL,
    target_id uuid,
    created_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    modified_at timestamp with time zone,
    CONSTRAINT post_external_reference_values_index_check CHECK ((index >= 0))
);

CREATE TABLE cms.post_files_entity (
    post_id uuid NOT NULL,
    file_entity_id uuid NOT NULL
);

CREATE TABLE cms.post_media_values (
    value_id uuid NOT NULL,
    post_id uuid NOT NULL,
    field_id uuid NOT NULL,
    index integer NOT NULL,
    file_id uuid,
    created_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    modified_at timestamp with time zone,
    CONSTRAINT post_media_values_index_check CHECK ((index >= 0))
);

CREATE TABLE cms.post_post_categories_entity (
    post_id uuid NOT NULL,
    post_category_id uuid NOT NULL
);

CREATE VIEW cms.post_read_candidates AS
 SELECT post.id,
    post.created_at,
    post.modified_at,
    post.deleted_at,
    post.slug,
    post.tags,
    post.title,
    post.content,
    post.excerpt,
    post.lang_code,
    post.user_id,
    post.post_type_id,
    post.status_id,
    post.version,
    definition.type_name,
    cms.post_is_visible(post.*, definition.*, true) AS is_public,
    ((NOT definition.disabled) AND (post.deleted_at IS NULL)) AS is_active
   FROM (cms.posts post
     JOIN cms.post_types definition ON ((definition.id = post.post_type_id)));

CREATE TABLE cms.post_reference_values (
    value_id uuid NOT NULL,
    post_id uuid NOT NULL,
    field_id uuid NOT NULL,
    index integer NOT NULL,
    target_post_id uuid,
    target_type_id uuid,
    created_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    modified_at timestamp with time zone,
    CONSTRAINT post_reference_values_index_check CHECK ((index >= 0))
);

CREATE TABLE cms.post_scalar_list_values (
    value_id uuid NOT NULL,
    post_id uuid NOT NULL,
    field_id uuid NOT NULL,
    index integer NOT NULL,
    bool boolean,
    "int" integer,
    long bigint,
    "float" double precision,
    "decimal" numeric,
    date_time timestamp without time zone,
    string_short character varying(256),
    string_text text,
    created_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    modified_at timestamp with time zone,
    CONSTRAINT post_scalar_list_values_check CHECK ((num_nonnulls(bool, "int", long, "float", "decimal", date_time, string_short, string_text) <= 1)),
    CONSTRAINT post_scalar_list_values_index_check CHECK ((index >= 0))
);

CREATE TABLE cms.post_statuses (
    id uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    modified_at timestamp with time zone,
    title text NOT NULL,
    slug character varying(256) NOT NULL,
    color character varying(50) NOT NULL,
    "order" integer NOT NULL,
    post_type_id uuid NOT NULL
);

COMMENT ON COLUMN cms.post_statuses.id IS 'ИД';

COMMENT ON COLUMN cms.post_statuses.created_at IS 'Создан';

COMMENT ON COLUMN cms.post_statuses.modified_at IS 'Изменен';

COMMENT ON COLUMN cms.post_statuses.title IS 'Название';

COMMENT ON COLUMN cms.post_statuses.slug IS 'Значение';

COMMENT ON COLUMN cms.post_statuses.color IS 'Цвет (канбан)';

COMMENT ON COLUMN cms.post_statuses."order" IS 'Порядок (канбан)';

CREATE TABLE cms.post_type_field_storage (
    field_id uuid NOT NULL,
    post_type_id uuid NOT NULL,
    column_name name NOT NULL,
    is_required boolean DEFAULT false NOT NULL
);

CREATE TABLE cms.post_type_presentations (
    post_type_id uuid NOT NULL,
    list_view_template_source_uri character varying(256),
    grid_settings jsonb
);

COMMENT ON COLUMN cms.post_type_presentations.post_type_id IS 'ИД';

CREATE TABLE cms.post_type_storage (
    post_type_id uuid NOT NULL,
    table_name name NOT NULL,
    applied_version bigint DEFAULT 1 NOT NULL,
    CONSTRAINT post_type_storage_applied_version_check CHECK ((applied_version > 0))
);

CREATE SEQUENCE cms.post_version_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;

ALTER SEQUENCE cms.post_version_seq OWNED BY cms.posts.version;

ALTER TABLE ONLY cms.feedbacks
    ADD CONSTRAINT pk_feedbacks PRIMARY KEY (id);

ALTER TABLE ONLY cms.meta_fields
    ADD CONSTRAINT pk_meta_fields PRIMARY KEY (id);

ALTER TABLE ONLY cms.meta_sequences
    ADD CONSTRAINT pk_meta_sequences PRIMARY KEY (id);

ALTER TABLE ONLY cms.nav_menus
    ADD CONSTRAINT pk_nav_menus PRIMARY KEY (id);

ALTER TABLE ONLY cms.post_categories
    ADD CONSTRAINT pk_post_categories PRIMARY KEY (id);

ALTER TABLE ONLY cms.post_category_meta_values
    ADD CONSTRAINT pk_post_category_meta_values PRIMARY KEY (id);

ALTER TABLE ONLY cms.post_category_types
    ADD CONSTRAINT pk_post_category_types PRIMARY KEY (id);

ALTER TABLE ONLY cms.post_files_entity
    ADD CONSTRAINT pk_post_files_entity PRIMARY KEY (post_id, file_entity_id);

ALTER TABLE ONLY cms.post_post_categories_entity
    ADD CONSTRAINT pk_post_post_categories_entity PRIMARY KEY (post_id, post_category_id);

ALTER TABLE ONLY cms.post_statuses
    ADD CONSTRAINT pk_post_statuses PRIMARY KEY (id);

ALTER TABLE ONLY cms.post_type_presentations
    ADD CONSTRAINT pk_post_type_presentations PRIMARY KEY (post_type_id);

ALTER TABLE ONLY cms.post_types
    ADD CONSTRAINT pk_post_types PRIMARY KEY (id);

ALTER TABLE ONLY cms.posts
    ADD CONSTRAINT pk_posts PRIMARY KEY (id);

ALTER TABLE ONLY cms.post_builtin_reference_values
    ADD CONSTRAINT post_builtin_reference_values_pkey PRIMARY KEY (value_id);

ALTER TABLE ONLY cms.post_choice_values
    ADD CONSTRAINT post_choice_values_pkey PRIMARY KEY (value_id);

ALTER TABLE ONLY cms.post_external_reference_values
    ADD CONSTRAINT post_external_reference_values_pkey PRIMARY KEY (value_id);

ALTER TABLE ONLY cms.post_media_values
    ADD CONSTRAINT post_media_values_pkey PRIMARY KEY (value_id);

ALTER TABLE ONLY cms.post_reference_values
    ADD CONSTRAINT post_reference_values_pkey PRIMARY KEY (value_id);

ALTER TABLE ONLY cms.post_scalar_list_values
    ADD CONSTRAINT post_scalar_list_values_pkey PRIMARY KEY (value_id);

ALTER TABLE ONLY cms.post_type_field_storage
    ADD CONSTRAINT post_type_field_storage_pkey PRIMARY KEY (field_id);

ALTER TABLE ONLY cms.post_type_field_storage
    ADD CONSTRAINT post_type_field_storage_post_type_id_column_name_key UNIQUE (post_type_id, column_name);

ALTER TABLE ONLY cms.post_type_storage
    ADD CONSTRAINT post_type_storage_pkey PRIMARY KEY (post_type_id);

ALTER TABLE ONLY cms.post_type_storage
    ADD CONSTRAINT post_type_storage_table_name_key UNIQUE (table_name);

ALTER TABLE ONLY cms.post_builtin_reference_values
    ADD CONSTRAINT uq_post_builtin_reference_values_position UNIQUE (post_id, field_id, index) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY cms.post_choice_values
    ADD CONSTRAINT uq_post_choice_values_position UNIQUE (post_id, field_id, index) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY cms.post_external_reference_values
    ADD CONSTRAINT uq_post_external_reference_values_position UNIQUE (post_id, field_id, index) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY cms.post_media_values
    ADD CONSTRAINT uq_post_media_values_position UNIQUE (post_id, field_id, index) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY cms.post_reference_values
    ADD CONSTRAINT uq_post_reference_values_position UNIQUE (post_id, field_id, index) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY cms.post_scalar_list_values
    ADD CONSTRAINT uq_post_scalar_list_values_position UNIQUE (post_id, field_id, index) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY cms.posts
    ADD CONSTRAINT uq_posts_id_post_type_id UNIQUE (id, post_type_id);

CREATE INDEX ix_feedbacks_authorized_user_id ON cms.feedbacks USING btree (authorized_user_id);

CREATE UNIQUE INDEX ix_meta_fields_post_type_id_key ON cms.meta_fields USING btree (post_type_id, key);

CREATE UNIQUE INDEX ix_meta_sequences_meta_field_id_scope_key ON cms.meta_sequences USING btree (meta_field_id, scope_key);

CREATE INDEX ix_post_builtin_reference_values_feedback ON cms.post_builtin_reference_values USING btree (feedback_id) WHERE (feedback_id IS NOT NULL);

CREATE INDEX ix_post_builtin_reference_values_field_target ON cms.post_builtin_reference_values USING btree (field_id, COALESCE(file_id, user_id, feedback_id, nav_menu_id));

CREATE INDEX ix_post_builtin_reference_values_file ON cms.post_builtin_reference_values USING btree (file_id) WHERE (file_id IS NOT NULL);

CREATE INDEX ix_post_builtin_reference_values_menu ON cms.post_builtin_reference_values USING btree (nav_menu_id) WHERE (nav_menu_id IS NOT NULL);

CREATE INDEX ix_post_builtin_reference_values_post ON cms.post_builtin_reference_values USING btree (post_id);

CREATE INDEX ix_post_builtin_reference_values_user ON cms.post_builtin_reference_values USING btree (user_id) WHERE (user_id IS NOT NULL);

CREATE INDEX ix_post_categories_parent_id ON cms.post_categories USING btree (parent_id);

CREATE INDEX ix_post_categories_post_category_type_id ON cms.post_categories USING btree (post_category_type_id);

CREATE INDEX ix_post_categories_post_type_id ON cms.post_categories USING btree (post_type_id);

CREATE INDEX ix_post_categories_root_id ON cms.post_categories USING btree (root_id);

CREATE INDEX ix_post_category_meta_values_meta_field_id_string_short ON cms.post_category_meta_values USING btree (meta_field_id, string_short);

CREATE INDEX ix_post_category_meta_values_post_category_id ON cms.post_category_meta_values USING btree (post_category_id);

CREATE INDEX ix_post_choice_values_field_variant ON cms.post_choice_values USING btree (field_id, variant_id, post_id);

CREATE INDEX ix_post_choice_values_post ON cms.post_choice_values USING btree (post_id);

CREATE INDEX ix_post_choice_values_variants ON cms.post_choice_values USING gin (variants_ids);

CREATE INDEX ix_post_external_reference_values_field_target ON cms.post_external_reference_values USING btree (field_id, target_id);

CREATE INDEX ix_post_files_entity_file_entity_id ON cms.post_files_entity USING btree (file_entity_id);

CREATE INDEX ix_post_media_values_field_file ON cms.post_media_values USING btree (field_id, file_id);

CREATE INDEX ix_post_media_values_file ON cms.post_media_values USING btree (file_id);

CREATE INDEX ix_post_media_values_post ON cms.post_media_values USING btree (post_id);

CREATE INDEX ix_post_post_categories_entity_post_category_id ON cms.post_post_categories_entity USING btree (post_category_id);

CREATE INDEX ix_post_reference_values_field_target ON cms.post_reference_values USING btree (field_id, target_post_id);

CREATE INDEX ix_post_reference_values_post ON cms.post_reference_values USING btree (post_id);

CREATE INDEX ix_post_reference_values_target ON cms.post_reference_values USING btree (target_post_id);

CREATE INDEX ix_post_scalar_list_values_field_post_order ON cms.post_scalar_list_values USING btree (field_id, post_id, index, value_id);

CREATE INDEX ix_post_scalar_list_values_post ON cms.post_scalar_list_values USING btree (post_id);

CREATE UNIQUE INDEX ix_post_statuses_post_type_id_slug ON cms.post_statuses USING btree (post_type_id, slug);

CREATE INDEX ix_post_types_type_name ON cms.post_types USING btree (type_name) WHERE (disabled IS TRUE);

CREATE INDEX ix_posts_post_type_id ON cms.posts USING btree (post_type_id);

CREATE INDEX ix_posts_post_type_id_slug_lower ON cms.posts USING btree (post_type_id, lower((slug)::text));

CREATE INDEX ix_posts_slug_lower ON cms.posts USING btree (lower((slug)::text));

CREATE INDEX ix_posts_status_id ON cms.posts USING btree (status_id);

CREATE INDEX ix_posts_user_id ON cms.posts USING btree (user_id);

CREATE UNIQUE INDEX uq_post_types_type_name ON cms.post_types USING btree (type_name);

CREATE TRIGGER assign_post_version BEFORE INSERT OR UPDATE ON cms.posts FOR EACH ROW EXECUTE FUNCTION cms.assign_post_version();

CREATE CONSTRAINT TRIGGER check_required_post_collection_after_post_write AFTER INSERT OR UPDATE OF post_type_id ON cms.posts DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.check_required_post_collection_after_change();

CREATE CONSTRAINT TRIGGER check_required_post_collection_after_removal AFTER DELETE ON cms.post_builtin_reference_values DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.check_required_post_collection_after_change();

CREATE CONSTRAINT TRIGGER check_required_post_collection_after_removal AFTER DELETE ON cms.post_choice_values DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.check_required_post_collection_after_change();

CREATE CONSTRAINT TRIGGER check_required_post_collection_after_removal AFTER DELETE ON cms.post_external_reference_values DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.check_required_post_collection_after_change();

CREATE CONSTRAINT TRIGGER check_required_post_collection_after_removal AFTER DELETE ON cms.post_media_values DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.check_required_post_collection_after_change();

CREATE CONSTRAINT TRIGGER check_required_post_collection_after_removal AFTER DELETE ON cms.post_reference_values DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.check_required_post_collection_after_change();

CREATE CONSTRAINT TRIGGER check_required_post_collection_after_removal AFTER DELETE ON cms.post_scalar_list_values DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.check_required_post_collection_after_change();

CREATE TRIGGER clear_post_collections_before_type_change BEFORE UPDATE OF post_type_id ON cms.posts FOR EACH ROW WHEN ((old.post_type_id IS DISTINCT FROM new.post_type_id)) EXECUTE FUNCTION cms.clear_post_collections_before_type_change();

CREATE TRIGGER clear_post_extension_before_type_change BEFORE UPDATE OF post_type_id ON cms.posts FOR EACH ROW WHEN ((old.post_type_id IS DISTINCT FROM new.post_type_id)) EXECUTE FUNCTION cms.clear_post_extension_before_type_change();

CREATE TRIGGER create_post_type_storage AFTER INSERT ON cms.post_types FOR EACH ROW EXECUTE FUNCTION cms.create_post_type_storage_after_insert();

CREATE TRIGGER drop_post_type_storage BEFORE DELETE ON cms.post_types FOR EACH ROW EXECUTE FUNCTION cms.drop_post_type_storage_before_delete();

CREATE CONSTRAINT TRIGGER ensure_post_extension_after_insert AFTER INSERT ON cms.posts DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.ensure_post_extension_after_write();

CREATE CONSTRAINT TRIGGER ensure_post_extension_after_type_change AFTER UPDATE OF post_type_id ON cms.posts DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN ((old.post_type_id IS DISTINCT FROM new.post_type_id)) EXECUTE FUNCTION cms.ensure_post_extension_after_write();

CREATE TRIGGER lock_post_category_hierarchy BEFORE INSERT OR DELETE OR UPDATE OF parent_id, slug ON cms.post_categories FOR EACH STATEMENT EXECUTE FUNCTION cms.lock_post_category_hierarchy();

CREATE TRIGGER lock_post_scalar_schema BEFORE INSERT OR UPDATE OF post_type_id ON cms.posts FOR EACH ROW EXECUTE FUNCTION cms.lock_post_scalar_schema();

CREATE TRIGGER refresh_post_category_descendants AFTER UPDATE OF parent_id, slug ON cms.post_categories FOR EACH ROW WHEN (((old.parent_id IS DISTINCT FROM new.parent_id) OR ((old.slug)::text IS DISTINCT FROM (new.slug)::text))) EXECUTE FUNCTION cms.refresh_post_category_descendants();

CREATE CONSTRAINT TRIGGER revalidate_new_post_collection_definition AFTER INSERT ON cms.meta_fields DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.revalidate_post_collection_definition();

CREATE TRIGGER revalidate_post_collection_definition AFTER UPDATE OF type, post_type_id, model_name, is_multiple, is_nullable, disabled, variants ON cms.meta_fields FOR EACH ROW WHEN ((((((((old.type IS DISTINCT FROM new.type) OR (old.post_type_id IS DISTINCT FROM new.post_type_id)) OR ((old.model_name)::text IS DISTINCT FROM (new.model_name)::text)) OR (old.is_multiple IS DISTINCT FROM new.is_multiple)) OR (old.is_nullable IS DISTINCT FROM new.is_nullable)) OR (old.disabled IS DISTINCT FROM new.disabled)) OR (old.variants IS DISTINCT FROM new.variants))) EXECUTE FUNCTION cms.revalidate_post_collection_definition();

CREATE TRIGGER set_post_category_path BEFORE INSERT OR UPDATE OF parent_id, slug ON cms.post_categories FOR EACH ROW EXECUTE FUNCTION cms.set_post_category_path();

CREATE TRIGGER sync_post_type_field_storage AFTER INSERT OR DELETE OR UPDATE ON cms.meta_fields FOR EACH ROW EXECUTE FUNCTION cms.sync_post_scalar_field_storage_required();

CREATE TRIGGER validate_post_collection_item BEFORE INSERT OR DELETE OR UPDATE ON cms.post_builtin_reference_values FOR EACH ROW EXECUTE FUNCTION cms.validate_post_collection_item();

CREATE TRIGGER validate_post_collection_item BEFORE INSERT OR DELETE OR UPDATE ON cms.post_choice_values FOR EACH ROW EXECUTE FUNCTION cms.validate_post_collection_item();

CREATE TRIGGER validate_post_collection_item BEFORE INSERT OR DELETE OR UPDATE ON cms.post_external_reference_values FOR EACH ROW EXECUTE FUNCTION cms.validate_post_collection_item();

CREATE TRIGGER validate_post_collection_item BEFORE INSERT OR DELETE OR UPDATE ON cms.post_media_values FOR EACH ROW EXECUTE FUNCTION cms.validate_post_collection_item();

CREATE TRIGGER validate_post_collection_item BEFORE INSERT OR DELETE OR UPDATE ON cms.post_reference_values FOR EACH ROW EXECUTE FUNCTION cms.validate_post_collection_item();

CREATE TRIGGER validate_post_collection_item BEFORE INSERT OR DELETE OR UPDATE ON cms.post_scalar_list_values FOR EACH ROW EXECUTE FUNCTION cms.validate_post_collection_item();

CREATE TRIGGER validate_post_field_type_change BEFORE UPDATE OF type, is_multiple, model_name ON cms.meta_fields FOR EACH ROW WHEN ((((old.type IS DISTINCT FROM new.type) OR (old.is_multiple IS DISTINCT FROM new.is_multiple)) OR ((old.model_name)::text IS DISTINCT FROM (new.model_name)::text))) EXECUTE FUNCTION cms.validate_post_field_type_change();

ALTER TABLE ONLY cms.feedbacks
    ADD CONSTRAINT fk_feedbacks_users_authorized_user_id FOREIGN KEY (authorized_user_id) REFERENCES core.users(id);

ALTER TABLE ONLY cms.meta_fields
    ADD CONSTRAINT fk_meta_fields_post_types_post_type_id FOREIGN KEY (post_type_id) REFERENCES cms.post_types(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.meta_sequences
    ADD CONSTRAINT fk_meta_sequences_meta_fields_meta_field_id FOREIGN KEY (meta_field_id) REFERENCES cms.meta_fields(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_categories
    ADD CONSTRAINT fk_post_categories_post_categories_parent_id FOREIGN KEY (parent_id) REFERENCES cms.post_categories(id);

ALTER TABLE ONLY cms.post_categories
    ADD CONSTRAINT fk_post_categories_post_categories_root_id FOREIGN KEY (root_id) REFERENCES cms.post_categories(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_categories
    ADD CONSTRAINT fk_post_categories_post_category_types_post_category_type_id FOREIGN KEY (post_category_type_id) REFERENCES cms.post_category_types(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_categories
    ADD CONSTRAINT fk_post_categories_post_types_post_type_id FOREIGN KEY (post_type_id) REFERENCES cms.post_types(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_category_meta_values
    ADD CONSTRAINT fk_post_category_meta_values_meta_fields_meta_field_id FOREIGN KEY (meta_field_id) REFERENCES public.meta_fields(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_category_meta_values
    ADD CONSTRAINT fk_post_category_meta_values_post_categories_post_category_id FOREIGN KEY (post_category_id) REFERENCES cms.post_categories(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_files_entity
    ADD CONSTRAINT fk_post_files_entity_files_file_entity_id FOREIGN KEY (file_entity_id) REFERENCES public.files(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_files_entity
    ADD CONSTRAINT fk_post_files_entity_posts_post_id FOREIGN KEY (post_id) REFERENCES cms.posts(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_media_values
    ADD CONSTRAINT fk_post_media_file FOREIGN KEY (file_id) REFERENCES public.files(id) ON DELETE SET NULL;

ALTER TABLE ONLY cms.post_post_categories_entity
    ADD CONSTRAINT fk_post_post_categories_entity_post_categories_post_category_id FOREIGN KEY (post_category_id) REFERENCES cms.post_categories(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_post_categories_entity
    ADD CONSTRAINT fk_post_post_categories_entity_posts_post_id FOREIGN KEY (post_id) REFERENCES cms.posts(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_reference_values
    ADD CONSTRAINT fk_post_reference_target FOREIGN KEY (target_post_id) REFERENCES cms.posts(id) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY cms.post_reference_values
    ADD CONSTRAINT fk_post_reference_target_type FOREIGN KEY (target_post_id, target_type_id) REFERENCES cms.posts(id, post_type_id) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY cms.post_statuses
    ADD CONSTRAINT fk_post_statuses_post_types_post_type_id FOREIGN KEY (post_type_id) REFERENCES cms.post_types(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_type_presentations
    ADD CONSTRAINT fk_post_type_presentations_post_types_post_type_id FOREIGN KEY (post_type_id) REFERENCES cms.post_types(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.posts
    ADD CONSTRAINT fk_posts_post_statuses_status_id FOREIGN KEY (status_id) REFERENCES cms.post_statuses(id) ON DELETE SET NULL;

ALTER TABLE ONLY cms.posts
    ADD CONSTRAINT fk_posts_post_types_post_type_id FOREIGN KEY (post_type_id) REFERENCES cms.post_types(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.posts
    ADD CONSTRAINT fk_posts_users_user_id FOREIGN KEY (user_id) REFERENCES core.users(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_builtin_reference_values
    ADD CONSTRAINT post_builtin_reference_values_feedback_id_fkey FOREIGN KEY (feedback_id) REFERENCES cms.feedbacks(id) ON DELETE SET NULL;

ALTER TABLE ONLY cms.post_builtin_reference_values
    ADD CONSTRAINT post_builtin_reference_values_field_id_fkey FOREIGN KEY (field_id) REFERENCES cms.meta_fields(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_builtin_reference_values
    ADD CONSTRAINT post_builtin_reference_values_file_id_fkey FOREIGN KEY (file_id) REFERENCES public.files(id) ON DELETE SET NULL;

ALTER TABLE ONLY cms.post_builtin_reference_values
    ADD CONSTRAINT post_builtin_reference_values_nav_menu_id_fkey FOREIGN KEY (nav_menu_id) REFERENCES cms.nav_menus(id) ON DELETE SET NULL;

ALTER TABLE ONLY cms.post_builtin_reference_values
    ADD CONSTRAINT post_builtin_reference_values_post_id_fkey FOREIGN KEY (post_id) REFERENCES cms.posts(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_builtin_reference_values
    ADD CONSTRAINT post_builtin_reference_values_user_id_fkey FOREIGN KEY (user_id) REFERENCES core.users(id) ON DELETE SET NULL;

ALTER TABLE ONLY cms.post_choice_values
    ADD CONSTRAINT post_choice_values_field_id_fkey FOREIGN KEY (field_id) REFERENCES cms.meta_fields(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_choice_values
    ADD CONSTRAINT post_choice_values_post_id_fkey FOREIGN KEY (post_id) REFERENCES cms.posts(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_external_reference_values
    ADD CONSTRAINT post_external_reference_values_field_id_fkey FOREIGN KEY (field_id) REFERENCES cms.meta_fields(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_external_reference_values
    ADD CONSTRAINT post_external_reference_values_post_id_fkey FOREIGN KEY (post_id) REFERENCES cms.posts(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_media_values
    ADD CONSTRAINT post_media_values_field_id_fkey FOREIGN KEY (field_id) REFERENCES cms.meta_fields(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_media_values
    ADD CONSTRAINT post_media_values_post_id_fkey FOREIGN KEY (post_id) REFERENCES cms.posts(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_reference_values
    ADD CONSTRAINT post_reference_values_field_id_fkey FOREIGN KEY (field_id) REFERENCES cms.meta_fields(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_reference_values
    ADD CONSTRAINT post_reference_values_post_id_fkey FOREIGN KEY (post_id) REFERENCES cms.posts(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_scalar_list_values
    ADD CONSTRAINT post_scalar_list_values_field_id_fkey FOREIGN KEY (field_id) REFERENCES cms.meta_fields(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_scalar_list_values
    ADD CONSTRAINT post_scalar_list_values_post_id_fkey FOREIGN KEY (post_id) REFERENCES cms.posts(id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_type_field_storage
    ADD CONSTRAINT post_type_field_storage_field_id_fkey FOREIGN KEY (field_id) REFERENCES cms.meta_fields(id) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY cms.post_type_field_storage
    ADD CONSTRAINT post_type_field_storage_post_type_id_fkey FOREIGN KEY (post_type_id) REFERENCES cms.post_type_storage(post_type_id) ON DELETE CASCADE;

ALTER TABLE ONLY cms.post_type_storage
    ADD CONSTRAINT post_type_storage_post_type_id_fkey FOREIGN KEY (post_type_id) REFERENCES cms.post_types(id) ON DELETE CASCADE;

ALTER TABLE ONLY public.meta_fields
    ADD CONSTRAINT fk_meta_fields_post_category_types_post_category_type_id FOREIGN KEY (post_category_type_id) REFERENCES cms.post_category_types(id) ON DELETE CASCADE;

ALTER TABLE public.meta_fields ENABLE ROW LEVEL SECURITY;

ALTER TABLE public.meta_sequences ENABLE ROW LEVEL SECURITY;

CREATE POLICY user_meta_fields ON public.meta_fields USING ((user_type_id IS NOT NULL)) WITH CHECK ((user_type_id IS NOT NULL));

CREATE POLICY user_meta_sequences ON public.meta_sequences USING ((EXISTS ( SELECT
   FROM public.meta_fields field
  WHERE ((field.id = meta_sequences.meta_field_id) AND (field.user_type_id IS NOT NULL))))) WITH CHECK ((EXISTS ( SELECT
   FROM public.meta_fields field
  WHERE ((field.id = meta_sequences.meta_field_id) AND (field.user_type_id IS NOT NULL)))));

REVOKE ALL ON ALL ROUTINES IN SCHEMA cms FROM PUBLIC;
