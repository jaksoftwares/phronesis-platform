using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TeacherReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "assigned_at",
                schema: "people",
                table: "teacher_applications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "assigned_reviewer_id",
                schema: "people",
                table: "teacher_applications",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "checks",
                schema: "people",
                table: "teacher_applications",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "interview_at",
                schema: "people",
                table: "teacher_applications",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "meet_link",
                schema: "people",
                table: "teacher_applications",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "teacher_application_notes",
                schema: "people",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    author_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    text = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    application_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_teacher_application_notes", x => x.id);
                    table.ForeignKey(
                        name: "fk_teacher_application_notes_teacher_applications_application_",
                        column: x => x.application_id,
                        principalSchema: "people",
                        principalTable: "teacher_applications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_teacher_applications_assigned_reviewer_id",
                schema: "people",
                table: "teacher_applications",
                column: "assigned_reviewer_id");

            migrationBuilder.CreateIndex(
                name: "ix_teacher_application_notes_application_id",
                schema: "people",
                table: "teacher_application_notes",
                column: "application_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "teacher_application_notes",
                schema: "people");

            migrationBuilder.DropIndex(
                name: "ix_teacher_applications_assigned_reviewer_id",
                schema: "people",
                table: "teacher_applications");

            migrationBuilder.DropColumn(
                name: "assigned_at",
                schema: "people",
                table: "teacher_applications");

            migrationBuilder.DropColumn(
                name: "assigned_reviewer_id",
                schema: "people",
                table: "teacher_applications");

            migrationBuilder.DropColumn(
                name: "checks",
                schema: "people",
                table: "teacher_applications");

            migrationBuilder.DropColumn(
                name: "interview_at",
                schema: "people",
                table: "teacher_applications");

            migrationBuilder.DropColumn(
                name: "meet_link",
                schema: "people",
                table: "teacher_applications");
        }
    }
}
