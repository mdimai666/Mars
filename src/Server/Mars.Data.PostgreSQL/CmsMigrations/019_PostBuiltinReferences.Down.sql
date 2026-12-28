DROP FUNCTION cms.read_post_meta_values(uuid[], uuid[], boolean);
ALTER FUNCTION cms.read_post_meta_values_before_builtin(uuid[], uuid[], boolean) RENAME TO read_post_meta_values;

DROP TRIGGER sync_post_builtin_reference ON cms.post_meta_values;
DROP TRIGGER sync_post_builtin_references_after_field_change ON public.meta_fields;
DROP TRIGGER sync_post_builtin_references_after_type_change ON cms.posts;
DROP FUNCTION cms.sync_post_builtin_reference();
DROP FUNCTION cms.rebuild_post_builtin_references();
DROP VIEW cms.post_builtin_reference_source;
DROP TABLE cms.post_builtin_reference_values;
