-- Run once as the trusted application login on a newly seeded site.
DO $example$
DECLARE
    actor jsonb;
    price_id uuid := gen_random_uuid();
BEGIN
    SELECT jsonb_build_object('user_id', membership.user_id, 'roles', jsonb_build_array(role.name))
    INTO STRICT actor
    FROM core.user_roles AS membership
    JOIN core.roles AS role ON role.id = membership.role_id
    WHERE role.name = 'Admin' AND role.is_active
    ORDER BY membership.user_id LIMIT 1;

    PERFORM cms.save_post_type_definition(actor, gen_random_uuid(), NULL,
        jsonb_build_object(
            'type_name', 'product', 'title', 'Product', 'tags', '[]'::jsonb,
            'disabled', false, 'visibility', 0, 'enabled_features', '[]'::jsonb,
            'statuses', '[]'::jsonb, 'fields', jsonb_build_array(jsonb_build_object(
                'id', price_id, 'key', 'price', 'title', 'Price', 'type', 15,
                'description', '', 'order', 0, 'tags', '[]'::jsonb, 'variants', '[]'::jsonb,
                'hidden', false, 'disabled', false, 'is_nullable', true, 'is_multiple', false
            ))
        ), true);

    PERFORM cms.create_post(actor, gen_random_uuid(), 'product', 'Tea', 'tea',
        '{}', '', '', '', '', '{}',
        jsonb_build_array(jsonb_build_object('meta_field_id', price_id, 'type', 15, 'decimal', 12.50)));
END
$example$;

SELECT cms.read_post(NULL, NULL, 'product', 'tea');
