-- The migration runs as the object owner. The migrator can assume that role,
-- and the application login receives only this explicit CMS operation grant.
REVOKE ALL ON SCHEMA cms FROM PUBLIC;
REVOKE ALL ON ALL TABLES IN SCHEMA cms FROM PUBLIC;
REVOKE ALL ON ALL SEQUENCES IN SCHEMA cms FROM PUBLIC;
REVOKE ALL ON ALL ROUTINES IN SCHEMA cms FROM PUBLIC;
ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

-- Core shares these two tables with category metadata. Ordinary table privileges
-- cover user metadata only; owner-executed CMS operations handle category rows.
ALTER TABLE public.meta_fields ENABLE ROW LEVEL SECURITY;
CREATE POLICY user_meta_fields ON public.meta_fields
    USING (user_type_id IS NOT NULL) WITH CHECK (user_type_id IS NOT NULL);

ALTER TABLE public.meta_sequences ENABLE ROW LEVEL SECURITY;
CREATE POLICY user_meta_sequences ON public.meta_sequences
    USING (EXISTS (SELECT FROM public.meta_fields AS field
        WHERE field.id = meta_field_id AND field.user_type_id IS NOT NULL))
    WITH CHECK (EXISTS (SELECT FROM public.meta_fields AS field
        WHERE field.id = meta_field_id AND field.user_type_id IS NOT NULL));

CREATE FUNCTION cms.runtime_operation_signatures()
RETURNS SETOF regprocedure LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT operation.oid::regprocedure
    FROM pg_proc AS operation
    WHERE operation.pronamespace = 'cms'::regnamespace AND operation.proargtypes[0] = 'jsonb'::regtype
      AND operation.proname IN (
        'create_post', 'update_post', 'delete_posts', 'upsert_generated_post_meta_values',
        'read_post', 'read_post_form', 'list_posts', 'read_post_grid', 'post_slug_occupied',
        'count_posts', 'count_posts_by_type', 'count_post_categories', 'count_post_type_fields', 'count_post_values',
        'save_post_type_definition', 'delete_post_type_definitions', 'update_post_type_presentation',
        'read_post_types', 'read_post_type_definitions',
        'save_post_category', 'delete_post_categories', 'rebuild_post_category_paths', 'read_post_categories',
        'save_post_category_type', 'delete_post_category_types', 'read_post_category_types',
        'read_post_category_detail', 'read_post_category_type_fields',
        'post_or_category_value_occupied', 'read_post_back_references', 'read_posts_for_query', 'query_content',
        'save_nav_menu', 'delete_nav_menus', 'read_nav_menus', 'read_active_nav_menus',
        'create_feedback', 'update_feedback_type', 'mark_feedback_read', 'delete_feedbacks', 'read_feedbacks', 'count_feedbacks',
        'write_meta_sequence'
      )
      AND (operation.proname <> 'read_posts_for_query' OR operation.pronargs = 4)
$$;

DO $$
DECLARE
    operation regprocedure;
BEGIN
    FOR operation IN SELECT cms.runtime_operation_signatures() LOOP
        EXECUTE format('ALTER FUNCTION %s SECURITY DEFINER SET search_path = pg_catalog, pg_temp', operation);
    END LOOP;
END;
$$;

CREATE PROCEDURE cms.grant_runtime_access(runtime_role name)
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    owner_role name;
    operation regprocedure;
BEGIN
    SELECT pg_get_userbyid(nspowner) INTO owner_role FROM pg_namespace WHERE oid = 'cms'::regnamespace;
    IF current_user <> owner_role OR pg_has_role(runtime_role, owner_role, 'MEMBER') OR EXISTS (
        SELECT FROM pg_roles AS role
        WHERE role.rolname = runtime_role
          AND (role.rolsuper OR role.rolcreaterole OR role.rolcreatedb OR role.rolreplication OR role.rolbypassrls)
    ) THEN
        RAISE EXCEPTION 'CMS privileges must be granted by the schema owner to a separate runtime role'
            USING ERRCODE = '42501';
    END IF;

    EXECUTE format('REVOKE ALL ON SCHEMA cms FROM %I', runtime_role);
    EXECUTE format('REVOKE ALL ON ALL TABLES IN SCHEMA cms FROM %I', runtime_role);
    EXECUTE format('REVOKE ALL ON ALL SEQUENCES IN SCHEMA cms FROM %I', runtime_role);
    EXECUTE format('REVOKE ALL ON ALL ROUTINES IN SCHEMA cms FROM %I', runtime_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES IN SCHEMA cms REVOKE ALL ON TABLES FROM %I', runtime_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES IN SCHEMA cms REVOKE ALL ON SEQUENCES FROM %I', runtime_role);
    EXECUTE format('ALTER DEFAULT PRIVILEGES IN SCHEMA cms REVOKE ALL ON FUNCTIONS FROM %I', runtime_role);
    EXECUTE format('GRANT USAGE ON SCHEMA cms TO %I', runtime_role);

    FOR operation IN SELECT cms.runtime_operation_signatures() LOOP
        EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO %I', operation, runtime_role);
    END LOOP;

    IF has_schema_privilege(runtime_role, 'cms', 'CREATE') OR EXISTS (
        SELECT FROM pg_class AS relation
        WHERE relation.relnamespace = 'cms'::regnamespace
          AND CASE
              WHEN relation.relkind = 'S' THEN has_sequence_privilege(runtime_role, relation.oid, 'USAGE,SELECT,UPDATE')
              WHEN relation.relkind IN ('r', 'p', 'v', 'm', 'f') THEN
                  has_table_privilege(runtime_role, relation.oid, 'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                  OR has_any_column_privilege(runtime_role, relation.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
              ELSE false
          END
    ) OR EXISTS (
        SELECT FROM pg_proc AS routine
        WHERE routine.pronamespace = 'cms'::regnamespace
          AND routine.oid NOT IN (SELECT cms.runtime_operation_signatures()::oid)
          AND has_function_privilege(runtime_role, routine.oid, 'EXECUTE')
    ) THEN
        RAISE EXCEPTION 'CMS runtime role still inherits schema, storage, or internal routine privileges'
            USING ERRCODE = '42501';
    END IF;
END;
$$;
