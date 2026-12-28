using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

[DbContext(typeof(MarsDbContext))]
[Migration("20261228140000_MigrateCmsNavMenuAndFeedbackOperations")]
public sealed class MigrateCmsNavMenuAndFeedbackOperations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(ReadScript("Up"));

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.Sql(ReadScript("Down"));

    private static string ReadScript(string direction)
    {
        var resourceName = $"Mars.Data.PostgreSQL.CmsMigrations.017_NavMenuAndFeedbackOperations.{direction}.sql";
        using var stream = typeof(MigrateCmsNavMenuAndFeedbackOperations).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing CMS migration script: {resourceName}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
