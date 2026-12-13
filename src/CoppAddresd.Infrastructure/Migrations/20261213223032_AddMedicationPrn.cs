using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMedicationPrn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "medication_prn_regimens",
                schema: "app",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    dosage = table.Column<decimal>(type: "numeric", nullable: false),
                    unit = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    min_interval_minutes = table.Column<int>(type: "integer", nullable: false),
                    max_per_day = table.Column<int>(type: "integer", nullable: false),
                    time_zone = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    start_date = table.Column<DateOnly>(type: "date", nullable: false),
                    end_date = table.Column<DateOnly>(type: "date", nullable: true),
                    reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    created_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_medication_prn_regimens", x => x.id);
                    table.UniqueConstraint("AK_medication_prn_regimens_patient_id_id", x => new { x.patient_id, x.id });
                    table.CheckConstraint("ck_prn_limits", "dosage > 0 AND min_interval_minutes > 0 AND max_per_day > 0 AND (end_date IS NULL OR end_date >= start_date)");
                    table.ForeignKey(
                        name: "FK_medication_prn_regimens_patient_profiles_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "app",
                        principalTable: "patient_profiles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "medication_prn_intakes",
                schema: "app",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    regimen_id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    local_date = table.Column<DateOnly>(type: "date", nullable: false),
                    reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: false),
                    recorded_at = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    channel = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_medication_prn_intakes", x => x.id);
                    table.ForeignKey(
                        name: "FK_medication_prn_intakes_medication_prn_regimens_patient_id_r~",
                        columns: x => new { x.patient_id, x.regimen_id },
                        principalSchema: "app",
                        principalTable: "medication_prn_regimens",
                        principalColumns: new[] { "patient_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_medication_prn_intakes_patient_id_regimen_id_local_date",
                schema: "app",
                table: "medication_prn_intakes",
                columns: new[] { "patient_id", "regimen_id", "local_date" });

            migrationBuilder.CreateIndex(
                name: "IX_medication_prn_intakes_patient_id_regimen_id_occurred_at",
                schema: "app",
                table: "medication_prn_intakes",
                columns: new[] { "patient_id", "regimen_id", "occurred_at" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_medication_prn_regimens_patient_id_name",
                schema: "app",
                table: "medication_prn_regimens",
                columns: new[] { "patient_id", "name" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "medication_prn_intakes",
                schema: "app");

            migrationBuilder.DropTable(
                name: "medication_prn_regimens",
                schema: "app");
        }
    }
}
