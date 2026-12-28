CREATE FUNCTION cms.save_nav_menu(
    menu_id uuid, creating boolean, menu_title text, menu_slug text, menu_disabled boolean, menu_tags text[],
    item_list jsonb, menu_class text, menu_style text, menu_roles text[], invert_roles boolean
) RETURNS uuid
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF creating THEN
        INSERT INTO cms.nav_menus (id, title, slug, disabled, tags, menu_items, class, style, roles, roles_inverse)
        VALUES (menu_id, menu_title, menu_slug, menu_disabled, menu_tags, item_list, menu_class, menu_style, menu_roles, invert_roles);
    ELSE
        UPDATE cms.nav_menus
        SET title = menu_title, slug = menu_slug, disabled = menu_disabled, tags = menu_tags, menu_items = item_list,
            class = menu_class, style = menu_style, roles = menu_roles, roles_inverse = invert_roles, modified_at = statement_timestamp()
        WHERE id = menu_id;
        IF NOT FOUND THEN RETURN NULL; END IF;
    END IF;
    RETURN menu_id;
END;
$$;

CREATE FUNCTION cms.delete_nav_menus(menu_ids uuid[]) RETURNS integer
LANGUAGE sql SET search_path = pg_catalog, pg_temp
AS $$
    WITH deleted AS (DELETE FROM cms.nav_menus WHERE id = ANY(menu_ids) RETURNING id)
    SELECT count(*)::integer FROM deleted
$$;

CREATE FUNCTION cms.read_active_nav_menus(menu_ids uuid[])
RETURNS TABLE (
    id uuid, created_at timestamptz, modified_at timestamptz, title varchar, slug varchar, disabled boolean,
    tags varchar[], menu_items jsonb, class varchar, style varchar, roles varchar[], roles_inverse boolean
)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT menu.id, menu.created_at, menu.modified_at, menu.title, menu.slug, menu.disabled, menu.tags,
        coalesce((
            SELECT jsonb_agg(entry.item ORDER BY entry.position)
            FROM jsonb_array_elements(menu.menu_items) WITH ORDINALITY AS entry(item, position)
            WHERE NOT coalesce((entry.item->>'Disabled')::boolean, false)
        ), '[]'::jsonb),
        menu.class, menu.style, menu.roles, menu.roles_inverse
    FROM cms.nav_menus AS menu WHERE NOT menu.disabled AND (menu_ids IS NULL OR menu.id = ANY(menu_ids))
$$;

CREATE FUNCTION cms.create_feedback(
    feedback_id uuid, feedback_title text, kind integer, body text, contact_email text,
    contact_phone text, contact_name text, author_id uuid
) RETURNS uuid
LANGUAGE sql SET search_path = pg_catalog, pg_temp
AS $$
    INSERT INTO cms.feedbacks (id, title, feedback_type, content, email, phone, filled_username, authorized_user_id, is_read)
    VALUES (feedback_id, feedback_title, kind, body, contact_email, contact_phone, contact_name, author_id, false)
    RETURNING id
$$;

CREATE FUNCTION cms.update_feedback_type(feedback_id uuid, kind integer) RETURNS boolean
LANGUAGE sql SET search_path = pg_catalog, pg_temp
AS $$
    WITH changed AS (
        UPDATE cms.feedbacks SET feedback_type = kind, modified_at = statement_timestamp()
        WHERE id = feedback_id RETURNING id
    )
    SELECT EXISTS (SELECT 1 FROM changed)
$$;

CREATE FUNCTION cms.mark_feedback_read(feedback_id uuid) RETURNS boolean
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    already_read boolean;
BEGIN
    SELECT is_read INTO already_read FROM cms.feedbacks WHERE id = feedback_id FOR UPDATE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    IF already_read THEN RETURN false; END IF;
    UPDATE cms.feedbacks SET is_read = true, modified_at = statement_timestamp() WHERE id = feedback_id;
    RETURN true;
END;
$$;

CREATE FUNCTION cms.delete_feedbacks(feedback_ids uuid[]) RETURNS integer
LANGUAGE sql SET search_path = pg_catalog, pg_temp
AS $$
    WITH deleted AS (DELETE FROM cms.feedbacks WHERE id = ANY(feedback_ids) RETURNING id)
    SELECT count(*)::integer FROM deleted
$$;
