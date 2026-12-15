using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SessionLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "last_reminder",
                schema: "classes",
                table: "class_sessions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "meet_link",
                schema: "classes",
                table: "class_sessions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "meet_link_set_at",
                schema: "classes",
                table: "class_sessions",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "last_reminder",
                schema: "classes",
                table: "class_sessions");

            migrationBuilder.DropColumn(
                name: "meet_link",
                schema: "classes",
                table: "class_sessions");

            migrationBuilder.DropColumn(
                name: "meet_link_set_at",
                schema: "classes",
                table: "class_sessions");
        }
    }
}
