using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TeacherOnboardingAndStanding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "agreement_accepted_at",
                schema: "people",
                table: "teachers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "agreement_version",
                schema: "people",
                table: "teachers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "onboarding_fee_paid_at",
                schema: "people",
                table: "teachers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "standing_changed_at",
                schema: "people",
                table: "teachers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "standing_changed_by",
                schema: "people",
                table: "teachers",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "standing_reason",
                schema: "people",
                table: "teachers",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "status_before_suspension",
                schema: "people",
                table: "teachers",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "agreement_accepted_at",
                schema: "people",
                table: "teachers");

            migrationBuilder.DropColumn(
                name: "agreement_version",
                schema: "people",
                table: "teachers");

            migrationBuilder.DropColumn(
                name: "onboarding_fee_paid_at",
                schema: "people",
                table: "teachers");

            migrationBuilder.DropColumn(
                name: "standing_changed_at",
                schema: "people",
                table: "teachers");

            migrationBuilder.DropColumn(
                name: "standing_changed_by",
                schema: "people",
                table: "teachers");

            migrationBuilder.DropColumn(
                name: "standing_reason",
                schema: "people",
                table: "teachers");

            migrationBuilder.DropColumn(
                name: "status_before_suspension",
                schema: "people",
                table: "teachers");
        }
    }
}
