using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Mars.Data.OwnedTypes.Files;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Mars.Data.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class InitialCore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "public");

            migrationBuilder.EnsureSchema(
                name: "core");

            migrationBuilder.CreateTable(
                name: "media_folders",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, comment: "ИД"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()", comment: "Создан"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true, comment: "Изменен"),
                    name = table.Column<string>(type: "varchar(256)", nullable: false, comment: "Имя папки"),
                    path = table.Column<string>(type: "text", maxLength: 2048, nullable: false, comment: "Физический путь папки от upload"),
                    parent_id = table.Column<Guid>(type: "uuid", nullable: true, comment: "ИД родительской папки"),
                    created_by = table.Column<Guid>(type: "uuid", nullable: false, comment: "ИД пользователя, создавшего папку"),
                    icon = table.Column<string>(type: "varchar(256)", nullable: true, comment: "Значок папки (зарезервировано)")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_media_folders", x => x.id);
                    table.ForeignKey(
                        name: "fk_media_folders_media_folders_parent_id",
                        column: x => x.parent_id,
                        principalTable: "media_folders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "options",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, comment: "ИД"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()", comment: "Создан"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true, comment: "Изменен"),
                    key = table.Column<string>(type: "varchar(256)", nullable: false),
                    type = table.Column<string>(type: "varchar(256)", nullable: false),
                    value = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_options", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "roles",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    name = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true),
                    normalized_name = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true),
                    concurrency_stamp = table.Column<string>(type: "varchar(256)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_roles", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "user_types",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, comment: "ИД"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()", comment: "Создан"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true, comment: "Изменен"),
                    title = table.Column<string>(type: "text", maxLength: 256, nullable: false, comment: "Название"),
                    type_name = table.Column<string>(type: "varchar(128)", maxLength: 100, nullable: false, comment: "Тип"),
                    tags = table.Column<List<string>>(type: "character varying(128)[]", nullable: false, comment: "Теги")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_types", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "role_claims",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.SerialColumn),
                    role_id = table.Column<Guid>(type: "uuid", nullable: false),
                    claim_type = table.Column<string>(type: "varchar(256)", nullable: true),
                    claim_value = table.Column<string>(type: "varchar(256)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_role_claims", x => x.id);
                    table.ForeignKey(
                        name: "fk_role_claims_asp_net_roles_role_id",
                        column: x => x.role_id,
                        principalSchema: "core",
                        principalTable: "roles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "meta_fields",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, comment: "ИД"),
                    user_type_id = table.Column<Guid>(type: "uuid", nullable: true),
                    post_category_type_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()", comment: "Создан"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true, comment: "Изменен"),
                    title = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false, comment: "Название"),
                    key = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false, comment: "Key"),
                    type = table.Column<int>(type: "integer", nullable: false, comment: "Тип"),
                    max_value = table.Column<decimal>(type: "numeric", nullable: true, comment: "Максимальное"),
                    min_value = table.Column<decimal>(type: "numeric", nullable: true, comment: "Минимальное"),
                    description = table.Column<string>(type: "text", maxLength: 256, nullable: false, comment: "Описание"),
                    is_nullable = table.Column<bool>(type: "boolean", nullable: false, comment: "IsNullable"),
                    is_multiple = table.Column<bool>(type: "boolean", nullable: false, comment: "Множественное: поле допускает несколько значений"),
                    options = table.Column<JsonNode>(type: "jsonb", nullable: true, comment: "Опции (точка расширения)"),
                    order = table.Column<int>(type: "integer", nullable: false, comment: "Порядок"),
                    tags = table.Column<List<string>>(type: "character varying(128)[]", nullable: false, comment: "Теги"),
                    hidden = table.Column<bool>(type: "boolean", nullable: false, comment: "Скрытое: хранится и отдаётся в API, но скрыт в формах"),
                    disabled = table.Column<bool>(type: "boolean", nullable: false, comment: "Отключен: исключён из генерации/форм, значения сохраняются"),
                    model_name = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: true, comment: "Модель"),
                    @default = table.Column<string>(name: "default", type: "jsonb", nullable: true),
                    variants = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_meta_fields", x => x.id);
                    // The category FK is installed once the CMS catalog exists.
                    table.ForeignKey(
                        name: "fk_meta_fields_user_types_user_type_id",
                        column: x => x.user_type_id,
                        principalSchema: "core",
                        principalTable: "user_types",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "users",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    first_name = table.Column<string>(type: "varchar(256)", nullable: false, comment: "Имя"),
                    last_name = table.Column<string>(type: "varchar(256)", nullable: false, comment: "Фамилия"),
                    middle_name = table.Column<string>(type: "varchar(256)", nullable: true, comment: "Отчество"),
                    birth_date = table.Column<DateTime>(type: "timestamp without time zone", nullable: true, comment: "День рождения"),
                    gender = table.Column<int>(type: "integer", nullable: false, comment: "Пол"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<int>(type: "integer", nullable: false),
                    avatar_url = table.Column<string>(type: "varchar(512)", nullable: true),
                    about = table.Column<string>(type: "text", nullable: true, comment: "О себе"),
                    user_type_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    normalized_user_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    normalized_email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    email_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    password_hash = table.Column<string>(type: "varchar(256)", nullable: true),
                    security_stamp = table.Column<string>(type: "varchar(256)", nullable: true),
                    concurrency_stamp = table.Column<string>(type: "varchar(256)", nullable: true),
                    phone_number = table.Column<string>(type: "varchar(20)", nullable: true),
                    phone_number_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    two_factor_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    lockout_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lockout_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    access_failed_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_users", x => x.id);
                    table.ForeignKey(
                        name: "fk_users_user_types_user_type_id",
                        column: x => x.user_type_id,
                        principalSchema: "core",
                        principalTable: "user_types",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "meta_sequences",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, comment: "ИД"),
                    meta_field_id = table.Column<Guid>(type: "uuid", nullable: false, comment: "Мета-поле"),
                    scope_key = table.Column<string>(type: "varchar(255)", maxLength: 255, nullable: false, comment: "Скоуп счётчика (префикс, опционально + дата)"),
                    last_value = table.Column<long>(type: "bigint", nullable: false, comment: "Последний выданный номер"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()", comment: "Создан"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true, comment: "Изменен")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_meta_sequences", x => x.id);
                    table.ForeignKey(
                        name: "fk_meta_sequences_non_post_meta_fields_meta_field_id",
                        column: x => x.meta_field_id,
                        principalSchema: "public",
                        principalTable: "meta_fields",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "files",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, comment: "ИД"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()", comment: "Создан"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true, comment: "Изменен"),
                    file_name = table.Column<string>(type: "varchar(256)", nullable: false, comment: "Имя файла"),
                    file_physical_path = table.Column<string>(type: "text", maxLength: 2048, nullable: false, comment: "Физический путь файла от upload"),
                    file_virtual_path = table.Column<string>(type: "text", maxLength: 2048, nullable: false, comment: "Виртуальный путь файла"),
                    file_size = table.Column<decimal>(type: "numeric(20,0)", nullable: false, comment: "Размер файла в байтах"),
                    file_ext = table.Column<string>(type: "varchar(20)", nullable: false, comment: "Расширение файла. Без ведущей точки."),
                    meta = table.Column<FileEntityMeta>(type: "jsonb", nullable: false, comment: "Мета поля"),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false, comment: "ИД пользователя"),
                    folder_id = table.Column<Guid>(type: "uuid", nullable: true, comment: "ИД папки медиа")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_files", x => x.id);
                    table.ForeignKey(
                        name: "fk_files_media_folders_folder_id",
                        column: x => x.folder_id,
                        principalTable: "media_folders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_files_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "core",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "user_api_keys",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, comment: "ИД"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()", comment: "Создан"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true, comment: "Изменен"),
                    name = table.Column<string>(type: "varchar(256)", nullable: false, comment: "Название"),
                    key_hash = table.Column<string>(type: "varchar(256)", nullable: false, comment: "Хэш секретной части ключа (SHA-256, base64)"),
                    key_prefix = table.Column<string>(type: "varchar(256)", nullable: false, comment: "Префикс ключа для отображения"),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true, comment: "Действителен до"),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_api_keys", x => x.id);
                    table.ForeignKey(
                        name: "fk_user_api_keys_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "core",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                },
                comment: "API ключ пользователя");

            migrationBuilder.CreateTable(
                name: "user_claims",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.SerialColumn),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    claim_type = table.Column<string>(type: "varchar(256)", nullable: true),
                    claim_value = table.Column<string>(type: "varchar(256)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_claims", x => x.id);
                    table.ForeignKey(
                        name: "fk_user_claims_asp_net_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "core",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_logins",
                schema: "core",
                columns: table => new
                {
                    login_provider = table.Column<string>(type: "varchar(256)", nullable: false),
                    provider_key = table.Column<string>(type: "varchar(256)", nullable: false),
                    provider_display_name = table.Column<string>(type: "varchar(256)", nullable: true),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_logins", x => new { x.login_provider, x.provider_key });
                    table.ForeignKey(
                        name: "fk_user_logins_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "core",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_meta_values",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, comment: "ИД"),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()", comment: "Создан"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true, comment: "Изменен"),
                    type = table.Column<int>(type: "integer", nullable: false),
                    index = table.Column<int>(type: "integer", nullable: false),
                    @bool = table.Column<bool>(name: "bool", type: "boolean", nullable: true),
                    @int = table.Column<int>(name: "int", type: "integer", nullable: true),
                    @float = table.Column<double>(name: "float", type: "double precision", nullable: true),
                    @decimal = table.Column<decimal>(name: "decimal", type: "numeric", nullable: true),
                    @long = table.Column<long>(name: "long", type: "bigint", nullable: true),
                    string_text = table.Column<string>(type: "text", nullable: true),
                    string_short = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    date_time = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    variant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    variants_ids = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    model_id = table.Column<Guid>(type: "uuid", nullable: true),
                    meta_field_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_meta_values", x => x.id);
                    table.ForeignKey(
                        name: "fk_user_meta_values_non_post_meta_fields_meta_field_id",
                        column: x => x.meta_field_id,
                        principalSchema: "public",
                        principalTable: "meta_fields",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_user_meta_values_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "core",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_passkeys",
                schema: "core",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    credential_id = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()", comment: "Создан"),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true, comment: "Изменен"),
                    disabled = table.Column<bool>(type: "boolean", nullable: false, comment: "Отключен"),
                    data_attestation_object = table.Column<byte[]>(type: "bytea", nullable: false),
                    data_client_data_json = table.Column<byte[]>(type: "bytea", nullable: false),
                    data_created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    data_is_backed_up = table.Column<bool>(type: "boolean", nullable: false),
                    data_is_backup_eligible = table.Column<bool>(type: "boolean", nullable: false),
                    data_is_user_verified = table.Column<bool>(type: "boolean", nullable: false),
                    data_name = table.Column<string>(type: "text", nullable: true),
                    data_public_key = table.Column<byte[]>(type: "bytea", nullable: false),
                    data_sign_count = table.Column<long>(type: "bigint", nullable: false),
                    data_transports = table.Column<string[]>(type: "text[]", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_passkeys", x => new { x.user_id, x.credential_id });
                    table.ForeignKey(
                        name: "fk_user_passkeys_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "core",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_roles",
                schema: "core",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_roles", x => new { x.role_id, x.user_id });
                    table.ForeignKey(
                        name: "fk_user_roles_roles_role_id",
                        column: x => x.role_id,
                        principalSchema: "core",
                        principalTable: "roles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_user_roles_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "core",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_tokens",
                schema: "core",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    login_provider = table.Column<string>(type: "varchar(256)", nullable: false),
                    name = table.Column<string>(type: "varchar(256)", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()", comment: "Создан"),
                    value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_tokens", x => new { x.user_id, x.login_provider, x.name });
                    table.ForeignKey(
                        name: "fk_user_tokens_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "core",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_files_folder_id",
                table: "files",
                column: "folder_id");

            migrationBuilder.CreateIndex(
                name: "ix_files_user_id",
                table: "files",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_media_folders_parent_id",
                table: "media_folders",
                column: "parent_id");

            migrationBuilder.CreateIndex(
                name: "ix_media_folders_path",
                table: "media_folders",
                column: "path",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_meta_fields_post_category_type_id_key",
                schema: "public",
                table: "meta_fields",
                columns: new[] { "post_category_type_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_meta_fields_user_type_id_key",
                schema: "public",
                table: "meta_fields",
                columns: new[] { "user_type_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_meta_sequences_meta_field_id_scope_key",
                table: "meta_sequences",
                columns: new[] { "meta_field_id", "scope_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_options_key",
                schema: "core",
                table: "options",
                column: "key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_role_claims_role_id",
                schema: "core",
                table: "role_claims",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "RoleNameIndex",
                schema: "core",
                table: "roles",
                column: "normalized_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_api_keys_user_id",
                schema: "core",
                table: "user_api_keys",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_user_claims_user_id",
                schema: "core",
                table: "user_claims",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_user_logins_user_id",
                schema: "core",
                table: "user_logins",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_user_meta_values_meta_field_id_string_short",
                schema: "core",
                table: "user_meta_values",
                columns: new[] { "meta_field_id", "string_short" });

            migrationBuilder.CreateIndex(
                name: "ix_user_meta_values_user_id",
                schema: "core",
                table: "user_meta_values",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_user_passkeys_credential_id",
                schema: "core",
                table: "user_passkeys",
                column: "credential_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_roles_user_id",
                schema: "core",
                table: "user_roles",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "EmailIndex",
                schema: "core",
                table: "users",
                column: "normalized_email");

            migrationBuilder.CreateIndex(
                name: "ix_users_user_type_id",
                schema: "core",
                table: "users",
                column: "user_type_id");

            migrationBuilder.CreateIndex(
                name: "UserNameIndex",
                schema: "core",
                table: "users",
                column: "normalized_user_name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "files");

            migrationBuilder.DropTable(
                name: "meta_sequences");

            migrationBuilder.DropTable(
                name: "options",
                schema: "core");

            migrationBuilder.DropTable(
                name: "role_claims",
                schema: "core");

            migrationBuilder.DropTable(
                name: "user_api_keys",
                schema: "core");

            migrationBuilder.DropTable(
                name: "user_claims",
                schema: "core");

            migrationBuilder.DropTable(
                name: "user_logins",
                schema: "core");

            migrationBuilder.DropTable(
                name: "user_meta_values",
                schema: "core");

            migrationBuilder.DropTable(
                name: "user_passkeys",
                schema: "core");

            migrationBuilder.DropTable(
                name: "user_roles",
                schema: "core");

            migrationBuilder.DropTable(
                name: "user_tokens",
                schema: "core");

            migrationBuilder.DropTable(
                name: "media_folders");

            migrationBuilder.DropTable(
                name: "meta_fields",
                schema: "public");

            migrationBuilder.DropTable(
                name: "roles",
                schema: "core");

            migrationBuilder.DropTable(
                name: "users",
                schema: "core");

            migrationBuilder.DropTable(
                name: "user_types",
                schema: "core");
        }
    }
}
