using System.Security.Claims;
using System.Text.Json.Serialization;
using CoppAddresd.Application.Features.Agents.Vita;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Internal;

/// <summary>El servicio interno publica únicamente para una sesión ya abierta por el dispositivo.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PilotPublication(string SessionId, int PlanVersion, long Revision, PilotStep[] Steps);

/// <summary>Consulta mínima sin valores del formulario.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PilotContextRequest(string SessionId);

/// <summary>Canal auxiliar privado. La clave interna nunca llega al cliente.</summary>
[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class VitaPilotController(IConfiguration configuration) : ControllerBase
{
    private VitaPilot? Pilot => configuration.GetValue<bool>("Vita:PilotEnabled") &&
        configuration.GetValue<bool>("Vita:InternalEnabled") && configuration.GetValue<bool>("Vita:CaptureEnabled")
        ? HttpContext.RequestServices.GetService<VitaPilot>() : null;

    [Authorize]
    [HttpPost("api/v1/vita/me/pilot")]
    public async Task<IActionResult> Device(PilotInput input, CancellationToken ct)
    {
        if (!User.HasClaim("aud", "app") ||
            !Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var user)) return Forbid();
        if (Pilot is not { } pilot) return NotFound();
        if (input.Operation is not ("start" or "cancel" or "read" or "screen" or "mounted" or "ready")
            || input.Revision < 0) return BadRequest();
        var frame = await pilot.ExchangeAsync(user, input, ct);
        return frame is null ? NoContent() : Ok(frame);
    }

    /// <summary>Suscripción SSE de un evento con cursor y latido. Sin tokens en la URL.</summary>
    [Authorize]
    [HttpPost("api/v1/vita/me/pilot/events")]
    public async Task<IActionResult> Events(PilotInput input, CancellationToken ct)
    {
        if (!User.HasClaim("aud", "app") ||
            !Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var user)) return Forbid();
        if (Pilot is not { } pilot) return NotFound();
        if (input.Operation != "events" || input.Revision <= 0) return BadRequest();
        var frame = await pilot.ExchangeAsync(user, input, ct);
        Response.Headers["X-Accel-Buffering"] = "no";
        var data = frame is null ? ": keepalive" :
            "data: " + System.Text.Json.JsonSerializer.Serialize(frame, System.Text.Json.JsonSerializerOptions.Web);
        return Content(data + "\n\n", "text/event-stream");
    }

    [AllowAnonymous, RequireAiInternalKey]
    [HttpPost("api/v1/internal/vita/pilot/context")]
    public async Task<IActionResult> Context([FromQuery] Guid userId, PilotContextRequest input, CancellationToken ct)
    {
        if (Pilot is not { } pilot) return NotFound();
        var frame = await pilot.ExchangeAsync(userId, new(input.SessionId, "context", 0), ct);
        return frame is null ? NoContent() : Ok(new { frame.PlanVersion, frame.Revision, frame.Screen,
            frame.Ready, frame.SupportsBatch });
    }

    [AllowAnonymous, RequireAiInternalKey]
    [HttpPost("api/v1/internal/vita/pilot/publish")]
    public async Task<IActionResult> Publish([FromQuery] Guid userId, PilotPublication input, CancellationToken ct)
    {
        if (Pilot is not { } pilot) return NotFound();
        if (input.PlanVersion != 1 || !PilotRules.Valid(input.Steps, batch: true)) return BadRequest();
        var frame = await pilot.ExchangeAsync(userId, new(input.SessionId, "publish", input.Revision), ct, input.Steps);
        return Ok(new { frame!.Revision });
    }
}
