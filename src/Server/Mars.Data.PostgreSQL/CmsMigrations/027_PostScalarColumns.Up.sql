DROP TRIGGER sync_post_scalar_extension ON cms.post_scalar_list_values;
DROP TRIGGER refresh_required_values_after_entry_write ON cms.post_field_entries;
DROP TRIGGER refresh_required_values_after_post_write ON cms.posts;
DROP TRIGGER sync_post_type_field_values ON cms.meta_fields;
DROP TRIGGER clear_scalar_values_before_post_type_change ON cms.posts;
DROP TRIGGER copy_scalar_values_after_post_type_change ON cms.posts;

DELETE FROM cms.post_field_entries AS entry USING cms.meta_fields AS field
WHERE field.id = entry.meta_field_id AND cms.optional_scalar_field_sql_type(field.type, true, field.is_multiple) IS NOT NULL;

CREATE OR REPLACE FUNCTION cms.sync_post_scalar_field_storage_required() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    type_id uuid := CASE WHEN TG_OP = 'DELETE' THEN OLD.post_type_id ELSE NEW.post_type_id END;
    target_field_id uuid := CASE WHEN TG_OP = 'DELETE' THEN OLD.id ELSE NEW.id END;
    storage_table name;
    storage_column name;
    old_type text;
    new_type text;
    old_required boolean;
    new_required boolean;
    has_values boolean;
    default_key text;
    default_value text;
    default_measure numeric;
BEGIN
    IF TG_OP = 'UPDATE' AND (OLD.type, OLD.is_multiple, OLD.is_nullable, OLD.disabled)
         IS NOT DISTINCT FROM (NEW.type, NEW.is_multiple, NEW.is_nullable, NEW.disabled) THEN
        RETURN NULL;
    END IF;
    IF TG_OP <> 'DELETE' THEN
        new_type := cms.optional_scalar_field_sql_type(NEW.type, true, NEW.is_multiple);
        new_required := new_type IS NOT NULL AND NOT NEW.is_nullable AND NOT NEW.disabled;
    END IF;

    SELECT storage.table_name, catalog.column_name, catalog.is_required
    INTO storage_table, storage_column, old_required
    FROM cms.post_type_storage AS storage
    LEFT JOIN cms.post_type_field_storage AS catalog ON catalog.field_id = target_field_id
    WHERE storage.post_type_id = type_id
    FOR UPDATE OF storage;
    IF NOT FOUND OR (storage_column IS NULL AND new_type IS NULL) THEN RETURN NULL; END IF;

    IF storage_column IS NOT NULL THEN
        old_type := cms.optional_scalar_field_sql_type(OLD.type, true, OLD.is_multiple);
        IF new_type IS DISTINCT FROM old_type THEN
            IF (old_type = 'integer' AND new_type IN ('bigint', 'numeric'))
                OR (old_type = 'bigint' AND new_type = 'numeric')
                OR (old_type = 'character varying(256)' AND new_type = 'text') THEN
                EXECUTE format('ALTER TABLE cms.%I ALTER COLUMN %I TYPE %s USING %I::%s',
                    storage_table, storage_column, new_type, storage_column, new_type);
            ELSE
                IF TG_OP = 'UPDATE' THEN
                    EXECUTE format('SELECT EXISTS (SELECT FROM cms.%I WHERE %I IS NOT NULL)',
                        storage_table, storage_column) INTO has_values;
                    IF has_values THEN
                        RAISE EXCEPTION 'Нельзя преобразовать заполненное поле "%" в новый тип.', OLD.key
                            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_field_conversion', COLUMN = OLD.key;
                    END IF;
                END IF;
                EXECUTE format('ALTER TABLE cms.%I DROP COLUMN %I', storage_table, storage_column);
                DELETE FROM cms.post_type_field_storage AS catalog WHERE catalog.field_id = target_field_id;
                storage_column := NULL;
                old_required := false;
            END IF;
        END IF;
    END IF;

    IF new_type IS NOT NULL THEN
        IF storage_column IS NULL THEN
            storage_column := 'field_' || replace(target_field_id::text, '-', '');
            EXECUTE format('ALTER TABLE cms.%I ADD COLUMN %I %s', storage_table, storage_column, new_type);
            INSERT INTO cms.post_type_field_storage (field_id, post_type_id, column_name)
            VALUES (target_field_id, type_id, storage_column);
            old_required := false;
        END IF;

        IF new_required AND NOT old_required THEN
            EXECUTE format('SELECT EXISTS (SELECT FROM cms.%I WHERE %I IS NULL)',
                storage_table, storage_column) INTO has_values;
            IF has_values THEN
                default_key := CASE NEW.type
                    WHEN 3 THEN 'Bool' WHEN 9 THEN 'Int' WHEN 11 THEN 'Long' WHEN 13 THEN 'Float'
                    WHEN 15 THEN 'Decimal' WHEN 16 THEN 'DateTime' WHEN 18 THEN 'StringShort' WHEN 28 THEN 'StringText'
                END;
                default_value := NEW."default"->>default_key;
                IF default_value IS NOT NULL THEN
                    default_measure := CASE
                        WHEN NEW.type IN (9, 11, 13, 15) THEN default_value::numeric
                        WHEN NEW.type IN (18, 28) THEN length(default_value)
                    END;
                END IF;
                IF default_value IS NULL OR (NEW.type = 18 AND length(default_value) > 256)
                    OR NEW.options ? 'generator'
                    OR (jsonb_typeof(NEW.options->'validators') = 'array' AND NEW.options->'validators' <> '[]'::jsonb)
                    OR default_measure < NEW.min_value OR default_measure > NEW.max_value THEN
                    RAISE EXCEPTION 'Required field "%" needs values for existing posts or a usable default', NEW.key
                        USING ERRCODE = '23514', CONSTRAINT = 'cms_required_scalar_value', COLUMN = NEW.key;
                END IF;
                EXECUTE format('UPDATE cms.%I SET %I = $1::%s WHERE %I IS NULL',
                    storage_table, storage_column, new_type, storage_column) USING default_value;
            END IF;
            EXECUTE format('ALTER TABLE cms.%I ALTER COLUMN %I SET NOT NULL', storage_table, storage_column);
        ELSIF old_required AND NOT new_required THEN
            EXECUTE format('ALTER TABLE cms.%I ALTER COLUMN %I DROP NOT NULL', storage_table, storage_column);
        END IF;
        IF old_required <> new_required THEN
            UPDATE cms.post_type_field_storage AS catalog SET is_required = new_required
            WHERE catalog.field_id = target_field_id;
        END IF;
    END IF;
    IF old_type IS DISTINCT FROM new_type OR old_required IS DISTINCT FROM new_required THEN
        UPDATE cms.post_type_storage SET applied_version = applied_version + 1 WHERE post_type_id = type_id;
    END IF;
    RETURN NULL;
