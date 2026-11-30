using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddWellnessAssessments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "wellness_assessment");

            migrationBuilder.CreateTable(
                name: "catalogs",
                schema: "wellness_assessment",
                columns: table => new
                {
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_catalogs", x => x.version);
                });

            migrationBuilder.CreateTable(
                name: "batteries",
                schema: "wellness_assessment",
                columns: table => new
                {
                    version = table.Column<int>(type: "integer", nullable: false),
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    title_es = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    title_en = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_batteries", x => new { x.version, x.id });
                    table.ForeignKey(
                        name: "FK_batteries_catalogs_version",
                        column: x => x.version,
                        principalSchema: "wellness_assessment",
                        principalTable: "catalogs",
                        principalColumn: "version",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "pauses",
                schema: "wellness_assessment",
                columns: table => new
                {
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    is_paused = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pauses", x => new { x.patient_id, x.version });
                    table.ForeignKey(
                        name: "FK_pauses_catalogs_version",
                        column: x => x.version,
                        principalSchema: "wellness_assessment",
                        principalTable: "catalogs",
                        principalColumn: "version",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_pauses_patient_profiles_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "app",
                        principalTable: "patient_profiles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "questions",
                schema: "wellness_assessment",
                columns: table => new
                {
                    version = table.Column<int>(type: "integer", nullable: false),
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    battery_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    text_es = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    text_en = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    screening_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_questions", x => new { x.version, x.id });
                    table.CheckConstraint("ck_assessment_questions_kind", "kind IN ('text', 'yes_no')");
                    table.CheckConstraint("ck_assessment_questions_screening", "screening_key IS NULL OR kind = 'yes_no'");
                    table.ForeignKey(
                        name: "FK_questions_batteries_version_battery_id",
                        columns: x => new { x.version, x.battery_id },
                        principalSchema: "wellness_assessment",
                        principalTable: "batteries",
                        principalColumns: new[] { "version", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "answers",
                schema: "wellness_assessment",
                columns: table => new
                {
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    operation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    question_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    value = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    channel = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    answered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_answers", x => new { x.patient_id, x.operation_id });
                    table.CheckConstraint("ck_assessment_answers_channel", "channel IN ('manual', 'ia')");
                    table.CheckConstraint("ck_assessment_answers_revision", "revision > 0");
                    table.ForeignKey(
                        name: "FK_answers_patient_profiles_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "app",
                        principalTable: "patient_profiles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_answers_questions_version_question_id",
                        columns: x => new { x.version, x.question_id },
                        principalSchema: "wellness_assessment",
                        principalTable: "questions",
                        principalColumns: new[] { "version", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_answers_version_question_id",
                schema: "wellness_assessment",
                table: "answers",
                columns: new[] { "version", "question_id" });

            migrationBuilder.CreateIndex(
                name: "ux_assessment_answers_revision",
                schema: "wellness_assessment",
                table: "answers",
                columns: new[] { "patient_id", "version", "question_id", "revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_assessment_batteries_position",
                schema: "wellness_assessment",
                table: "batteries",
                columns: new[] { "version", "position" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_pauses_version",
                schema: "wellness_assessment",
                table: "pauses",
                column: "version");

            migrationBuilder.CreateIndex(
                name: "ux_assessment_questions_position",
                schema: "wellness_assessment",
                table: "questions",
                columns: new[] { "version", "battery_id", "position" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_assessment_questions_screening",
                schema: "wellness_assessment",
                table: "questions",
                columns: new[] { "version", "screening_key" },
                unique: true);

            migrationBuilder.Sql(WellnessAssessmentCatalogV1.Sql);
            migrationBuilder.Sql("""
                GRANT USAGE ON SCHEMA wellness_assessment TO app_user;
                GRANT SELECT ON ALL TABLES IN SCHEMA wellness_assessment TO app_user;
                GRANT INSERT ON wellness_assessment.answers, wellness_assessment.pauses TO app_user;
                GRANT UPDATE (is_paused) ON wellness_assessment.pauses TO app_user;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "answers",
                schema: "wellness_assessment");

            migrationBuilder.DropTable(
                name: "pauses",
                schema: "wellness_assessment");

            migrationBuilder.DropTable(
                name: "questions",
                schema: "wellness_assessment");

            migrationBuilder.DropTable(
                name: "batteries",
                schema: "wellness_assessment");

            migrationBuilder.DropTable(
                name: "catalogs",
                schema: "wellness_assessment");

            migrationBuilder.Sql("DROP SCHEMA wellness_assessment;");
        }
    }
}
