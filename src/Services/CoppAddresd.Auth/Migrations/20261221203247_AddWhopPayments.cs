using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Auth.Migrations
{
    /// <inheritdoc />
    public partial class AddWhopPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CurrentPeriodEnd",
                schema: "auth",
                table: "PaidActivations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastRenewedAt",
                schema: "auth",
                table: "PaidActivations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provider",
                schema: "auth",
                table: "PaidActivations",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "simulated");

            migrationBuilder.AddColumn<string>(
                name: "ProviderMembershipId",
                schema: "auth",
                table: "PaidActivations",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderPaymentId",
                schema: "auth",
                table: "PaidActivations",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderRefundedPaymentId",
                schema: "auth",
                table: "PaidActivations",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProviderSyncedAt",
                schema: "auth",
                table: "PaidActivations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProviderUpdatedAt",
                schema: "auth",
                table: "PaidActivations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PaidCheckoutOrders",
                schema: "auth",
                columns: table => new
                {
                    OrderId = table.Column<Guid>(type: "uuid", nullable: false),
                    Provider = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    MemberName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    Plan = table.Column<string>(type: "character varying(7)", maxLength: 7, nullable: false),
                    AmountCents = table.Column<int>(type: "integer", nullable: false),
                    Language = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: false),
                    CheckoutKeyHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    ActivationCodeHash = table.Column<byte[]>(type: "bytea", nullable: false),
                    CheckoutConfigurationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProviderPaymentId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Status = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    ReviewReason = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaidCheckoutOrders", x => x.OrderId);
                });

            migrationBuilder.CreateTable(
                name: "PaymentWebhookEvents",
                schema: "auth",
                columns: table => new
                {
                    WebhookId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ResourceId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LeaseUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentWebhookEvents", x => x.WebhookId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaidActivations_ProviderMembershipId",
                schema: "auth",
                table: "PaidActivations",
                column: "ProviderMembershipId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaidActivations_ProviderPaymentId",
                schema: "auth",
                table: "PaidActivations",
                column: "ProviderPaymentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaidCheckoutOrders_CreatedAt",
                schema: "auth",
                table: "PaidCheckoutOrders",
                column: "CreatedAt",
                filter: "\"Status\" = 'pending'");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentWebhookEvents_NextAttemptAt",
                schema: "auth",
                table: "PaymentWebhookEvents",
                column: "NextAttemptAt",
                filter: "\"NextAttemptAt\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaidCheckoutOrders",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "PaymentWebhookEvents",
                schema: "auth");

            migrationBuilder.DropIndex(
                name: "IX_PaidActivations_ProviderMembershipId",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropIndex(
                name: "IX_PaidActivations_ProviderPaymentId",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "CurrentPeriodEnd",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "LastRenewedAt",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "Provider",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "ProviderMembershipId",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "ProviderPaymentId",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "ProviderRefundedPaymentId",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "ProviderSyncedAt",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "ProviderUpdatedAt",
                schema: "auth",
                table: "PaidActivations");
        }
    }
}
