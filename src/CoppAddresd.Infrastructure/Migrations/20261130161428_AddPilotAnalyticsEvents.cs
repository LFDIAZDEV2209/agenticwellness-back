using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPilotAnalyticsEvents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "analytics");

            migrationBuilder.CreateTable(
                name: "pilot_events",
                schema: "analytics",
                columns: table => new
                {
                    subject = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    event_name = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    step = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    measurement_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    source = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    module = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pilot_events", x => new { x.subject, x.event_id, x.occurred_at });
                });

            migrationBuilder.CreateIndex(
                name: "ix_pilot_events_occurred_at",
                schema: "analytics",
                table: "pilot_events",
                column: "occurred_at");

            migrationBuilder.Sql("""
                GRANT USAGE ON SCHEMA analytics TO app_user;
                GRANT SELECT, INSERT ON analytics.pilot_events TO app_user;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pilot_events",
                schema: "analytics");
        }
    }
}
