LOCK TABLE cms.posts, public.meta_fields, cms.post_field_entries,
    cms.post_scalar_list_values, cms.post_choice_values IN SHARE ROW EXCLUSIVE MODE;

CREATE TEMP TABLE post_field_values_for_downgrade ON COMMIT DROP AS
SELECT * FROM cms.post_meta_values;

WITH primary_entries AS MATERIALIZED (
    SELECT DISTINCT ON (entry.post_id, entry.meta_field_id)
        entry.id, entry.post_id, entry.meta_field_id, catalog.post_type_id
    FROM cms.post_field_entries AS entry
    JOIN cms.post_type_field_storage AS catalog ON catalog.field_id = entry.meta_field_id
    JOIN cms.posts AS post ON post.id = entry.post_id AND post.post_type_id = catalog.post_type_id
    ORDER BY entry.post_id, entry.meta_field_id, entry."index", entry.id
), requested AS (
    SELECT post_type_id, array_agg(DISTINCT meta_field_id) AS fields, array_agg(DISTINCT post_id) AS posts
    FROM primary_entries
    GROUP BY post_type_id
), current_scalars AS MATERIALIZED (
    SELECT value.*
    FROM requested
    CROSS JOIN LATERAL cms.read_post_scalar_values(requested.post_type_id, requested.fields, requested.posts) AS value
)
UPDATE pg_temp.post_field_values_for_downgrade AS stored
SET "bool" = current."bool", "int" = current."int", "long" = current."long", "float" = current."float",
    "decimal" = current."decimal", date_time = current.date_time,
    string_short = current.string_short, string_text = current.string_text
FROM primary_entries AS entry
LEFT JOIN current_scalars AS current ON current.post_id = entry.post_id AND current.field_id = entry.meta_field_id
WHERE stored.id = entry.id;

DROP TRIGGER sync_post_scalar_extension ON cms.post_scalar_list_values;
DROP TRIGGER refresh_required_values_after_entry_write ON cms.post_field_entries;
DROP VIEW cms.post_meta_values;
DROP FUNCTION cms.write_post_field_value_view();
DROP FUNCTION cms.sync_post_scalar_extension_after_write();

ALTER TABLE cms.post_scalar_list_values DROP CONSTRAINT fk_post_scalar_entry;
ALTER TABLE cms.post_choice_values DROP CONSTRAINT fk_post_choice_entry;
ALTER TABLE cms.post_reference_values DROP CONSTRAINT fk_post_reference_entry;
DROP INDEX cms.ix_post_field_entries_field_post;

ALTER TABLE cms.post_field_entries RENAME TO post_meta_values;
ALTER TABLE cms.post_meta_values
    ADD COLUMN "bool" boolean, ADD COLUMN "int" integer, ADD COLUMN "long" bigint,
    ADD COLUMN "float" double precision, ADD COLUMN "decimal" numeric,
    ADD COLUMN date_time timestamp without time zone, ADD COLUMN string_short varchar(256), ADD COLUMN string_text text,
    ADD COLUMN variant_id uuid, ADD COLUMN variants_ids uuid[];

UPDATE cms.post_meta_values AS stored
SET "bool" = value."bool", "int" = value."int", "long" = value."long", "float" = value."float",
    "decimal" = value."decimal", date_time = value.date_time, string_short = value.string_short,
    string_text = value.string_text, variant_id = value.variant_id, variants_ids = value.variants_ids
FROM pg_temp.post_field_values_for_downgrade AS value
WHERE value.id = stored.id;

ALTER TABLE cms.post_meta_values ALTER COLUMN variants_ids SET NOT NULL;
CREATE INDEX ix_post_meta_values_meta_field_id_string_short ON cms.post_meta_values(meta_field_id, string_short);

DELETE FROM cms.post_scalar_list_values AS value
USING public.meta_fields AS field, cms.posts AS post
WHERE field.id = value.field_id AND post.id = value.post_id
  AND (field.post_type_id IS DISTINCT FROM post.post_type_id OR NOT field.is_multiple);

DELETE FROM cms.post_choice_values AS value
USING public.meta_fields AS field, cms.posts AS post
WHERE field.id = value.field_id AND post.id = value.post_id
  AND field.post_type_id IS DISTINCT FROM post.post_type_id;

