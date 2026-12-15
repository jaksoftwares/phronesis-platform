using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ResourceCoAuthors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "resource_co_authors",
                schema: "content",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    resource_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    added_by = table.Column<Guid>(type: "uuid", nullable: false),
                    added_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_resource_co_authors", x => x.id);
                    table.ForeignKey(
                        name: "fk_resource_co_authors_resource_resource_id",
                        column: x => x.resource_id,
                        principalSchema: "content",
                        principalTable: "resources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "resource_contributions",
                schema: "content",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    resource_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    action = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_resource_contributions", x => x.id);
                    table.ForeignKey(
                        name: "fk_resource_contributions_resources_resource_id",
                        column: x => x.resource_id,
                        principalSchema: "content",
                        principalTable: "resources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_resource_co_authors_resource_id_user_id",
                schema: "content",
                table: "resource_co_authors",
                columns: new[] { "resource_id", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_resource_co_authors_user_id",
                schema: "content",
                table: "resource_co_authors",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_resource_contributions_resource_id_at",
                schema: "content",
                table: "resource_contributions",
                columns: new[] { "resource_id", "at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "resource_co_authors",
                schema: "content");

            migrationBuilder.DropTable(
                name: "resource_contributions",
                schema: "content");
        }
    }
}
