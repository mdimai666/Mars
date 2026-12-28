LOCK TABLE cms.posts, public.meta_fields, cms.post_meta_values,
    cms.post_scalar_list_values, cms.post_choice_values IN SHARE ROW EXCLUSIVE MODE;

-- The scalar store also supplies the authored values used to rebuild per-type columns.
-- Existing list payloads and choice IDs take precedence over their former copies.
INSERT INTO cms.post_scalar_list_values (
    value_id, post_id, field_id, "index", "bool", "int", "long", "float", "decimal", date_time, string_short, string_text
)
SELECT value.id, value.post_id, value.meta_field_id, value."index",
    CASE WHEN field.type = 3 THEN value."bool" END,
    CASE WHEN field.type = 9 THEN value."int" END,
    CASE WHEN field.type = 11 THEN value."long" END,
    CASE WHEN field.type = 13 THEN value."float" END,
    CASE WHEN field.type = 15 THEN value."decimal" END,
    CASE WHEN field.type = 16 THEN value.date_time END,
    CASE WHEN field.type = 18 THEN value.string_short END,
    CASE WHEN field.type = 28 THEN value.string_text END
FROM cms.post_meta_values AS value
JOIN public.meta_fields AS field ON field.id = value.meta_field_id
WHERE cms.scalar_eav_column(field.type) IS NOT NULL
ON CONFLICT (value_id) DO NOTHING;

INSERT INTO cms.post_choice_values (value_id, post_id, field_id, "index", variant_id, variants_ids)
SELECT value.id, value.post_id, value.meta_field_id, value."index",
    CASE WHEN field.type = 30 THEN value.variant_id END,
    CASE WHEN field.type = 31 THEN value.variants_ids ELSE ARRAY[]::uuid[] END
FROM cms.post_meta_values AS value
JOIN public.meta_fields AS field ON field.id = value.meta_field_id
WHERE field.type IN (30, 31)
ON CONFLICT (value_id) DO NOTHING;

-- Preserve the authoritative primary scalars if their per-type columns changed independently.
WITH primary_entries AS MATERIALIZED (
    SELECT DISTINCT ON (value.post_id, value.meta_field_id)
        value.id, value.post_id, value.meta_field_id, catalog.post_type_id
    FROM cms.post_meta_values AS value
    JOIN cms.post_type_field_storage AS catalog ON catalog.field_id = value.meta_field_id
    JOIN cms.posts AS post ON post.id = value.post_id AND post.post_type_id = catalog.post_type_id
    ORDER BY value.post_id, value.meta_field_id, value."index", value.id
), requested AS (
    SELECT post_type_id, array_agg(DISTINCT meta_field_id) AS fields, array_agg(DISTINCT post_id) AS posts
    FROM primary_entries
    GROUP BY post_type_id
), current_scalars AS MATERIALIZED (
    SELECT value.*
    FROM requested
    CROSS JOIN LATERAL cms.read_post_scalar_values(requested.post_type_id, requested.fields, requested.posts) AS value
)
UPDATE cms.post_scalar_list_values AS stored
SET "bool" = current."bool", "int" = current."int", "long" = current."long", "float" = current."float",
    "decimal" = current."decimal", date_time = current.date_time,
    string_short = current.string_short, string_text = current.string_text
FROM primary_entries AS entry
LEFT JOIN current_scalars AS current ON current.post_id = entry.post_id AND current.field_id = entry.meta_field_id
WHERE stored.value_id = entry.id;

DROP TRIGGER sync_post_scalar_values ON cms.post_meta_values;
DROP TRIGGER refresh_required_values_after_eav_write ON cms.post_meta_values;
DROP TRIGGER sync_post_scalar_values_to_lists ON cms.post_meta_values;
DROP TRIGGER sync_post_values_to_choices ON cms.post_meta_values;
DROP TRIGGER sync_post_type_scalar_lists ON public.meta_fields;
DROP TRIGGER sync_post_type_choices ON public.meta_fields;
DROP TRIGGER sync_post_scalar_lists_after_type_change ON cms.posts;
DROP TRIGGER sync_post_choices_after_type_change ON cms.posts;
DROP VIEW cms.post_scalar_list_source;
DROP VIEW cms.post_choice_source;

