LOCK TABLE cms.posts, public.meta_fields, cms.post_meta_values IN SHARE ROW EXCLUSIVE MODE;

CREATE TABLE cms.post_choice_values (
    value_id uuid PRIMARY KEY,
    post_id uuid NOT NULL REFERENCES cms.posts(id) ON DELETE CASCADE,
    field_id uuid NOT NULL REFERENCES public.meta_fields(id) ON DELETE CASCADE,
    "index" integer NOT NULL,
    variant_id uuid,
    variants_ids uuid[] NOT NULL,
    CHECK (variant_id IS NULL OR cardinality(variants_ids) = 0)
);

CREATE INDEX ix_post_choice_values_post ON cms.post_choice_values (post_id);
CREATE INDEX ix_post_choice_values_field_variant ON cms.post_choice_values (field_id, variant_id, post_id);
CREATE INDEX ix_post_choice_values_variants ON cms.post_choice_values USING gin (variants_ids);

CREATE VIEW cms.post_choice_source AS
SELECT value.id AS value_id, value.post_id, value.meta_field_id AS field_id, value."index",
    CASE WHEN field.type = 30 THEN value.variant_id END AS variant_id,
    CASE WHEN field.type = 31 THEN value.variants_ids ELSE ARRAY[]::uuid[] END AS variants_ids
FROM cms.post_meta_values AS value
JOIN public.meta_fields AS field ON field.id = value.meta_field_id
JOIN cms.posts AS post ON post.id = value.post_id AND post.post_type_id = field.post_type_id
WHERE field.type IN (30, 31);

CREATE FUNCTION cms.sync_post_choice_value(target_value uuid, target_post uuid, target_field uuid) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    owner_type uuid;
BEGIN
    SELECT CASE WHEN type IN (30, 31) THEN post_type_id END
    INTO owner_type
    FROM public.meta_fields WHERE id = target_field FOR SHARE;
    IF owner_type IS NULL THEN RETURN; END IF;

    PERFORM 1 FROM cms.posts WHERE id = target_post AND post_type_id = owner_type FOR NO KEY UPDATE;
    IF NOT FOUND THEN RETURN; END IF;

    DELETE FROM cms.post_choice_values WHERE value_id = target_value;
    INSERT INTO cms.post_choice_values
    SELECT * FROM cms.post_choice_source WHERE value_id = target_value;
END;
$$;

CREATE FUNCTION cms.sync_post_choices_from_eav() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        PERFORM cms.sync_post_choice_value(OLD.id, OLD.post_id, OLD.meta_field_id);
        RETURN NULL;
    END IF;

    IF TG_OP = 'UPDATE' AND (OLD.id, OLD.post_id, OLD.meta_field_id) IS DISTINCT FROM (NEW.id, NEW.post_id, NEW.meta_field_id) THEN
        PERFORM 1 FROM public.meta_fields WHERE id = OLD.meta_field_id FOR SHARE;
        PERFORM 1 FROM cms.posts WHERE id = OLD.post_id FOR NO KEY UPDATE;
        DELETE FROM cms.post_choice_values WHERE value_id = OLD.id;
    END IF;
    PERFORM cms.sync_post_choice_value(NEW.id, NEW.post_id, NEW.meta_field_id);
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.rebuild_post_choices_after_field_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM post.id FROM cms.posts AS post
    WHERE EXISTS (
        SELECT 1 FROM cms.post_meta_values AS value WHERE value.post_id = post.id AND value.meta_field_id = NEW.id
    )
    ORDER BY post.id FOR NO KEY UPDATE;
    DELETE FROM cms.post_choice_values WHERE field_id = OLD.id;
    INSERT INTO cms.post_choice_values
    SELECT * FROM cms.post_choice_source WHERE field_id = NEW.id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.rebuild_post_choices_after_type_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    DELETE FROM cms.post_choice_values WHERE post_id = NEW.id;
    INSERT INTO cms.post_choice_values
    SELECT * FROM cms.post_choice_source WHERE post_id = NEW.id;
    RETURN NULL;
END;
$$;

REVOKE EXECUTE ON FUNCTION cms.sync_post_choice_value(uuid, uuid, uuid) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.sync_post_choices_from_eav() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.rebuild_post_choices_after_field_change() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.rebuild_post_choices_after_type_change() FROM PUBLIC;

CREATE TRIGGER sync_post_values_to_choices
AFTER INSERT OR DELETE OR UPDATE OF id, post_id, meta_field_id, "index", variant_id, variants_ids ON cms.post_meta_values
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_choices_from_eav();

CREATE TRIGGER sync_post_type_choices
AFTER UPDATE OF post_type_id, type ON public.meta_fields
FOR EACH ROW WHEN (
    (OLD.type IN (30, 31) OR NEW.type IN (30, 31))
    AND (OLD.post_type_id, OLD.type) IS DISTINCT FROM (NEW.post_type_id, NEW.type)
)
EXECUTE FUNCTION cms.rebuild_post_choices_after_field_change();

CREATE TRIGGER sync_post_choices_after_type_change
AFTER UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.rebuild_post_choices_after_type_change();

INSERT INTO cms.post_choice_values SELECT * FROM cms.post_choice_source;
