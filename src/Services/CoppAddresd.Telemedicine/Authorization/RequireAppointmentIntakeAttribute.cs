using CoppAddresd.Telemedicine.Application.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Telemedicine.Authorization;

/// <summary>
/// Pausa solo la entrada de citas nuevas después de autorización y antes del model binding.
/// Lee la configuración vigente en cada petición para permitir el rollback.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireAppointmentIntakeAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var options = context.HttpContext.RequestServices.GetRequiredService<IOptionsMonitor<TelemedicineOptions>>();
        if (options.CurrentValue.AppointmentIntakeEnabled)
            return;

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status410Gone,
            Title = "La creación de nuevas citas está deshabilitada.",
        };
        problem.Extensions["code"] = "appointment_intake_disabled";
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        context.Result = new ObjectResult(problem)
        {
            StatusCode = StatusCodes.Status410Gone,
            ContentTypes = { "application/problem+json" },
        };
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
