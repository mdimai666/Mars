-- Stage 4 targets clean installations. Protect pre-existing collection data from being discarded.
DO $$
BEGIN
    IF EXISTS (SELECT FROM cms.post_field_entries) THEN
        RAISE EXCEPTION 'Typed post collection storage requires a clean installation.';
    END IF;
END;
$$;

DROP VIEW cms.post_meta_values;
DROP FUNCTION cms.write_post_field_value_view();
DROP TRIGGER sync_post_type_references ON cms.meta_fields;
DROP TRIGGER sync_post_references_after_source_type_change ON cms.posts;
DROP TRIGGER sync_post_media_after_field_change ON cms.meta_fields;
DROP TRIGGER sync_post_media_after_source_type_change ON cms.posts;
DROP TRIGGER sync_post_builtin_references_after_field_change ON cms.meta_fields;
DROP TRIGGER sync_post_builtin_references_after_type_change ON cms.posts;
DROP VIEW cms.post_reference_source, cms.post_media_source, cms.post_builtin_reference_source;

ALTER TABLE cms.post_scalar_list_values DROP CONSTRAINT fk_post_scalar_entry;
ALTER TABLE cms.post_choice_values DROP CONSTRAINT fk_post_choice_entry;
ALTER TABLE cms.post_reference_values DROP CONSTRAINT fk_post_reference_entry, ALTER COLUMN target_post_id DROP NOT NULL;
-- The two original inline value_id FKs kept their names when the old table was renamed.
ALTER TABLE cms.post_media_values DROP CONSTRAINT post_media_values_value_id_fkey, ALTER COLUMN file_id DROP NOT NULL;
ALTER TABLE cms.post_builtin_reference_values DROP CONSTRAINT post_builtin_reference_values_value_id_fkey,
    DROP COLUMN target_id, DROP CONSTRAINT post_builtin_reference_values_check;
ALTER TABLE cms.post_builtin_reference_values ADD CHECK (num_nonnulls(file_id, user_id, feedback_id, nav_menu_id) <= 1);
-- Keep the empty positions of optional links when media or other built-in targets are deleted.
ALTER TABLE cms.post_media_values DROP CONSTRAINT fk_post_media_file,
    ADD CONSTRAINT fk_post_media_file FOREIGN KEY (file_id) REFERENCES public.files(id) ON DELETE SET NULL;
ALTER TABLE cms.post_builtin_reference_values
    DROP CONSTRAINT post_builtin_reference_values_file_id_fkey,
    DROP CONSTRAINT post_builtin_reference_values_user_id_fkey,
    DROP CONSTRAINT post_builtin_reference_values_feedback_id_fkey,
    DROP CONSTRAINT post_builtin_reference_values_nav_menu_id_fkey,
    ADD FOREIGN KEY (file_id) REFERENCES public.files(id) ON DELETE SET NULL,
    ADD FOREIGN KEY (user_id) REFERENCES core.users(id) ON DELETE SET NULL,
    ADD FOREIGN KEY (feedback_id) REFERENCES cms.feedbacks(id) ON DELETE SET NULL,
    ADD FOREIGN KEY (nav_menu_id) REFERENCES cms.nav_menus(id) ON DELETE SET NULL;
CREATE INDEX ix_post_builtin_reference_values_field_target
    ON cms.post_builtin_reference_values (field_id, (coalesce(file_id, user_id, feedback_id, nav_menu_id)));

DROP TABLE cms.post_field_entries;
DROP TRIGGER reject_single_scalar_list_value ON cms.post_scalar_list_values;
DROP FUNCTION cms.reject_single_scalar_entry();
DROP FUNCTION cms.sync_post_scalar_list_item(uuid, uuid, uuid), cms.sync_post_scalar_lists_from_eav(),
    cms.rebuild_post_scalar_lists_after_field_change(), cms.rebuild_post_scalar_lists_after_type_change(),
    cms.sync_post_choice_value(uuid, uuid, uuid), cms.sync_post_choices_from_eav(),
    cms.rebuild_post_choices_after_field_change(), cms.rebuild_post_choices_after_type_change(),
    cms.sync_post_reference(uuid, boolean), cms.remove_old_post_reference(), cms.sync_post_references_from_eav(),
    cms.rebuild_post_references_after_field_change(), cms.rebuild_post_references_after_source_type_change(),
    cms.sync_post_media_value(), cms.rebuild_post_media_after_field_change(), cms.rebuild_post_media_after_source_type_change(),
    cms.sync_post_builtin_reference(), cms.rebuild_post_builtin_references();

-- External providers own their targets. PostgreSQL stores their IDs without a target FK.
CREATE TABLE cms.post_external_reference_values (
    value_id uuid PRIMARY KEY,
    post_id uuid NOT NULL REFERENCES cms.posts(id) ON DELETE CASCADE,
    field_id uuid NOT NULL REFERENCES cms.meta_fields(id) ON DELETE CASCADE,
    "index" integer NOT NULL,
    target_id uuid
);
CREATE INDEX ix_post_external_reference_values_field_target
    ON cms.post_external_reference_values (field_id, target_id);

CREATE FUNCTION cms.post_collection_tables() RETURNS name[]
LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, pg_temp
RETURN ARRAY['post_scalar_list_values', 'post_choice_values', 'post_reference_values',
    'post_media_values', 'post_builtin_reference_values', 'post_external_reference_values']::name[];

DO $$
DECLARE
    store name;
BEGIN
    FOREACH store IN ARRAY cms.post_collection_tables() LOOP
        EXECUTE format('ALTER TABLE cms.%I ADD COLUMN created_at timestamptz NOT NULL DEFAULT statement_timestamp(),
            ADD COLUMN modified_at timestamptz,
            ADD CHECK ("index" >= 0),
            ADD CONSTRAINT %I UNIQUE (post_id, field_id, "index") DEFERRABLE INITIALLY DEFERRED',
            store, 'uq_' || store || '_position');
    END LOOP;
END;
$$;

CREATE FUNCTION cms.post_collection_table(field_type integer, multiple boolean, model text) RETURNS name
LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, pg_temp
RETURN CASE
    WHEN multiple AND cms.scalar_eav_column(field_type) IS NOT NULL THEN 'post_scalar_list_values'
    WHEN field_type IN (30, 31) THEN 'post_choice_values'
    WHEN field_type IN (101, 102) THEN 'post_media_values'
    WHEN field_type = 100 THEN CASE
        WHEN model = 'Post' OR model LIKE 'Post.%' THEN 'post_reference_values'
        WHEN model IN ('File', 'User', 'Feedback', 'NavMenu') THEN 'post_builtin_reference_values'
        ELSE 'post_external_reference_values'
    END
END::name;

CREATE FUNCTION cms.clear_post_collections(target_post uuid, retained_ids uuid[]) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    store name;
BEGIN
    FOREACH store IN ARRAY cms.post_collection_tables() LOOP
        EXECUTE format('DELETE FROM cms.%I WHERE post_id = $1 AND value_id <> ALL($2)', store)
        USING target_post, retained_ids;
    END LOOP;
END;
$$;

CREATE FUNCTION cms.clear_post_collections_before_type_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM cms.clear_post_collections(OLD.id, ARRAY[]::uuid[]);
    RETURN NEW;
END;
$$;

CREATE TRIGGER clear_post_collections_before_type_change
BEFORE UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.clear_post_collections_before_type_change();
