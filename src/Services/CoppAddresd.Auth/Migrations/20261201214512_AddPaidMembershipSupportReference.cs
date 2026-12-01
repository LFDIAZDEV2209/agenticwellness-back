using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Auth.Migrations
{
    /// <inheritdoc />
    public partial class AddPaidMembershipSupportReference : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateSequence(
                name: "PaidActivationSupportReference",
                schema: "auth",
                startValue: 100000L);

            migrationBuilder.AddColumn<string>(
                name: "MemberName",
                schema: "auth",
                table: "PaidActivations",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SupportReference",
                schema: "auth",
                table: "PaidActivations",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValueSql: "'AW-' || nextval('auth.\"PaidActivationSupportReference\"'::regclass)::text");

            migrationBuilder.CreateIndex(
                name: "IX_PaidActivations_SupportReference",
                schema: "auth",
                table: "PaidActivations",
                column: "SupportReference",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PaidActivations_SupportReference",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "MemberName",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "SupportReference",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropSequence(
                name: "PaidActivationSupportReference",
                schema: "auth");
        }
    }
}
