using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StaffAndInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "org");

            migrationBuilder.CreateTable(
                name: "departments",
                schema: "org",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    normalized_name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_departments", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "staff_invitations",
                schema: "org",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    normalized_email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    display_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    department_id = table.Column<Guid>(type: "uuid", nullable: true),
                    job_title = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    role_keys = table.Column<string[]>(type: "text[]", nullable: false),
                    token_hash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: true),
                    invited_by = table.Column<Guid>(type: "uuid", nullable: false),
                    invited_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    accepted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_invitations", x => x.id);
                    table.ForeignKey(
                        name: "fk_staff_invitations_departments_department_id",
                        column: x => x.department_id,
                        principalSchema: "org",
                        principalTable: "departments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_staff_invitations_users_invited_by",
                        column: x => x.invited_by,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_staff_invitations_users_revoked_by",
                        column: x => x.revoked_by,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_staff_invitations_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "staff_profiles",
                schema: "org",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    department_id = table.Column<Guid>(type: "uuid", nullable: true),
                    job_title = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    invited_by = table.Column<Guid>(type: "uuid", nullable: true),
                    joined_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_staff_profiles", x => x.id);
                    table.ForeignKey(
                        name: "fk_staff_profiles_departments_department_id",
                        column: x => x.department_id,
                        principalSchema: "org",
                        principalTable: "departments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_staff_profiles_users_invited_by",
                        column: x => x.invited_by,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_staff_profiles_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_departments_normalized_name",
                schema: "org",
                table: "departments",
                column: "normalized_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_staff_invitations_department_id",
                schema: "org",
                table: "staff_invitations",
                column: "department_id");

            migrationBuilder.CreateIndex(
                name: "ix_staff_invitations_invited_by",
                schema: "org",
                table: "staff_invitations",
                column: "invited_by");

            migrationBuilder.CreateIndex(
                name: "ix_staff_invitations_normalized_email",
                schema: "org",
                table: "staff_invitations",
                column: "normalized_email");

            migrationBuilder.CreateIndex(
                name: "ix_staff_invitations_revoked_by",
                schema: "org",
                table: "staff_invitations",
                column: "revoked_by");

            migrationBuilder.CreateIndex(
                name: "ix_staff_invitations_token_hash",
                schema: "org",
                table: "staff_invitations",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_staff_invitations_user_id",
                schema: "org",
                table: "staff_invitations",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_staff_profiles_department_id",
                schema: "org",
                table: "staff_profiles",
                column: "department_id");

            migrationBuilder.CreateIndex(
                name: "ix_staff_profiles_invited_by",
                schema: "org",
                table: "staff_profiles",
                column: "invited_by");

            migrationBuilder.CreateIndex(
                name: "ix_staff_profiles_user_id",
                schema: "org",
                table: "staff_profiles",
                column: "user_id",
                unique: true);

            // Anyone who already holds a staff role (the bootstrap Super Admin) becomes a staff member.
            migrationBuilder.Sql("""
                INSERT INTO org.staff_profiles (id, user_id, department_id, job_title, invited_by, joined_at, created_at, updated_at)
                SELECT gen_random_uuid(), u.id, NULL, NULL, NULL, now(), now(), now()
                FROM identity.users u
                WHERE EXISTS (
                    SELECT 1 FROM access.user_roles ur JOIN access.roles r ON r.id = ur.role_id
                    WHERE ur.user_id = u.id AND r.kind = 'Staff')
                AND NOT EXISTS (SELECT 1 FROM org.staff_profiles p WHERE p.user_id = u.id);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "staff_invitations",
                schema: "org");

            migrationBuilder.DropTable(
                name: "staff_profiles",
                schema: "org");

            migrationBuilder.DropTable(
                name: "departments",
                schema: "org");
        }
    }
}
