DROP TRIGGER drop_post_type_storage ON cms.post_types;
DROP TRIGGER create_post_type_storage ON cms.post_types;

DO $$
DECLARE
    storage_table name;
BEGIN
    FOR storage_table IN SELECT table_name FROM cms.post_type_storage ORDER BY table_name LOOP
        EXECUTE format('DROP TABLE cms.%I', storage_table);
    END LOOP;
END;
$$;

DROP FUNCTION cms.drop_post_type_storage_before_delete();
DROP FUNCTION cms.create_post_type_storage_after_insert();
DROP FUNCTION cms.create_post_type_storage(uuid);
DROP TABLE cms.post_type_storage;
ALTER TABLE cms.posts DROP CONSTRAINT uq_posts_id_post_type_id;
