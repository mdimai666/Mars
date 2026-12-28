DROP TRIGGER sync_post_type_field_storage ON public.meta_fields;
DROP FUNCTION cms.sync_post_type_field_storage();

DO $$
DECLARE
    field record;
BEGIN
    FOR field IN
        SELECT post_type_id, field_id
        FROM cms.post_type_field_storage
        ORDER BY post_type_id, field_id
    LOOP
        PERFORM cms.sync_decimal_field_storage(field.post_type_id, field.field_id, false);
    END LOOP;
END;
$$;

DROP FUNCTION cms.sync_decimal_field_storage(uuid, uuid, boolean);
DROP TABLE cms.post_type_field_storage;