END;
$$;

-- Column changes validate existing singles. Check collection/reference payloads only for other fields.
CREATE OR REPLACE FUNCTION cms.validate_post_field_type_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF cms.optional_scalar_field_sql_type(OLD.type, true, OLD.is_multiple) IS NOT NULL THEN RETURN NEW; END IF;
    IF EXISTS (
        SELECT FROM cms.post_meta_values AS value WHERE value.meta_field_id = OLD.id
          AND CASE OLD.type
              WHEN 3 THEN value."bool" IS NOT NULL
              WHEN 9 THEN value."int" IS NOT NULL
              WHEN 11 THEN value."long" IS NOT NULL
              WHEN 13 THEN value."float" IS NOT NULL
              WHEN 15 THEN value."decimal" IS NOT NULL
              WHEN 16 THEN value.date_time IS NOT NULL
              WHEN 18 THEN value.string_short IS NOT NULL
              WHEN 28 THEN value.string_text IS NOT NULL
              WHEN 30 THEN value.variant_id IS NOT NULL
              WHEN 31 THEN cardinality(value.variants_ids) > 0
              WHEN 100 THEN value.model_id IS NOT NULL
              WHEN 101 THEN value.model_id IS NOT NULL
              WHEN 102 THEN value.model_id IS NOT NULL
              ELSE false
          END
    ) THEN
        RAISE EXCEPTION 'Нельзя преобразовать заполненное поле "%" в новый тип.', OLD.key
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_field_conversion', COLUMN = OLD.key;
    END IF;
    IF cms.optional_scalar_field_sql_type(NEW.type, true, NEW.is_multiple) IS NOT NULL THEN
        DELETE FROM cms.post_field_entries WHERE meta_field_id = OLD.id;
    ELSE
        UPDATE cms.post_field_entries SET type = NEW.type WHERE meta_field_id = OLD.id;
    END IF;
    RETURN NEW;
END;
$$;

DROP TRIGGER validate_post_field_type_change ON cms.meta_fields;
CREATE TRIGGER validate_post_field_type_change
BEFORE UPDATE OF type, is_multiple ON cms.meta_fields
FOR EACH ROW WHEN ((OLD.type, OLD.is_multiple) IS DISTINCT FROM (NEW.type, NEW.is_multiple))
EXECUTE FUNCTION cms.validate_post_field_type_change();

CREATE FUNCTION cms.clear_post_extension_before_type_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    storage_table name;
BEGIN
    SELECT table_name INTO STRICT storage_table FROM cms.post_type_storage WHERE post_type_id = OLD.post_type_id;
    EXECUTE format('DELETE FROM cms.%I WHERE post_id = $1', storage_table) USING OLD.id;
    RETURN NEW;
END;
$$;

CREATE TRIGGER clear_post_extension_before_type_change
BEFORE UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.clear_post_extension_before_type_change();

DROP FUNCTION cms.sync_post_scalar_extension_after_write();
DROP FUNCTION cms.refresh_required_post_values_after_write();
DROP FUNCTION cms.refresh_required_post_values(uuid);
DROP FUNCTION cms.sync_post_type_scalar_field_values();
DROP FUNCTION cms.backfill_post_scalar_field(uuid);
DROP FUNCTION cms.backfill_optional_post_scalar_field(uuid);
DROP FUNCTION cms.sync_post_scalar_value(uuid, uuid);
DROP FUNCTION cms.sync_optional_post_scalar_value(uuid, uuid);
DROP FUNCTION cms.sync_post_scalar_values_from_eav();
DROP FUNCTION cms.move_post_scalar_values();
DROP FUNCTION cms.try_activate_required_post_scalar(uuid, boolean);
DROP FUNCTION cms.sync_post_type_field_storage();
DROP FUNCTION cms.apply_scalar_field_storage(uuid, uuid, text, boolean);
DROP FUNCTION cms.apply_scalar_field_storage_before_widening(uuid, uuid, text, boolean);
DROP FUNCTION cms.sync_post_decimal_values_from_eav();
DROP FUNCTION cms.sync_post_type_field_values();
DROP FUNCTION cms.move_post_decimal_values();
DROP FUNCTION cms.backfill_post_decimal_field(uuid);
DROP FUNCTION cms.sync_post_decimal_value(uuid, uuid);
DROP FUNCTION cms.sync_decimal_field_storage(uuid, uuid, boolean);
