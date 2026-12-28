DROP TRIGGER sync_post_media_value ON cms.post_meta_values;
DROP TRIGGER sync_post_media_after_field_change ON public.meta_fields;
DROP TRIGGER sync_post_media_after_source_type_change ON cms.posts;

DROP FUNCTION cms.sync_post_media_value();
DROP FUNCTION cms.rebuild_post_media_after_field_change();
DROP FUNCTION cms.rebuild_post_media_after_source_type_change();
DROP VIEW cms.post_media_source;
DROP TABLE cms.post_media_values;