ALTER TABLE cms.post_meta_values RENAME TO post_field_entries;
ALTER TABLE cms.post_field_entries
    DROP COLUMN "bool", DROP COLUMN "int", DROP COLUMN "long", DROP COLUMN "float",
    DROP COLUMN "decimal", DROP COLUMN date_time, DROP COLUMN string_short, DROP COLUMN string_text,
    DROP COLUMN variant_id, DROP COLUMN variants_ids;

CREATE INDEX ix_post_field_entries_field_post ON cms.post_field_entries(meta_field_id, post_id, "index", id);

ALTER TABLE cms.post_scalar_list_values ADD CONSTRAINT fk_post_scalar_entry
    FOREIGN KEY (value_id) REFERENCES cms.post_field_entries(id) ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE cms.post_choice_values ADD CONSTRAINT fk_post_choice_entry
    FOREIGN KEY (value_id) REFERENCES cms.post_field_entries(id) ON DELETE CASCADE ON UPDATE CASCADE;
ALTER TABLE cms.post_reference_values ADD CONSTRAINT fk_post_reference_entry
    FOREIGN KEY (value_id) REFERENCES cms.post_field_entries(id) ON DELETE CASCADE ON UPDATE CASCADE;

-- EF and existing CLR selectors use this row shape. The payload lives in the typed stores.
CREATE VIEW cms.post_meta_values AS
SELECT entry.id, entry.post_id, entry.meta_field_id, entry.created_at, entry.modified_at, entry.type, entry."index",
    scalar."bool", scalar."int", scalar."long", scalar."float", scalar."decimal", scalar.date_time,
    coalesce(scalar.string_short, selected_variant.key)::varchar(256) AS string_short,
    scalar.string_text, choice.variant_id, coalesce(choice.variants_ids, ARRAY[]::uuid[]) AS variants_ids, entry.model_id
FROM cms.post_field_entries AS entry
LEFT JOIN cms.post_scalar_list_values AS scalar ON scalar.value_id = entry.id
LEFT JOIN cms.post_choice_values AS choice ON choice.value_id = entry.id
LEFT JOIN public.meta_fields AS field ON field.id = entry.meta_field_id AND choice.variant_id IS NOT NULL
LEFT JOIN LATERAL (
    SELECT variant->>'Key' AS key
    FROM jsonb_array_elements(field.variants) AS variant
    WHERE (variant->>'Id')::uuid = choice.variant_id
    LIMIT 1
) AS selected_variant ON choice.variant_id IS NOT NULL;

CREATE OR REPLACE FUNCTION cms.write_post_field_value(
    value cms.post_field_value, insert_only boolean, allow_field_change boolean
) RETURNS boolean
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    field_id uuid;
    field_type integer;
