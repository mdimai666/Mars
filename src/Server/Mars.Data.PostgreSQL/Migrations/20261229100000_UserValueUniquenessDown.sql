DROP TRIGGER zz_create_user_value_uniqueness ON public.meta_fields;
DROP TRIGGER remove_user_value_uniqueness ON public.meta_fields;
DROP TRIGGER remove_user_value_uniqueness_on_delete ON public.meta_fields;
DROP TRIGGER a_remove_user_type_value_uniqueness ON core.user_types;

DO $$
DECLARE
    field public.meta_fields%ROWTYPE;
BEGIN
    FOR field IN SELECT f.* FROM public.meta_fields f
        JOIN user_data_private.uniqueness_locks l ON l.field_id = f.id ORDER BY f.id
    LOOP
        PERFORM core.configure_user_value_uniqueness(field, false);
    END LOOP;
END;
$$;

DROP FUNCTION core.sync_user_value_uniqueness();
DROP FUNCTION core.remove_user_type_value_uniqueness();
DROP FUNCTION core.configure_user_value_uniqueness(public.meta_fields, boolean);
DROP FUNCTION core.check_user_value_uniqueness();
DROP FUNCTION core.user_field_is_unique(public.meta_fields);
DROP TABLE user_data_private.uniqueness_locks;
DROP SCHEMA user_data_private;
