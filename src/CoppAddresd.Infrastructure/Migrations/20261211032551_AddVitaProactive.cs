using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Infrastructure.Migrations
{
    /// <summary>
    /// Vita proactiva, corte 1 (openspec vita-proactiva §2.1): crea solo
    /// <c>app.vita_proactive_preferences</c> (opt-in por canal y presupuesto) y
    /// <c>app.vita_proactive_events</c> (rastro auditable AWA-170). Aditiva: no
    /// toca tablas existentes; Down elimina únicamente estas dos tablas.
    /// </summary>
    public partial class AddVitaProactive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "vita_proactive_events",
                schema: "app",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    trigger = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    topic = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    local_date = table.Column<DateOnly>(type: "date", nullable: false),
                    channel = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    decision = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    data_refs = table.Column<string>(type: "jsonb", nullable: true),
                    message_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    template_version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamptz", nullable: false, defaultValueSql: "now()"),
                    opened_at = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    replied_at = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    action_at = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    feedback = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vita_proactive_events", x => x.id);
                    table.CheckConstraint("ck_vita_proactive_events_channel", "channel IS NULL OR channel IN ('push','chat')");
                    table.CheckConstraint("ck_vita_proactive_events_decision", "decision IN ('queued','evaluating','sent','blocked','suppressed','failed')");
                    table.CheckConstraint("ck_vita_proactive_events_feedback", "feedback IS NULL OR feedback IN ('opened','replied','dismissed','mute_topic')");
                    table.CheckConstraint("ck_vita_proactive_events_trigger", "trigger IN ('plan_idle','streak_risk','measure_due','checkin_wrap','welcome_back')");
                    table.ForeignKey(
                        name: "FK_vita_proactive_events_patient_profiles_patient_id",
                        column: x => x.patient_id,
                        principalSchema: "app",
                        principalTable: "patient_profiles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "vita_proactive_preferences",
                schema: "app",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    channels = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{\"push\":false,\"chat\":false,\"whatsapp\":false,\"voice\":false}'::jsonb"),
                    max_per_day = table.Column<short>(type: "smallint", nullable: false, defaultValue: (short)2),
                    quiet_start = table.Column<TimeOnly>(type: "time", nullable: false, defaultValueSql: "'21:30'::time"),
                    quiet_end = table.Column<TimeOnly>(type: "time", nullable: false, defaultValueSql: "'08:00'::time"),
                    quiet_mode_until = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    muted_topics = table.Column<List<string>>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    consent_version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    consented_at = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    updated_at = table.Column<DateTime>(type: "timestamptz", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vita_proactive_preferences", x => x.user_id);
                    table.CheckConstraint("ck_vita_proactive_preferences_consent", "NOT enabled OR (consented_at IS NOT NULL AND consent_version IS NOT NULL)");
                    table.CheckConstraint("ck_vita_proactive_preferences_max_per_day", "max_per_day BETWEEN 0 AND 2");
                });

            migrationBuilder.CreateIndex(
                name: "ix_vita_proactive_events_created_at",
                schema: "app",
                table: "vita_proactive_events",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "IX_vita_proactive_events_patient_id",
                schema: "app",
                table: "vita_proactive_events",
                column: "patient_id");

            migrationBuilder.CreateIndex(
                name: "ix_vita_proactive_events_queued",
                schema: "app",
                table: "vita_proactive_events",
                column: "created_at",
                filter: "decision = 'queued'");

            migrationBuilder.CreateIndex(
                name: "ix_vita_proactive_events_user_created_at",
                schema: "app",
                table: "vita_proactive_events",
                columns: new[] { "user_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ux_vita_proactive_events_user_topic_day_live",
                schema: "app",
                table: "vita_proactive_events",
                columns: new[] { "user_id", "topic", "local_date" },
                unique: true,
                filter: "decision IN ('queued','evaluating','sent')");

            migrationBuilder.CreateIndex(
                name: "ix_vita_proactive_preferences_enabled",
                schema: "app",
                table: "vita_proactive_preferences",
                column: "user_id",
                filter: "enabled AND consented_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "vita_proactive_events",
                schema: "app");

            migrationBuilder.DropTable(
                name: "vita_proactive_preferences",
                schema: "app");
        }
    }
}
