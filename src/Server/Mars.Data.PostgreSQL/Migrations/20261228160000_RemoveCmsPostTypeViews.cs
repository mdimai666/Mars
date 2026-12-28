using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228160000_RemoveCmsPostTypeViews")]
public sealed class RemoveCmsPostTypeViews : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""
            DO $$
            DECLARE
                view_name text;
            BEGIN
                FOR view_name IN
                    SELECT view_table.relname
                    FROM pg_catalog.pg_class AS view_table
                    JOIN pg_catalog.pg_namespace AS view_schema ON view_schema.oid = view_table.relnamespace
                    WHERE view_table.relkind = 'v' AND view_schema.nspname = 'public'
                        AND starts_with(view_table.relname, 'mt_view_')
                        AND EXISTS (
                            SELECT 1 FROM pg_catalog.pg_rewrite AS view_rule
                            JOIN pg_catalog.pg_depend AS dependency ON dependency.objid = view_rule.oid
                            WHERE view_rule.ev_class = view_table.oid
                                AND dependency.classid = 'pg_catalog.pg_rewrite'::regclass
                                AND dependency.refclassid = 'pg_catalog.pg_class'::regclass
                                AND dependency.refobjid = 'cms.post_types'::regclass
                        )
                LOOP
                    EXECUTE format('DROP VIEW public.%I', view_name);
                END LOOP;
            END
            $$;
            """);

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Earlier versions generate these views on demand.
    }
}
