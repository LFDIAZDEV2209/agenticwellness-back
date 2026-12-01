using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Auth.Migrations
{
    /// <inheritdoc />
    public partial class AddPaidSubscriptionTrace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "TrialStartedAt",
                schema: "auth",
                table: "PaidActivations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PaidActivationEmailAttempts",
                schema: "auth",
                columns: table => new
                {
                    PaymentId = table.Column<Guid>(type: "uuid", nullable: false),
                    EmailRevision = table.Column<int>(type: "integer", nullable: false),
                    Attempt = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    OccurredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaidActivationEmailAttempts", x => new { x.PaymentId, x.EmailRevision, x.Attempt });
                    table.ForeignKey(
                        name: "FK_PaidActivationEmailAttempts_PaidActivations_PaymentId",
                        column: x => x.PaymentId,
                        principalSchema: "auth",
                        principalTable: "PaidActivations",
                        principalColumn: "PaymentId",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaidActivationEmailAttempts",
                schema: "auth");

            migrationBuilder.DropColumn(
                name: "TrialStartedAt",
                schema: "auth",
                table: "PaidActivations");
        }
    }
}
