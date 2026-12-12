using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StoreDownloadConcerns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "concern",
                schema: "store",
                table: "downloads",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "None");

            migrationBuilder.AddColumn<string>(
                name: "link_id",
                schema: "store",
                table: "downloads",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "ix_downloads_concern_at",
                schema: "store",
                table: "downloads",
                columns: new[] { "concern", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_downloads_link_id",
                schema: "store",
                table: "downloads",
                column: "link_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_downloads_concern_at",
                schema: "store",
                table: "downloads");

            migrationBuilder.DropIndex(
                name: "ix_downloads_link_id",
                schema: "store",
                table: "downloads");

            migrationBuilder.DropColumn(
                name: "concern",
                schema: "store",
                table: "downloads");

            migrationBuilder.DropColumn(
                name: "link_id",
                schema: "store",
                table: "downloads");
        }
    }
}
