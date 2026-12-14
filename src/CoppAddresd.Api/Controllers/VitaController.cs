using System.Security.Claims;
using CoppAddresd.Application.Features.Agents.Vita;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[System.Text.Json.Serialization.JsonUnmappedMemberHandlingAttribute(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record VitaPatientConfirmation(string ProposalId, bool Confirmed, bool ConfirmedUnusual = false);

/// <summary>Identificador protegido en cuerpo para que nunca aparezca en una URL.</summary>
[System.Text.Json.Serialization.JsonUnmappedMemberHandlingAttribute(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record VitaReceiptLookup(string ProposalId);

/// <summary>Fachada de Vita para el paciente autenticado; no acepta identidades del cliente.</summary>
[ApiController]
[Route("api/v1/vita/me")]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class VitaController(ISender sender, IConfiguration configuration) : ControllerBase
{
    private Guid? UserId => User.HasClaim("aud", "app")
        && Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    [HttpGet("/api/v1/vita/nudges")]
    public async Task<IActionResult> Nudge([FromQuery] string screen, CancellationToken ct)
    {
        if (UserId is not { } user) return Forbid();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var service = HttpContext.RequestServices.GetRequiredService<CoppAddresd.Application.Features.Chat.IVitaNudges>();
            var module = screen switch
            {
                "diet" => "wellness-diet",
                "prof" => "profile",
                _ => screen
            };
            var nudge = await service.ReadAsync(user, module, budget.Token);
            return nudge is null ? NoContent() : Ok(nudge);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return NoContent();
        }
    }

    /// <summary>Consulta de solo lectura tras una interrupción o pérdida de respuesta.</summary>
    [HttpPost("capture/receipt")]
    public async Task<ActionResult<VitaCaptureReceiptDto>> Receipt(
        [FromBody] VitaReceiptLookup request, CancellationToken ct)
    {
        if (UserId is not { } userId) return Forbid();
        if (!configuration.GetValue<bool>("Vita:InternalEnabled") ||
            !configuration.GetValue<bool>("Vita:CaptureEnabled") ||
            !configuration.GetValue<bool>("Vita:PilotEnabled")) return NotFound();
        if (string.IsNullOrWhiteSpace(request.ProposalId) ||
            request.ProposalId.Length > VitaCaptureRules.MaxTokenLength) return BadRequest();
        var receipt = await sender.Send(new FindVitaReceipt(userId, request.ProposalId), ct);
        return receipt is null ? NoContent() : Ok(receipt);
    }

    /// <summary>El botón y la voz confirman la misma propuesta protegida y comparten el recibo.</summary>
    [HttpPost("capture/confirm")]
    public async Task<ActionResult<VitaCaptureReceiptDto>> ConfirmCapture(
        [FromBody] VitaPatientConfirmation request, CancellationToken ct)
    {
        if (UserId is not { } userId) return Forbid();
        if (!configuration.GetValue<bool>("Vita:InternalEnabled") || !configuration.GetValue<bool>("Vita:CaptureEnabled"))
            return NotFound();
        if (!request.Confirmed || string.IsNullOrWhiteSpace(request.ProposalId) || request.ProposalId.Length > VitaCaptureRules.MaxTokenLength)
            return BadRequest();
        var tokens = HttpContext.RequestServices.GetRequiredService<IVitaCaptureProposalTokens>();
        var original = tokens.Unprotect(request.ProposalId);
        if (original.UserId != userId || original.Channel is not ("vita_chat" or "vita_voice")) return Forbid();
        var input = new ConfirmVitaCaptureRequest(request.ProposalId, original.Channel, original.TurnId,
            request.Confirmed, request.ConfirmedUnusual);
        return Ok(await sender.Send(new ConfirmVitaCaptureCommand(userId, input), ct));
    }

    /// <summary>Lee una capacidad actual, sin completar tareas ni materializar contenido.</summary>
    [HttpGet("context")]
    [ProducesResponseType(typeof(VitaContextDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<VitaContextDto>> Context(CancellationToken ct,
        [FromQuery] string scope = "day", [FromQuery] string? resourceVersion = null)
    {
        if (UserId is not { } userId) return Forbid();
        var result = await sender.Send(new GetVitaContextQuery(userId, scope, resourceVersion), ct);
        return StatusCode(VitaHttpStatus.For(result.Status), result);
    }

    /// <summary>Especialistas publicados activos para todo paciente autorizado; sin prompts ni herramientas.</summary>
    [HttpGet("agents")]
    public async Task<ActionResult<IReadOnlyList<VitaAgentDto>>> Agents(CancellationToken ct)
    {
        if (UserId is not { } userId) return Forbid();
        return Ok(await sender.Send(new GetVitaAgentsQuery(userId), ct));
    }

    /// <summary>Propone completar podcast o ejercicio; no modifica datos.</summary>
    [HttpPost("task-completion-proposals")]
    public async Task<ActionResult<VitaTaskProposalDto>> Prepare([FromBody] PrepareVitaTaskRequest request, CancellationToken ct)
    {
        if (UserId is not { } userId) return Forbid();
        if (!configuration.GetValue<bool>("Vita:TaskCompletionEnabled")) return NotFound();
        try { return Ok(await sender.Send(new PrepareVitaTaskCommand(userId, request), ct)); }
        catch (VitaUnavailableException) { return StatusCode(503, new { code = "VITA_UNAVAILABLE" }); }
    }

    /// <summary>Confirma la propuesta vigente; el reintento conserva la clave de idempotencia del servidor.</summary>
    [HttpPost("task-completion-confirmations")]
    public async Task<ActionResult<CoppAddresd.Application.DTOs.ProgramProgress.CompleteTaskResponseDto>> Confirm(
        [FromBody] ConfirmVitaTaskRequest request, CancellationToken ct)
    {
        if (UserId is not { } userId) return Forbid();
        if (!configuration.GetValue<bool>("Vita:TaskCompletionEnabled")) return NotFound();
        try { return Ok(await sender.Send(new ConfirmVitaTaskCommand(userId, request), ct)); }
        catch (VitaUnavailableException) { return StatusCode(503, new { code = "VITA_UNAVAILABLE" }); }
    }
}

public static class VitaHttpStatus
{
    public static int For(string status) => status switch
    {
        "forbidden" => StatusCodes.Status403Forbidden,
        "unavailable" => StatusCodes.Status503ServiceUnavailable,
        "stale" => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status200OK
    };
}
