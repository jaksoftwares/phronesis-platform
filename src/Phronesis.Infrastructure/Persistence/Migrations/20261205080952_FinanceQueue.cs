using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class FinanceQueue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "confirmed_amount",
                schema: "commerce",
                table: "payment_submissions",
                type: "numeric(19,4)",
                precision: 19,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "decided_at",
                schema: "commerce",
                table: "payment_submissions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "decided_by",
                schema: "commerce",
                table: "payment_submissions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "rejection_reason",
                schema: "commerce",
                table: "payment_submissions",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "reminded_at",
                schema: "commerce",
                table: "payment_submissions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "amount_paid",
                schema: "commerce",
                table: "orders",
                type: "numeric(19,4)",
                precision: 19,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "settlement_note",
                schema: "commerce",
                table: "orders",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "subscriptions",
                schema: "commerce",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    plan_id = table.Column<Guid>(type: "uuid", nullable: false),
                    plan_code = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    plan_name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    starts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ends_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_subscriptions", x => x.id);
                    table.ForeignKey(
                        name: "fk_subscriptions_orders_order_id",
                        column: x => x.order_id,
                        principalSchema: "commerce",
                        principalTable: "orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_subscriptions_order_id",
                schema: "commerce",
                table: "subscriptions",
                column: "order_id");

            migrationBuilder.CreateIndex(
                name: "ix_subscriptions_user_id_plan_id_ends_at",
                schema: "commerce",
                table: "subscriptions",
                columns: new[] { "user_id", "plan_id", "ends_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "subscriptions",
                schema: "commerce");

            migrationBuilder.DropColumn(
                name: "confirmed_amount",
                schema: "commerce",
                table: "payment_submissions");

            migrationBuilder.DropColumn(
                name: "decided_at",
                schema: "commerce",
                table: "payment_submissions");

            migrationBuilder.DropColumn(
                name: "decided_by",
                schema: "commerce",
                table: "payment_submissions");

            migrationBuilder.DropColumn(
                name: "rejection_reason",
                schema: "commerce",
                table: "payment_submissions");

            migrationBuilder.DropColumn(
                name: "reminded_at",
                schema: "commerce",
                table: "payment_submissions");

            migrationBuilder.DropColumn(
                name: "amount_paid",
                schema: "commerce",
                table: "orders");

            migrationBuilder.DropColumn(
                name: "settlement_note",
                schema: "commerce",
                table: "orders");
        }
    }
}
