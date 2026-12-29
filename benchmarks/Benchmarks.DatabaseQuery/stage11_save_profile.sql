-- Run as the administrator of a disposable, seeded stage 11 database.
-- Profile an update inside a rolled-back transaction; HTTP measures commit.
\set ON_ERROR_STOP on
SELECT post.id AS post_id, post.version AS version,
    jsonb_build_object('user_id', post.user_id, 'roles', ARRAY['Admin']) AS actor,
    post.title, post.slug, post.tags,
    coalesce(post.content, '') AS content, coalesce(post.excerpt, '') AS excerpt,
    coalesce(post.lang_code, '') AS lang_code
FROM cms.posts AS post
JOIN cms.post_types AS definition ON definition.id = post.post_type_id
WHERE definition.type_name = 'product' AND post.slug = 'item-000000' \gset

SELECT jsonb_agg(to_jsonb(value)) AS meta
FROM cms.read_post_meta_values(ARRAY[:'post_id'::uuid], NULL, false) AS value \gset
SELECT to_regprocedure('cms.post_exists(jsonb,uuid)') IS NOT NULL AS optimized \gset

LOAD 'auto_explain';
SET client_min_messages = log;
SET auto_explain.log_analyze = on;
SET auto_explain.log_buffers = on;
SET auto_explain.log_timing = off;
SET auto_explain.log_nested_statements = on;
SET auto_explain.log_min_duration = 0;

\if :optimized
    EXPLAIN (ANALYZE, BUFFERS) SELECT cms.post_exists(:'actor'::jsonb, :'post_id'::uuid);
\else
    EXPLAIN (ANALYZE, BUFFERS)
    SELECT cms.read_post(:'actor'::jsonb, post_id => :'post_id'::uuid, include_detail => false) IS NOT NULL;
\endif

BEGIN;
EXPLAIN (ANALYZE, BUFFERS)
SELECT cms.update_post(:'actor'::jsonb, :'post_id'::uuid, :version::bigint, 'product',
    :'title', :'slug', :'tags'::text[], NULL, :'content', :'excerpt', :'lang_code', '{}', :'meta'::jsonb);
ROLLBACK;
