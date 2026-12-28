DROP FUNCTION cms.create_feedback(uuid, text, integer, text, text, text, text, uuid);
DROP FUNCTION cms.update_feedback_type(uuid, integer);
DROP FUNCTION cms.mark_feedback_read(uuid);
DROP FUNCTION cms.delete_feedbacks(uuid[]);
DROP FUNCTION cms.read_feedbacks(uuid[], boolean, text, boolean);
DROP FUNCTION cms.count_feedbacks(boolean, timestamptz);

CREATE FUNCTION cms.context_user_id(actor jsonb) RETURNS uuid
LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT CASE WHEN jsonb_typeof(actor->'user_id') = 'string'
        AND (actor->>'user_id') ~ '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$'
        THEN (actor->>'user_id')::uuid END
$$;

CREATE FUNCTION cms.context_is_admin(actor jsonb) RETURNS boolean
LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT cms.context_user_id(actor) IS NOT NULL
        AND coalesce(jsonb_typeof(actor->'roles') = 'array' AND (actor->'roles') ? 'Admin', false)
$$;

CREATE FUNCTION cms.require_admin(actor jsonb) RETURNS void
LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    IF NOT cms.context_is_admin(actor) THEN
        RAISE EXCEPTION 'CMS administrator required' USING ERRCODE = '42501';
    END IF;
END;
$$;

CREATE FUNCTION cms.create_feedback(
    actor jsonb, feedback_id uuid, feedback_title text, kind integer, body text, contact_email text,
    contact_phone text, contact_name text
) RETURNS TABLE (
    id uuid, created_at timestamptz, title text, feedback_type integer, content text,
    email varchar, phone varchar, filled_username varchar, is_authorized_user boolean, is_read boolean
)
LANGUAGE sql SET search_path = pg_catalog, pg_temp
AS $$
    WITH created AS (
        INSERT INTO cms.feedbacks (id, title, feedback_type, content, email, phone, filled_username, authorized_user_id, is_read)
        VALUES (feedback_id, feedback_title, kind, body, contact_email, contact_phone, contact_name, cms.context_user_id(actor), false)
        RETURNING *
    )
    SELECT created.id, created.created_at, created.title, created.feedback_type, created.content,
        coalesce(created.email, author.email), coalesce(created.phone, author.phone_number)::varchar,
        coalesce(created.filled_username, concat_ws(' ', author.last_name, author.first_name, author.middle_name))::varchar,
        created.authorized_user_id IS NOT NULL, created.is_read
    FROM created LEFT JOIN core.users AS author ON author.id = created.authorized_user_id
$$;

CREATE FUNCTION cms.update_feedback_type(actor jsonb, feedback_id uuid, kind integer) RETURNS boolean
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM cms.require_admin(actor);
    UPDATE cms.feedbacks SET feedback_type = kind, modified_at = statement_timestamp() WHERE id = feedback_id;
    RETURN FOUND;
END;
$$;

CREATE FUNCTION cms.mark_feedback_read(actor jsonb, feedback_id uuid) RETURNS boolean
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    already_read boolean;
BEGIN
    PERFORM cms.require_admin(actor);
    SELECT is_read INTO already_read FROM cms.feedbacks WHERE id = feedback_id FOR UPDATE;
    IF NOT FOUND THEN RETURN NULL; END IF;
    IF already_read THEN RETURN false; END IF;
    UPDATE cms.feedbacks SET is_read = true, modified_at = statement_timestamp() WHERE id = feedback_id;
    RETURN true;
END;
$$;

CREATE FUNCTION cms.delete_feedbacks(actor jsonb, feedback_ids uuid[]) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    removed integer;
BEGIN
    PERFORM cms.require_admin(actor);
    DELETE FROM cms.feedbacks WHERE id = ANY(feedback_ids);
    GET DIAGNOSTICS removed = ROW_COUNT;
    RETURN removed;
END;
$$;

CREATE FUNCTION cms.read_feedbacks(actor jsonb, feedback_ids uuid[], read_filter boolean, search_pattern text, include_author boolean)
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
      AND cms.context_is_admin(actor)
      AND (read_filter IS NULL OR feedback.is_read = read_filter)
      AND (search_pattern IS NULL OR feedback.email ILIKE search_pattern OR feedback.title ILIKE search_pattern)
$$;

CREATE FUNCTION cms.count_feedbacks(actor jsonb, read_filter boolean, created_since timestamptz) RETURNS integer
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp
AS $$
    SELECT count(*)::integer FROM cms.feedbacks AS feedback
    WHERE cms.context_is_admin(actor)
      AND (read_filter IS NULL OR feedback.is_read = read_filter)
      AND (created_since IS NULL OR feedback.created_at >= created_since)
$$;
