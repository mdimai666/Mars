LOCK TABLE cms.posts, public.meta_fields, cms.post_meta_values, public.files IN SHARE ROW EXCLUSIVE MODE;

CREATE TABLE cms.post_media_values (
    value_id uuid PRIMARY KEY REFERENCES cms.post_meta_values(id) ON DELETE CASCADE ON UPDATE CASCADE,
    post_id uuid NOT NULL REFERENCES cms.posts(id) ON DELETE CASCADE,
    field_id uuid NOT NULL REFERENCES public.meta_fields(id) ON DELETE CASCADE,
    "index" integer NOT NULL,
    file_id uuid NOT NULL,
    CONSTRAINT fk_post_media_file FOREIGN KEY (file_id) REFERENCES public.files(id) ON DELETE CASCADE
);

CREATE INDEX ix_post_media_values_post ON cms.post_media_values (post_id);
CREATE INDEX ix_post_media_values_file ON cms.post_media_values (file_id);
CREATE INDEX ix_post_media_values_field_file ON cms.post_media_values (field_id, file_id);

CREATE VIEW cms.post_media_source AS
SELECT value.id AS value_id, value.post_id, field.id AS field_id, value."index", file.id AS file_id
FROM cms.post_meta_values AS value
JOIN public.meta_fields AS field ON field.id = value.meta_field_id
JOIN cms.posts AS post ON post.id = value.post_id AND post.post_type_id = field.post_type_id
JOIN public.files AS file ON file.id = value.model_id
WHERE field.type IN (101, 102);

CREATE FUNCTION cms.sync_post_media_value() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field_key text;
BEGIN
    SELECT field.key INTO field_key
    FROM cms.post_meta_values AS value
    JOIN public.meta_fields AS field ON field.id = value.meta_field_id
    JOIN cms.posts AS post ON post.id = value.post_id AND post.post_type_id = field.post_type_id
    WHERE value.id = NEW.id AND value.model_id IS NOT NULL AND field.type IN (101, 102)
    FOR SHARE OF field
    FOR KEY SHARE OF post;

    IF FOUND THEN
        INSERT INTO cms.post_media_values
        SELECT * FROM cms.post_media_source WHERE value_id = NEW.id
        ON CONFLICT (value_id) DO UPDATE SET
            post_id = EXCLUDED.post_id, field_id = EXCLUDED.field_id, "index" = EXCLUDED."index",
            file_id = EXCLUDED.file_id;
        IF FOUND THEN RETURN NULL; END IF;

        IF TG_OP = 'INSERT' OR (OLD.post_id, OLD.meta_field_id, OLD.model_id)
            IS DISTINCT FROM (NEW.post_id, NEW.meta_field_id, NEW.model_id) THEN
            RAISE EXCEPTION 'Поле "%" ссылается на отсутствующий файл.', field_key
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_media_target', COLUMN = field_key;
        END IF;
    END IF;

    DELETE FROM cms.post_media_values WHERE value_id = NEW.id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.rebuild_post_media_after_field_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM post.id FROM cms.posts AS post
    WHERE EXISTS (
        SELECT 1 FROM cms.post_meta_values AS value WHERE value.post_id = post.id AND value.meta_field_id = NEW.id
    )
    ORDER BY post.id FOR KEY SHARE;

    DELETE FROM cms.post_media_values WHERE field_id = NEW.id;
    INSERT INTO cms.post_media_values
    SELECT * FROM cms.post_media_source WHERE field_id = NEW.id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.rebuild_post_media_after_source_type_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    DELETE FROM cms.post_media_values WHERE post_id = NEW.id;
    INSERT INTO cms.post_media_values
    SELECT * FROM cms.post_media_source WHERE post_id = NEW.id;
    RETURN NULL;
END;
$$;

REVOKE EXECUTE ON FUNCTION cms.sync_post_media_value() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.rebuild_post_media_after_field_change() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.rebuild_post_media_after_source_type_change() FROM PUBLIC;

CREATE CONSTRAINT TRIGGER sync_post_media_value
AFTER INSERT OR UPDATE OF id, post_id, meta_field_id, model_id, "index" ON cms.post_meta_values
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.sync_post_media_value();

CREATE CONSTRAINT TRIGGER sync_post_media_after_field_change
AFTER UPDATE OF post_type_id, type ON public.meta_fields
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (
    (OLD.type IN (101, 102) OR NEW.type IN (101, 102))
    AND (OLD.post_type_id, OLD.type) IS DISTINCT FROM (NEW.post_type_id, NEW.type)
)
EXECUTE FUNCTION cms.rebuild_post_media_after_field_change();

CREATE TRIGGER sync_post_media_after_source_type_change
AFTER UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.rebuild_post_media_after_source_type_change();

INSERT INTO cms.post_media_values SELECT * FROM cms.post_media_source;
