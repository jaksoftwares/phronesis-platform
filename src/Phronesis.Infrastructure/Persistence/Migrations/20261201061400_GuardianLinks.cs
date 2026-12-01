using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GuardianLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "guardian_links",
                schema: "people",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    learner_id = table.Column<Guid>(type: "uuid", nullable: true),
                    guardian_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    initiator = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    relationship = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    is_primary_payer = table.Column<bool>(type: "boolean", nullable: false),
                    can_see_progress = table.Column<bool>(type: "boolean", nullable: false),
                    can_see_attendance = table.Column<bool>(type: "boolean", nullable: false),
                    can_see_payments = table.Column<bool>(type: "boolean", nullable: false),
                    consent_given_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    consent_version = table.Column<int>(type: "integer", nullable: true),
                    invited_email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: true),
                    token_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: true),
                    invited_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    accepted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_guardian_links", x => x.id);
                    table.ForeignKey(
                        name: "fk_guardian_links_learner_profile_learner_id",
                        column: x => x.learner_id,
                        principalSchema: "people",
                        principalTable: "learners",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_guardian_links_users_guardian_user_id",
                        column: x => x.guardian_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_guardian_links_guardian_user_id",
                schema: "people",
                table: "guardian_links",
                column: "guardian_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_guardian_links_learner_id",
                schema: "people",
                table: "guardian_links",
                column: "learner_id");

            migrationBuilder.CreateIndex(
                name: "ix_guardian_links_learner_id_guardian_user_id",
                schema: "people",
                table: "guardian_links",
                columns: new[] { "learner_id", "guardian_user_id" },
                unique: true,
                filter: "status = 'Active'");

            migrationBuilder.CreateIndex(
                name: "ix_guardian_links_token_hash",
                schema: "people",
                table: "guardian_links",
                column: "token_hash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "guardian_links",
                schema: "people");
        }
    }
}
