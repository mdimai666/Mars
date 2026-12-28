LOCK TABLE cms.posts, public.meta_fields, cms.post_meta_values, cms.post_types IN SHARE ROW EXCLUSIVE MODE;

CREATE TABLE cms.post_reference_values (
    value_id uuid PRIMARY KEY,
    post_id uuid NOT NULL REFERENCES cms.posts(id) ON DELETE CASCADE,
    field_id uuid NOT NULL REFERENCES public.meta_fields(id) ON DELETE CASCADE,
    "index" integer NOT NULL,
    target_post_id uuid NOT NULL,
    target_type_id uuid,
    CONSTRAINT fk_post_reference_target FOREIGN KEY (target_post_id)
        REFERENCES cms.posts(id) DEFERRABLE INITIALLY DEFERRED,
    CONSTRAINT fk_post_reference_target_type FOREIGN KEY (target_post_id, target_type_id)
        REFERENCES cms.posts(id, post_type_id) DEFERRABLE INITIALLY DEFERRED
);

CREATE INDEX ix_post_reference_values_post ON cms.post_reference_values (post_id);
CREATE INDEX ix_post_reference_values_target ON cms.post_reference_values (target_post_id);
CREATE INDEX ix_post_reference_values_field_target ON cms.post_reference_values (field_id, target_post_id);

CREATE VIEW cms.post_reference_source AS
SELECT value.id AS value_id, value.post_id, field.id AS field_id, value."index",
    target.id AS target_post_id,
    CASE WHEN field.model_name <> 'Post' THEN target.post_type_id END AS target_type_id
FROM cms.post_meta_values AS value
JOIN public.meta_fields AS field ON field.id = value.meta_field_id
JOIN cms.posts AS source_post ON source_post.id = value.post_id AND source_post.post_type_id = field.post_type_id
JOIN cms.posts AS target ON target.id = value.model_id
JOIN cms.post_types AS target_type ON target_type.id = target.post_type_id
WHERE field.type = 100
  AND (field.model_name = 'Post' OR field.model_name = 'Post.' || target_type.type_name);

CREATE FUNCTION cms.sync_post_reference(target_value uuid, validate_target boolean) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field_key text;
    configured_model text;
BEGIN
    SELECT field.key, field.model_name INTO field_key, configured_model
    FROM cms.post_meta_values AS value
    JOIN public.meta_fields AS field ON field.id = value.meta_field_id
    JOIN cms.posts AS source_post ON source_post.id = value.post_id AND source_post.post_type_id = field.post_type_id
    WHERE value.id = target_value AND value.model_id IS NOT NULL AND field.type = 100
      AND (field.model_name = 'Post' OR field.model_name LIKE 'Post.%')
    FOR SHARE OF field
    FOR KEY SHARE OF source_post;
    IF NOT FOUND THEN RETURN; END IF;

    INSERT INTO cms.post_reference_values
    SELECT * FROM cms.post_reference_source WHERE value_id = target_value
    ON CONFLICT (value_id) DO UPDATE SET
        post_id = EXCLUDED.post_id, field_id = EXCLUDED.field_id, "index" = EXCLUDED."index",
        target_post_id = EXCLUDED.target_post_id, target_type_id = EXCLUDED.target_type_id;

    IF NOT FOUND AND validate_target THEN
        RAISE EXCEPTION 'Поле "%" ссылается на отсутствующий пост или пост другого типа. Ожидается %.', field_key, configured_model
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_reference_model', COLUMN = field_key;
    END IF;
END;
$$;

CREATE FUNCTION cms.remove_old_post_reference() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF TG_OP = 'DELETE' OR (OLD.id, OLD.post_id, OLD.meta_field_id, OLD.model_id)
        IS DISTINCT FROM (NEW.id, NEW.post_id, NEW.meta_field_id, NEW.model_id) THEN
        DELETE FROM cms.post_reference_values WHERE value_id = OLD.id;
    END IF;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.sync_post_references_from_eav() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF TG_OP = 'INSERT' OR (OLD.id, OLD.post_id, OLD.meta_field_id, OLD.model_id)
        IS DISTINCT FROM (NEW.id, NEW.post_id, NEW.meta_field_id, NEW.model_id) THEN
        PERFORM cms.sync_post_reference(NEW.id, true);
    ELSIF OLD."index" IS DISTINCT FROM NEW."index" THEN
        PERFORM cms.sync_post_reference(NEW.id, false);
    END IF;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.rebuild_post_references_after_field_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    definition public.meta_fields;
BEGIN
    SELECT * INTO definition FROM public.meta_fields WHERE id = NEW.id;
    IF NOT FOUND THEN RETURN NULL; END IF;

    PERFORM post.id FROM cms.posts AS post
    WHERE EXISTS (
        SELECT 1 FROM cms.post_meta_values AS value WHERE value.post_id = post.id AND value.meta_field_id = definition.id
    )
    ORDER BY post.id FOR KEY SHARE;

    -- A rename resolves to the same target type. A retargeting must still fit existing materialized links.
    IF definition.type = 100 AND (definition.model_name = 'Post' OR definition.model_name LIKE 'Post.%')
        AND EXISTS (
            SELECT 1 FROM cms.post_reference_values AS stored
            JOIN cms.posts AS source_post ON source_post.id = stored.post_id
            WHERE stored.field_id = definition.id AND source_post.post_type_id = definition.post_type_id
              AND NOT EXISTS (SELECT 1 FROM cms.post_reference_source AS source WHERE source.value_id = stored.value_id)
        ) THEN
        RAISE EXCEPTION 'Связи поля "%" не соответствуют модели %.', definition.key, definition.model_name
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_reference_model', COLUMN = definition.key;
    END IF;

    DELETE FROM cms.post_reference_values WHERE field_id = definition.id;
    INSERT INTO cms.post_reference_values
    SELECT * FROM cms.post_reference_source WHERE field_id = definition.id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.rebuild_post_references_after_source_type_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    DELETE FROM cms.post_reference_values WHERE post_id = NEW.id;
    INSERT INTO cms.post_reference_values
    SELECT * FROM cms.post_reference_source WHERE post_id = NEW.id;
    RETURN NULL;
END;
$$;

REVOKE EXECUTE ON FUNCTION cms.sync_post_reference(uuid, boolean) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.remove_old_post_reference() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.sync_post_references_from_eav() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.rebuild_post_references_after_field_change() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.rebuild_post_references_after_source_type_change() FROM PUBLIC;

CREATE TRIGGER remove_old_post_reference
AFTER DELETE OR UPDATE OF id, post_id, meta_field_id, model_id ON cms.post_meta_values
FOR EACH ROW EXECUTE FUNCTION cms.remove_old_post_reference();

CREATE CONSTRAINT TRIGGER sync_post_references_from_eav
AFTER INSERT OR UPDATE OF id, post_id, meta_field_id, model_id, "index" ON cms.post_meta_values
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.sync_post_references_from_eav();

CREATE CONSTRAINT TRIGGER sync_post_type_references
AFTER UPDATE OF post_type_id, type, model_name ON public.meta_fields
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (
    (OLD.type = 100 OR NEW.type = 100)
    AND (OLD.post_type_id, OLD.type, OLD.model_name) IS DISTINCT FROM (NEW.post_type_id, NEW.type, NEW.model_name)
)
EXECUTE FUNCTION cms.rebuild_post_references_after_field_change();

CREATE TRIGGER sync_post_references_after_source_type_change
AFTER UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.rebuild_post_references_after_source_type_change();

INSERT INTO cms.post_reference_values SELECT * FROM cms.post_reference_source;
