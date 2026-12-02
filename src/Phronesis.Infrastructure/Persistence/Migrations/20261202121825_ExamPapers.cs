using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ExamPapers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "exam_duration_minutes",
                schema: "content",
                table: "resources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "exam_kind",
                schema: "content",
                table: "resources",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "exam_paper_number",
                schema: "content",
                table: "resources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "exam_source",
                schema: "content",
                table: "resources",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "exam_term",
                schema: "content",
                table: "resources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "exam_total_marks",
                schema: "content",
                table: "resources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "exam_year",
                schema: "content",
                table: "resources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "marking_scheme_id",
                schema: "content",
                table: "resources",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "rights_evidence_content_type",
                schema: "content",
                table: "resources",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "rights_evidence_key",
                schema: "content",
                table: "resources",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "rights_evidence_name",
                schema: "content",
                table: "resources",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "rights_evidence_uploaded_at",
                schema: "content",
                table: "resources",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "rights_evidence_uploaded_by",
                schema: "content",
                table: "resources",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_resources_marking_scheme_id",
                schema: "content",
                table: "resources",
                column: "marking_scheme_id");

            migrationBuilder.AddForeignKey(
                name: "fk_resources_resources_marking_scheme_id",
                schema: "content",
                table: "resources",
                column: "marking_scheme_id",
                principalSchema: "content",
                principalTable: "resources",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_resources_resources_marking_scheme_id",
                schema: "content",
                table: "resources");

            migrationBuilder.DropIndex(
                name: "ix_resources_marking_scheme_id",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "exam_duration_minutes",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "exam_kind",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "exam_paper_number",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "exam_source",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "exam_term",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "exam_total_marks",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "exam_year",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "marking_scheme_id",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "rights_evidence_content_type",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "rights_evidence_key",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "rights_evidence_name",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "rights_evidence_uploaded_at",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "rights_evidence_uploaded_by",
                schema: "content",
                table: "resources");
        }
    }
}