BEGIN
    INSERT INTO cms.post_field_entries AS stored (
        id, post_id, meta_field_id, created_at, modified_at, type, "index", model_id
    ) VALUES (
        value.id, value.post_id, value.meta_field_id, coalesce(value.created_at, statement_timestamp()),
        value.modified_at, value.type, value."index", value.model_id
    )
    ON CONFLICT (id) DO UPDATE SET
        meta_field_id = CASE WHEN allow_field_change THEN EXCLUDED.meta_field_id ELSE stored.meta_field_id END,
        type = EXCLUDED.type, "index" = EXCLUDED."index", modified_at = EXCLUDED.modified_at, model_id = EXCLUDED.model_id
    WHERE NOT insert_only AND stored.post_id = value.post_id
    RETURNING stored.meta_field_id INTO field_id;

    IF NOT FOUND THEN
        IF insert_only THEN
            RAISE unique_violation USING CONSTRAINT = 'pk_post_meta_values',
                MESSAGE = format('Post field value %s already exists', value.id);
        END IF;
        RETURN false;
    END IF;

    SELECT field.type INTO STRICT field_type FROM public.meta_fields AS field WHERE field.id = field_id FOR SHARE;
    -- An explicit type is needed while widening a scalar. Historical CLR writes can supply zero.
    IF value.type <> 0 AND field_id = value.meta_field_id THEN field_type := value.type; END IF;

    IF cms.scalar_eav_column(field_type) IS NOT NULL THEN
        INSERT INTO cms.post_scalar_list_values (
            value_id, post_id, field_id, "index", "bool", "int", "long", "float", "decimal",
            date_time, string_short, string_text
        ) VALUES (
            value.id, value.post_id, field_id, value."index",
            CASE WHEN field_type = 3 THEN value."bool" END,
            CASE WHEN field_type = 9 THEN value."int" END,
            CASE WHEN field_type = 11 THEN value."long" END,
            CASE WHEN field_type = 13 THEN value."float" END,
            CASE WHEN field_type = 15 THEN value."decimal" END,
            CASE WHEN field_type = 16 THEN value.date_time END,
            CASE WHEN field_type = 18 THEN value.string_short END,
            CASE WHEN field_type = 28 THEN value.string_text END
        ) ON CONFLICT (value_id) DO UPDATE SET
            post_id = EXCLUDED.post_id, field_id = EXCLUDED.field_id, "index" = EXCLUDED."index",
            "bool" = EXCLUDED."bool", "int" = EXCLUDED."int", "long" = EXCLUDED."long", "float" = EXCLUDED."float",
            "decimal" = EXCLUDED."decimal", date_time = EXCLUDED.date_time, string_short = EXCLUDED.string_short,
            string_text = EXCLUDED.string_text;
    ELSE
        DELETE FROM cms.post_scalar_list_values WHERE value_id = value.id;
    END IF;

    IF field_type IN (30, 31) THEN
        INSERT INTO cms.post_choice_values (value_id, post_id, field_id, "index", variant_id, variants_ids)
        VALUES (value.id, value.post_id, field_id, value."index",
                CASE WHEN field_type = 30 THEN value.variant_id END,
                CASE WHEN field_type = 31 THEN value.variants_ids ELSE ARRAY[]::uuid[] END)
        ON CONFLICT (value_id) DO UPDATE SET
            post_id = EXCLUDED.post_id, field_id = EXCLUDED.field_id, "index" = EXCLUDED."index",
            variant_id = EXCLUDED.variant_id, variants_ids = EXCLUDED.variants_ids;
    ELSE
        DELETE FROM cms.post_choice_values WHERE value_id = value.id;
    END IF;
    RETURN true;
END;
$$;

CREATE FUNCTION cms.sync_post_scalar_extension_after_write() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF TG_OP = 'DELETE' OR (TG_OP = 'UPDATE'
        AND (OLD.post_id, OLD.field_id) IS DISTINCT FROM (NEW.post_id, NEW.field_id)) THEN
        PERFORM cms.sync_post_scalar_value(OLD.post_id, OLD.field_id);
    END IF;
    IF TG_OP <> 'DELETE' THEN
        PERFORM cms.sync_post_scalar_value(NEW.post_id, NEW.field_id);
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER sync_post_scalar_extension
AFTER INSERT OR UPDATE OR DELETE ON cms.post_scalar_list_values
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_scalar_extension_after_write();

CREATE CONSTRAINT TRIGGER refresh_required_values_after_entry_write
AFTER INSERT OR UPDATE OR DELETE ON cms.post_field_entries
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
EXECUTE FUNCTION cms.refresh_required_post_values_after_write();

CREATE FUNCTION cms.write_post_field_value_view() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    value cms.post_field_value;
    replace_entry boolean := false;
BEGIN
    IF TG_OP = 'DELETE' THEN
        DELETE FROM cms.post_field_entries WHERE id = OLD.id;
        RETURN OLD;
    END IF;
    IF TG_OP = 'UPDATE' AND (OLD.id, OLD.post_id) IS DISTINCT FROM (NEW.id, NEW.post_id) THEN
        DELETE FROM cms.post_field_entries WHERE id = OLD.id;
        replace_entry := true;
    END IF;

    NEW.created_at := coalesce(NEW.created_at, statement_timestamp());
    value := NEW;
    PERFORM cms.write_post_field_value(value, TG_OP = 'INSERT' OR replace_entry, true);
    RETURN NEW;
END;
$$;

CREATE TRIGGER write_post_field_value
INSTEAD OF INSERT OR UPDATE OR DELETE ON cms.post_meta_values
FOR EACH ROW EXECUTE FUNCTION cms.write_post_field_value_view();
