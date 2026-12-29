CREATE SCHEMA user_data;
REVOKE ALL ON SCHEMA user_data FROM PUBLIC;

CREATE UNIQUE INDEX uq_users_id_user_type_id ON core.users (id, user_type_id);

CREATE FUNCTION core.create_user_type_storage(type_id uuid) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO pg_catalog, pg_temp
    AS $$
BEGIN
    EXECUTE format('CREATE TABLE user_data.%I (
        user_id uuid PRIMARY KEY,
        user_type_id uuid NOT NULL DEFAULT %L CHECK (user_type_id = %L),
        FOREIGN KEY (user_id, user_type_id) REFERENCES core.users (id, user_type_id) ON DELETE CASCADE
    )', 'user_' || replace(type_id::text, '-', ''), type_id, type_id);
END;
$$;

CREATE FUNCTION core.user_field_value_type(field_type integer) RETURNS text
    LANGUAGE sql IMMUTABLE STRICT
    SET search_path TO pg_catalog, pg_temp
    AS $$
    SELECT CASE field_type
        WHEN 3 THEN 'boolean'
        WHEN 9 THEN 'integer'
        WHEN 11 THEN 'bigint'
        WHEN 13 THEN 'double precision'
        WHEN 15 THEN 'numeric'
        WHEN 16 THEN 'timestamp without time zone'
        WHEN 18 THEN 'varchar(256)'
        WHEN 28 THEN 'text'
        WHEN 30 THEN 'uuid'
        WHEN 100 THEN 'uuid'
        WHEN 101 THEN 'uuid'
        WHEN 102 THEN 'uuid'
    END
$$;

CREATE FUNCTION core.user_field_uses_table(field public.meta_fields) RETURNS boolean
    LANGUAGE sql IMMUTABLE STRICT
    SET search_path TO pg_catalog, pg_temp
    AS $$
    SELECT field.type <> 110 AND (field.is_multiple OR field.type IN (31, 100, 101, 102))
$$;

CREATE FUNCTION core.create_user_field_storage(field public.meta_fields) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO pg_catalog, pg_temp
    AS $$
DECLARE
    owner_table name := 'user_' || replace(field.user_type_id::text, '-', '');
    field_name name := 'field_' || replace(field.id::text, '-', '');
    value_type text := core.user_field_value_type(field.type);
    target_table text;
BEGIN
    IF field.type = 110 THEN RETURN; END IF;
    IF value_type IS NULL AND field.type <> 31 THEN
        RAISE EXCEPTION 'Unsupported user field type %', field.type
            USING ERRCODE = '23514', CONSTRAINT = 'user_field_storage', COLUMN = field.key;
    END IF;

    IF core.user_field_uses_table(field) THEN
        target_table := CASE
            WHEN field.type IN (101, 102) OR (field.type = 100 AND field.model_name = 'File') THEN 'public.files'
            WHEN field.type = 100 AND (field.model_name = 'User' OR field.model_name LIKE 'User.%') THEN 'core.users'
        END;
        EXECUTE format('CREATE TABLE user_data.%I (
            id uuid PRIMARY KEY,
            user_id uuid NOT NULL REFERENCES user_data.%I (user_id) ON DELETE CASCADE,
            position integer NOT NULL%s%s%s
        )', field_name, owner_table,
            CASE WHEN field.is_multiple THEN '' ELSE ' CHECK (position <= 0), UNIQUE (user_id)' END,
            CASE WHEN field.type = 31 THEN '' ELSE ', value ' || value_type ||
                CASE WHEN field.is_nullable THEN '' ELSE ' NOT NULL' END END,
            CASE WHEN target_table IS NULL THEN '' ELSE
                ', FOREIGN KEY (value) REFERENCES ' || target_table || ' (id) DEFERRABLE INITIALLY DEFERRED' END);
        IF field.is_multiple THEN
            EXECUTE format('CREATE INDEX ON user_data.%I (user_id, position, id)', field_name);
        END IF;
        IF field.type = 31 THEN
            -- A value row without choices represents the empty selection.
            EXECUTE format('CREATE TABLE user_data.%I (
                value_id uuid NOT NULL REFERENCES user_data.%I (id) ON DELETE CASCADE,
                position integer NOT NULL CHECK (position >= 0),
                variant_id uuid NOT NULL,
                PRIMARY KEY (value_id, position)
            )', field_name || '_choices', field_name);
        END IF;
    ELSE
        EXECUTE format('ALTER TABLE user_data.%I ADD COLUMN %I %s,
            ADD COLUMN %I uuid UNIQUE, ADD COLUMN %I integer',
            owner_table, field_name, value_type, field_name || '_id', field_name || '_index');
    END IF;
