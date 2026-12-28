using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261229060000_AddCmsReadVisibility")]
public sealed class AddCmsReadVisibility : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("036_CmsReadVisibility.Up"));

    protected override void Down(MigrationBuilder migrationBuilder)
        => throw new NotSupportedException("The CMS visibility rules require a clean installation.");
}
