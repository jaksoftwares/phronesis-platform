using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SubscriptionLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "changed_at",
                schema: "commerce",
                table: "subscriptions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "changed_by",
                schema: "commerce",
                table: "subscriptions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reason",
                schema: "commerce",
                table: "subscriptions",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "renewal_reminded_at",
                schema: "commerce",
                table: "subscriptions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                schema: "commerce",
                table: "subscriptions",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "suspended_at",
                schema: "commerce",
                table: "entitlements",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_subscriptions_status_ends_at",
                schema: "commerce",
                table: "subscriptions",
                columns: new[] { "status", "ends_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_subscriptions_status_ends_at",
                schema: "commerce",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "changed_at",
                schema: "commerce",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "changed_by",
                schema: "commerce",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "reason",
                schema: "commerce",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "renewal_reminded_at",
                schema: "commerce",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "xmin",
                schema: "commerce",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "suspended_at",
                schema: "commerce",
                table: "entitlements");
        }
    }
}
