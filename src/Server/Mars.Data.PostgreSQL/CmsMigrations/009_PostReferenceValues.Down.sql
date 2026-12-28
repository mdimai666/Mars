DROP TRIGGER remove_old_post_reference ON cms.post_meta_values;
DROP TRIGGER sync_post_references_from_eav ON cms.post_meta_values;
DROP TRIGGER sync_post_type_references ON public.meta_fields;
DROP TRIGGER sync_post_references_after_source_type_change ON cms.posts;

DROP FUNCTION cms.sync_post_references_from_eav();
DROP FUNCTION cms.remove_old_post_reference();
DROP FUNCTION cms.sync_post_reference(uuid, boolean);
DROP FUNCTION cms.rebuild_post_references_after_field_change();
DROP FUNCTION cms.rebuild_post_references_after_source_type_change();
DROP VIEW cms.post_reference_source;
DROP TABLE cms.post_reference_values;
