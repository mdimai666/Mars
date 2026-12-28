CREATE FUNCTION cms.read_nav_menus(menu_ids uuid[], search_pattern text)
RETURNS TABLE (
    id uuid, created_at timestamptz, modified_at timestamptz, title varchar, slug varchar, disabled boolean,
    tags varchar[], menu_items jsonb, class varchar, style varchar, roles varchar[], roles_inverse boolean
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT menu.id, menu.created_at, menu.modified_at, menu.title, menu.slug, menu.disabled,
        menu.tags, menu.menu_items, menu.class, menu.style, menu.roles, menu.roles_inverse
    FROM cms.nav_menus AS menu
    WHERE (menu_ids IS NULL OR menu.id = ANY(menu_ids))
      AND (search_pattern IS NULL OR menu.slug ILIKE search_pattern OR menu.title ILIKE search_pattern)
$$;

CREATE FUNCTION cms.read_feedbacks(feedback_ids uuid[], read_filter boolean, search_pattern text, include_author boolean)
RETURNS TABLE (
    id uuid, created_at timestamptz, modified_at timestamptz, title text, feedback_type integer,
    content text, email varchar, phone varchar, filled_username varchar, is_read boolean, authorized_user_id uuid,
    author_email varchar, author_phone text, author_name text
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT feedback.id, feedback.created_at, feedback.modified_at, feedback.title, feedback.feedback_type,
        feedback.content, feedback.email, feedback.phone, feedback.filled_username, feedback.is_read,
        feedback.authorized_user_id, author.email, author.phone_number,
        CASE WHEN author.id IS NOT NULL THEN concat_ws(' ', author.last_name, author.first_name, author.middle_name) END
    FROM cms.feedbacks AS feedback
    LEFT JOIN core.users AS author ON include_author AND author.id = feedback.authorized_user_id
    WHERE (feedback_ids IS NULL OR feedback.id = ANY(feedback_ids))
      AND (read_filter IS NULL OR feedback.is_read = read_filter)
      AND (search_pattern IS NULL OR feedback.email ILIKE search_pattern OR feedback.title ILIKE search_pattern)
$$;

CREATE FUNCTION cms.count_feedbacks(read_filter boolean, created_since timestamptz) RETURNS integer
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.feedbacks AS feedback
    WHERE (read_filter IS NULL OR feedback.is_read = read_filter)
      AND (created_since IS NULL OR feedback.created_at >= created_since)
$$;
