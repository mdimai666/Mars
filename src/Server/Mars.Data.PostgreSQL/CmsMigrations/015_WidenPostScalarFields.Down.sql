DROP FUNCTION cms.apply_scalar_field_storage(uuid, uuid, text, boolean);
ALTER FUNCTION cms.apply_scalar_field_storage_before_widening(uuid, uuid, text, boolean)
    RENAME TO apply_scalar_field_storage;
