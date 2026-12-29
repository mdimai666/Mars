using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261229100000_UserValueUniqueness")]
public sealed class UserValueUniqueness : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => Apply(migrationBuilder, "Up");

    protected override void Down(MigrationBuilder migrationBuilder) => Apply(migrationBuilder, "Down");

    private static void Apply(MigrationBuilder migrationBuilder, string direction)
    {
        var resource = $"{typeof(UserValueUniqueness).Namespace}.20261229100000_UserValueUniqueness{direction}.sql";
        using var reader = new StreamReader(typeof(UserValueUniqueness).Assembly.GetManifestResourceStream(resource)!);
        migrationBuilder.Sql(reader.ReadToEnd());
    }
}
