using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261229090000_UserTypeStorage")]
public sealed class UserTypeStorage : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => Apply(migrationBuilder, "Up");

    protected override void Down(MigrationBuilder migrationBuilder) => Apply(migrationBuilder, "Down");

    private static void Apply(MigrationBuilder migrationBuilder, string direction)
    {
        var resource = $"{typeof(UserTypeStorage).Namespace}.20261229090000_UserTypeStorage{direction}.sql";
        using var reader = new StreamReader(typeof(UserTypeStorage).Assembly.GetManifestResourceStream(resource)!);
        migrationBuilder.Sql(reader.ReadToEnd());
    }
}
