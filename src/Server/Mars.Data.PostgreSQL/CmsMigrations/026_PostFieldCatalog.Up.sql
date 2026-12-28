ALTER TABLE public.meta_fields SET SCHEMA cms;
ALTER TABLE public.meta_sequences SET SCHEMA cms;

CREATE TABLE public.meta_fields (
    LIKE cms.meta_fields INCLUDING DEFAULTS INCLUDING COMMENTS INCLUDING CONSTRAINTS,
    CONSTRAINT pk_meta_fields PRIMARY KEY (id)
);
CREATE UNIQUE INDEX ix_meta_fields_user_type_id_key ON public.meta_fields(user_type_id, key);
CREATE UNIQUE INDEX ix_meta_fields_post_category_type_id_key ON public.meta_fields(post_category_type_id, key);

CREATE TABLE public.meta_sequences (
    LIKE cms.meta_sequences INCLUDING DEFAULTS INCLUDING COMMENTS INCLUDING CONSTRAINTS,
    CONSTRAINT pk_meta_sequences PRIMARY KEY (id)
);
CREATE UNIQUE INDEX ix_meta_sequences_meta_field_id_scope_key ON public.meta_sequences(meta_field_id, scope_key);

INSERT INTO public.meta_fields SELECT * FROM cms.meta_fields WHERE post_type_id IS NULL;
INSERT INTO public.meta_sequences
SELECT sequence.* FROM cms.meta_sequences AS sequence
JOIN public.meta_fields AS field ON field.id = sequence.meta_field_id;

ALTER TABLE core.user_meta_values DROP CONSTRAINT fk_user_meta_values_meta_fields_meta_field_id;
ALTER TABLE cms.post_category_meta_values DROP CONSTRAINT fk_post_category_meta_values_meta_fields_meta_field_id;
ALTER TABLE core.user_meta_values ADD CONSTRAINT fk_user_meta_values_meta_fields_meta_field_id
    FOREIGN KEY (meta_field_id) REFERENCES public.meta_fields(id) ON DELETE CASCADE;
ALTER TABLE cms.post_category_meta_values ADD CONSTRAINT fk_post_category_meta_values_meta_fields_meta_field_id
    FOREIGN KEY (meta_field_id) REFERENCES public.meta_fields(id) ON DELETE CASCADE;

ALTER TABLE public.meta_fields
    DROP COLUMN post_type_id,
    ADD CONSTRAINT fk_meta_fields_user_types_user_type_id
        FOREIGN KEY (user_type_id) REFERENCES core.user_types(id) ON DELETE CASCADE,
    ADD CONSTRAINT fk_meta_fields_post_category_types_post_category_type_id
        FOREIGN KEY (post_category_type_id) REFERENCES cms.post_category_types(id) ON DELETE CASCADE,
    ADD CONSTRAINT ck_meta_fields_owner CHECK (num_nonnulls(user_type_id, post_category_type_id) = 1);
ALTER TABLE public.meta_sequences ADD CONSTRAINT fk_meta_sequences_meta_fields_meta_field_id
    FOREIGN KEY (meta_field_id) REFERENCES public.meta_fields(id) ON DELETE CASCADE;

ALTER TABLE cms.meta_fields DISABLE TRIGGER USER;
DELETE FROM cms.meta_fields WHERE post_type_id IS NULL;
ALTER TABLE cms.meta_fields ENABLE TRIGGER USER;
ALTER TABLE cms.meta_fields
    DROP COLUMN user_type_id,
    DROP COLUMN post_category_type_id,
    ALTER COLUMN post_type_id SET NOT NULL;

-- Stored views track the table by OID. Function bodies also contain textual references.
DO $$
DECLARE
    definition record;
BEGIN
    FOR definition IN
        SELECT pg_get_functiondef(operation.oid) AS sql
        FROM pg_proc AS operation
        JOIN pg_namespace AS ns ON ns.oid = operation.pronamespace
        WHERE ns.nspname = 'cms' AND operation.prosrc LIKE '%public.meta_fields%'
          AND operation.proname <> 'save_post_category'
    LOOP
        EXECUTE replace(definition.sql, 'public.meta_fields', 'cms.meta_fields');
    END LOOP;
END;
$$;

CREATE FUNCTION cms.write_meta_sequence(target_field uuid, target_scope text, requested_value bigint)
RETURNS bigint
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    stored_value bigint;
BEGIN
    IF EXISTS (SELECT FROM cms.meta_fields WHERE id = target_field) THEN
        INSERT INTO cms.meta_sequences AS sequence (id, meta_field_id, scope_key, last_value)
        VALUES (gen_random_uuid(), target_field, target_scope, coalesce(requested_value, 1))
        ON CONFLICT (meta_field_id, scope_key) DO UPDATE
        SET last_value = coalesce(requested_value, sequence.last_value + 1), modified_at = statement_timestamp()
        RETURNING last_value INTO stored_value;
    ELSE
        INSERT INTO public.meta_sequences AS sequence (id, meta_field_id, scope_key, last_value)
        VALUES (gen_random_uuid(), target_field, target_scope, coalesce(requested_value, 1))
        ON CONFLICT (meta_field_id, scope_key) DO UPDATE
        SET last_value = coalesce(requested_value, sequence.last_value + 1), modified_at = statement_timestamp()
        RETURNING last_value INTO stored_value;
    END IF;
    RETURN stored_value;
END;
$$;
