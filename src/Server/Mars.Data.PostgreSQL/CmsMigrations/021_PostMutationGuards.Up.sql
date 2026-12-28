CREATE FUNCTION cms.lock_writable_post_type(requested_type text) RETURNS text
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM post_type.id FROM cms.post_types AS post_type
    WHERE post_type.type_name = requested_type AND NOT post_type.disabled
    FOR SHARE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Тип поста "%" отключён или отсутствует.', requested_type
            USING ERRCODE = '23514', CONSTRAINT = 'cms_writable_post_type';
    END IF;
    RETURN requested_type;
END;
$$;

CREATE FUNCTION cms.lock_post_type_edit(requested_id uuid, expected_version xid) RETURNS boolean
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    current_version xid;
BEGIN
    SELECT post_type.xmin INTO current_version
    FROM cms.post_types AS post_type WHERE post_type.id = requested_id
    FOR NO KEY UPDATE;

    IF NOT FOUND THEN RETURN false; END IF;
    IF expected_version IS NOT NULL AND current_version <> expected_version THEN
        RAISE EXCEPTION 'Версия схемы типа изменилась.'
            USING ERRCODE = '23514', CONSTRAINT = 'cms_post_type_edit_version';
    END IF;
    RETURN true;
END;
$$;