CREATE VIEW cms.post_scalar_list_source AS
SELECT value.id AS value_id, value.post_id, value.meta_field_id AS field_id, value."index",
    CASE WHEN field.type = 3 THEN value."bool" END AS "bool",
    CASE WHEN field.type = 9 THEN value."int" END AS "int",
    CASE WHEN field.type = 11 THEN value."long" END AS "long",
    CASE WHEN field.type = 13 THEN value."float" END AS "float",
    CASE WHEN field.type = 15 THEN value."decimal" END AS "decimal",
    CASE WHEN field.type = 16 THEN value.date_time END AS date_time,
    CASE WHEN field.type = 18 THEN value.string_short END AS string_short,
    CASE WHEN field.type = 28 THEN value.string_text END AS string_text
FROM cms.post_meta_values AS value
JOIN public.meta_fields AS field ON field.id = value.meta_field_id
JOIN cms.posts AS post ON post.id = value.post_id AND post.post_type_id = field.post_type_id
WHERE field.is_multiple AND cms.scalar_eav_column(field.type) IS NOT NULL;

CREATE VIEW cms.post_choice_source AS
SELECT value.id AS value_id, value.post_id, value.meta_field_id AS field_id, value."index",
    CASE WHEN field.type = 30 THEN value.variant_id END AS variant_id,
    CASE WHEN field.type = 31 THEN value.variants_ids ELSE ARRAY[]::uuid[] END AS variants_ids
FROM cms.post_meta_values AS value
JOIN public.meta_fields AS field ON field.id = value.meta_field_id
JOIN cms.posts AS post ON post.id = value.post_id AND post.post_type_id = field.post_type_id
WHERE field.type IN (30, 31);

CREATE TRIGGER sync_post_scalar_values
AFTER INSERT OR DELETE OR UPDATE OF post_id, meta_field_id, "index", "bool", "int", "long", "float", "decimal", date_time,
    string_short, string_text ON cms.post_meta_values
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_scalar_values_from_eav();

CREATE TRIGGER sync_post_scalar_values_to_lists
AFTER INSERT OR DELETE OR UPDATE OF id, post_id, meta_field_id, "index", "bool", "int", "long", "float",
    "decimal", date_time, string_short, string_text ON cms.post_meta_values
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_scalar_lists_from_eav();

CREATE TRIGGER sync_post_type_scalar_lists
AFTER UPDATE OF post_type_id, type, is_multiple ON public.meta_fields
FOR EACH ROW WHEN (
    (OLD.is_multiple OR NEW.is_multiple)
    AND (OLD.post_type_id, OLD.type, OLD.is_multiple) IS DISTINCT FROM (NEW.post_type_id, NEW.type, NEW.is_multiple)
)
EXECUTE FUNCTION cms.rebuild_post_scalar_lists_after_field_change();

CREATE TRIGGER sync_post_scalar_lists_after_type_change
AFTER UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.rebuild_post_scalar_lists_after_type_change();

CREATE TRIGGER sync_post_values_to_choices
AFTER INSERT OR DELETE OR UPDATE OF id, post_id, meta_field_id, "index", variant_id, variants_ids ON cms.post_meta_values
FOR EACH ROW EXECUTE FUNCTION cms.sync_post_choices_from_eav();

CREATE TRIGGER sync_post_type_choices
AFTER UPDATE OF post_type_id, type ON public.meta_fields
FOR EACH ROW WHEN (
    (OLD.type IN (30, 31) OR NEW.type IN (30, 31))
    AND (OLD.post_type_id, OLD.type) IS DISTINCT FROM (NEW.post_type_id, NEW.type)
)
EXECUTE FUNCTION cms.rebuild_post_choices_after_field_change();

CREATE TRIGGER sync_post_choices_after_type_change
AFTER UPDATE OF post_type_id ON cms.posts
FOR EACH ROW WHEN (OLD.post_type_id IS DISTINCT FROM NEW.post_type_id)
EXECUTE FUNCTION cms.rebuild_post_choices_after_type_change();

CREATE CONSTRAINT TRIGGER refresh_required_values_after_eav_write
AFTER INSERT OR DELETE OR UPDATE OF post_id, meta_field_id, "index", "bool", "int", "long", "float", "decimal",
    date_time, string_short, string_text ON cms.post_meta_values
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
EXECUTE FUNCTION cms.refresh_required_post_values_after_write();
