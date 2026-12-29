CREATE SCHEMA user_data_private;
REVOKE ALL ON SCHEMA user_data_private FROM PUBLIC;

CREATE TABLE user_data_private.uniqueness_locks (
    field_id uuid PRIMARY KEY REFERENCES public.meta_fields (id) ON DELETE CASCADE
);

CREATE FUNCTION core.user_field_is_unique(field public.meta_fields) RETURNS boolean
    LANGUAGE sql IMMUTABLE STRICT
    SET search_path TO pg_catalog, pg_temp
    RETURN field.type IN (9, 11, 13, 15, 16, 18, 28) AND coalesce(
        field.options @> '{"validators":[{"type":"unique"}]}'::jsonb, false);

CREATE FUNCTION core.check_user_value_uniqueness() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO pg_catalog, pg_temp
    AS $$
DECLARE
    occupied boolean;
BEGIN
    -- Serialize writes for this field. An UPDATE also aborts a writer with an older
    -- transaction snapshot at REPEATABLE READ, where a row lock alone would be insufficient.
    UPDATE user_data_private.uniqueness_locks SET field_id = field_id WHERE field_id = TG_ARGV[0]::uuid;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'The uniqueness rule changed after the transaction started' USING ERRCODE = '40001';
    END IF;

    -- Compare the stored, typed values exactly, including texts larger than a B-tree key.
    EXECUTE format('SELECT EXISTS (SELECT FROM user_data.%1$I
        WHERE user_id <> $1 AND %2$I = ($2).%2$I)', TG_TABLE_NAME, TG_ARGV[1])
        INTO occupied USING NEW.user_id, NEW;
    IF occupied THEN
        RAISE EXCEPTION 'This user field value is already in use'
            USING ERRCODE = '23505', CONSTRAINT = 'user_field_value_unique', COLUMN = TG_ARGV[0];
    END IF;
    RETURN NULL;
END;
$$;

CREATE FUNCTION core.configure_user_value_uniqueness(field public.meta_fields, enabled boolean) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO pg_catalog, pg_temp
    AS $$
DECLARE
    field_name name := 'field_' || replace(field.id::text, '-', '');
    field_table boolean := core.user_field_uses_table(field);
    table_name name := CASE WHEN field_table THEN field_name ELSE 'user_' || replace(field.user_type_id::text, '-', '') END;
    value_column name := CASE WHEN field_table THEN 'value' ELSE field_name END;
    trigger_name name := field_name || '_unique';
    skip_empty text := CASE WHEN field.type IN (18, 28) THEN format(' AND length(%I) > 0', value_column) ELSE '' END;
    trigger_skip_empty text := CASE WHEN field.type IN (18, 28) THEN format(' AND length(NEW.%I) > 0', value_column) ELSE '' END;
    occupied boolean;
BEGIN
    IF NOT enabled THEN
        IF to_regclass(format('user_data.%I', table_name)) IS NOT NULL THEN
            EXECUTE format('DROP TRIGGER IF EXISTS %I ON user_data.%I', trigger_name, table_name);
        END IF;
        DELETE FROM user_data_private.uniqueness_locks WHERE field_id = field.id;
        RETURN;
    END IF;

    INSERT INTO user_data_private.uniqueness_locks (field_id) VALUES (field.id);
    EXECUTE format('CREATE TRIGGER %I AFTER INSERT OR UPDATE OF %I, user_id ON user_data.%I
        FOR EACH ROW WHEN (NEW.%I IS NOT NULL%s)
        EXECUTE FUNCTION core.check_user_value_uniqueness(%L, %L)',
        trigger_name, value_column, table_name, value_column, trigger_skip_empty, field.id, value_column);
    EXECUTE format('SELECT EXISTS (
        SELECT FROM user_data.%I WHERE %I IS NOT NULL%s GROUP BY %I HAVING count(DISTINCT user_id) > 1
    )', table_name, value_column, skip_empty, value_column) INTO occupied;
    IF occupied THEN
        RAISE EXCEPTION 'Cannot make user field "%" unique while multiple users share a value', field.key
            USING ERRCODE = '23514', CONSTRAINT = 'user_field_storage', COLUMN = field.key;
    END IF;
END;
$$;

CREATE FUNCTION core.sync_user_value_uniqueness() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO pg_catalog, pg_temp
    AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF core.user_field_is_unique(OLD) THEN
            PERFORM core.configure_user_value_uniqueness(OLD, false);
        END IF;
        RETURN OLD;
    END IF;
    IF TG_OP = 'UPDATE' AND (OLD.type, OLD.is_multiple, core.user_field_is_unique(OLD)) IS NOT DISTINCT FROM
        (NEW.type, NEW.is_multiple, core.user_field_is_unique(NEW)) THEN
        RETURN NEW;
    END IF;
    IF TG_WHEN = 'BEFORE' AND core.user_field_is_unique(OLD) THEN
        PERFORM core.configure_user_value_uniqueness(OLD, false);
    ELSIF TG_WHEN = 'AFTER' AND core.user_field_is_unique(NEW) THEN
        PERFORM core.configure_user_value_uniqueness(NEW, true);
    END IF;
    RETURN NEW;
END;
$$;

CREATE FUNCTION core.remove_user_type_value_uniqueness() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO pg_catalog, pg_temp
    AS $$
DECLARE
    field public.meta_fields%ROWTYPE;
BEGIN
    FOR field IN SELECT f.* FROM public.meta_fields f
        WHERE f.user_type_id = OLD.id AND core.user_field_is_unique(f) ORDER BY f.id
    LOOP
        PERFORM core.configure_user_value_uniqueness(field, false);
    END LOOP;
    RETURN OLD;
END;
$$;

-- On updates remove the trigger before the physical column changes and recreate it after.
CREATE TRIGGER remove_user_value_uniqueness BEFORE UPDATE ON public.meta_fields
    FOR EACH ROW WHEN (OLD.user_type_id IS NOT NULL) EXECUTE FUNCTION core.sync_user_value_uniqueness();
CREATE TRIGGER zz_create_user_value_uniqueness AFTER INSERT OR UPDATE ON public.meta_fields
    FOR EACH ROW WHEN (NEW.user_type_id IS NOT NULL) EXECUTE FUNCTION core.sync_user_value_uniqueness();
CREATE TRIGGER remove_user_value_uniqueness_on_delete BEFORE DELETE ON public.meta_fields
    FOR EACH ROW WHEN (OLD.user_type_id IS NOT NULL) EXECUTE FUNCTION core.sync_user_value_uniqueness();
CREATE TRIGGER a_remove_user_type_value_uniqueness BEFORE DELETE ON core.user_types
    FOR EACH ROW EXECUTE FUNCTION core.remove_user_type_value_uniqueness();

DO $$
DECLARE
    field public.meta_fields%ROWTYPE;
BEGIN
    FOR field IN SELECT f.* FROM public.meta_fields f
        WHERE f.user_type_id IS NOT NULL AND core.user_field_is_unique(f) ORDER BY f.id
    LOOP
        PERFORM core.configure_user_value_uniqueness(field, true);
    END LOOP;
END;
$$;

REVOKE EXECUTE ON FUNCTION core.user_field_is_unique(public.meta_fields),
    core.check_user_value_uniqueness(), core.configure_user_value_uniqueness(public.meta_fields, boolean),
    core.sync_user_value_uniqueness(), core.remove_user_type_value_uniqueness() FROM PUBLIC;
