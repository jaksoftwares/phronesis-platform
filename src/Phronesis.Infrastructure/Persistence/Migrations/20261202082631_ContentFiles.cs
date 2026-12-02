using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ContentFiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "file_key",
                schema: "content",
                table: "resource_versions",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "file_name",
                schema: "content",
                table: "resource_versions",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "file_pages",
                schema: "content",
                table: "resource_versions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "file_sha256",
                schema: "content",
                table: "resource_versions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "file_size_bytes",
                schema: "content",
                table: "resource_versions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "file_uploaded_at",
                schema: "content",
                table: "resource_versions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "resource_file_accesses",
                schema: "content",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    resource_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version_number = table.Column<int>(type: "integer", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    mode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    pages = table.Column<int>(type: "integer", nullable: true),
                    ip_address = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_resource_file_accesses", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_resource_file_accesses_resource_id_at",
                schema: "content",
                table: "resource_file_accesses",
                columns: new[] { "resource_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_resource_file_accesses_user_id_at",
                schema: "content",
                table: "resource_file_accesses",
                columns: new[] { "user_id", "at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "resource_file_accesses",
                schema: "content");

            migrationBuilder.DropColumn(
                name: "file_key",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "file_name",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "file_pages",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "file_sha256",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "file_size_bytes",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "file_uploaded_at",
                schema: "content",
                table: "resource_versions");
        }
    }
}
