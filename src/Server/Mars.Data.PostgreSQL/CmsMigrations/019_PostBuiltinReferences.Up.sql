LOCK TABLE cms.posts, public.meta_fields, cms.post_meta_values, public.files, core.users, cms.feedbacks, cms.nav_menus
IN SHARE ROW EXCLUSIVE MODE;

CREATE TABLE cms.post_builtin_reference_values (
    value_id uuid PRIMARY KEY REFERENCES cms.post_meta_values(id) ON DELETE CASCADE ON UPDATE CASCADE,
    post_id uuid NOT NULL REFERENCES cms.posts(id) ON DELETE CASCADE,
    field_id uuid NOT NULL REFERENCES public.meta_fields(id) ON DELETE CASCADE,
    "index" integer NOT NULL,
    file_id uuid REFERENCES public.files(id) ON DELETE CASCADE,
    user_id uuid REFERENCES core.users(id) ON DELETE CASCADE,
    feedback_id uuid REFERENCES cms.feedbacks(id) ON DELETE CASCADE,
    nav_menu_id uuid REFERENCES cms.nav_menus(id) ON DELETE CASCADE,
    target_id uuid GENERATED ALWAYS AS (coalesce(file_id, user_id, feedback_id, nav_menu_id)) STORED,
    CHECK (num_nonnulls(file_id, user_id, feedback_id, nav_menu_id) = 1)
);

CREATE INDEX ix_post_builtin_reference_values_post ON cms.post_builtin_reference_values(post_id);
CREATE INDEX ix_post_builtin_reference_values_field_target ON cms.post_builtin_reference_values(field_id, target_id);
CREATE INDEX ix_post_builtin_reference_values_file ON cms.post_builtin_reference_values(file_id) WHERE file_id IS NOT NULL;
CREATE INDEX ix_post_builtin_reference_values_user ON cms.post_builtin_reference_values(user_id) WHERE user_id IS NOT NULL;
CREATE INDEX ix_post_builtin_reference_values_feedback ON cms.post_builtin_reference_values(feedback_id) WHERE feedback_id IS NOT NULL;
CREATE INDEX ix_post_builtin_reference_values_menu ON cms.post_builtin_reference_values(nav_menu_id) WHERE nav_menu_id IS NOT NULL;

CREATE VIEW cms.post_builtin_reference_source AS
SELECT value.id AS value_id, value.post_id, field.id AS field_id, value."index",
    file.id AS file_id, author.id AS user_id, feedback.id AS feedback_id, menu.id AS nav_menu_id
FROM cms.post_meta_values AS value
JOIN public.meta_fields AS field ON field.id = value.meta_field_id AND field.type = 100
JOIN cms.posts AS post ON post.id = value.post_id AND post.post_type_id = field.post_type_id
LEFT JOIN public.files AS file ON field.model_name = 'File' AND file.id = value.model_id
LEFT JOIN core.users AS author ON field.model_name = 'User' AND author.id = value.model_id
LEFT JOIN cms.feedbacks AS feedback ON field.model_name = 'Feedback' AND feedback.id = value.model_id
LEFT JOIN cms.nav_menus AS menu ON field.model_name = 'NavMenu' AND menu.id = value.model_id
WHERE coalesce(file.id, author.id, feedback.id, menu.id) IS NOT NULL;

