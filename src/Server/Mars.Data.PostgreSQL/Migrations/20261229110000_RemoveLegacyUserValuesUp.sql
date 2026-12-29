LOCK TABLE core.user_meta_values IN ACCESS EXCLUSIVE MODE;

DO $$
BEGIN
    IF EXISTS (SELECT FROM core.user_meta_values) THEN
        RAISE EXCEPTION 'Cannot remove core.user_meta_values because it contains user data'
            USING DETAIL = 'This migration supports empty legacy user metadata storage only.';
    END IF;
END;
$$;

DROP TRIGGER update_legacy_user_field_storage ON public.meta_fields;
DROP FUNCTION core.update_legacy_user_field_storage();
DROP TABLE core.user_meta_values;
