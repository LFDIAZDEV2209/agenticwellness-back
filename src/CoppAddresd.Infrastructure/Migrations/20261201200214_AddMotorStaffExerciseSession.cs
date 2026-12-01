using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMotorStaffExerciseSession : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "motor_staff_exercise_session",
                schema: "app",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<int>(type: "integer", nullable: false),
                    local_date = table.Column<DateOnly>(type: "date", nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    plan_version = table.Column<int>(type: "integer", nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    exercise_ids = table.Column<string[]>(type: "text[]", nullable: false),
                    duration_minutes = table.Column<int>(type: "integer", nullable: false),
                    symptoms = table.Column<string[]>(type: "text[]", nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_motor_staff_exercise_session", x => x.id);
                    table.CheckConstraint("ck_staff_exercise_day", "day BETWEEN 1 AND 365");
                    table.CheckConstraint("ck_staff_exercise_duration", "duration_minutes BETWEEN 1 AND 1440");
                    table.CheckConstraint("ck_staff_exercise_items", "cardinality(exercise_ids) BETWEEN 1 AND 60");
                    table.CheckConstraint("ck_staff_exercise_reason", "(revision = 1 AND reason IS NULL) OR (revision > 1 AND NULLIF(btrim(reason), '') IS NOT NULL)");
                    table.CheckConstraint("ck_staff_exercise_revision", "revision > 0 AND plan_version > 0");
                    table.CheckConstraint("ck_staff_exercise_symptoms", "symptoms <@ ARRAY['mareo','hambre','fatiga','insomnio','nauseas']::text[]");
                    table.ForeignKey(
                        name: "FK_motor_staff_exercise_session_person_person_id",
                        column: x => x.person_id,
                        principalSchema: "app",
                        principalTable: "person",
                        principalColumn: "patient_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_motor_staff_exercise_session_person_id_actor_user_id_reques~",
                schema: "app",
                table: "motor_staff_exercise_session",
                columns: new[] { "person_id", "actor_user_id", "request_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_motor_staff_exercise_session_person_id_created_at_id",
                schema: "app",
                table: "motor_staff_exercise_session",
                columns: new[] { "person_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "IX_motor_staff_exercise_session_person_id_day_revision",
                schema: "app",
                table: "motor_staff_exercise_session",
                columns: new[] { "person_id", "day", "revision" },
                unique: true,
                descending: new[] { false, false, true });
            migrationBuilder.Sql("REVOKE UPDATE, DELETE, TRUNCATE ON app.motor_staff_exercise_session FROM app_user;");
            migrationBuilder.Sql("GRANT SELECT, INSERT ON app.motor_staff_exercise_session TO app_user;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE app.motor_staff_exercise_session IN ACCESS EXCLUSIVE MODE;
                DO $guard$
                BEGIN
                    IF EXISTS (SELECT 1 FROM app.motor_staff_exercise_session) THEN
                        RAISE EXCEPTION 'No se puede retirar el registro de sesiones con revisiones persistidas';
                    END IF;
                END
                $guard$;
                """);
            migrationBuilder.DropTable(
                name: "motor_staff_exercise_session",
                schema: "app");
        }
    }
}
