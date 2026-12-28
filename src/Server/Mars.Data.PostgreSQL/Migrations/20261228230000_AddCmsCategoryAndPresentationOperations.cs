using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228230000_AddCmsCategoryAndPresentationOperations")]
public sealed class AddCmsCategoryAndPresentationOperations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("032_CategoryAndPresentationOperations.Up"));

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""
            DROP FUNCTION cms.read_metadata_for_query(text);
            DROP FUNCTION cms.count_post_values();
            DROP FUNCTION cms.count_post_type_fields();
            DROP FUNCTION cms.count_post_categories(text);
            DROP FUNCTION cms.count_posts(text);
            DROP FUNCTION cms.post_or_category_value_occupied(boolean, uuid, integer, jsonb, uuid);
            DROP FUNCTION cms.read_post_back_references(uuid, uuid[]);
            DROP FUNCTION cms.read_posts_for_query(text, uuid[], boolean);
            DROP FUNCTION cms.delete_post_category_types(uuid[]);
            DROP FUNCTION cms.save_post_category_type(uuid, boolean, text, text, text[], jsonb);
            DROP FUNCTION cms.convert_category_meta_value(text, integer);
            DROP FUNCTION cms.read_post_category_type_fields(uuid);
            DROP FUNCTION cms.read_post_category_types(uuid[], text, text);
            DROP FUNCTION cms.rebuild_post_category_paths(uuid, uuid);
            DROP FUNCTION cms.read_post_category_detail(uuid);
            DROP FUNCTION cms.read_post_categories(uuid[], text, text, text, text);
            DROP FUNCTION cms.update_post_type_presentation(uuid, text, jsonb, jsonb);
            """);
}
