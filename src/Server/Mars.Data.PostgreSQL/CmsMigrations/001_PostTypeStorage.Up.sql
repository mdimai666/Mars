ALTER TABLE cms.posts ADD CONSTRAINT uq_posts_id_post_type_id UNIQUE (id, post_type_id);

CREATE TABLE cms.post_type_storage (
    post_type_id uuid PRIMARY KEY REFERENCES cms.post_types(id) ON DELETE CASCADE,
    table_name name NOT NULL UNIQUE,
    applied_version bigint NOT NULL DEFAULT 1 CHECK (applied_version > 0)
);

CREATE FUNCTION cms.create_post_type_storage(type_id uuid) RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog, pg_temp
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
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM cms.create_post_type_storage(NEW.id);
    RETURN NEW;
END;
$$;

CREATE FUNCTION cms.drop_post_type_storage_before_delete() RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, pg_temp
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

REVOKE EXECUTE ON FUNCTION cms.create_post_type_storage(uuid) FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.create_post_type_storage_after_insert() FROM PUBLIC;
REVOKE EXECUTE ON FUNCTION cms.drop_post_type_storage_before_delete() FROM PUBLIC;

CREATE TRIGGER create_post_type_storage
AFTER INSERT ON cms.post_types
FOR EACH ROW EXECUTE FUNCTION cms.create_post_type_storage_after_insert();

CREATE TRIGGER drop_post_type_storage
BEFORE DELETE ON cms.post_types
FOR EACH ROW EXECUTE FUNCTION cms.drop_post_type_storage_before_delete();

DO $$
DECLARE
    type_id uuid;
BEGIN
    FOR type_id IN SELECT id FROM cms.post_types ORDER BY id LOOP
        PERFORM cms.create_post_type_storage(type_id);
    END LOOP;
END;
$$;
