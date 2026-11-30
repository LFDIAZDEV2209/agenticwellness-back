using CoppAddresd.Api.Context;
using CoppAddresd.Application.Features.Measurements.Wellness;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[ApiController]
[Authorize(Policy = PatientPolicy)]
[Route("api/v1/me/vitals")]
public sealed class MyWellnessVitalsController(IMediator mediator, ICurrentContext current) : ControllerBase
{
    public const string PatientPolicy = "WellnessVitalsPatient";

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<VitalDay>>> Read([FromQuery] int days = 90, CancellationToken ct = default)
    {
        if (current.UserId is not { } userId) return Unauthorized();
        Response.Headers.CacheControl = "no-store";
        return Ok(await mediator.Send(new ReadWellnessVitals(userId, days), ct));
    }

    [HttpPut]
    public async Task<IActionResult> Put(VitalCapture capture, CancellationToken ct)
    {
        if (current.UserId is not { } userId) return Unauthorized();
        return await mediator.Send(new RecordWellnessVital(userId, capture), ct)
            ? NoContent()
            : Conflict(new { message = "El identificador ya pertenece a otra medición." });
    }
}
