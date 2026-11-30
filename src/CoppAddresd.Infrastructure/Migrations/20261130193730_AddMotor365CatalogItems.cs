using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMotor365CatalogItems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "catalog_motor365_items",
                schema: "app",
                columns: table => new
                {
                    kind = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false, collation: "C"),
                    code = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false, collation: "C"),
                    content_json = table.Column<string>(type: "jsonb", nullable: false),
                    media_id = table.Column<Guid>(type: "uuid", nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_catalog_motor365_items", x => new { x.kind, x.code });
                    table.CheckConstraint("ck_catalog_motor365_kind", "kind IN ('food-catalog', 'exercise-catalog')");
                    table.CheckConstraint("ck_catalog_motor365_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_catalog_motor365_items_media_items_media_id",
                        column: x => x.media_id,
                        principalSchema: "app",
                        principalTable: "media_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_catalog_motor365_items_media_id",
                schema: "app",
                table: "catalog_motor365_items",
                column: "media_id");

            migrationBuilder.Sql("""
                GRANT SELECT, INSERT, UPDATE, DELETE ON app.catalog_motor365_items TO app_user;
                CREATE TRIGGER catalog_motor365_items_audit
                AFTER INSERT OR UPDATE OR DELETE ON app.catalog_motor365_items
                FOR EACH ROW EXECUTE FUNCTION audit.audit_trigger_function('code');
                """);

            // Copia congelada de los accesores v5.2. Una versión futura del motor no altera esta migración.
            using var stream = typeof(AddMotor365CatalogItems).Assembly.GetManifestResourceStream(
                "CoppAddresd.Infrastructure.Migrations.Wellness365-v52-catalog-seed.jsonl")
                ?? throw new InvalidOperationException("No se encontró la semilla de catálogos v5.2.");
            using var reader = new System.IO.StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var row = document.RootElement;
                migrationBuilder.InsertData(
                    schema: "app", table: "catalog_motor365_items",
                    columns: ["kind", "code", "content_json", "version", "updated_at"],
                    columnTypes: ["character varying(24)", "character varying(60)", "jsonb", "integer", "timestamp with time zone"],
                    values: [row.GetProperty("kind").GetString(), row.GetProperty("code").GetString(),
                        row.GetProperty("content").GetRawText(), 1, new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero)]);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "catalog_motor365_items",
                schema: "app");
        }
    }
}
