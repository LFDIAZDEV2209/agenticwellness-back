using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMotor365ContentBundles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "content_kind",
                schema: "erp",
                table: "motor365_parameter_drafts",
                type: "character varying(24)",
                maxLength: 24,
                nullable: false,
                defaultValue: "parameters");

            migrationBuilder.AddColumn<int>(
                name: "content_version",
                schema: "erp",
                table: "motor365_parameter_drafts",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_motor365_parameter_drafts_content_kind_content_version",
                schema: "erp",
                table: "motor365_parameter_drafts",
                columns: new[] { "content_kind", "content_version" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_motor365_parameter_drafts_content_kind_content_version",
                schema: "erp",
                table: "motor365_parameter_drafts");

            migrationBuilder.DropColumn(
                name: "content_kind",
                schema: "erp",
                table: "motor365_parameter_drafts");

            migrationBuilder.DropColumn(
                name: "content_version",
                schema: "erp",
                table: "motor365_parameter_drafts");
        }
    }
}
