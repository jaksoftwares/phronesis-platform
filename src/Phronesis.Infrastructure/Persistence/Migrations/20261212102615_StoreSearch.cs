using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StoreSearch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

            migrationBuilder.AddColumn<string[]>(
                name: "exam_kinds",
                schema: "store",
                table: "products",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<int[]>(
                name: "grades",
                schema: "store",
                table: "products",
                type: "integer[]",
                nullable: false,
                defaultValue: new int[0]);

            migrationBuilder.AddColumn<string[]>(
                name: "subject_codes",
                schema: "store",
                table: "products",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<int[]>(
                name: "terms",
                schema: "store",
                table: "products",
                type: "integer[]",
                nullable: false,
                defaultValue: new int[0]);

            migrationBuilder.AddColumn<int[]>(
                name: "years",
                schema: "store",
                table: "products",
                type: "integer[]",
                nullable: false,
                defaultValue: new int[0]);

            // Keep the papers' facts recorded so far: copy them out of the JSON column before dropping it.
            migrationBuilder.Sql("""
                UPDATE store.products SET
                    grades = ARRAY(SELECT jsonb_array_elements_text(facets->'grades')::int),
                    subject_codes = ARRAY(SELECT jsonb_array_elements_text(facets->'subjectCodes')),
                    exam_kinds = ARRAY(SELECT jsonb_array_elements_text(facets->'examKinds')),
                    years = ARRAY(SELECT jsonb_array_elements_text(facets->'years')::int),
                    terms = ARRAY(SELECT jsonb_array_elements_text(facets->'terms')::int);
                """);

            migrationBuilder.DropColumn(
                name: "facets",
                schema: "store",
                table: "products");

            migrationBuilder.CreateTable(
                name: "preview_opens",
                schema: "store",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_id = table.Column<Guid>(type: "uuid", nullable: false),
                    paper_id = table.Column<Guid>(type: "uuid", nullable: false),
                    viewer = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_preview_opens", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_preview_opens_product_id_at",
                schema: "store",
                table: "preview_opens",
                columns: new[] { "product_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_preview_opens_product_id_paper_id_viewer_at",
                schema: "store",
                table: "preview_opens",
                columns: new[] { "product_id", "paper_id", "viewer", "at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "preview_opens",
                schema: "store");

            migrationBuilder.DropColumn(
                name: "exam_kinds",
                schema: "store",
                table: "products");

            migrationBuilder.DropColumn(
                name: "grades",
                schema: "store",
                table: "products");

            migrationBuilder.DropColumn(
                name: "subject_codes",
                schema: "store",
                table: "products");

            migrationBuilder.DropColumn(
                name: "terms",
                schema: "store",
                table: "products");

            migrationBuilder.DropColumn(
                name: "years",
                schema: "store",
                table: "products");

            migrationBuilder.AddColumn<string>(
                name: "facets",
                schema: "store",
                table: "products",
                type: "jsonb",
                nullable: false,
                defaultValue: "{}");
        }
    }
}
