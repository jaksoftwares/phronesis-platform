using System;
using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LibrarySearch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "featured_at",
                schema: "content",
                table: "resources",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<NpgsqlTsVector>(
                name: "search_vector",
                schema: "content",
                table: "resource_versions",
                type: "tsvector",
                nullable: true,
                computedColumnSql: "setweight(to_tsvector('english'::regconfig, coalesce(title, '')), 'A') || setweight(to_tsvector('simple'::regconfig, coalesce(title, '')), 'A') || setweight(to_tsvector('english'::regconfig, coalesce(description, '')), 'B') || setweight(to_tsvector('simple'::regconfig, coalesce(description, '')), 'C')",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "ix_resource_versions_grades",
                schema: "content",
                table: "resource_versions",
                column: "grades")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_resource_versions_search_vector",
                schema: "content",
                table: "resource_versions",
                column: "search_vector")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_resource_versions_subject_codes",
                schema: "content",
                table: "resource_versions",
                column: "subject_codes")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "ix_resource_versions_title_trgm",
                schema: "content",
                table: "resource_versions",
                column: "title")
                .Annotation("Npgsql:IndexMethod", "gin")
                .Annotation("Npgsql:IndexOperators", new[] { "gin_trgm_ops" });

            migrationBuilder.CreateIndex(
                name: "ix_resource_versions_topic_ids",
                schema: "content",
                table: "resource_versions",
                column: "topic_ids")
                .Annotation("Npgsql:IndexMethod", "gin");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_resource_versions_grades",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropIndex(
                name: "ix_resource_versions_search_vector",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropIndex(
                name: "ix_resource_versions_subject_codes",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropIndex(
                name: "ix_resource_versions_title_trgm",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropIndex(
                name: "ix_resource_versions_topic_ids",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "search_vector",
                schema: "content",
                table: "resource_versions");

            migrationBuilder.DropColumn(
                name: "featured_at",
                schema: "content",
                table: "resources");

            migrationBuilder.AlterDatabase()
                .OldAnnotation("Npgsql:PostgresExtension:pg_trgm", ",,");
        }
    }
}
