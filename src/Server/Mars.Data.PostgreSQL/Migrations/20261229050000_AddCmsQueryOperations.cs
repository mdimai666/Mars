using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261229050000_AddCmsQueryOperations")]
public sealed class AddCmsQueryOperations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("035_CmsQueryOperations.Up"));

    protected override void Down(MigrationBuilder migrationBuilder)
        => throw new NotSupportedException("The CMS query operations require a clean installation.");
}
