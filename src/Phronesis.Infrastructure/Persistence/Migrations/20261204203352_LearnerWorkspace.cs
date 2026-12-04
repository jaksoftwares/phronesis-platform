using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LearnerWorkspace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "learning");

            migrationBuilder.CreateTable(
                name: "bookmarks",
                schema: "learning",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    learner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    resource_id = table.Column<Guid>(type: "uuid", nullable: false),
                    saved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bookmarks", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "resource_progress",
                schema: "learning",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    learner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    resource_id = table.Column<Guid>(type: "uuid", nullable: false),
                    first_opened_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_opened_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    opens = table.Column<int>(type: "integer", nullable: false),
                    seconds_spent = table.Column<int>(type: "integer", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_resource_progress", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_bookmarks_learner_user_id_resource_id",
                schema: "learning",
                table: "bookmarks",
                columns: new[] { "learner_user_id", "resource_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_bookmarks_learner_user_id_saved_at",
                schema: "learning",
                table: "bookmarks",
                columns: new[] { "learner_user_id", "saved_at" });

            migrationBuilder.CreateIndex(
                name: "ix_resource_progress_learner_user_id_last_opened_at",
                schema: "learning",
                table: "resource_progress",
                columns: new[] { "learner_user_id", "last_opened_at" });

            migrationBuilder.CreateIndex(
                name: "ix_resource_progress_learner_user_id_resource_id",
                schema: "learning",
                table: "resource_progress",
                columns: new[] { "learner_user_id", "resource_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bookmarks",
                schema: "learning");

            migrationBuilder.DropTable(
                name: "resource_progress",
                schema: "learning");
        }
    }
}
