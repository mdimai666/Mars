-- Run as the administrator of a disposable, seeded stage 11 database.
\set ON_ERROR_STOP on
LOAD 'auto_explain';
SET client_min_messages = log;
SET auto_explain.log_analyze = on;
SET auto_explain.log_buffers = on;
SET auto_explain.log_timing = off;
SET auto_explain.log_nested_statements = on;
SET auto_explain.log_min_duration = 0;

SELECT post.id AS post_id,
    jsonb_build_object('user_id', post.user_id, 'roles', ARRAY['Admin']) AS actor
FROM cms.posts AS post
JOIN cms.post_types AS definition ON definition.id = post.post_type_id
WHERE definition.type_name = 'product' AND post.slug = 'item-000000' \gset

EXPLAIN (ANALYZE, BUFFERS)
SELECT cms.read_post(:'actor'::jsonb, :'post_id'::uuid);
