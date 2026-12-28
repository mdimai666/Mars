using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228180000_StoreCmsSingleScalarsInColumns")]
public sealed class StoreCmsSingleScalarsInColumns : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("027_PostScalarColumns.Up"));
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("027_PostScalarWrites.Up"));
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("027_ReadPostScalarColumns.Up"));
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("027_RoutePostScalarWrites.Up"));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => throw new NotSupportedException("Single scalar column storage requires a clean installation.");
}
