CREATE FUNCTION cms.write_post_field_value(
    value cms.post_field_value, insert_only boolean, allow_field_change boolean
) RETURNS boolean
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    INSERT INTO cms.post_meta_values AS stored (
        id, post_id, meta_field_id, created_at, modified_at, type, "index",
        "bool", "int", "long", "float", "decimal", date_time, string_short, string_text,
        variant_id, variants_ids, model_id
    ) VALUES (
        value.id, value.post_id, value.meta_field_id, coalesce(value.created_at, statement_timestamp()), value.modified_at,
        value.type, value."index", value."bool", value."int", value."long", value."float", value."decimal",
        value.date_time, value.string_short, value.string_text, value.variant_id, value.variants_ids, value.model_id
    )
    ON CONFLICT (id) DO UPDATE SET
        meta_field_id = CASE WHEN allow_field_change THEN EXCLUDED.meta_field_id ELSE stored.meta_field_id END,
        type = EXCLUDED.type, "index" = EXCLUDED."index", modified_at = EXCLUDED.modified_at,
        "bool" = EXCLUDED."bool", "int" = EXCLUDED."int", "long" = EXCLUDED."long", "float" = EXCLUDED."float",
        "decimal" = EXCLUDED."decimal", date_time = EXCLUDED.date_time, string_short = EXCLUDED.string_short,
        string_text = EXCLUDED.string_text, variant_id = EXCLUDED.variant_id, variants_ids = EXCLUDED.variants_ids,
        model_id = EXCLUDED.model_id
    WHERE NOT insert_only AND stored.post_id = value.post_id;

    IF insert_only AND NOT FOUND THEN
        RAISE unique_violation USING CONSTRAINT = 'pk_post_meta_values',
            MESSAGE = format('Post field value %s already exists', value.id);
    END IF;
    RETURN FOUND;
END;
$$;
