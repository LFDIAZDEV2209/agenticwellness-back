using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json.Serialization;
using CoppAddresd.Application.Features.Agents.Vita;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CoppAddresd.Api.Controllers;

/// <summary>Etapa vista en el teléfono. Solo códigos: una frase no cabe en estos patrones.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record VitaPhoneVoiceEvent(
    [property: JsonRequired] Guid Id,
    [Required, RegularExpression(VitaPhoneVoiceEvent.Name)] string Stage,
    [Required, RegularExpression(VitaPhoneVoiceEvent.Name)] string Code,
    [Range(0, 1_000_000)] int Seq = 0,
    [Range(0, 3_600_000)] int? ElapsedMs = null,
    [RegularExpression(VitaPhoneVoiceEvent.Name)] string? Screen = null,
    [RegularExpression(VitaPhoneVoiceEvent.Name)] string? Tool = null)
{
    internal const string Name = "[a-z0-9_-]{1,64}";
}

/// <summary>Lote de una sesión de voz. El titular sale del JWT, nunca del cuerpo.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record VitaPhoneVoiceEvents(
    [Required, RegularExpression("[A-Za-z0-9_-]{1,36}")] string SessionId,
    [Required, MinLength(1), MaxLength(50)] IReadOnlyList<VitaPhoneVoiceEvent> Events,
    [RegularExpression(VitaVoiceEventBatch.ReleasePattern)] string? Release = null);

/// <summary>
/// Recibe del teléfono las etapas de un turno de voz y las encola para AI, que comprueba el titular y
/// el catálogo. La respuesta es la misma para una sesión propia, ajena o inexistente.
/// </summary>
[ApiController]
[Route("api/v1/vita/me/voice/events")]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class VitaVoiceEventsController(IVitaVoiceEvents? events = null) : ControllerBase
{
    /// <summary>Política de límite por paciente.</summary>
    public const string Rate = "vita-voice-events";

    /// <summary>Encola el lote. Es de mejor esfuerzo: 202 no garantiza que se guarde.</summary>
    [HttpPost]
    [RequestSizeLimit(32 * 1024)]
    [EnableRateLimiting(Rate)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public IActionResult Post([FromBody] VitaPhoneVoiceEvents request)
    {
        if (!User.HasClaim("aud", "app")
            || !Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Forbid();
        if (events is null) return NotFound();
        // El binder admite `null` dentro de la lista aunque el tipo no lo permita.
        if (request.Events.Any(e => e is null)) return BadRequest();
        events.Emit(new("app",
            [.. request.Events.Select(e => new VitaVoiceEvent(e.Id, e.Stage, e.Code, e.Seq,
                ElapsedMs: e.ElapsedMs, Screen: e.Screen, Tool: e.Tool))],
            SessionId: request.SessionId, UserId: userId, Release: request.Release));
        return Accepted();
    }
}
