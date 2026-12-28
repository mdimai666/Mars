using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228162000_RouteCmsFieldValueWrites")]
public sealed class RouteCmsFieldValueWrites : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(ReadScript("024_RoutePostFieldValueWrites.Up"));
        migrationBuilder.Sql(ReadScript("024_WritePostFieldValue"));
        migrationBuilder.Sql(ReadScript("024_PostFieldOperations"));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var script in new[] { "011_CreatePost.Up", "012_UpdatePost.Up", "018_UpsertGeneratedPostMetaValues.Up" })
        {
            migrationBuilder.Sql(ReadScript(script).Replace("CREATE FUNCTION", "CREATE OR REPLACE FUNCTION", StringComparison.Ordinal));
        }

        migrationBuilder.Sql(ReadScript("024_RoutePostFieldValueWrites.Down"));
    }

    internal static string ReadScript(string name)
    {
        var resourceName = $"Mars.Data.PostgreSQL.CmsMigrations.{name}.sql";
        using var stream = typeof(RouteCmsFieldValueWrites).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing CMS migration script: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
