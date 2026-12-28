using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228190000_StoreCmsCollectionsAndReferences")]
public sealed class StoreCmsCollectionsAndReferences : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("028_PostCollectionStorage.Up"));
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("028_ReadPostCollections.Up"));
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("028_WritePostCollections.Up"));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => throw new NotSupportedException("Typed collection and reference storage requires a clean installation.");
}
