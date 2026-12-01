using CoppAddresd.Api.Authorization;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Api.Middleware;

/// <summary>Registra la lectura clínica antes de empezar a enviar el resultado.</summary>
public sealed class HealthAccessAuditFilter(AppDbContext db, HealthTenantContext tenant) : IAsyncResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (http.User.Identity?.IsAuthenticated == true
            && (tenant.IsAuthorized || http.User.HasClaim("aud", "app"))
            && (context.Result as IStatusCodeActionResult)?.StatusCode is not (>= 300)
            && context.ActionDescriptor is ControllerActionDescriptor action
            && (HttpMethods.IsGet(http.Request.Method) || IsExport(action))
            && IsHealthAction(action))
        {
            var ct = http.RequestAborted;
            var route = context.RouteData.Values;
            Guid? patientId = null;
            foreach (var name in new[] { "patientId", "personId", "id" })
            {
                if (!Guid.TryParse(route.GetValueOrDefault(name)?.ToString(), out var id)) continue;
                patientId = id;
                break;
            }

            var clinicId = patientId is { } patient
                ? await db.PatientProfiles.AsNoTracking().Where(p => p.Id == patient)
                    .Select(p => p.ClinicId).SingleOrDefaultAsync(ct)
                : null;
            var resource = $"{action.ControllerName}.{action.ActionName}";
            var resourceId = patientId?.ToString() ?? action.AttributeRouteInfo?.Template ?? resource;
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT audit.record_health_access({resource}, {resourceId}, {clinicId}::uuid)", ct);
        }

        await next();
    }

    private static bool IsExport(ControllerActionDescriptor action) =>
        (action.ControllerTypeInfo.AsType() == typeof(Motor365TimelineController) && action.ActionName == "Export")
        || (action.ControllerTypeInfo.AsType() == typeof(ProgramController) && action.ActionName == "ExportBiometriaCsv");

    private static bool IsHealthAction(ControllerActionDescriptor action) =>
        IsExport(action) || action.MethodInfo.IsDefined(typeof(PatientScopeAttribute), inherit: true)
        || action.ControllerTypeInfo.AsType() == typeof(AuditController)
        || action.ControllerTypeInfo.AsType() == typeof(PatientsController)
        || action.ControllerTypeInfo.AsType() == typeof(Motor365PlanController)
        || action.ControllerTypeInfo.AsType() == typeof(Motor365TimelineController)
        || action.ControllerTypeInfo.AsType() == typeof(Year365ReportController)
        || (action.ControllerTypeInfo.AsType() == typeof(Motor365Controller)
            && action.ActionName is not ("Health" or "GetFoods" or "GetExercises"));
}
