using System.Text.Json;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Auth.Controllers;

/// <summary>Recibe avisos firmados de Whop. Solo los guarda: el trabajo lo hace <see cref="WhopSyncWorker"/>.</summary>
[ApiController]
[AllowAnonymous]
[Route("api/auth/webhooks/whop")]
public sealed class WhopWebhookController(
    WhopSettings settings, WhopWebhookInbox inbox, TimeProvider clock, ILogger<WhopWebhookController> logger) : ControllerBase
{
    private const int MaxBodyBytes = 262_144;

    [HttpPost]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        if (settings.WebhookSecret.Length == 0)
            return NotFound();

        // La firma cubre los bytes originales, por eso no se usa el enlace de modelos.
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        var body = buffer.ToArray();
        var id = Request.Headers["webhook-id"].ToString();
        if (id.Length > 128 || !WhopWebhookSignature.IsValid(settings.WebhookSecret, id,
            Request.Headers["webhook-timestamp"], Request.Headers["webhook-signature"], body, clock.GetUtcNow()))
        {
            logger.LogWarning("Aviso de Whop rechazado por firma o fecha no válida.");
            return Unauthorized();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            await inbox.StoreAsync(id, document.RootElement, ct);
            return Ok();
        }
        catch (JsonException)
        {
            return BadRequest();
        }
    }
}
