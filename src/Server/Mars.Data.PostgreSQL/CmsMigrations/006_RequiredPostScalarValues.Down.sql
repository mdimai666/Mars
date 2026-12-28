LOCK TABLE cms.posts, public.meta_fields, cms.post_meta_values IN SHARE ROW EXCLUSIVE MODE;

DROP TRIGGER refresh_required_values_after_post_write ON cms.posts;
DROP TRIGGER refresh_required_values_after_eav_write ON cms.post_meta_values;
DROP TRIGGER lock_post_scalar_schema ON cms.posts;
DROP TRIGGER sync_post_type_field_storage ON public.meta_fields;

CREATE TRIGGER sync_post_type_field_storage
AFTER INSERT OR UPDATE OR DELETE ON public.meta_fields
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_type_field_storage();

DO $$
DECLARE
    field record;
BEGIN
    FOR field IN SELECT post_type_id, field_id FROM cms.post_type_field_storage WHERE is_required
        ORDER BY post_type_id, field_id
    LOOP
        PERFORM cms.sync_decimal_field_storage(field.post_type_id, field.field_id, false);
    END LOOP;
END;
$$;

DROP FUNCTION cms.read_post_scalar_values(uuid, uuid[], uuid[]);
ALTER FUNCTION cms.read_optional_post_scalar_values(uuid, uuid[], uuid[]) RENAME TO read_post_scalar_values;
DROP FUNCTION cms.sync_post_scalar_field_storage_required();
DROP FUNCTION cms.try_activate_required_post_scalar(uuid, boolean);
DROP FUNCTION cms.refresh_required_post_values_after_write();
DROP FUNCTION cms.lock_post_scalar_schema();
DROP FUNCTION cms.backfill_post_scalar_field(uuid);
ALTER FUNCTION cms.backfill_optional_post_scalar_field(uuid) RENAME TO backfill_post_scalar_field;
DROP FUNCTION cms.refresh_required_post_values(uuid);
DROP FUNCTION cms.sync_post_scalar_value(uuid, uuid);
ALTER FUNCTION cms.sync_optional_post_scalar_value(uuid, uuid) RENAME TO sync_post_scalar_value;
ALTER TABLE cms.post_type_field_storage DROP COLUMN is_required;
