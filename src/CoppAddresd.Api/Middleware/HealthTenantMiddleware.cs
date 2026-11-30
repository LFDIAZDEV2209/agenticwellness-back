using CoppAddresd.Api.Context;
using CoppAddresd.Api.Security;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Application.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Api.Middleware;

/// <summary>Activa RLS únicamente después de comprobar el contexto solicitado con Auth.</summary>
public sealed class HealthTenantMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, ICurrentContext current, HealthTenantContext tenant)
    {
        if (http.User.Identity?.IsAuthenticated != true || current.UserId is not { } userId)
        {
            await next(http);
            return;
        }

        if (http.User.IsInRole("Auditor") && !HttpMethods.IsGet(http.Request.Method)
            && !HttpMethods.IsHead(http.Request.Method) && !HttpMethods.IsOptions(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (!http.User.HasClaim("aud", "erp") || http.User.HasClaim("aud", "app"))
        {
            await next(http);
            return;
        }

        var clinic = current.ActiveClinicId;
        var organization = current.ActiveOrganizationId;
        if ((http.Request.Headers.ContainsKey("X-Clinic-Id") && clinic is null)
            || (http.Request.Headers.ContainsKey("X-Organization-Id") && organization is null))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (clinic is null && organization is null)
        {
            tenant.IsAuthorized = http.User.IsInRole("Admin") && !http.User.IsInRole("Auditor");
            await next(http);
            return;
        }

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<AppDbContext>();
        if (clinic is { } clinicId)
        {
            var actual = await db.Clinics.AsNoTracking().Where(x => x.Id == clinicId)
                .Select(x => (Guid?)x.OrganizationId).SingleOrDefaultAsync(ct);
            if (actual is null || (organization is { } requested && requested != actual))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            organization = actual;
        }
        else if (!await db.Organizations.AsNoTracking().AnyAsync(x => x.Id == organization, ct))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var scopes = new List<ScopeEntry>();
        if (clinic is { } scopedClinic) scopes.Add(new("Clinic", scopedClinic));
        scopes.Add(new("Organization", organization));
        scopes.Add(ScopeEntry.Global);

        var auth = http.RequestServices.GetRequiredService<IScopedAuthorizationClient>();
        var permissions = await auth.GetEffectivePermissionsAsync(userId, current.SecurityStamp ?? "", scopes, ct);
        tenant.OrganizationId = organization;
        tenant.ClinicId = clinic;
        tenant.IsAuthorized = permissions.Any(IsHealthPermission)
            && (http.User.IsInRole("Admin") || await HasTenantAssignmentAsync(http, userId, scopes, ct));
        tenant.CanViewTenantPatients = tenant.IsAuthorized && permissions.Contains("Patients.View");

        await next(http);
    }

    private static async Task<bool> HasTenantAssignmentAsync(
        HttpContext http, Guid userId, IReadOnlyList<ScopeEntry> scopes, CancellationToken ct)
    {
        var client = http.RequestServices.GetRequiredService<IAuthScopedAssignmentsClient>();
        var assignments = await client.GetAsync(userId, ct);
        var localScopes = scopes.Where(scope => scope.ScopeId is not null).ToHashSet();
        return assignments.Roles.Any(role => role.IsActive && localScopes.Contains(new(role.ScopeType, role.ScopeId)))
            || assignments.Permissions.Any(permission => permission.Effect == "Grant"
                && IsHealthPermission(permission.PermissionCode)
                && localScopes.Contains(new(permission.ScopeType, permission.ScopeId)));
    }

    private static bool IsHealthPermission(string code) =>
        code == "Audit.View"
        || code.StartsWith("Patients.", StringComparison.Ordinal)
        || code.StartsWith("Documents.", StringComparison.Ordinal)
        || code.StartsWith("Appointments.", StringComparison.Ordinal)
        || code.StartsWith("ClinicalRecords.", StringComparison.Ordinal)
        || code.StartsWith("Wellness.", StringComparison.Ordinal)
        || code.StartsWith("Nutrition.", StringComparison.Ordinal)
        || code.StartsWith("Program.", StringComparison.Ordinal);
}
