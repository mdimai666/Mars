using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Mars.Data.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class SeparateCoreAndCmsSchemas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "cms");

            migrationBuilder.EnsureSchema(
                name: "core");

            migrationBuilder.RenameTable(
                name: "users",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "user_types",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "user_tokens",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "user_roles",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "user_passkeys",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "user_meta_values",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "user_logins",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "user_claims",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "user_api_keys",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "roles",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "role_claims",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "posts",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "post_types",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "post_type_presentations",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "post_statuses",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "post_post_categories_entity",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "post_meta_values",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "post_files_entity",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "post_category_types",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "post_category_meta_values",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "post_categories",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "options",
                schema: "public",
                newSchema: "core");

            migrationBuilder.RenameTable(
                name: "nav_menus",
                schema: "public",
                newSchema: "cms");

            migrationBuilder.RenameTable(
                name: "feedbacks",
                schema: "public",
                newSchema: "cms");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameTable(
                name: "users",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "user_types",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "user_tokens",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "user_roles",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "user_passkeys",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "user_meta_values",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "user_logins",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "user_claims",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "user_api_keys",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "roles",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "role_claims",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "posts",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "post_types",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "post_type_presentations",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "post_statuses",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "post_post_categories_entity",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "post_meta_values",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "post_files_entity",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "post_category_types",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "post_category_meta_values",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "post_categories",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "options",
                schema: "core",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "nav_menus",
                schema: "cms",
                newSchema: "public");

            migrationBuilder.RenameTable(
                name: "feedbacks",
                schema: "cms",
                newSchema: "public");
        }
    }
}
