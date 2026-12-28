using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228220000_AddNavMenuAndFeedbackReads")]
public sealed class AddNavMenuAndFeedbackReads : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("031_NavMenuAndFeedbackReads.Up"));

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql("""
            DROP FUNCTION cms.count_feedbacks(boolean, timestamptz);
            DROP FUNCTION cms.read_feedbacks(uuid[], boolean, text, boolean);
            DROP FUNCTION cms.read_nav_menus(uuid[], text);
            """);
}
