using System.Data.Common;
using System.Security.Claims;
using CoppAddresd.Application.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace CoppAddresd.Infrastructure.Persistence;

/// <summary>Contexto validado por la API para las conexiones de la petición.</summary>
public sealed class HealthTenantContext
{
    public Guid? OrganizationId { get; set; }
    public Guid? ClinicId { get; set; }
    public bool IsAuthorized { get; set; }
    public bool CanViewTenantPatients { get; set; }
    public bool TrustedService { get; set; }
    public bool SignedRead { get; set; }
}

public sealed class HealthTenantConnectionInterceptor(
    IHttpContextAccessor http, HealthTenantContext tenant, IAuditActorContext audit, IHostEnvironment? environment = null) : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (connection is not NpgsqlConnection pg) return;
        using var command = CreateCommand(pg);
        CheckDatabaseRole(command.ExecuteScalar());
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (connection is not NpgsqlConnection pg) return;
        await using var command = CreateCommand(pg);
        CheckDatabaseRole(await command.ExecuteScalarAsync(cancellationToken));
    }

    private void CheckDatabaseRole(object? bypassesRls)
    {
        if (environment?.IsProduction() == true && http.HttpContext is not null && bypassesRls is not false)
            throw new InvalidOperationException("La conexión HTTP de la API requiere un rol PostgreSQL sin SUPERUSER ni BYPASSRLS.");
    }

    private NpgsqlCommand CreateCommand(NpgsqlConnection connection)
    {
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT rolsuper OR rolbypassrls FROM pg_catalog.pg_roles WHERE rolname = current_user),
                   set_config('copp.health_mode', @mode, false),
                   set_config('copp.health_user_id', @actor, false),
                   set_config('copp.health_org_id', @org, false),
                   set_config('copp.health_clinic_id', @clinic, false),
                   set_config('copp.health_read_only', @read_only, false),
                   set_config('audit.actor_type', @actor_type, false),
                   set_config('audit.user_id', @audit_user, false),
                   set_config('audit.user_email', @email, false),
                   set_config('audit.user_role', @role, false),
                   set_config('audit.ip_address', @ip, false),
                   set_config('audit.request_id', @request, false),
                   set_config('audit.correlation_id', @correlation, false)
            """;

        var request = http.HttpContext;
        var user = request?.User;
        var mode = "deny";
        Guid? actor = null;
        if (request is null || tenant.TrustedService || tenant.SignedRead)
            mode = "system";
        else if (user?.Identity?.IsAuthenticated == true
            && Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
        {
            actor = id;
            if (user.HasClaim("aud", "app") && !user.HasClaim("aud", "erp"))
                mode = "self";
            else if (tenant.IsAuthorized && user.HasClaim("aud", "erp"))
                mode = tenant.OrganizationId is null ? "global" : "tenant";
        }

        command.Parameters.AddWithValue("mode", mode);
        command.Parameters.AddWithValue("actor", actor?.ToString() ?? "");
        command.Parameters.AddWithValue("org", tenant.OrganizationId?.ToString() ?? "");
        command.Parameters.AddWithValue("clinic", tenant.ClinicId?.ToString() ?? "");
        command.Parameters.AddWithValue("read_only", tenant.SignedRead || user?.IsInRole("Auditor") == true ? "true" : "false");
        command.Parameters.AddWithValue("actor_type", audit.ActorType.ToString().ToUpperInvariant());
        command.Parameters.AddWithValue("audit_user", audit.UserId?.ToString() ?? "");
        command.Parameters.AddWithValue("email", audit.UserEmail ?? "");
        command.Parameters.AddWithValue("role", audit.UserRole ?? "");
        command.Parameters.AddWithValue("ip", audit.IpAddress ?? "");
        command.Parameters.AddWithValue("request", audit.RequestId ?? "");
        command.Parameters.AddWithValue("correlation", audit.CorrelationId ?? "");
        return command;
    }
}
