using Microsoft.EntityFrameworkCore.Migrations;

namespace Mars.Data.PostgreSQL.Migrations;

public sealed partial class MoveCmsPostTypeCatalog : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("026_PostFieldCatalog.Up"));
        migrationBuilder.Sql(RouteCmsFieldValueWrites.ReadScript("026_PostTypeDefinitions.Up"));
        migrationBuilder.Sql("DROP FUNCTION cms.lock_post_type_edit(uuid, xid)");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => throw new NotSupportedException("The PostgreSQL CMS post type catalog requires a clean installation.");
}
