CREATE FUNCTION cms.delete_posts(post_ids uuid[], expected_version xid DEFAULT NULL) RETURNS integer
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    deleted_count integer;
BEGIN
    DELETE FROM cms.posts AS post
    WHERE post.id = ANY(post_ids) AND (expected_version IS NULL OR post.xmin = expected_version);

    GET DIAGNOSTICS deleted_count = ROW_COUNT;
    IF expected_version IS NOT NULL AND deleted_count = 0 THEN
        RAISE EXCEPTION 'Версия поста изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_delete_post_version';
    END IF;
    RETURN deleted_count;
END;
$$;
