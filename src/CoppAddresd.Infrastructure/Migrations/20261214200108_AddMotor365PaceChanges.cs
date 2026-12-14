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
