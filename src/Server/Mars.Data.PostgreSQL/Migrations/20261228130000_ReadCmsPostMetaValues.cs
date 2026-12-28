using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228130000_ReadCmsPostMetaValues")]
public sealed class ReadCmsPostMetaValues : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(ReadScript("Up"));

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(ReadScript("Down"));

    private static string ReadScript(string direction)
    {
        var resourceName = $"Mars.Data.PostgreSQL.CmsMigrations.014_ReadPostMetaValues.{direction}.sql";
        using var stream = typeof(ReadCmsPostMetaValues).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing CMS migration script: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
