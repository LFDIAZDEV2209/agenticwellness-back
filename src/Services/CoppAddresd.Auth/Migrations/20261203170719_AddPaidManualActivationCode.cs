using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoppAddresd.Auth.Migrations
{
    /// <inheritdoc />
    public partial class AddPaidManualActivationCode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ActivationCodeExpiresAt",
                schema: "auth",
                table: "PaidActivations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "ActivationCodeHash",
                schema: "auth",
                table: "PaidActivations",
                type: "bytea",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ActivationCodeExpiresAt",
                schema: "auth",
                table: "PaidActivations");

            migrationBuilder.DropColumn(
                name: "ActivationCodeHash",
                schema: "auth",
                table: "PaidActivations");
        }
    }
}
