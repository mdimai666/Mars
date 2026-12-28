-- Run as the administrator of a disposable, seeded stage 11 database.
\set ON_ERROR_STOP on
\if :{?min_duration}
\else
    \set min_duration 2ms
\endif

LOAD 'auto_explain';
SET client_min_messages = log;
SET auto_explain.log_analyze = on;
SET auto_explain.log_buffers = on;
SET auto_explain.log_timing = off;
SET auto_explain.log_nested_statements = on;
SET auto_explain.log_min_duration = :'min_duration';

WITH input AS (
    SELECT jsonb_build_object('user_id', product.user_id, 'roles', ARRAY['Admin']) AS actor,
        jsonb_build_object(
            'type', 'product', 'take', 20, 'skip', 0, 'sort', 'Title',
            'include_category', true, 'include_total_count', true, 'include_detail', false,
            'meta_fields', ARRAY['price', 'sku', 'manufacturer'],
            'filters', jsonb_build_array(
                jsonb_build_object('key', 'price', 'op', 'gte', 'value', '200'),
                jsonb_build_object('key', 'price', 'op', 'lte', 'value', '500'),
                jsonb_build_object('key', 'manufacturer', 'op', 'in', 'values', ARRAY[maker.id])
            )
        ) AS query
    FROM cms.posts AS product
    JOIN cms.post_types AS product_type ON product_type.id = product.post_type_id
    CROSS JOIN cms.posts AS maker
    JOIN cms.post_types AS maker_type ON maker_type.id = maker.post_type_id
    WHERE product_type.type_name = 'product' AND product.slug = 'item-000000'
      AND maker_type.type_name = 'manufacturer' AND maker.slug = 'maker-0'
)
SELECT actor, query FROM input \gset

SELECT result->'total' AS total, jsonb_array_length(result->'items') AS page_size
FROM (SELECT cms.read_post_grid(:'actor'::jsonb, :'query'::jsonb) AS result OFFSET 0) AS grid;
