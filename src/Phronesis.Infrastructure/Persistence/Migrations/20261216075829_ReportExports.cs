using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReportExports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "report_exports",
                schema: "admin",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    requested_by = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    from_date = table.Column<DateOnly>(type: "date", nullable: false),
                    to_date = table.Column<DateOnly>(type: "date", nullable: false),
                    grade = table.Column<int>(type: "integer", nullable: true),
                    subject = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    plan = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    rows = table.Column<int>(type: "integer", nullable: true),
                    size_bytes = table.Column<long>(type: "bigint", nullable: true),
                    file_key = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    failure_reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_report_exports", x => x.id);
                    table.ForeignKey(
                        name: "fk_report_exports_users_requested_by",
                        column: x => x.requested_by,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_resource_versions_published_at",
                schema: "content",
                table: "resource_versions",
                column: "published_at");

            migrationBuilder.CreateIndex(
                name: "ix_resource_file_accesses_at",
                schema: "content",
                table: "resource_file_accesses",
                column: "at");

            migrationBuilder.CreateIndex(
                name: "ix_payment_submissions_status_paid_at",
                schema: "commerce",
                table: "payment_submissions",
                columns: new[] { "status", "paid_at" });

            migrationBuilder.CreateIndex(
                name: "ix_orders_paid_at",
                schema: "commerce",
                table: "orders",
                column: "paid_at");

            migrationBuilder.CreateIndex(
                name: "ix_class_sessions_starts_at",
                schema: "classes",
                table: "class_sessions",
                column: "starts_at");

            migrationBuilder.CreateIndex(
                name: "ix_bookings_starts_at",
                schema: "booking",
                table: "bookings",
                column: "starts_at");

            migrationBuilder.CreateIndex(
                name: "ix_attempts_completed_at",
                schema: "assessment",
                table: "attempts",
                column: "completed_at");

            migrationBuilder.CreateIndex(
                name: "ix_attempts_started_at",
                schema: "assessment",
                table: "attempts",
                column: "started_at");

            migrationBuilder.CreateIndex(
                name: "ix_attempts_submitted_at",
                schema: "assessment",
                table: "attempts",
                column: "submitted_at");

            migrationBuilder.CreateIndex(
                name: "ix_report_exports_requested_by_requested_at",
                schema: "admin",
                table: "report_exports",
                columns: new[] { "requested_by", "requested_at" });

            migrationBuilder.CreateIndex(
                name: "ix_report_exports_status_requested_at",
                schema: "admin",
                table: "report_exports",
                columns: new[] { "status", "requested_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "report_exports",
                schema: "admin");

            migrationBuilder.DropIndex(
                name: "ix_resource_versions_published_at",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropIndex(
                name: "ix_resource_file_accesses_at",
                schema: "content",
                table: "resource_file_accesses");

            migrationBuilder.DropIndex(
                name: "ix_payment_submissions_status_paid_at",
                schema: "commerce",
                table: "payment_submissions");

            migrationBuilder.DropIndex(
                name: "ix_orders_paid_at",
                schema: "commerce",
                table: "orders");

            migrationBuilder.DropIndex(
                name: "ix_class_sessions_starts_at",
                schema: "classes",
                table: "class_sessions");

            migrationBuilder.DropIndex(
                name: "ix_bookings_starts_at",
                schema: "booking",
                table: "bookings");

            migrationBuilder.DropIndex(
                name: "ix_attempts_completed_at",
                schema: "assessment",
                table: "attempts");

            migrationBuilder.DropIndex(
                name: "ix_attempts_started_at",
                schema: "assessment",
                table: "attempts");

            migrationBuilder.DropIndex(
                name: "ix_attempts_submitted_at",
                schema: "assessment",
                table: "attempts");
        }
    }
}
