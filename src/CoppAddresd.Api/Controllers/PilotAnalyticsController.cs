using System.Text.Json;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Application.Features.Analytics;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CoppAddresd.Api.Controllers;

[ApiController]
[Route("api/v1/analytics/pilot")]
[EnableRateLimiting(PilotAnalyticsApi.Rate)]
public sealed class PilotAnalyticsController(ISender sender) : ControllerBase
{
    private const int MaxBodyBytes = 32 * 1024;

    [HttpPost("events/batch")]
    [Authorize(Policy = PilotAnalyticsApi.Ingest)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Record(CancellationToken ct)
    {
        if (!Request.HasJsonContentType())
            return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (Request.ContentLength > MaxBodyBytes)
            return StatusCode(StatusCodes.Status413PayloadTooLarge);

        try
        {
            using var document = await JsonDocument.ParseAsync(Request.Body, new JsonDocumentOptions { MaxDepth = 8 }, ct);
            var result = await sender.Send(new RecordPilotAnalyticsBatch(PilotAnalyticsApi.UserId(User), document.RootElement), ct);
            return result switch
            {
                PilotAnalyticsIngestionResult.Accepted => NoContent(),
                PilotAnalyticsIngestionResult.Unavailable => StatusCode(StatusCodes.Status503ServiceUnavailable),
                _ => InvalidBatch(),
            };
        }
        catch (JsonException)
        {
            return InvalidBatch();
        }
        catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
    }

    [HttpGet("summary")]
    [Authorize(Policy = PilotAnalyticsApi.Read)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<PilotAnalyticsSummary>> Summary(CancellationToken ct, [FromQuery] int days = 30)
    {
        var summary = await sender.Send(new GetPilotAnalyticsSummary(days), ct);
        return summary is null ? BadRequest(new { code = "invalid_days" }) : Ok(summary);
    }

    private BadRequestObjectResult InvalidBatch() => BadRequest(new { code = "invalid_analytics_batch" });
}