END;
$$;

CREATE FUNCTION core.set_user_scalar_constraint(field public.meta_fields) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO pg_catalog, pg_temp
    AS $$
DECLARE
    owner_table name := 'user_' || replace(field.user_type_id::text, '-', '');
    field_name name := 'field_' || replace(field.id::text, '-', '');
BEGIN
    EXECUTE format('ALTER TABLE user_data.%I ADD CONSTRAINT %I CHECK (
        (%I IS NULL AND %I IS NULL AND %I IS NULL)
        OR (%I IS NOT NULL AND %I IS NOT NULL AND %I <= 0%s)
    )', owner_table, field_name || '_shape', field_name || '_id', field_name, field_name || '_index',
        field_name || '_id', field_name || '_index', field_name || '_index',
        CASE WHEN field.is_nullable THEN '' ELSE format(' AND %I IS NOT NULL', field_name) END);
END;
$$;

CREATE FUNCTION core.drop_user_field_storage(field public.meta_fields) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO pg_catalog, pg_temp
    AS $$
DECLARE
    owner_table name := 'user_' || replace(field.user_type_id::text, '-', '');
    field_name name := 'field_' || replace(field.id::text, '-', '');
BEGIN
    IF field.type = 110 THEN RETURN; END IF;
    IF core.user_field_uses_table(field) THEN
        IF field.type = 31 THEN
            EXECUTE format('DROP TABLE user_data.%I', field_name || '_choices');
        END IF;
        EXECUTE format('DROP TABLE user_data.%I', field_name);
    ELSE
        EXECUTE format('ALTER TABLE user_data.%I DROP COLUMN %I, DROP COLUMN %I, DROP COLUMN %I',
            owner_table, field_name, field_name || '_id', field_name || '_index');
    END IF;
END;
$$;

CREATE FUNCTION core.user_field_widening(old_type integer, new_type integer) RETURNS boolean
    LANGUAGE sql IMMUTABLE STRICT
    SET search_path TO pg_catalog, pg_temp
    RETURN (old_type = 9 AND new_type IN (11, 15)) OR (old_type = 11 AND new_type = 15)
        OR (old_type = 18 AND new_type = 28);

-- The transitional storage still serves the application until its read/write cutover.
CREATE FUNCTION core.update_legacy_user_field_storage() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO pg_catalog, pg_temp
    AS $$
