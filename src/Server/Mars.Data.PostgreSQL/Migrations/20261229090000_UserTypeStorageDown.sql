DO $$
DECLARE
    storage_table name;
    has_rows boolean;
BEGIN
    FOR storage_table IN SELECT tablename FROM pg_catalog.pg_tables WHERE schemaname = 'user_data' LOOP
        EXECUTE format('LOCK TABLE user_data.%I IN ACCESS EXCLUSIVE MODE', storage_table);
        EXECUTE format('SELECT EXISTS (SELECT FROM user_data.%I)', storage_table) INTO has_rows;
        IF has_rows THEN
            RAISE EXCEPTION 'Cannot roll back user type storage while it contains rows';
        END IF;
    END LOOP;
END;
$$;

DROP TRIGGER drop_user_field_storage ON public.meta_fields;
DROP TRIGGER update_legacy_user_field_storage ON public.meta_fields;
DROP TRIGGER update_user_field_storage ON public.meta_fields;
DROP TRIGGER create_user_field_storage ON public.meta_fields;
DROP TRIGGER drop_user_type_storage ON core.user_types;
DROP TRIGGER preserve_user_type_storage_id ON core.user_types;
DROP TRIGGER create_user_type_storage ON core.user_types;
DROP PROCEDURE core.grant_user_storage_access(name);
DROP FUNCTION core.sync_user_type_storage();
DROP FUNCTION core.sync_user_field_storage();
DROP FUNCTION core.update_legacy_user_field_storage();
DROP FUNCTION core.user_field_widening(integer, integer);
DROP FUNCTION core.drop_user_field_storage(public.meta_fields);
DROP FUNCTION core.set_user_scalar_constraint(public.meta_fields);
DROP FUNCTION core.create_user_field_storage(public.meta_fields);
DROP FUNCTION core.user_field_uses_table(public.meta_fields);
DROP FUNCTION core.user_field_value_type(integer);
DROP FUNCTION core.create_user_type_storage(uuid);
DROP SCHEMA user_data CASCADE;
DROP INDEX core.uq_users_id_user_type_id;
