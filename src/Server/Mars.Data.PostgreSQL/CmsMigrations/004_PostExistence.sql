-- Existence checks share card visibility without building a card or metadata.
CREATE FUNCTION cms.post_exists(actor jsonb, post_id uuid) RETURNS boolean
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT EXISTS (
        SELECT FROM cms.post_read_candidates AS post
        WHERE post.id = post_id
          AND cms.can_read_post(post.is_active, post.is_public,
              (SELECT cms.context_is_admin(actor)), false)
    )
$$;

REVOKE ALL ON FUNCTION cms.post_exists(jsonb, uuid) FROM PUBLIC;

CREATE OR REPLACE FUNCTION cms.runtime_operation_signatures() RETURNS SETOF regprocedure
    LANGUAGE sql STABLE
    SET search_path TO 'pg_catalog', 'pg_temp'
    AS $$
    SELECT operation.oid::regprocedure
    FROM pg_proc AS operation
    WHERE operation.pronamespace = 'cms'::regnamespace AND operation.proargtypes[0] = 'jsonb'::regtype
      AND operation.proname IN (
        'create_post', 'update_post', 'delete_posts', 'regenerate_post_meta_values',
        'post_exists', 'read_post', 'read_post_form', 'list_posts', 'read_post_grid', 'post_slug_occupied',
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

-- Existing installations may migrate without passing the runtime role again.
-- Give the new operation to exactly the roles already allowed to read cards.
DO $migration$
DECLARE
    runtime_role name;
BEGIN
    FOR runtime_role IN
        SELECT role.rolname
        FROM pg_proc AS operation
        CROSS JOIN LATERAL aclexplode(coalesce(operation.proacl, acldefault('f', operation.proowner))) AS permission
        JOIN pg_roles AS role ON role.oid = permission.grantee
        WHERE operation.oid = 'cms.read_post(jsonb,uuid,text,text,boolean,boolean)'::regprocedure
          AND permission.privilege_type = 'EXECUTE' AND permission.grantee <> operation.proowner
    LOOP
        EXECUTE format('GRANT EXECUTE ON FUNCTION cms.post_exists(jsonb, uuid) TO %I', runtime_role);
    END LOOP;
END;
$migration$;
