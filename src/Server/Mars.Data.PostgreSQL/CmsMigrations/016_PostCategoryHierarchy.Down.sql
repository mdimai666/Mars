DROP TRIGGER refresh_post_category_descendants ON cms.post_categories;
DROP TRIGGER set_post_category_path ON cms.post_categories;
DROP TRIGGER lock_post_category_hierarchy ON cms.post_categories;
DROP FUNCTION cms.refresh_post_category_descendants();
DROP FUNCTION cms.set_post_category_path();
DROP FUNCTION cms.lock_post_category_hierarchy();
