using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228164000_SplitCmsPostFieldValues")]
public sealed class SplitCmsPostFieldValues : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("025_SplitPostFieldValues.Up"));
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("025_ReadTypedPostFieldValues.Up"));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("025_SplitPostFieldValues.Down"));
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("025_ReadTypedPostFieldValues.Down"));
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("024_WritePostFieldValue")
            .Replace("CREATE FUNCTION", "CREATE OR REPLACE FUNCTION", StringComparison.Ordinal));
    }
}
