using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LearnersAndGuardians : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "people");

            migrationBuilder.CreateSequence(
                name: "admission_numbers",
                schema: "people");

            migrationBuilder.CreateTable(
                name: "guardians",
                schema: "people",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    county_code = table.Column<int>(type: "integer", nullable: false),
                    phone_number = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_guardians", x => x.id);
                    table.ForeignKey(
                        name: "fk_guardians_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "learners",
                schema: "people",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    admission_number = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    date_of_birth = table.Column<DateOnly>(type: "date", nullable: false),
                    curriculum = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    grade = table.Column<int>(type: "integer", nullable: false),
                    county_code = table.Column<int>(type: "integer", nullable: false),
                    subject_codes = table.Column<string[]>(type: "text[]", nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_learners", x => x.id);
                    table.ForeignKey(
                        name: "fk_learners_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_guardians_county_code",
                schema: "people",
                table: "guardians",
                column: "county_code");

            migrationBuilder.CreateIndex(
                name: "ix_guardians_user_id",
                schema: "people",
                table: "guardians",
                column: "user_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_learners_admission_number",
                schema: "people",
                table: "learners",
                column: "admission_number",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_learners_county_code",
                schema: "people",
                table: "learners",
                column: "county_code");

            migrationBuilder.CreateIndex(
                name: "ix_learners_user_id",
                schema: "people",
                table: "learners",
                column: "user_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "guardians",
                schema: "people");

            migrationBuilder.DropTable(
                name: "learners",
                schema: "people");

            migrationBuilder.DropSequence(
                name: "admission_numbers",
                schema: "people");
        }
    }
}
