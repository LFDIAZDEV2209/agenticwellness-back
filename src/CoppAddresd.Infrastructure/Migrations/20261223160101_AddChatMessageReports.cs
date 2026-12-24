using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChatMessageReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "chat_message_reports",
                schema: "app",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    execution_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    reason = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    source = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    comment = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    reply_text = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "open"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_chat_message_reports", x => x.id);
                    table.CheckConstraint("ck_chat_message_reports_comment", "comment IS NULL OR char_length(comment) BETWEEN 1 AND 1000");
                    table.CheckConstraint("ck_chat_message_reports_reason", "reason IN ('offensive', 'unsafe', 'inaccurate', 'other')");
                    table.CheckConstraint("ck_chat_message_reports_reply_text", "char_length(reply_text) BETWEEN 1 AND 4000");
                    table.CheckConstraint("ck_chat_message_reports_source", "source IN ('text', 'voice')");
                    table.CheckConstraint("ck_chat_message_reports_status", "status IN ('open', 'reviewed', 'dismissed')");
                });

            migrationBuilder.CreateIndex(
                name: "ix_chat_message_reports_status_created_at",
                schema: "app",
                table: "chat_message_reports",
                columns: new[] { "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_chat_message_reports_user_id_created_at",
                schema: "app",
                table: "chat_message_reports",
                columns: new[] { "user_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ux_chat_message_reports_user_execution_reason",
                schema: "app",
                table: "chat_message_reports",
                columns: new[] { "user_id", "execution_id", "reason" },
                unique: true,
                filter: "execution_id IS NOT NULL");

            // FK hacia auth."Users" (creada por SQL, patrón device_tokens): la tabla
            // vive en el schema auth y la gestiona el Auth Service (otro DbContext).
            // ON DELETE CASCADE: al eliminar la cuenta se borran sus reportes
            // (texto de la respuesta de la IA y comentario incluidos).
            migrationBuilder.Sql("""
                ALTER TABLE app.chat_message_reports
                    ADD CONSTRAINT fk_chat_message_reports_user_id
                    FOREIGN KEY (user_id) REFERENCES auth."Users" ("Id")
                    ON DELETE CASCADE;
                """);

            // Permisos mínimos para el rol de la aplicación (convención app_user):
            // la API solo inserta y consulta (conteo / deduplicación). La revisión
            // de reportes se hace con un rol administrativo.
            migrationBuilder.Sql("""
                GRANT SELECT, INSERT ON app.chat_message_reports TO app_user;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE app.chat_message_reports DROP CONSTRAINT IF EXISTS fk_chat_message_reports_user_id;
                """);

            migrationBuilder.DropTable(
                name: "chat_message_reports",
                schema: "app");
        }
    }
}
