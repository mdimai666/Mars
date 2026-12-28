using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261229070000_AddCmsRuntimePrivileges")]
public sealed class AddCmsRuntimePrivileges : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("037_CmsRuntimePrivileges.Up"));

    protected override void Down(MigrationBuilder migrationBuilder)
        => throw new NotSupportedException("The CMS runtime privileges require a clean installation.");
}
