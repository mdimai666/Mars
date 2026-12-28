CREATE FUNCTION cms.lock_post_category_hierarchy() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    PERFORM pg_advisory_xact_lock(hashtext('cms.post_categories.hierarchy'));
    RETURN NULL;
END;
$$;

CREATE FUNCTION cms.set_post_category_path() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    parent cms.post_categories;
BEGIN
    IF NEW.parent_id IS NULL THEN
        NEW.path_ids := ARRAY[NEW.id];
        NEW.slug_path := '/' || NEW.slug;
    ELSE
        SELECT * INTO parent FROM cms.post_categories AS category WHERE category.id = NEW.parent_id;
        IF NOT FOUND OR NEW.id = NEW.parent_id OR NEW.id = ANY(parent.path_ids) THEN
            RAISE EXCEPTION 'Недопустимая родительская категория.'
                USING ERRCODE = '23514', CONSTRAINT = 'cms_post_category_parent';
        END IF;
        NEW.path_ids := parent.path_ids || NEW.id;
        NEW.slug_path := parent.slug_path || '/' || NEW.slug;
    END IF;
    NEW.path := '/' || array_to_string(NEW.path_ids, '/');
    NEW.root_id := NEW.path_ids[1];
    NEW.levels_count := cardinality(NEW.path_ids);
    RETURN NEW;
END;
$$;

CREATE FUNCTION cms.refresh_post_category_descendants() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    WITH RECURSIVE descendants(id, path_ids, slug_path) AS (
        SELECT NEW.id, NEW.path_ids, NEW.slug_path::text
        UNION ALL
        SELECT child.id, parent.path_ids || child.id, parent.slug_path || '/' || child.slug
        FROM descendants AS parent
        JOIN cms.post_categories AS child ON child.parent_id = parent.id
        WHERE child.id <> ALL(parent.path_ids)
    )
    UPDATE cms.post_categories AS child
    SET path_ids = tree.path_ids, slug_path = tree.slug_path, root_id = tree.path_ids[1],
        path = '/' || array_to_string(tree.path_ids, '/'), levels_count = cardinality(tree.path_ids)
    FROM descendants AS tree WHERE child.id = tree.id AND child.id <> NEW.id;

    RETURN NULL;
END;
$$;

CREATE TRIGGER lock_post_category_hierarchy
BEFORE INSERT OR UPDATE OF parent_id, slug OR DELETE ON cms.post_categories
FOR EACH STATEMENT EXECUTE FUNCTION cms.lock_post_category_hierarchy();

CREATE TRIGGER set_post_category_path
BEFORE INSERT OR UPDATE OF parent_id, slug ON cms.post_categories
FOR EACH ROW EXECUTE FUNCTION cms.set_post_category_path();

CREATE TRIGGER refresh_post_category_descendants
AFTER UPDATE OF parent_id, slug ON cms.post_categories
FOR EACH ROW WHEN ((OLD.parent_id, OLD.slug) IS DISTINCT FROM (NEW.parent_id, NEW.slug))
EXECUTE FUNCTION cms.refresh_post_category_descendants();
