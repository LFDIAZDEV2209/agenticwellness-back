using System.Security.Claims;
using CoppAddresd.Application.Common;
using CoppAddresd.Application.DTOs.Ai;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Chat;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
public class ChatController : ControllerBase
{
    private readonly IMediator _mediator;
    private readonly ILogger<ChatController> _logger;

    public ChatController(IMediator mediator, ILogger<ChatController> logger)
    {
        _mediator = mediator;
        _logger = logger;
    }

    /// <summary>
    /// La identidad del usuario proviene SOLO del JWT autenticado
    /// (ClaimTypes.NameIdentifier); el body del cliente nunca define quién es
    /// el usuario ni el propietario de memoria/threads.
    /// </summary>
    private string? AuthenticatedUserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private string? ResolvePatientThread(ChatRequestDto request) =>
        string.IsNullOrWhiteSpace(request.ThreadId) && request.SupportsVita && User.HasClaim("aud", "app")
            && Guid.TryParse(AuthenticatedUserId, out var owner) && owner != Guid.Empty
            ? PatientChatThread.ForUser(owner)
            : request.ThreadId;

    [HttpPost]
    [CoppAddresd.Api.Authorization.RequireAiConsent("chat")]
    public async Task<ActionResult<ChatResult>> Chat(
        [FromBody] ChatRequestDto request,
        CancellationToken ct
    )
    {
        List<Guid>? attachmentIds = null;
        if (request.AttachmentIds is { Length: > 0 } attachments)
        {
            if (!request.SupportsVita || !User.HasClaim("aud", "app") || User.Identity?.IsAuthenticated != true)
                return StatusCode(403, new { code = "vita_identity_required" });
            if (attachments.Length > 4)
                return BadRequest(new { code = "attachment_limit_exceeded" });
            attachmentIds = new List<Guid>(attachments.Length);
            foreach (var attachment in attachments)
            {
                if (!Guid.TryParseExact(attachment, "D", out var id) || id == Guid.Empty)
                    return BadRequest(new { code = "invalid_attachment_request" });
                attachmentIds.Add(id);
            }
        }

        try
        {
            string? patientId = null;
            if (attachmentIds is not null)
            {
                if (!Guid.TryParse(AuthenticatedUserId, out var userId) || userId == Guid.Empty)
                    return Unauthorized(new { code = "vita_identity_required" });
                patientId = (await _mediator.Send(new ResolveVitaAttachmentPatientQuery(userId), ct)).ToString("D");
            }
            var command = new ChatCommand(
                request.Message,
                request.Agent,
                ResolvePatientThread(request),
                request.AgentTypeId,
                AuthenticatedUserId,
                request.Language,
                PatientId: patientId,
                SupportsVita: request.SupportsVita,
                AttachmentIds: attachmentIds
            );
            var result = await _mediator.Send(command, ct);
            return Ok(result);
        }
        catch (AiServiceException ex)
        {
            _logger.LogWarning("AI Service rechazó el chat (status {Status})", ex.StatusCode);
            return StatusCode(502, new { error = "No fue posible procesar la solicitud." });
        }
        catch (CoppAddresd.Domain.Exceptions.AiConsentException) { throw; }
        catch (CoppAddresd.Domain.Exceptions.ForbiddenException) { throw; }
        catch (VitaAttachmentException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError("Chat request failed: {ErrorType}", ex.GetType().Name);
            return StatusCode(500, new { error = "No fue posible procesar la solicitud." });
        }
    }

