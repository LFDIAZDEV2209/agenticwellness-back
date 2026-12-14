using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMotor365PaceChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "engine_pace_change",
                schema: "app",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    from_day = table.Column<int>(type: "integer", nullable: false),
                    goal = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    from_pace = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    to_pace = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    previous_kcal = table.Column<int>(type: "integer", nullable: false),
                    next_kcal = table.Column<int>(type: "integer", nullable: false),
                    previous_goal_day = table.Column<int>(type: "integer", nullable: true),
                    next_goal_day = table.Column<int>(type: "integer", nullable: true),
                    plan_version = table.Column<int>(type: "integer", nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_engine_pace_change", x => x.id);
                    table.CheckConstraint("ck_motor365_pace_change_day", "from_day BETWEEN 2 AND 365");
                    table.CheckConstraint("ck_motor365_pace_change_goal", "goal IN ('LoseWeight', 'GainMuscle', 'Tone')");
                    table.CheckConstraint("ck_motor365_pace_change_kcal", "previous_kcal > 0 AND next_kcal > 0");
                    table.CheckConstraint("ck_motor365_pace_change_pace", "from_pace IN ('Slow', 'Moderate', 'Maximum') AND to_pace IN ('Slow', 'Moderate', 'Maximum') AND from_pace <> to_pace");
                    table.CheckConstraint("ck_motor365_pace_change_plan_version", "plan_version >= 1");
                    table.ForeignKey(
                        name: "FK_engine_pace_change_person_person_id",
                        column: x => x.person_id,
                        principalSchema: "app",
                        principalTable: "person",
                        principalColumn: "patient_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_engine_pace_change_person_id_changed_at",
                schema: "app",
                table: "engine_pace_change",
                columns: new[] { "person_id", "changed_at" });

            // Mismo trato que engine_pause_day: el API solo lee e inserta, cada organización ve a sus
            // pacientes y cada cambio queda auditado. Condicional porque las bases parciales de prueba
            // no instalan el rol ni las funciones de aislamiento.
            migrationBuilder.Sql("""
                DO $pace_acl$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'app_user') THEN
                        REVOKE UPDATE, DELETE, TRUNCATE ON app.engine_pace_change FROM app_user;
                        GRANT SELECT, INSERT ON app.engine_pace_change TO app_user;
                    END IF;
                    IF to_regprocedure('app.health_system()') IS NOT NULL THEN
                        ALTER TABLE app.engine_pace_change ENABLE ROW LEVEL SECURITY;
                        ALTER TABLE app.engine_pace_change FORCE ROW LEVEL SECURITY;
                        CREATE POLICY health_visible ON app.engine_pace_change
                            USING (app.health_system() OR EXISTS (
                                SELECT 1 FROM app.person p WHERE p.patient_id = engine_pace_change.person_id))
                            WITH CHECK (app.health_system() OR EXISTS (
                                SELECT 1 FROM app.person p WHERE p.patient_id = engine_pace_change.person_id));
                        CREATE POLICY health_insert ON app.engine_pace_change AS RESTRICTIVE
                            FOR INSERT WITH CHECK (app.health_can_write());
                        CREATE POLICY health_update ON app.engine_pace_change AS RESTRICTIVE
                            FOR UPDATE USING (app.health_can_write()) WITH CHECK (app.health_can_write());
                        CREATE POLICY health_delete ON app.engine_pace_change AS RESTRICTIVE
                            FOR DELETE USING (app.health_can_write());
                        CREATE TRIGGER kan155_health_changes AFTER INSERT OR UPDATE OR DELETE ON app.engine_pace_change
                            FOR EACH ROW EXECUTE FUNCTION audit.health_change('id', 'person_id', '');
                    END IF;
                END;
                $pace_acl$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "engine_pace_change",
                schema: "app");
        }
    }
}