CREATE FUNCTION cms.sync_post_builtin_reference() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field_key text;
BEGIN
    SELECT field.key INTO field_key
    FROM cms.post_meta_values AS value
    JOIN public.meta_fields AS field ON field.id = value.meta_field_id
    JOIN cms.posts AS post ON post.id = value.post_id AND post.post_type_id = field.post_type_id
    WHERE value.id = NEW.id AND value.model_id IS NOT NULL AND field.type = 100
      AND field.model_name IN ('File', 'User', 'Feedback', 'NavMenu')
    FOR SHARE OF field FOR KEY SHARE OF post;

    IF FOUND THEN
        INSERT INTO cms.post_builtin_reference_values (value_id, post_id, field_id, "index", file_id, user_id, feedback_id, nav_menu_id)
        SELECT * FROM cms.post_builtin_reference_source WHERE value_id = NEW.id
        ON CONFLICT (value_id) DO UPDATE SET
            post_id = EXCLUDED.post_id, field_id = EXCLUDED.field_id, "index" = EXCLUDED."index",
            file_id = EXCLUDED.file_id, user_id = EXCLUDED.user_id,
            feedback_id = EXCLUDED.feedback_id, nav_menu_id = EXCLUDED.nav_menu_id;
        IF FOUND THEN RETURN NULL; END IF;

        IF TG_OP = 'INSERT' OR (OLD.post_id, OLD.meta_field_id, OLD.model_id)
            IS DISTINCT FROM (NEW.post_id, NEW.meta_field_id, NEW.model_id) THEN
            RAISE EXCEPTION 'Поле "%" ссылается на отсутствующую запись.', field_key
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_builtin_reference_target', COLUMN = field_key;
        END IF;
    END IF;

    DELETE FROM cms.post_builtin_reference_values WHERE value_id = NEW.id;
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.rebuild_post_builtin_references() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF TG_TABLE_NAME = 'meta_fields' THEN
        PERFORM post.id FROM cms.posts AS post
        WHERE EXISTS (
            SELECT 1 FROM cms.post_meta_values AS value WHERE value.post_id = post.id AND value.meta_field_id = NEW.id
        )
        ORDER BY post.id FOR KEY SHARE;

        DELETE FROM cms.post_builtin_reference_values WHERE field_id = NEW.id;
        INSERT INTO cms.post_builtin_reference_values (value_id, post_id, field_id, "index", file_id, user_id, feedback_id, nav_menu_id)
        SELECT * FROM cms.post_builtin_reference_source WHERE field_id = NEW.id;
    ELSE
        DELETE FROM cms.post_builtin_reference_values WHERE post_id = NEW.id;
        INSERT INTO cms.post_builtin_reference_values (value_id, post_id, field_id, "index", file_id, user_id, feedback_id, nav_menu_id)
        SELECT * FROM cms.post_builtin_reference_source WHERE post_id = NEW.id;
    END IF;
    RETURN NULL;
END;
$$;

REVOKE EXECUTE ON FUNCTION cms.sync_post_builtin_reference() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.rebuild_post_builtin_references() FROM PUBLIC;

CREATE CONSTRAINT TRIGGER sync_post_builtin_reference
AFTER INSERT OR UPDATE OF id, post_id, meta_field_id, model_id, "index" ON cms.post_meta_values
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION cms.sync_post_builtin_reference();

CREATE CONSTRAINT TRIGGER sync_post_builtin_references_after_field_change
AFTER UPDATE OF post_type_id, type, model_name ON public.meta_fields
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (
    ((OLD.type = 100 AND OLD.model_name IN ('File', 'User', 'Feedback', 'NavMenu'))
        OR (NEW.type = 100 AND NEW.model_name IN ('File', 'User', 'Feedback', 'NavMenu')))
    AND (OLD.post_type_id, OLD.type, OLD.model_name) IS DISTINCT FROM (NEW.post_type_id, NEW.type, NEW.model_name)
)
EXECUTE FUNCTION cms.rebuild_post_builtin_references();

CREATE TRIGGER sync_post_builtin_references_after_type_change
AFTER UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.rebuild_post_builtin_references();

INSERT INTO cms.post_builtin_reference_values (value_id, post_id, field_id, "index", file_id, user_id, feedback_id, nav_menu_id)
SELECT * FROM cms.post_builtin_reference_source;

ALTER FUNCTION cms.read_post_meta_values(uuid[], uuid[], boolean) RENAME TO read_post_meta_values_before_builtin;

CREATE FUNCTION cms.read_post_meta_values(target_posts uuid[], target_fields uuid[], retain_unresolved boolean)
RETURNS TABLE (
    id uuid, post_id uuid, meta_field_id uuid, created_at timestamptz, modified_at timestamptz,
    type integer, "index" integer, "bool" boolean, "int" integer, "long" bigint, "float" double precision,
    "decimal" numeric, date_time timestamp without time zone, string_short varchar(256), string_text text,
    variant_id uuid, variants_ids uuid[], model_id uuid
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT value.id, value.post_id, value.meta_field_id, value.created_at, value.modified_at,
        value.type, value."index", value."bool", value."int", value."long", value."float", value."decimal",
        value.date_time, value.string_short, value.string_text, value.variant_id, value.variants_ids,
        CASE WHEN NOT retain_unresolved AND field.type = 100 AND field.model_name IN ('File', 'User', 'Feedback', 'NavMenu')
            THEN builtin.target_id ELSE coalesce(builtin.target_id, value.model_id) END
    FROM cms.read_post_meta_values_before_builtin(target_posts, target_fields, retain_unresolved) AS value
    JOIN public.meta_fields AS field ON field.id = value.meta_field_id
    LEFT JOIN cms.post_builtin_reference_values AS builtin ON builtin.value_id = value.id
$$;
