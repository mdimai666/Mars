CREATE FUNCTION cms.validate_post_field_type_change() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF OLD.post_type_id IS DISTINCT FROM NEW.post_type_id OR OLD.post_type_id IS NULL THEN RETURN NEW; END IF;

    IF NOT OLD.is_multiple AND NOT NEW.is_multiple AND (NEW.is_nullable OR NOT NEW.disabled)
        AND ((OLD.type = 9 AND NEW.type IN (11, 15)) OR (OLD.type = 11 AND NEW.type = 15)
             OR (OLD.type = 18 AND NEW.type = 28))
        AND EXISTS (SELECT 1 FROM cms.post_type_field_storage WHERE field_id = OLD.id) THEN
        -- The scalar DDL trigger widens the column and copies nonempty compatibility values.
        UPDATE cms.post_meta_values SET type = NEW.type
        WHERE meta_field_id = OLD.id AND CASE OLD.type
            WHEN 9 THEN "int" IS NULL WHEN 11 THEN "long" IS NULL WHEN 18 THEN string_short IS NULL END;
        RETURN NEW;
    END IF;

    IF EXISTS (
        SELECT 1 FROM cms.post_meta_values AS value WHERE value.meta_field_id = OLD.id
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

    UPDATE cms.post_meta_values SET type = NEW.type
    WHERE meta_field_id = OLD.id;
    RETURN NEW;
END;
$$;

REVOKE EXECUTE ON FUNCTION cms.validate_post_field_type_change() FROM PUBLIC;

CREATE TRIGGER validate_post_field_type_change
BEFORE UPDATE OF type ON public.meta_fields
FOR EACH ROW WHEN (OLD.type IS DISTINCT FROM NEW.type)
EXECUTE FUNCTION cms.validate_post_field_type_change();
