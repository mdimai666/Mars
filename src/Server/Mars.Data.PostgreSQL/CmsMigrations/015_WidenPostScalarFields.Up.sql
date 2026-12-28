ALTER FUNCTION cms.apply_scalar_field_storage(uuid, uuid, text, boolean)
    RENAME TO apply_scalar_field_storage_before_widening;

CREATE FUNCTION cms.apply_scalar_field_storage(
    type_id uuid, meta_field_id uuid, sql_type text, preserve_values boolean
) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    storage_table name;
    storage_column name;
    old_sql_type text;
    old_eav_column name;
    new_eav_column name;
    new_field_type integer;
    field_key text;
    failed_constraint text;
BEGIN
    IF preserve_values AND sql_type IS NOT NULL THEN
        SELECT storage.table_name, catalog.column_name, format_type(attribute.atttypid, attribute.atttypmod)
        INTO storage_table, storage_column, old_sql_type
        FROM cms.post_type_storage AS storage
        JOIN cms.post_type_field_storage AS catalog USING (post_type_id)
        JOIN pg_namespace AS namespace ON namespace.nspname = 'cms'
        JOIN pg_class AS physical ON physical.relnamespace = namespace.oid AND physical.relname = storage.table_name
        JOIN pg_attribute AS attribute ON attribute.attrelid = physical.oid AND attribute.attname = catalog.column_name
        WHERE storage.post_type_id = type_id AND catalog.field_id = meta_field_id
        FOR UPDATE OF storage;

        old_eav_column := CASE old_sql_type
            WHEN 'integer' THEN 'int'
            WHEN 'bigint' THEN 'long'
            WHEN 'character varying(256)' THEN 'string_short'
        END;
        new_eav_column := CASE
            WHEN old_sql_type = 'integer' AND sql_type = 'bigint' THEN 'long'
            WHEN old_sql_type IN ('integer', 'bigint') AND sql_type = 'numeric' THEN 'decimal'
            WHEN old_sql_type = 'character varying(256)' AND sql_type = 'text' THEN 'string_text'
        END;

        IF new_eav_column IS NOT NULL THEN
            SELECT field.type INTO STRICT new_field_type FROM public.meta_fields AS field WHERE field.id = meta_field_id;
            EXECUTE format('ALTER TABLE cms.%I ALTER COLUMN %I TYPE %s USING %I::%s',
                storage_table, storage_column, sql_type, storage_column, sql_type);
            EXECUTE format(
                'UPDATE cms.post_meta_values SET %I = %I, %I = NULL, type = $2, modified_at = statement_timestamp()
                 WHERE meta_field_id = $1 AND %I IS NOT NULL',
                new_eav_column, old_eav_column, old_eav_column, old_eav_column
            ) USING meta_field_id, new_field_type;
            UPDATE cms.post_type_storage SET applied_version = applied_version + 1 WHERE post_type_id = type_id;
            RETURN;
        END IF;
    END IF;

    BEGIN
        PERFORM cms.apply_scalar_field_storage_before_widening(type_id, meta_field_id, sql_type, preserve_values);
    EXCEPTION WHEN check_violation THEN
        GET STACKED DIAGNOSTICS failed_constraint = CONSTRAINT_NAME;
        IF failed_constraint IS DISTINCT FROM ('empty_' || replace(meta_field_id::text, '-', '')) THEN RAISE; END IF;
        SELECT key INTO field_key FROM public.meta_fields WHERE id = meta_field_id;
        RAISE EXCEPTION 'Нельзя изменить хранение заполненного поля "%" без преобразования значений.', field_key
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_field_conversion', COLUMN = field_key;
    END;
END;
$$;

REVOKE EXECUTE ON FUNCTION cms.apply_scalar_field_storage(uuid, uuid, text, boolean) FROM PUBLIC;
