DROP TRIGGER sync_post_values_to_choices ON cms.post_meta_values;
DROP TRIGGER sync_post_type_choices ON public.meta_fields;
DROP TRIGGER sync_post_choices_after_type_change ON cms.posts;

DROP FUNCTION cms.sync_post_choices_from_eav();
DROP FUNCTION cms.sync_post_choice_value(uuid, uuid, uuid);
DROP FUNCTION cms.rebuild_post_choices_after_field_change();
DROP FUNCTION cms.rebuild_post_choices_after_type_change();
DROP VIEW cms.post_choice_source;
DROP TABLE cms.post_choice_values;
