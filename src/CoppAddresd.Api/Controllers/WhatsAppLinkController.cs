using CoppAddresd.Application.Interfaces;
using CoppAddresd.WhatsApp.Binding;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

/// <summary>
/// Vinculación de WhatsApp desde la app (AWA-110): la persona autenticada pide un código de un
/// solo uso y lo envía al bot. Reemplaza la vinculación por documento + OTP por SMS.
/// Sin canal de WhatsApp habilitado, el estado responde <c>available=false</c> y el código 404.
/// </summary>
[ApiController, Authorize(Policy = Motor365PlanController.PatientWritePolicy)]
[Route("api/v1/people/me/whatsapp-link")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WhatsAppLinkController(IPatientScopeActor actor, IPatientScopeGuard scope, IServiceProvider services)
    : ControllerBase
{
    [HttpGet]
    [EndpointSummary("Consultar si el número de WhatsApp de la persona está vinculado")]
    public async Task<IResult> Status(CancellationToken ct)
    {
        if (actor.UserId is not { } user) return Results.Forbid();
        var patient = await scope.EnsureSelfAsync(user, ct);
        var codes = services.GetService<WhatsAppLinkCodes>();
        return Results.Ok(codes is null ? new WhatsAppLinkStatus(false, false) : await codes.StatusAsync(patient, ct));
    }

    [HttpPost("code"), RequestSizeLimit(64)]
    [EndpointSummary("Emitir un código de un solo uso para vincular WhatsApp")]
    public async Task<IResult> Issue(CancellationToken ct)
    {
        if (actor.UserId is not { } user) return Results.Forbid();
        var patient = await scope.EnsureSelfAsync(user, ct);
        var codes = services.GetService<WhatsAppLinkCodes>();
        if (codes is null) return Results.NotFound(new { error = "whatsapp_unavailable" });
        if ((await codes.StatusAsync(patient, ct)).Linked) return Results.Conflict(new { error = "already_linked" });
        var code = await codes.IssueAsync(patient, user, ct);
        return code is null ? Results.Conflict(new { error = "patient_inactive" }) : Results.Ok(code);
    }
}