    [HttpPost("stream")]
    [CoppAddresd.Api.Authorization.RequireAiConsent("chat")]
    public async Task Stream([FromBody] ChatRequestDto request, CancellationToken ct)
    {
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers.Connection = "keep-alive";

        try
        {
            var command = new StreamChatCommand(
                request.Message,
                request.Agent,
                ResolvePatientThread(request),
                request.AgentTypeId,
                AuthenticatedUserId,
                request.Language,
                SupportsVita: request.SupportsVita
            );
            var chunks = await _mediator.Send(command, ct);

            await foreach (var chunk in chunks.WithCancellation(ct))
            {
                await Response.WriteAsync(chunk.RawData + "\n", ct);
                await Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Stream cancelled by client");
        }
        catch (AiServiceException ex)
        {
            _logger.LogWarning("AI Service rechazó el stream (status {Status})", ex.StatusCode);
            var errorPayload =
                "event: error\ndata: {\"error\":\"No fue posible procesar la solicitud.\"}\n\n";
            await Response.WriteAsync(errorPayload, ct);
            await Response.Body.FlushAsync(ct);
        }
        catch (CoppAddresd.Domain.Exceptions.AiConsentException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError("Stream failed: {ErrorType}", ex.GetType().Name);
            var errorPayload =
                "event: error\ndata: {\"error\":\"No fue posible procesar la solicitud.\"}\n\n";
            await Response.WriteAsync(errorPayload, ct);
            await Response.Body.FlushAsync(ct);
        }
    }

    /// <summary>
    /// Abre una sesión de voz conversacional (ElevenLabs) para el paciente
    /// autenticado. La identidad proviene SOLO del JWT; el backend valida,
    /// audita y devuelve un signed URL de vida corta (la API key nunca sale
    /// del ai-service). Ante indisponibilidad del ai-service responde
    /// 502/503 con mensaje amigable, sin filtrar trazas internas.
    /// </summary>
    [HttpPost("voice/session")]
    [CoppAddresd.Api.Authorization.RequireAiConsent("voice")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(VoiceSessionResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<VoiceSessionResponseDto>> CreateVoiceSession(
        [FromBody] VoiceSessionRequestDto request,
        CancellationToken ct
    )
    {
        var userId = AuthenticatedUserId;
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { message = "Usuario no identificado." });

        try
        {
            var command = new VoiceSessionCommand(
                userId,
                PatientId: null,
                ThreadId: request.ThreadId,
                Language: request.Language,
                SupportsVitaVoice: request.SupportsVitaVoice
            );
            var result = await _mediator.Send(command, ct);
            return Ok(result);
        }
        catch (AiServiceException ex) when (ex.StatusCode == 429)
        {
            // Minutos de voz del mes agotados (límite del ai-service). No es un fallo: la app lo explica.
            _logger.LogInformation("Sesión de voz rechazada: minutos del mes agotados");
            return StatusCode(StatusCodes.Status429TooManyRequests,
                new { code = "VITA_VOICE_QUOTA_EXCEEDED", remainingSeconds = 0 });
        }
        catch (AiServiceException ex)
        {
            // El estado basta para el diagnóstico. El proveedor puede devolver contenido.
            _logger.LogWarning("AI Service rechazó la sesión de voz (status {Status})", ex.StatusCode);
            var status = ex.StatusCode switch { 403 => 403, 404 => 404, 503 => 503, _ => 502 };
            return StatusCode(
                status,
                new ProblemDetails
                {
                    Type = $"https://httpstatuses.io/{status}",
                    Title =
                        status == StatusCodes.Status503ServiceUnavailable
                            ? "Service Unavailable"
                            : "Bad Gateway",
                    Status = status,
                    Detail =
                        "No pudimos iniciar el asistente de voz en este momento. Intenta de nuevo en unos minutos.",
                    Instance = HttpContext.Request.Path,
                }
            );
        }
        catch (HttpRequestException ex)
        {
            // ai-service offline o red caída: 503 sin exponer el destino.
            _logger.LogError("AI Service no alcanzable al abrir sesión de voz: {ErrorType}",
                ex.GetType().Name);
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new ProblemDetails
                {
                    Type = "https://httpstatuses.io/503",
                    Title = "Service Unavailable",
                    Status = StatusCodes.Status503ServiceUnavailable,
                    Detail =
                        "No pudimos iniciar el asistente de voz en este momento. Intenta de nuevo en unos minutos.",
                    Instance = HttpContext.Request.Path,
                }
            );
        }
        catch (CoppAddresd.Domain.Exceptions.AiConsentException) { throw; }
        catch (CoppAddresd.Domain.Exceptions.ForbiddenException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError("Voice session request failed: {ErrorType}", ex.GetType().Name);
            return StatusCode(500, new { error = "No fue posible procesar la solicitud." });
        }
    }

    /// <summary>
    /// Registra la retroalimentación del paciente sobre una respuesta del chat
    /// (rating 1-5 + comentario). La identidad (<c>user_id</c>) proviene
    /// exclusivamente del JWT; el body nunca define quién califica.
    /// Ante indisponibilidad del ai-service responde 502/503 con mensaje
    /// clínico amigable, sin filtrar trazas internas.
    /// </summary>
    [HttpPost("feedback")]
    [CoppAddresd.Api.Authorization.RequireAiConsent("chat")]
    [ProducesResponseType(typeof(ChatFeedbackResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ChatFeedbackResponseDto>> SendFeedback(
        [FromBody] ChatFeedbackRequestDto request,
        CancellationToken ct
    )
    {
        var userId = AuthenticatedUserId;
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized(new { message = "Usuario no identificado." });

        try
        {
            var command = new SendChatFeedbackCommand(
                request.ExecutionId,
                request.ThreadId,
                request.Rating,
                request.Comment,
                userId
            );
            var result = await _mediator.Send(command, ct);
            return Ok(result);
        }
        catch (AiServiceException ex)
        {
            // El ai-service respondió error: se loguea el detalle interno pero
            // al paciente solo llega un mensaje clínico amigable (RFC 7807).
            _logger.LogWarning("AI Service rechazó el feedback (status {Status})", ex.StatusCode);
            return StatusCode(
                StatusCodes.Status502BadGateway,
                new ProblemDetails
                {
                    Type = "https://httpstatuses.io/502",
                    Title = "Bad Gateway",
                    Status = StatusCodes.Status502BadGateway,
                    Detail =
                        "El asistente inteligente no está disponible temporalmente. Intente en unos minutos.",
                    Instance = HttpContext.Request.Path,
                }
            );
        }
        catch (HttpRequestException ex)
        {
            // ai-service offline o red caída: 503 sin exponer el destino.
            _logger.LogError(ex, "AI Service no alcanzable al enviar feedback");
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new ProblemDetails
                {
                    Type = "https://httpstatuses.io/503",
                    Title = "Service Unavailable",
                    Status = StatusCodes.Status503ServiceUnavailable,
                    Detail =
                        "El asistente inteligente no está disponible temporalmente. Intente en unos minutos.",
                    Instance = HttpContext.Request.Path,
                }
            );
        }
    }

    /// <summary>
    /// Reporta una respuesta de Vita (contenido ofensivo, peligroso o incorrecto
    /// generado por IA). La identidad sale solo del JWT; el body no define quién
    /// reporta. No exige consentimiento de IA: quien lo retiró después sigue
    /// pudiendo reportar lo que ya recibió. Máx. 20 reportes por persona y hora.
    /// </summary>
    [HttpPost("reports")]
    [ProducesResponseType(typeof(ChatReportCreatedDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<ChatReportCreatedDto>> ReportReply(
        [FromBody] ChatReportRequestDto request,
        CancellationToken ct
    )
    {
        if (!Guid.TryParse(AuthenticatedUserId, out var userId) || userId == Guid.Empty)
            return Unauthorized(new { message = "Usuario no identificado." });

        var result = await _mediator.Send(
            new ReportChatReplyCommand(
                userId,
                request.ExecutionId,
                request.Reason?.Trim().ToLowerInvariant() ?? string.Empty,
                request.Comment,
                request.ReplyText ?? string.Empty,
                request.Source?.Trim().ToLowerInvariant() ?? string.Empty
            ),
            ct
        );
        if (result.RateLimited)
            return StatusCode(
                StatusCodes.Status429TooManyRequests,
                new ProblemDetails
                {
                    Type = "https://httpstatuses.io/429",
                    Title = "Too Many Requests",
                    Status = StatusCodes.Status429TooManyRequests,
                    Detail = "Has enviado muchos reportes. Inténtalo de nuevo más tarde.",
                    Instance = HttpContext.Request.Path,
                }
            );
        return Ok(new ChatReportCreatedDto(result.Id!.Value));
    }
}

public record ChatRequestDto(
    string Message,
    string? Agent = null,
    string? ThreadId = null,
    string? AgentTypeId = null,
    string? Language = null,
    bool SupportsVita = false,
    string[]? AttachmentIds = null
);
