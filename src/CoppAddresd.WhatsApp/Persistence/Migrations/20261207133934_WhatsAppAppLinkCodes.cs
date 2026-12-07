using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.WhatsApp.Persistence.Migrations
{
    /// <summary>
    /// AWA-110: vinculación de WhatsApp con un código emitido en la app, sin documento ni SMS.
    /// <list type="bullet">
    /// <item><c>whatsapp.link_codes</c>: solo el hash SHA-256 del código, un uso, vence a los 10 minutos.</item>
    /// <item><c>binding_sessions.code_attempts_at</c>: intentos de canje de la última hora por número (máx. 5).</item>
    /// </list>
    /// Aditiva: no toca datos existentes.
    /// </summary>
    public partial class WhatsAppAppLinkCodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset[]>(
                name: "code_attempts_at",
                schema: "whatsapp",
                table: "binding_sessions",
                type: "timestamp with time zone[]",
                nullable: false,
                defaultValueSql: "ARRAY[]::timestamptz[]");

            migrationBuilder.CreateTable(
                name: "link_codes",
                schema: "whatsapp",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    patient_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    first_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_link_codes", x => x.id);
                    table.CheckConstraint("ck_link_codes_hash", "octet_length(code_hash) = 32");
                });

            migrationBuilder.CreateIndex(
                name: "IX_link_codes_code_hash",
                schema: "whatsapp",
                table: "link_codes",
                column: "code_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_link_codes_patient_id",
                schema: "whatsapp",
                table: "link_codes",
                column: "patient_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "link_codes",
                schema: "whatsapp");

            migrationBuilder.DropColumn(
                name: "code_attempts_at",
                schema: "whatsapp",
                table: "binding_sessions");
        }
    }
}
