using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228210000_AddCmsPostReadOperations")]
public sealed class AddCmsPostReadOperations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("030_PostReads.Up"));

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""
            DROP FUNCTION cms.count_posts_by_type(uuid);
            DROP FUNCTION cms.post_slug_occupied(text, text, uuid);
            DROP FUNCTION cms.read_post_grid(jsonb);
            DROP FUNCTION cms.list_posts(jsonb);
            DROP FUNCTION cms.read_post_filter_matches(cms.meta_fields, text, text, text[]);
            DROP FUNCTION cms.read_post_form(uuid);
            DROP FUNCTION cms.read_post(uuid, text, text, boolean, boolean);
            DROP FUNCTION cms.read_post_rows(uuid[], boolean, boolean, text[], boolean);
            DROP FUNCTION cms.post_is_visible(cms.posts, cms.post_types, boolean);
            """);
}
