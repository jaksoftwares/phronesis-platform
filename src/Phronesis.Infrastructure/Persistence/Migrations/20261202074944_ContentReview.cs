using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ContentReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "archived_at",
                schema: "content",
                table: "resources",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "published_version",
                schema: "content",
                table: "resources",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<List<string>>(
                name: "checks",
                schema: "content",
                table: "resource_versions",
                type: "text[]",
                nullable: false,
                defaultValue: new List<string>());

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "decided_at",
                schema: "content",
                table: "resource_versions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "decided_by",
                schema: "content",
                table: "resource_versions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "description",
                schema: "content",
                table: "resource_versions",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<int[]>(
                name: "grades",
                schema: "content",
                table: "resource_versions",
                type: "integer[]",
                nullable: false,
                defaultValue: new int[0]);

            migrationBuilder.AddColumn<Guid[]>(
                name: "objective_ids",
                schema: "content",
                table: "resource_versions",
                type: "uuid[]",
                nullable: false,
                defaultValue: new Guid[0]);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "published_at",
                schema: "content",
                table: "resource_versions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "published_by",
                schema: "content",
                table: "resource_versions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "review_started_at",
                schema: "content",
                table: "resource_versions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reviewer_user_id",
                schema: "content",
                table: "resource_versions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "scheduled_by",
                schema: "content",
                table: "resource_versions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "scheduled_for",
                schema: "content",
                table: "resource_versions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "status",
                schema: "content",
                table: "resource_versions",
                type: "character varying(30)",
                maxLength: 30,
                nullable: false,
                defaultValue: "Draft");

            migrationBuilder.AddColumn<string[]>(
                name: "subject_codes",
                schema: "content",
                table: "resource_versions",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "submitted_at",
                schema: "content",
                table: "resource_versions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "tags",
                schema: "content",
                table: "resource_versions",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<string>(
                name: "title",
                schema: "content",
                table: "resource_versions",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<Guid[]>(
                name: "topic_ids",
                schema: "content",
                table: "resource_versions",
                type: "uuid[]",
                nullable: false,
                defaultValue: new Guid[0]);

            migrationBuilder.AddColumn<string>(
                name: "type",
                schema: "content",
                table: "resource_versions",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "resource_comments",
                schema: "content",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    resource_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version_number = table.Column<int>(type: "integer", nullable: false),
                    author_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    body = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    reply_to_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_resource_comments", x => x.id);
                    table.ForeignKey(
                        name: "fk_resource_comments_resource_resource_id",
                        column: x => x.resource_id,
                        principalSchema: "content",
                        principalTable: "resources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_resource_versions_status_scheduled_for",
                schema: "content",
                table: "resource_versions",
                columns: new[] { "status", "scheduled_for" });

            migrationBuilder.CreateIndex(
                name: "ix_resource_comments_resource_id_created_at",
                schema: "content",
                table: "resource_comments",
                columns: new[] { "resource_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "resource_comments",
                schema: "content");

            migrationBuilder.DropIndex(
                name: "ix_resource_versions_status_scheduled_for",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "archived_at",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "published_version",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "checks",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "decided_at",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "decided_by",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "description",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "grades",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "objective_ids",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "published_at",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "published_by",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "review_started_at",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "reviewer_user_id",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "scheduled_by",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "scheduled_for",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "status",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "subject_codes",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "submitted_at",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "tags",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "title",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "topic_ids",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "type",
                schema: "content",
                table: "resource_versions");
        }
    }
}
