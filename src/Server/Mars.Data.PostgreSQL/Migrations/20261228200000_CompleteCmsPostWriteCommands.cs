using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228200000_CompleteCmsPostWriteCommands")]
public sealed class CompleteCmsPostWriteCommands : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("029_PostWriteCommands.Up"));

    protected override void Down(MigrationBuilder migrationBuilder)
        => throw new NotSupportedException("The CMS post write contract requires a clean installation.");
}
