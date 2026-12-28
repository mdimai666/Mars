LOCK TABLE cms.posts, public.meta_fields, cms.post_meta_values IN SHARE ROW EXCLUSIVE MODE;

CREATE TABLE cms.post_scalar_list_values (
    value_id uuid PRIMARY KEY,
    post_id uuid NOT NULL REFERENCES cms.posts(id) ON DELETE CASCADE,
    field_id uuid NOT NULL REFERENCES public.meta_fields(id) ON DELETE CASCADE,
    "index" integer NOT NULL,
    "bool" boolean,
    "int" integer,
    "long" bigint,
    "float" double precision,
    "decimal" numeric,
    date_time timestamp without time zone,
    string_short varchar(256),
    string_text text,
    CHECK (num_nonnulls("bool", "int", "long", "float", "decimal", date_time, string_short, string_text) <= 1)
);

CREATE INDEX ix_post_scalar_list_values_post ON cms.post_scalar_list_values (post_id);
CREATE INDEX ix_post_scalar_list_values_field_post_order
    ON cms.post_scalar_list_values (field_id, post_id, "index", value_id);

CREATE VIEW cms.post_scalar_list_source AS
SELECT value.id AS value_id, value.post_id, value.meta_field_id AS field_id, value."index",
    CASE WHEN field.type = 3 THEN value."bool" END AS "bool",
    CASE WHEN field.type = 9 THEN value."int" END AS "int",
    CASE WHEN field.type = 11 THEN value."long" END AS "long",
    CASE WHEN field.type = 13 THEN value."float" END AS "float",
    CASE WHEN field.type = 15 THEN value."decimal" END AS "decimal",
    CASE WHEN field.type = 16 THEN value.date_time END AS date_time,
    CASE WHEN field.type = 18 THEN value.string_short END AS string_short,
    CASE WHEN field.type = 28 THEN value.string_text END AS string_text
FROM cms.post_meta_values AS value
JOIN public.meta_fields AS field ON field.id = value.meta_field_id
JOIN cms.posts AS post ON post.id = value.post_id AND post.post_type_id = field.post_type_id
WHERE field.is_multiple AND cms.scalar_eav_column(field.type) IS NOT NULL;

CREATE FUNCTION cms.sync_post_scalar_list_item(target_value uuid, target_post uuid, target_field uuid) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    owner_type uuid;
BEGIN
    -- A definition change takes the same field lock before rebuilding its typed rows.
    SELECT CASE WHEN is_multiple AND cms.scalar_eav_column(type) IS NOT NULL THEN post_type_id END
    INTO owner_type
    FROM public.meta_fields WHERE id = target_field FOR SHARE;
    IF owner_type IS NULL THEN RETURN; END IF;

    PERFORM 1 FROM cms.posts WHERE id = target_post AND post_type_id = owner_type FOR NO KEY UPDATE;
    IF NOT FOUND THEN RETURN; END IF;

    DELETE FROM cms.post_scalar_list_values WHERE value_id = target_value;
    INSERT INTO cms.post_scalar_list_values
    SELECT * FROM cms.post_scalar_list_source WHERE value_id = target_value;
END;
$$;

CREATE FUNCTION cms.sync_post_scalar_lists_from_eav() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        PERFORM cms.sync_post_scalar_list_item(OLD.id, OLD.post_id, OLD.meta_field_id);
        RETURN NULL;
    END IF;

    IF TG_OP = 'UPDATE' AND (OLD.id, OLD.post_id, OLD.meta_field_id) IS DISTINCT FROM (NEW.id, NEW.post_id, NEW.meta_field_id) THEN
        -- The identity or owner changed, so the old typed row must disappear.
        PERFORM 1 FROM public.meta_fields WHERE id = OLD.meta_field_id FOR SHARE;
        PERFORM 1 FROM cms.posts WHERE id = OLD.post_id FOR NO KEY UPDATE;
        DELETE FROM cms.post_scalar_list_values WHERE value_id = OLD.id;
    END IF;
    PERFORM cms.sync_post_scalar_list_item(NEW.id, NEW.post_id, NEW.meta_field_id);
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.rebuild_post_scalar_lists_after_field_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM post.id FROM cms.posts AS post
    WHERE EXISTS (
        SELECT 1 FROM cms.post_meta_values AS value WHERE value.post_id = post.id AND value.meta_field_id = NEW.id
    )
    ORDER BY post.id FOR NO KEY UPDATE;
    DELETE FROM cms.post_scalar_list_values WHERE field_id = OLD.id;
    INSERT INTO cms.post_scalar_list_values
    SELECT * FROM cms.post_scalar_list_source WHERE field_id = NEW.id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.rebuild_post_scalar_lists_after_type_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    DELETE FROM cms.post_scalar_list_values WHERE post_id = NEW.id;
    INSERT INTO cms.post_scalar_list_values
    SELECT * FROM cms.post_scalar_list_source WHERE post_id = NEW.id;
    RETURN NULL;
END;
$$;

REVOKE EXECUTE ON FUNCTION cms.sync_post_scalar_list_item(uuid, uuid, uuid) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.sync_post_scalar_lists_from_eav() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.rebuild_post_scalar_lists_after_field_change() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.rebuild_post_scalar_lists_after_type_change() FROM PUBLIC;

CREATE TRIGGER sync_post_scalar_values_to_lists
AFTER INSERT OR DELETE OR UPDATE OF id, post_id, meta_field_id, "index", "bool", "int", "long", "float",
    "decimal", date_time, string_short, string_text ON cms.post_meta_values
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_scalar_lists_from_eav();

CREATE TRIGGER sync_post_type_scalar_lists
AFTER UPDATE OF post_type_id, type, is_multiple ON public.meta_fields
FOR EACH ROW WHEN (
    (OLD.is_multiple OR NEW.is_multiple)
    AND (OLD.post_type_id, OLD.type, OLD.is_multiple) IS DISTINCT FROM (NEW.post_type_id, NEW.type, NEW.is_multiple)
)
EXECUTE FUNCTION cms.rebuild_post_scalar_lists_after_field_change();

CREATE TRIGGER sync_post_scalar_lists_after_type_change
AFTER UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.rebuild_post_scalar_lists_after_type_change();

INSERT INTO cms.post_scalar_list_values SELECT * FROM cms.post_scalar_list_source;
