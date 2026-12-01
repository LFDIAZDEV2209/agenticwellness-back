using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMotorPrivateFollowUp : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "motor_follow_up",
                schema: "app",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    text = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    channel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_motor_follow_up", x => x.id);
                    table.ForeignKey(
                        name: "FK_motor_follow_up_person_person_id",
                        column: x => x.person_id,
                        principalSchema: "app",
                        principalTable: "person",
                        principalColumn: "patient_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_motor_follow_up_person_id_created_at_id",
                schema: "app",
                table: "motor_follow_up",
                columns: new[] { "person_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ux_motor_follow_up_request",
                schema: "app",
                table: "motor_follow_up",
                columns: new[] { "person_id", "actor_user_id", "request_id" },
                unique: true);

            // El API consume solo lectura e inserción. No conceder edición ni borrado al rol de ejecución.
            migrationBuilder.Sql("GRANT SELECT, INSERT ON app.motor_follow_up TO app_user;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "motor_follow_up",
                schema: "app");
        }
    }
}
