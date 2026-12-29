using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261229110000_RemoveLegacyUserValues")]
public sealed class RemoveLegacyUserValues : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => Apply(migrationBuilder, "Up");

    protected override void Down(MigrationBuilder migrationBuilder) => Apply(migrationBuilder, "Down");

    private static void Apply(MigrationBuilder migrationBuilder, string direction)
    {
        var resource = $"{typeof(RemoveLegacyUserValues).Namespace}.20261229110000_RemoveLegacyUserValues{direction}.sql";
        using var reader = new StreamReader(typeof(RemoveLegacyUserValues).Assembly.GetManifestResourceStream(resource)!);
        migrationBuilder.Sql(reader.ReadToEnd());
    }
}
