using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Phronesis.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Safeguarding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "safeguarding");

            migrationBuilder.CreateSequence(
                name: "concern_numbers",
                schema: "safeguarding");

            migrationBuilder.AddColumn<bool>(
                name: "takedown_is_final",
                schema: "content",
                table: "resources",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "takedown_reason",
                schema: "content",
                table: "resources",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "taken_down_at",
                schema: "content",
                table: "resources",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "taken_down_by",
                schema: "content",
                table: "resources",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "taken_down_from",
                schema: "content",
                table: "resources",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "concerns",
                schema: "safeguarding",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<long>(type: "bigint", nullable: false),
                    subject = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    subject_id = table.Column<Guid>(type: "uuid", nullable: true),
                    subject_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    excerpt = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    raised_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    description = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    raised_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    severity = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    assignee_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    pick_up_due = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    picked_up_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    escalated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    outcome = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    closed_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_concerns", x => x.id);
                    table.ForeignKey(
                        name: "fk_concerns_users_assignee_user_id",
                        column: x => x.assignee_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_concerns_users_closed_by_user_id",
                        column: x => x.closed_by_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_concerns_users_raised_by_user_id",
                        column: x => x.raised_by_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_concerns_users_subject_user_id",
                        column: x => x.subject_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "teacher_blocks",
                schema: "safeguarding",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    learner_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    teacher_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    blocked_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    blocked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_teacher_blocks", x => x.id);
                    table.ForeignKey(
                        name: "fk_teacher_blocks_users_blocked_by_user_id",
                        column: x => x.blocked_by_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_teacher_blocks_users_learner_user_id",
                        column: x => x.learner_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_teacher_blocks_users_teacher_user_id",
                        column: x => x.teacher_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "concern_records",
                schema: "safeguarding",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    concern_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    text = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_concern_records", x => x.id);
                    table.ForeignKey(
                        name: "fk_concern_records_concerns_concern_id",
                        column: x => x.concern_id,
                        principalSchema: "safeguarding",
                        principalTable: "concerns",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_concern_records_users_by_user_id",
                        column: x => x.by_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "restrictions",
                schema: "safeguarding",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    concern_id = table.Column<Guid>(type: "uuid", nullable: true),
                    imposed_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    starts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ends_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lifted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lifted_by_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_restrictions", x => x.id);
                    table.ForeignKey(
                        name: "fk_restrictions_concerns_concern_id",
                        column: x => x.concern_id,
                        principalSchema: "safeguarding",
                        principalTable: "concerns",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_restrictions_users_imposed_by_user_id",
                        column: x => x.imposed_by_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_restrictions_users_lifted_by_user_id",
                        column: x => x.lifted_by_user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_restrictions_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_resources_taken_down_at",
                schema: "content",
                table: "resources",
                column: "taken_down_at",
                filter: "taken_down_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_concern_records_by_user_id",
                schema: "safeguarding",
                table: "concern_records",
                column: "by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_concern_records_concern_id_at",
                schema: "safeguarding",
                table: "concern_records",
                columns: new[] { "concern_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_concerns_assignee_user_id",
                schema: "safeguarding",
                table: "concerns",
                column: "assignee_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_concerns_closed_by_user_id",
                schema: "safeguarding",
                table: "concerns",
                column: "closed_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_concerns_number",
                schema: "safeguarding",
                table: "concerns",
                column: "number",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_concerns_raised_by_user_id",
                schema: "safeguarding",
                table: "concerns",
                column: "raised_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_concerns_status_pick_up_due",
                schema: "safeguarding",
                table: "concerns",
                columns: new[] { "status", "pick_up_due" });

            migrationBuilder.CreateIndex(
                name: "ix_concerns_subject_id",
                schema: "safeguarding",
                table: "concerns",
                column: "subject_id",
                unique: true,
                filter: "subject = 'Class'");

            migrationBuilder.CreateIndex(
                name: "ix_concerns_subject_user_id",
                schema: "safeguarding",
                table: "concerns",
                column: "subject_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_restrictions_concern_id",
                schema: "safeguarding",
                table: "restrictions",
                column: "concern_id");

            migrationBuilder.CreateIndex(
                name: "ix_restrictions_imposed_by_user_id",
                schema: "safeguarding",
                table: "restrictions",
                column: "imposed_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_restrictions_lifted_by_user_id",
                schema: "safeguarding",
                table: "restrictions",
                column: "lifted_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_restrictions_user_id_kind",
                schema: "safeguarding",
                table: "restrictions",
                columns: new[] { "user_id", "kind" });

            migrationBuilder.CreateIndex(
                name: "ix_teacher_blocks_blocked_by_user_id",
                schema: "safeguarding",
                table: "teacher_blocks",
                column: "blocked_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_teacher_blocks_learner_user_id_teacher_user_id",
                schema: "safeguarding",
                table: "teacher_blocks",
                columns: new[] { "learner_user_id", "teacher_user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_teacher_blocks_teacher_user_id",
                schema: "safeguarding",
                table: "teacher_blocks",
                column: "teacher_user_id");

            // Concerns already raised from classes join the same workspace.
            migrationBuilder.Sql("""
                INSERT INTO safeguarding.concerns (id, number, subject, subject_id, subject_user_id, excerpt, raised_by_user_id, description, raised_at, severity, status,
                    assignee_user_id, pick_up_due, picked_up_at, outcome, closed_by_user_id, closed_at, created_at, updated_at)
                SELECT gen_random_uuid(), nextval('safeguarding.concern_numbers'), 'Class', i.id, CASE WHEN i.raised_by = 'Learner' THEN i.teacher_user_id END,
                    (SELECT o.title FROM classes.offerings o WHERE o.id = i.offering_id), i.raised_by_user_id, i.description, i.raised_at, 'High',
                    CASE WHEN i.status = 'Open' THEN 'New' ELSE 'Closed' END, i.resolved_by_user_id, i.raised_at + INTERVAL '4 hours', i.resolved_at,
                    CASE i.status WHEN 'Upheld' THEN 'ActionTaken' WHEN 'Dismissed' THEN 'NoActionNeeded' END, i.resolved_by_user_id, i.resolved_at, i.raised_at, i.raised_at
                FROM classes.incidents i
                WHERE i.kind = 'Concern'
                ORDER BY i.raised_at;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "concern_records",
                schema: "safeguarding");

            migrationBuilder.DropTable(
                name: "restrictions",
                schema: "safeguarding");

            migrationBuilder.DropTable(
                name: "teacher_blocks",
                schema: "safeguarding");

            migrationBuilder.DropTable(
                name: "concerns",
                schema: "safeguarding");

            migrationBuilder.DropIndex(
                name: "ix_resources_taken_down_at",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "takedown_is_final",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "takedown_reason",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "taken_down_at",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "taken_down_by",
                schema: "content",
                table: "resources");

            migrationBuilder.DropColumn(
                name: "taken_down_from",
                schema: "content",
                table: "resources");

            migrationBuilder.DropSequence(
                name: "concern_numbers",
                schema: "safeguarding");
        }
    }
}
