using System.ComponentModel.DataAnnotations;
using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Application.Interfaces;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

/// <summary>
/// Autoservicio del paciente para Vita proactiva: preferencias/opt-in por
/// canal y feedback sobre cada mensaje («No más de esto»). El usuario sale
/// siempre del JWT (audiencia <c>app</c>); nunca se acepta un id del cliente.
/// Orquestación pura: la validación vive en los validadores FluentValidation.
/// </summary>
[ApiController, Authorize(Policy = Motor365PlanController.PatientWritePolicy)]
[Route("api/v1/people/me/vita-proactive")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class VitaProactiveController(ISender sender, IPatientScopeActor actor) : ControllerBase
{
    /// <summary>Preferencias actuales (valores por defecto sin opt-in si nunca se guardaron).</summary>
    [HttpGet("preferences")]
    public async Task<ActionResult<VitaProactivePreferencesDto>> Get(CancellationToken ct) =>
        actor.UserId is { } user ? Ok(await sender.Send(new GetVitaProactivePreferencesQuery(user), ct)) : Forbid();

    /// <summary>Reemplaza las preferencias. Activar exige <c>consentVersion</c> vigente.</summary>
    [HttpPut("preferences"), RequestSizeLimit(4096)]
    public async Task<ActionResult<VitaProactivePreferencesDto>> Put(
        [FromBody] VitaProactivePreferencesInput input, CancellationToken ct) =>
        actor.UserId is { } user
            ? Ok(await sender.Send(new UpdateVitaProactivePreferencesCommand(user, input), ct))
            : Forbid();

    /// <summary>Feedback sobre un evento propio: opened | replied | dismissed | mute_topic.</summary>
    [HttpPost("events/{id:guid}/feedback"), RequestSizeLimit(1024)]
    public async Task<IActionResult> Feedback(Guid id, [FromBody] FeedbackInput input, CancellationToken ct)
    {
        if (actor.UserId is not { } user) return Forbid();
        var found = await sender.Send(new RecordVitaProactiveFeedbackCommand(user, id, input.Kind), ct);
        return found ? NoContent() : NotFound();
    }

    public sealed record FeedbackInput([Required, StringLength(16)] string Kind);
}
