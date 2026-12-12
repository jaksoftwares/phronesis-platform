using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StorePurchases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "download_limit",
                schema: "store",
                table: "products",
                type: "integer",
                nullable: false,
                defaultValue: 5);

            migrationBuilder.AddColumn<int>(
                name: "link_minutes",
                schema: "store",
                table: "products",
                type: "integer",
                nullable: false,
                defaultValue: 15);

            migrationBuilder.CreateTable(
                name: "downloads",
                schema: "store",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    purchase_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    paper_id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false),
                    mode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ip_address = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_downloads", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_downloads_paper_id_at",
                schema: "store",
                table: "downloads",
                columns: new[] { "paper_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_downloads_purchase_id_mode",
                schema: "store",
                table: "downloads",
                columns: new[] { "purchase_id", "mode" });

            migrationBuilder.CreateIndex(
                name: "ix_downloads_user_id_at",
                schema: "store",
                table: "downloads",
                columns: new[] { "user_id", "at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "downloads",
                schema: "store");

            migrationBuilder.DropColumn(
                name: "download_limit",
                schema: "store",
                table: "products");

            migrationBuilder.DropColumn(
                name: "link_minutes",
                schema: "store",
                table: "products");
        }
    }
}
