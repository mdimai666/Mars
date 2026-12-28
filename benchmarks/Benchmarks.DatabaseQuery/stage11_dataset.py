"""Build and check equivalent product rows in the EF/EAV and PostgreSQL-first stores."""

import json
from uuid import NAMESPACE_URL, uuid5


def identifier(name):
    return str(uuid5(NAMESPACE_URL, f"mars-stage4/{name}"))


def storage(sql):
    if sql("SELECT to_regclass('cms.post_type_storage')") == "":
        return "public", None

    # The names come from the catalog created for this benchmark's product type.
    names = sql("""
        SELECT format('%I.%I|%I|%I', 'cms', storage.table_name, price.column_name, sku.column_name)
        FROM cms.post_type_storage AS storage
        JOIN cms.post_types AS type ON type.id = storage.post_type_id
        JOIN cms.post_type_field_storage AS price ON price.post_type_id = type.id
        JOIN cms.meta_fields AS price_field ON price_field.id = price.field_id AND price_field.key = 'price'
        JOIN cms.post_type_field_storage AS sku ON sku.post_type_id = type.id
        JOIN cms.meta_fields AS sku_field ON sku_field.id = sku.field_id AND sku_field.key = 'sku'
        WHERE type.type_name = 'product'
    """)
    return "cms", names.split("|")


def seed_products(sql, count):
    schema, physical = storage(sql)
    if physical:
        table, price, sku = physical
        values = f"""
            INSERT INTO {table} (post_id, {price}, {sku})
            SELECT id, price, slug FROM benchmark_products;

            INSERT INTO cms.post_reference_values (value_id, post_id, field_id, index, target_post_id, target_type_id)
            SELECT gen_random_uuid(), product.id, '{identifier("manufacturer")}', 0, maker.id, maker.post_type_id
            FROM benchmark_products AS product JOIN cms.posts AS maker ON maker.slug = product.maker
            WHERE maker.post_type_id = (SELECT id FROM cms.post_types WHERE type_name = 'manufacturer');
        """
    else:
        values = f"""
            INSERT INTO public.post_meta_values (id, post_id, meta_field_id, index, type, created_at, decimal)
            SELECT gen_random_uuid(), id, '{identifier("price")}', 0, 15, now(), price FROM benchmark_products;

            INSERT INTO public.post_meta_values (id, post_id, meta_field_id, index, type, created_at, string_short)
            SELECT gen_random_uuid(), id, '{identifier("sku")}', 0, 18, now(), slug FROM benchmark_products;

            INSERT INTO public.post_meta_values (id, post_id, meta_field_id, index, type, created_at, model_id)
            SELECT gen_random_uuid(), product.id, '{identifier("manufacturer")}', 0, 100, now(), maker.id
            FROM benchmark_products AS product JOIN public.posts AS maker ON maker.slug = product.maker
            WHERE maker.post_type_id = (SELECT id FROM public.post_types WHERE type_name = 'manufacturer');
        """
    loaded = int(sql(f"""
        SELECT count(*) FROM {schema}.posts AS post
        JOIN {schema}.post_types AS type ON type.id = post.post_type_id
        WHERE type.type_name = 'product'
    """))
    if not 1 <= loaded <= count:
        raise RuntimeError(f"Expected a seeded product model with 1 to {count} products, found {loaded}")
    # Collection validation takes one transaction-level lock per reference.
    for start in range(loaded, count, 10_000):
        stop = min(start + 10_000, count) - 1
        sql(f"""
            BEGIN;
            CREATE TEMP TABLE benchmark_products ON COMMIT DROP AS
            SELECT md5('mars-stage11/product/' || n)::uuid AS id, 'item-' || lpad(n::text, 6, '0') AS slug,
                   100 + (n * 37) % 900 AS price, 'maker-' || n % 10 AS maker
            FROM generate_series({start}, {stop}) AS source(n);

            INSERT INTO {schema}.posts (id, post_type_id, user_id, title, slug, tags, lang_code)
            SELECT product.id, sample.post_type_id, sample.user_id, product.slug, product.slug, sample.tags, sample.lang_code
            FROM benchmark_products AS product
            CROSS JOIN {schema}.posts AS sample
            WHERE sample.id = '{identifier("item-000000")}';

            {values}
            COMMIT;
        """)


def verify_dataset(sql, count, target_price):
    schema, physical = storage(sql)
    if physical:
        table, price, sku = physical
        joins = f"""
            LEFT JOIN {table} AS scalar ON scalar.post_id = post.id
            LEFT JOIN cms.post_reference_values AS maker ON maker.post_id = post.id
                AND maker.field_id = '{identifier("manufacturer")}' AND maker.index = 0
        """
        value_columns = f"scalar.{price} AS price, scalar.{sku} AS sku, maker.target_post_id AS maker_id"
    else:
        joins = f"""
            LEFT JOIN public.post_meta_values AS price ON price.post_id = post.id
                AND price.meta_field_id = '{identifier("price")}' AND price.index = 0
            LEFT JOIN public.post_meta_values AS sku ON sku.post_id = post.id
                AND sku.meta_field_id = '{identifier("sku")}' AND sku.index = 0
            LEFT JOIN public.post_meta_values AS maker ON maker.post_id = post.id
                AND maker.meta_field_id = '{identifier("manufacturer")}' AND maker.index = 0
        """
        value_columns = "price.decimal AS price, sku.string_short AS sku, maker.model_id AS maker_id"

    makers = ", ".join(f"'{identifier(f'maker-{index}')}'::uuid" for index in range(10))
    result = json.loads(sql(f"""
        WITH actual AS (
            SELECT post.id, post.slug, post.title, {value_columns}
            FROM {schema}.posts AS post
            JOIN {schema}.post_types AS type ON type.id = post.post_type_id
            {joins}
            WHERE type.type_name = 'product' AND post.deleted_at IS NULL
        ), expected AS (
            SELECT 'item-' || lpad(n::text, 6, '0') AS slug,
                   CASE WHEN n = 0 THEN {target_price} ELSE 100 + (n * 37) % 900 END AS price,
                   (ARRAY[{makers}])[n % 10 + 1] AS maker_id
            FROM generate_series(0, {count - 1}) AS source(n)
        )
        SELECT json_build_object(
            'rows', count(actual.id),
            'mismatches', count(*) FILTER (WHERE actual.id IS NULL OR expected.slug IS NULL
                OR actual.title IS DISTINCT FROM expected.slug OR actual.sku IS DISTINCT FROM expected.slug
                OR actual.price IS DISTINCT FROM expected.price OR actual.maker_id IS DISTINCT FROM expected.maker_id),
            'digest', md5(string_agg(
                concat_ws('|', actual.id, actual.slug, actual.title, trim_scale(actual.price::numeric),
                          actual.sku, actual.maker_id), E'\\n' ORDER BY actual.slug, actual.id))
        )
        FROM actual FULL JOIN expected USING (slug)
    """))
    if result["rows"] != count or result["mismatches"] != 0:
        raise RuntimeError(f"Unexpected persisted dataset: {result}")
    return result
