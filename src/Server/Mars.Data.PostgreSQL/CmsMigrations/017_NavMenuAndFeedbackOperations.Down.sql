DROP FUNCTION cms.save_nav_menu(uuid, boolean, text, text, boolean, text[], jsonb, text, text, text[], boolean);
DROP FUNCTION cms.delete_nav_menus(uuid[]);
DROP FUNCTION cms.read_active_nav_menus(uuid[]);
DROP FUNCTION cms.create_feedback(uuid, text, integer, text, text, text, text, uuid);
DROP FUNCTION cms.update_feedback_type(uuid, integer);
DROP FUNCTION cms.mark_feedback_read(uuid);
DROP FUNCTION cms.delete_feedbacks(uuid[]);
