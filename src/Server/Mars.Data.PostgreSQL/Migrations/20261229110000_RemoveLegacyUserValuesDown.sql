DO $$
DECLARE
    storage_table name;
    has_rows boolean;
BEGIN
    FOR storage_table IN SELECT tablename FROM pg_catalog.pg_tables WHERE schemaname = 'user_data' LOOP
        EXECUTE format('LOCK TABLE user_data.%I IN ACCESS EXCLUSIVE MODE', storage_table);
        EXECUTE format('SELECT EXISTS (SELECT FROM user_data.%I)', storage_table) INTO has_rows;
        IF has_rows THEN
            RAISE EXCEPTION 'Cannot restore legacy user value storage while user_data contains rows';
        END IF;
    END LOOP;
END;
$$;


CREATE TABLE core.user_meta_values (
    id uuid CONSTRAINT pk_user_meta_values PRIMARY KEY,
    user_id uuid NOT NULL CONSTRAINT fk_user_meta_values_users_user_id
        REFERENCES core.users(id) ON DELETE CASCADE,
    created_at timestamp with time zone NOT NULL DEFAULT now(),
    modified_at timestamp with time zone,
    type integer NOT NULL,
    index integer NOT NULL,
    bool boolean,
    int integer,
    float double precision,
    decimal numeric,
    long bigint,
    string_text text,
    string_short character varying(256),
    date_time timestamp without time zone,
    variant_id uuid,
    variants_ids uuid[] NOT NULL,
    model_id uuid,
    meta_field_id uuid NOT NULL CONSTRAINT fk_user_meta_values_non_post_meta_fields_meta_field_id
        REFERENCES public.meta_fields(id) ON DELETE CASCADE
);

COMMENT ON COLUMN core.user_meta_values.id IS 'ИД';
COMMENT ON COLUMN core.user_meta_values.created_at IS 'Создан';
COMMENT ON COLUMN core.user_meta_values.modified_at IS 'Изменен';
CREATE INDEX ix_user_meta_values_meta_field_id_string_short ON core.user_meta_values (meta_field_id, string_short);
CREATE INDEX ix_user_meta_values_user_id ON core.user_meta_values (user_id);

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

CREATE TRIGGER update_legacy_user_field_storage AFTER UPDATE ON public.meta_fields
    FOR EACH ROW WHEN (OLD.user_type_id IS NOT NULL AND NEW.user_type_id IS NOT NULL)
    EXECUTE FUNCTION core.update_legacy_user_field_storage();
REVOKE EXECUTE ON FUNCTION core.update_legacy_user_field_storage() FROM PUBLIC;