BEGIN
    IF (OLD.type, OLD.is_multiple, OLD.is_nullable) IS NOT DISTINCT FROM
       (NEW.type, NEW.is_multiple, NEW.is_nullable)
       AND (OLD.type <> 100 OR OLD.model_name IS NOT DISTINCT FROM NEW.model_name) THEN
        RETURN NULL;
    END IF;
    LOCK TABLE core.user_meta_values IN SHARE ROW EXCLUSIVE MODE;
    IF EXISTS (
        SELECT FROM core.user_meta_values AS v WHERE v.meta_field_id = OLD.id AND (
            OLD.is_multiple <> NEW.is_multiple
            OR (OLD.type = 100 AND OLD.model_name IS DISTINCT FROM NEW.model_name AND v.model_id IS NOT NULL)
            OR (OLD.type <> NEW.type AND NOT core.user_field_widening(OLD.type, NEW.type)
                AND (NEW.type = 110 OR OLD.type = 31 OR cardinality(v.variants_ids) > 0 OR
                    num_nonnulls(v.bool, v.int, v.long, v.float, v.decimal, v.date_time,
                        v.string_short, v.string_text, v.variant_id, v.model_id) > 0))
            OR (OLD.is_nullable AND NOT NEW.is_nullable AND OLD.type <> 31 AND
                num_nonnulls(v.bool, v.int, v.long, v.float, v.decimal, v.date_time,
                    v.string_short, v.string_text, v.variant_id, v.model_id) = 0)
        )
    ) THEN
        RAISE EXCEPTION 'Cannot convert populated user field "%"', OLD.key
            USING ERRCODE = '23514', CONSTRAINT = 'user_field_storage', COLUMN = OLD.key;
    END IF;

    IF OLD.type <> NEW.type THEN
        UPDATE core.user_meta_values AS v SET type = NEW.type, modified_at = statement_timestamp(),
            long = CASE WHEN OLD.type = 9 AND NEW.type = 11 THEN v.int END,
            decimal = CASE WHEN OLD.type = 9 AND NEW.type = 15 THEN v.int
                           WHEN OLD.type = 11 AND NEW.type = 15 THEN v.long END,
            string_text = CASE WHEN OLD.type = 18 AND NEW.type = 28 THEN v.string_short END,
            int = NULL, bool = NULL, float = NULL, date_time = NULL, string_short = NULL,
            variant_id = NULL, variants_ids = '{}', model_id = NULL
        WHERE v.meta_field_id = OLD.id;
    END IF;
    RETURN NULL;
END;
$$;

CREATE FUNCTION core.sync_user_field_storage() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO pg_catalog, pg_temp
    AS $$
DECLARE
    owner_id uuid := CASE WHEN TG_OP = 'DELETE' THEN OLD.user_type_id ELSE NEW.user_type_id END;
    field_id uuid := CASE WHEN TG_OP = 'DELETE' THEN OLD.id ELSE NEW.id END;
    owner_table name := 'user_' || replace(owner_id::text, '-', '');
    field_name name := 'field_' || replace(field_id::text, '-', '');
    old_table boolean;
    new_table boolean;
    model_changed boolean;
    has_values boolean;
    preserves_rows boolean;
    violated_constraint text;
