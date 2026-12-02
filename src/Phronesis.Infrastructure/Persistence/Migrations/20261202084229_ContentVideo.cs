using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ContentVideo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "preview_seconds",
                schema: "content",
                table: "resources");

            migrationBuilder.AddColumn<string>(
                name: "preview_video_id",
                schema: "content",
                table: "resource_versions",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "preview_video_seconds",
                schema: "content",
                table: "resource_versions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "preview_video_state",
                schema: "content",
                table: "resource_versions",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "video_id",
                schema: "content",
                table: "resource_versions",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "video_seconds",
                schema: "content",
                table: "resource_versions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "video_state",
                schema: "content",
                table: "resource_versions",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "preview_video_id",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "preview_video_seconds",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "preview_video_state",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "video_id",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "video_seconds",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "video_state",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.AddColumn<int>(
                name: "preview_seconds",
                schema: "content",
                table: "resources",
                type: "integer",
                nullable: true);
        }
    }
}
