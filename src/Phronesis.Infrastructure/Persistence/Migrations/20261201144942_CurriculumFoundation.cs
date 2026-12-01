using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CurriculumFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "academic");

            migrationBuilder.CreateTable(
                name: "curricula",
                schema: "academic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    is_archived = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_curricula", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "education_levels",
                schema: "academic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    curriculum_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    is_archived = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_education_levels", x => x.id);
                    table.ForeignKey(
                        name: "fk_education_levels_curricula_curriculum_id",
                        column: x => x.curriculum_id,
                        principalSchema: "academic",
                        principalTable: "curricula",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "subjects",
                schema: "academic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    curriculum_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    is_archived = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_subjects", x => x.id);
                    table.ForeignKey(
                        name: "fk_subjects_curricula_curriculum_id",
                        column: x => x.curriculum_id,
                        principalSchema: "academic",
                        principalTable: "curricula",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "grades",
                schema: "academic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    curriculum_id = table.Column<Guid>(type: "uuid", nullable: false),
                    level_id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    sort_order = table.Column<int>(type: "integer", nullable: false),
                    is_archived = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_grades", x => x.id);
                    table.ForeignKey(
                        name: "fk_grades_curricula_curriculum_id",
                        column: x => x.curriculum_id,
                        principalSchema: "academic",
                        principalTable: "curricula",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_grades_education_levels_level_id",
                        column: x => x.level_id,
                        principalSchema: "academic",
                        principalTable: "education_levels",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "grade_subjects",
                schema: "academic",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    grade_id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject_id = table.Column<Guid>(type: "uuid", nullable: false),
                    is_archived = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_grade_subjects", x => x.id);
                    table.ForeignKey(
                        name: "fk_grade_subjects_grades_grade_id",
                        column: x => x.grade_id,
                        principalSchema: "academic",
                        principalTable: "grades",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_grade_subjects_subject_subject_id",
                        column: x => x.subject_id,
                        principalSchema: "academic",
                        principalTable: "subjects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_curricula_code",
                schema: "academic",
                table: "curricula",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_education_levels_curriculum_id_code",
                schema: "academic",
                table: "education_levels",
                columns: new[] { "curriculum_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_grade_subjects_grade_id_subject_id",
                schema: "academic",
                table: "grade_subjects",
                columns: new[] { "grade_id", "subject_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_grade_subjects_subject_id",
                schema: "academic",
                table: "grade_subjects",
                column: "subject_id");

            migrationBuilder.CreateIndex(
                name: "ix_grades_curriculum_id_number",
                schema: "academic",
                table: "grades",
                columns: new[] { "curriculum_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_grades_level_id",
                schema: "academic",
                table: "grades",
                column: "level_id");

            migrationBuilder.CreateIndex(
                name: "ix_subjects_curriculum_id_code",
                schema: "academic",
                table: "subjects",
                columns: new[] { "curriculum_id", "code" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "grade_subjects",
                schema: "academic");

            migrationBuilder.DropTable(
                name: "grades",
                schema: "academic");

            migrationBuilder.DropTable(
                name: "subjects",
                schema: "academic");

            migrationBuilder.DropTable(
                name: "education_levels",
                schema: "academic");

            migrationBuilder.DropTable(
                name: "curricula",
                schema: "academic");
        }
    }
}
