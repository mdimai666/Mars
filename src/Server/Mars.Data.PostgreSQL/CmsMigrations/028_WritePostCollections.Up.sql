CREATE FUNCTION cms.validate_post_collection_item() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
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
$$;

CREATE FUNCTION cms.check_required_post_collection(target_post uuid, target_field uuid) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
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
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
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

CREATE CONSTRAINT TRIGGER check_required_post_collection_after_post_write
AFTER INSERT OR UPDATE OF post_type_id ON cms.posts DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION cms.check_required_post_collection_after_change();

DO $$
DECLARE
    store name;
BEGIN
    FOREACH store IN ARRAY cms.post_collection_tables() LOOP
        EXECUTE format('CREATE TRIGGER validate_post_collection_item BEFORE INSERT OR UPDATE OR DELETE ON cms.%I
            FOR EACH ROW EXECUTE FUNCTION cms.validate_post_collection_item()', store);
        EXECUTE format('CREATE CONSTRAINT TRIGGER check_required_post_collection_after_removal
            AFTER DELETE ON cms.%I DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW EXECUTE FUNCTION cms.check_required_post_collection_after_change()', store);
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION cms.validate_post_field_type_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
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
$$;

DROP TRIGGER validate_post_field_type_change ON cms.meta_fields;
CREATE TRIGGER validate_post_field_type_change BEFORE UPDATE OF type, is_multiple, model_name ON cms.meta_fields
FOR EACH ROW WHEN ((OLD.type, OLD.is_multiple, OLD.model_name) IS DISTINCT FROM (NEW.type, NEW.is_multiple, NEW.model_name))
EXECUTE FUNCTION cms.validate_post_field_type_change();

CREATE FUNCTION cms.revalidate_post_collection_definition() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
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
$$;

CREATE CONSTRAINT TRIGGER revalidate_new_post_collection_definition
AFTER INSERT ON cms.meta_fields DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW EXECUTE FUNCTION cms.revalidate_post_collection_definition();

CREATE TRIGGER revalidate_post_collection_definition
AFTER UPDATE OF type, post_type_id, model_name, is_multiple, is_nullable, disabled, variants ON cms.meta_fields
FOR EACH ROW WHEN ((OLD.type, OLD.post_type_id, OLD.model_name, OLD.is_multiple, OLD.is_nullable, OLD.disabled, OLD.variants)
    IS DISTINCT FROM (NEW.type, NEW.post_type_id, NEW.model_name, NEW.is_multiple, NEW.is_nullable, NEW.disabled, NEW.variants))
EXECUTE FUNCTION cms.revalidate_post_collection_definition();
DROP FUNCTION cms.write_post_field_value(cms.post_field_value, boolean, boolean);

CREATE FUNCTION cms.write_post_field_value(value cms.post_field_value, insert_only boolean) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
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
$$;

CREATE OR REPLACE FUNCTION cms.create_post(
    post_id uuid, type_name text, author_id uuid, post_title text, post_slug text, post_tags text[],
    status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid;
    value cms.post_field_value;
BEGIN
    SELECT post_type.id INTO type_id
    FROM cms.post_types AS post_type
    WHERE post_type.type_name = create_post.type_name
    FOR SHARE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Тип поста "%" не найден.', type_name
            USING ERRCODE = '23514', CONSTRAINT = 'cms_create_post_type';
    END IF;

    INSERT INTO cms.posts (id, post_type_id, user_id, title, slug, tags, status_id, content, excerpt, lang_code)
    VALUES (
        post_id, type_id, author_id, post_title, post_slug, post_tags,
        (SELECT status.id FROM cms.post_statuses AS status
         WHERE status.post_type_id = type_id AND status.slug = NULLIF(status_slug, '')),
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

CREATE OR REPLACE FUNCTION cms.update_post(
    target_post uuid, expected_version xid, type_name text, post_title text, post_slug text, post_tags text[],
    status_slug text, post_content text, post_excerpt text, post_lang_code text, categories uuid[], meta_values jsonb
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid;
    previous_type_id uuid;
    updated_at timestamptz := statement_timestamp();
    value cms.post_field_value;
BEGIN
    SELECT post_type.id INTO type_id
    FROM cms.post_types AS post_type
    WHERE post_type.type_name = update_post.type_name
    FOR SHARE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Тип поста "%" не найден.', type_name
            USING ERRCODE = '23514', CONSTRAINT = 'cms_update_post_type';
    END IF;

    SELECT post.post_type_id INTO previous_type_id
    FROM cms.posts AS post WHERE post.id = target_post AND post.xmin = expected_version;

    UPDATE cms.posts AS post
    SET post_type_id = type_id, title = post_title, slug = post_slug, tags = post_tags,
        status_id = (SELECT status.id FROM cms.post_statuses AS status
                     WHERE status.post_type_id = type_id AND status.slug = NULLIF(status_slug, '')),
        content = post_content, excerpt = post_excerpt, lang_code = post_lang_code, modified_at = updated_at
    WHERE post.id = target_post AND post.xmin = expected_version;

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

    IF meta_values IS NULL THEN RETURN target_post; END IF;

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

    RETURN target_post;
END;
$$;

CREATE OR REPLACE FUNCTION cms.upsert_generated_post_meta_values(meta_values jsonb) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    written_count integer := 0;
    value cms.post_field_value;
    stored_id uuid;
    stored_index integer;
BEGIN
    PERFORM post.id FROM cms.posts AS post
    WHERE post.id IN (SELECT requested.post_id FROM jsonb_to_recordset(meta_values) AS requested(post_id uuid))
    ORDER BY post.id FOR NO KEY UPDATE;

    IF EXISTS (
        SELECT 1 FROM jsonb_to_recordset(meta_values) AS requested(post_id uuid, meta_field_id uuid)
        LEFT JOIN cms.posts AS post ON post.id = requested.post_id
        LEFT JOIN cms.meta_fields AS field ON field.id = requested.meta_field_id AND field.post_type_id = post.post_type_id
        WHERE field.id IS NULL
    ) THEN
        RAISE EXCEPTION 'Пост или его метаполе не найдено.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_generated_post_meta_owner';
    END IF;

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
    RETURN written_count;
END;
$$;