BEGIN
    IF TG_OP = 'UPDATE' AND (OLD.user_type_id, OLD.id) IS DISTINCT FROM (NEW.user_type_id, NEW.id) THEN
        RAISE EXCEPTION 'User field identity and ownership are immutable'
            USING ERRCODE = '23514', CONSTRAINT = 'user_field_storage', COLUMN = OLD.key;
    END IF;
    IF TG_OP = 'DELETE' THEN
        -- Deleting a type removes all of its storage before the catalog cascades.
        IF to_regclass(format('user_data.%I', owner_table)) IS NOT NULL THEN
            PERFORM core.drop_user_field_storage(OLD);
        END IF;
        RETURN NULL;
    END IF;
    IF TG_OP = 'UPDATE' THEN
        old_table := core.user_field_uses_table(OLD);
        new_table := core.user_field_uses_table(NEW);
        model_changed := OLD.type = 100 AND OLD.model_name IS DISTINCT FROM NEW.model_name;
        IF (OLD.type, OLD.is_multiple, OLD.is_nullable) IS NOT DISTINCT FROM
           (NEW.type, NEW.is_multiple, NEW.is_nullable) AND NOT model_changed THEN
            RETURN NULL;
        END IF;
        IF OLD.type <> 110 THEN
            -- Lock the data before checking whether a conversion can preserve it.
            EXECUTE format('LOCK TABLE user_data.%I IN ACCESS EXCLUSIVE MODE',
                CASE WHEN old_table THEN field_name ELSE owner_table END);
            preserves_rows := OLD.is_multiple = NEW.is_multiple AND old_table = new_table
                AND NEW.type <> 110 AND NOT model_changed
                AND (OLD.type = NEW.type OR (core.user_field_value_type(OLD.type) IS NOT NULL
                    AND core.user_field_value_type(NEW.type) IS NOT NULL
                    AND OLD.type NOT IN (100, 101, 102) AND NEW.type NOT IN (100, 101, 102)));
            IF NOT preserves_rows THEN
                IF old_table THEN
                    EXECUTE format('SELECT EXISTS (SELECT FROM user_data.%I)', field_name) INTO has_values;
                ELSE
                    EXECUTE format('SELECT EXISTS (SELECT FROM user_data.%I WHERE %I IS NOT NULL)',
                        owner_table, field_name || '_id') INTO has_values;
                END IF;
            ELSIF OLD.type <> NEW.type AND NOT core.user_field_widening(OLD.type, NEW.type) THEN
                EXECUTE format('SELECT EXISTS (SELECT FROM user_data.%I WHERE %I IS NOT NULL)',
                    CASE WHEN old_table THEN field_name ELSE owner_table END,
                    CASE WHEN old_table THEN 'value' ELSE field_name END) INTO has_values;
            END IF;
            IF has_values THEN
                RAISE EXCEPTION 'Cannot convert populated user field "%"', OLD.key
                    USING ERRCODE = '23514', CONSTRAINT = 'user_field_storage', COLUMN = OLD.key;
            END IF;

            IF preserves_rows THEN
                IF NOT old_table THEN
                    EXECUTE format('ALTER TABLE user_data.%I DROP CONSTRAINT %I',
                        owner_table, field_name || '_shape');
                END IF;
                IF OLD.type <> NEW.type THEN
                    IF core.user_field_widening(OLD.type, NEW.type) THEN
                        EXECUTE format('ALTER TABLE user_data.%I ALTER COLUMN %I TYPE %s',
                            CASE WHEN old_table THEN field_name ELSE owner_table END,
                            CASE WHEN old_table THEN 'value' ELSE field_name END, core.user_field_value_type(NEW.type));
                    ELSE
                        EXECUTE format('ALTER TABLE user_data.%I ALTER COLUMN %I TYPE %s USING NULL::%s',
                            CASE WHEN old_table THEN field_name ELSE owner_table END,
                            CASE WHEN old_table THEN 'value' ELSE field_name END,
                            core.user_field_value_type(NEW.type), core.user_field_value_type(NEW.type));
                    END IF;
                END IF;
                IF NOT old_table THEN
                    PERFORM core.set_user_scalar_constraint(NEW);
                ELSIF NEW.type <> 31 AND OLD.is_nullable <> NEW.is_nullable THEN
                    EXECUTE format('ALTER TABLE user_data.%I ALTER COLUMN value %s NOT NULL',
                        field_name, CASE WHEN NEW.is_nullable THEN 'DROP' ELSE 'SET' END);
                END IF;
                RETURN NULL;
            END IF;
            PERFORM core.drop_user_field_storage(OLD);
        END IF;
    END IF;

    PERFORM core.create_user_field_storage(NEW);
    IF NEW.type <> 110 AND NOT core.user_field_uses_table(NEW) THEN
        PERFORM core.set_user_scalar_constraint(NEW);
    END IF;
    RETURN NULL;
EXCEPTION
    WHEN check_violation OR not_null_violation THEN
        GET STACKED DIAGNOSTICS violated_constraint = CONSTRAINT_NAME;
        IF violated_constraint = 'user_field_storage' THEN RAISE; END IF;
        RAISE EXCEPTION 'Cannot apply storage definition for user field "%"', COALESCE(NEW.key, OLD.key)
            USING ERRCODE = '23514', CONSTRAINT = 'user_field_storage', COLUMN = COALESCE(NEW.key, OLD.key);
END;
$$;

CREATE FUNCTION core.sync_user_type_storage() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO pg_catalog, pg_temp
    AS $$
DECLARE
    field public.meta_fields%ROWTYPE;
