using CoppAddresd.Application.Interfaces;
using CoppAddresd.Infrastructure.Persistence;

namespace CoppAddresd.Api.Context;

/// <summary>Adapta el contexto ERP al guard de aplicación; solo el rol Admin exceptúa alcance.</summary>
public sealed class PatientScopeActor(ICurrentContext context, IHttpContextAccessor http, HealthTenantContext? tenant = null) : IPatientScopeActor
{
    public Guid? UserId => context.UserId;
    public bool IsAdmin => http.HttpContext?.User.IsInRole("Admin") == true || tenant?.CanViewTenantPatients == true;
    public Task<Guid?> ProfessionalIdAsync(CancellationToken ct) => context.GetProfessionalIdAsync(ct);
    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct) => context.HasPermissionAsync(permission, ct);
}
