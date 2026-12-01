using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Auth.Security;

internal sealed record ErpRoleRestrictions(bool IsAdministrative, bool ReadOnly)
{
    internal const string MfaClaim = "erp_mfa";

    private static readonly string[] AdminRoles = ["Admin", "clinical_admin", "OrganizationAdmin", "ClinicAdmin"];

    public bool RequiresMfa(AuthSettings settings) =>
        IsAdministrative && settings.Mfa.EnforceAdministrative;

    public static async Task<ErpRoleRestrictions> ResolveAsync(
        AuthDbContext db, Guid userId, IEnumerable<string> globalRoles, CancellationToken ct)
    {
        var scopedRoles = await db.ScopedRoleAssignments.AsNoTracking()
            .Where(x => x.UserId == userId && x.Role.IsActive
                && (AdminRoles.Contains(x.Role.Name!) || x.Role.Name == "Auditor"))
            .Select(x => x.Role.Name!)
            .Distinct().ToListAsync(ct);
        var roles = globalRoles.Concat(scopedRoles).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new(AdminRoles.Any(roles.Contains), roles.Contains("Auditor"));
    }
}
