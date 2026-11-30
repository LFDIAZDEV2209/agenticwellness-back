using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoppAddresd.Infrastructure.Migrations;

/// <summary>Habilita la purga de los eventos del piloto desde Auth.</summary>
[DbContext(typeof(AppDbContext))]
[Migration("20261130183000_GrantPilotAnalyticsDelete")]
public sealed class GrantPilotAnalyticsDelete : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("GRANT DELETE ON analytics.pilot_events TO app_user;");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("REVOKE DELETE ON analytics.pilot_events FROM app_user;");
}
