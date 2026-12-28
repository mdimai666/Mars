DROP TRIGGER sync_post_scalar_values_to_lists ON cms.post_meta_values;
DROP TRIGGER sync_post_type_scalar_lists ON public.meta_fields;
DROP TRIGGER sync_post_scalar_lists_after_type_change ON cms.posts;

DROP FUNCTION cms.sync_post_scalar_lists_from_eav();
DROP FUNCTION cms.sync_post_scalar_list_item(uuid, uuid, uuid);
DROP FUNCTION cms.rebuild_post_scalar_lists_after_field_change();
DROP FUNCTION cms.rebuild_post_scalar_lists_after_type_change();
DROP VIEW cms.post_scalar_list_source;
DROP TABLE cms.post_scalar_list_values;
