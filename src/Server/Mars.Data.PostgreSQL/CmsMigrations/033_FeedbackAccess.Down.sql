DROP FUNCTION cms.create_feedback(jsonb, uuid, text, integer, text, text, text, text);
DROP FUNCTION cms.update_feedback_type(jsonb, uuid, integer);
DROP FUNCTION cms.mark_feedback_read(jsonb, uuid);
DROP FUNCTION cms.delete_feedbacks(jsonb, uuid[]);
DROP FUNCTION cms.read_feedbacks(jsonb, uuid[], boolean, text, boolean);
DROP FUNCTION cms.count_feedbacks(jsonb, boolean, timestamptz);
DROP FUNCTION cms.require_admin(jsonb);
DROP FUNCTION cms.context_is_admin(jsonb);
DROP FUNCTION cms.context_user_id(jsonb);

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