BEGIN
    IF TG_OP = 'INSERT' THEN
        PERFORM core.create_user_type_storage(NEW.id);
        RETURN NEW;
    END IF;
    IF TG_OP = 'UPDATE' THEN
        RAISE EXCEPTION 'User type identity is immutable'
            USING ERRCODE = '23514', CONSTRAINT = 'user_type_storage', COLUMN = 'id';
    END IF;
    FOR field IN SELECT * FROM public.meta_fields WHERE user_type_id = OLD.id ORDER BY id LOOP
        PERFORM core.drop_user_field_storage(field);
    END LOOP;
    EXECUTE format('DROP TABLE user_data.%I', 'user_' || replace(OLD.id::text, '-', ''));
    RETURN OLD;
END;
$$;

CREATE TRIGGER create_user_type_storage AFTER INSERT ON core.user_types
    FOR EACH ROW EXECUTE FUNCTION core.sync_user_type_storage();
CREATE TRIGGER preserve_user_type_storage_id BEFORE UPDATE OF id ON core.user_types
    FOR EACH ROW WHEN (OLD.id IS DISTINCT FROM NEW.id) EXECUTE FUNCTION core.sync_user_type_storage();
CREATE TRIGGER drop_user_type_storage BEFORE DELETE ON core.user_types
    FOR EACH ROW EXECUTE FUNCTION core.sync_user_type_storage();
CREATE TRIGGER create_user_field_storage AFTER INSERT ON public.meta_fields
    FOR EACH ROW WHEN (NEW.user_type_id IS NOT NULL) EXECUTE FUNCTION core.sync_user_field_storage();
CREATE TRIGGER update_user_field_storage AFTER UPDATE ON public.meta_fields
    FOR EACH ROW WHEN (OLD.user_type_id IS NOT NULL OR NEW.user_type_id IS NOT NULL)
    EXECUTE FUNCTION core.sync_user_field_storage();
CREATE TRIGGER update_legacy_user_field_storage AFTER UPDATE ON public.meta_fields
    FOR EACH ROW WHEN (OLD.user_type_id IS NOT NULL AND NEW.user_type_id IS NOT NULL)
    EXECUTE FUNCTION core.update_legacy_user_field_storage();
CREATE TRIGGER drop_user_field_storage AFTER DELETE ON public.meta_fields
    FOR EACH ROW WHEN (OLD.user_type_id IS NOT NULL) EXECUTE FUNCTION core.sync_user_field_storage();

DO $$
DECLARE
    field public.meta_fields%ROWTYPE;
BEGIN
    PERFORM core.create_user_type_storage(id) FROM core.user_types ORDER BY id;
    FOR field IN SELECT * FROM public.meta_fields WHERE user_type_id IS NOT NULL ORDER BY id LOOP
        PERFORM core.create_user_field_storage(field);
        IF field.type <> 110 AND NOT core.user_field_uses_table(field) THEN
            PERFORM core.set_user_scalar_constraint(field);
        END IF;
    END LOOP;
END;
$$;

CREATE PROCEDURE core.grant_user_storage_access(runtime_role name)
    LANGUAGE plpgsql
    SET search_path TO pg_catalog, pg_temp
    AS $$
BEGIN
    IF has_schema_privilege(runtime_role, 'user_data', 'CREATE') THEN
        RAISE EXCEPTION 'The runtime role cannot have CREATE access to user_data' USING ERRCODE = '42501';
    END IF;
    EXECUTE format('GRANT USAGE ON SCHEMA user_data TO %I', runtime_role);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA user_data TO %I', runtime_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES IN SCHEMA user_data
        GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO %I', runtime_role);
END;
$$;

REVOKE EXECUTE ON FUNCTION core.create_user_type_storage(uuid), core.user_field_value_type(integer),
    core.user_field_uses_table(public.meta_fields), core.create_user_field_storage(public.meta_fields),
    core.set_user_scalar_constraint(public.meta_fields), core.drop_user_field_storage(public.meta_fields),
    core.user_field_widening(integer, integer), core.sync_user_field_storage(), core.sync_user_type_storage(),
    core.update_legacy_user_field_storage()
    FROM PUBLIC;
REVOKE EXECUTE ON PROCEDURE core.grant_user_storage_access(name) FROM PUBLIC;
