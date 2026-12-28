using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261229080000_FinalizeCmsAccessAndRegeneration")]
public sealed class FinalizeCmsAccessAndRegeneration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("038_CmsStageEightReview.Up"));

    protected override void Down(MigrationBuilder migrationBuilder)
        => throw new NotSupportedException("The CMS operation changes require a clean installation.");
}
