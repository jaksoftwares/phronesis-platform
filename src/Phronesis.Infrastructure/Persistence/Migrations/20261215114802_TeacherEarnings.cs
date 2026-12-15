using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TeacherEarnings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "earnings_rates",
                schema: "classes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    one_to_one_per_hour = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    group_per_hour = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    group_per_learner_hour = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    platform_fee_percent = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    effective_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    set_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_earnings_rates", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "teacher_earnings",
                schema: "classes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    teacher_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    offering_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    class_kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    session_starts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    minutes = table.Column<int>(type: "integer", nullable: false),
                    learners = table.Column<int>(type: "integer", nullable: false),
                    gross = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    fee = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    net = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    rates_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    payout_id = table.Column<Guid>(type: "uuid", nullable: true),
                    note = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_teacher_earnings", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "teacher_payouts",
                schema: "classes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    teacher_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    amount = table.Column<decimal>(type: "numeric(19,4)", precision: 19, scale: 4, nullable: false),
                    reference = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    paid_on = table.Column<DateOnly>(type: "date", nullable: false),
                    through = table.Column<DateOnly>(type: "date", nullable: false),
                    lines = table.Column<int>(type: "integer", nullable: false),
                    note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    recorded_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_teacher_payouts", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_earnings_rates_effective_from",
                schema: "classes",
                table: "earnings_rates",
                column: "effective_from");

            migrationBuilder.CreateIndex(
                name: "ix_teacher_earnings_payout_id",
                schema: "classes",
                table: "teacher_earnings",
                column: "payout_id");

            migrationBuilder.CreateIndex(
                name: "ix_teacher_earnings_session_id",
                schema: "classes",
                table: "teacher_earnings",
                column: "session_id",
                unique: true,
                filter: "kind = 'Session'");

            migrationBuilder.CreateIndex(
                name: "ix_teacher_earnings_teacher_user_id_status_session_starts_at",
                schema: "classes",
                table: "teacher_earnings",
                columns: new[] { "teacher_user_id", "status", "session_starts_at" });

            migrationBuilder.CreateIndex(
                name: "ix_teacher_payouts_teacher_user_id_paid_on",
                schema: "classes",
                table: "teacher_payouts",
                columns: new[] { "teacher_user_id", "paid_on" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "earnings_rates",
                schema: "classes");

            migrationBuilder.DropTable(
                name: "teacher_earnings",
                schema: "classes");

            migrationBuilder.DropTable(
                name: "teacher_payouts",
                schema: "classes");
        }
    }
}
