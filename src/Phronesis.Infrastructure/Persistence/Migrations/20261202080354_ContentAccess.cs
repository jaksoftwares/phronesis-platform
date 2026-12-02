using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ContentAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "access",
                schema: "content",
                table: "resources",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Premium");

            migrationBuilder.AddColumn<int>(
                name: "preview_pages",
                schema: "content",
                table: "resources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "preview_seconds",
                schema: "content",
                table: "resources",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "access",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "preview_pages",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "preview_seconds",
                schema: "content",
                table: "resources");
        }
    }
}
