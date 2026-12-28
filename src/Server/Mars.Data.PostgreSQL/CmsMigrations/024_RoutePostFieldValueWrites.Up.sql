CREATE TYPE cms.post_field_value AS (
    id uuid, post_id uuid, meta_field_id uuid, created_at timestamptz, modified_at timestamptz,
    type integer, "index" integer, "bool" boolean, "int" integer, "long" bigint, "float" double precision,
    "decimal" numeric, date_time timestamp without time zone, string_short varchar(256), string_text text,
    variant_id uuid, variants_ids uuid[], model_id uuid
);

CREATE VIEW cms.post_field_entry_index AS
SELECT id, post_id, meta_field_id, "index" FROM cms.post_meta_values;
