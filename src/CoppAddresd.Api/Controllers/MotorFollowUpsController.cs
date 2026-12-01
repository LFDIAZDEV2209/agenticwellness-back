using System.ComponentModel.DataAnnotations;
using CoppAddresd.Application.Features.Motor365;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[ApiController, Authorize]
[Route("api/v1/program/erp/patients/{patientId:guid}/motor-timeline/follow-ups")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MotorFollowUpsController(MotorFollowUpAccess access, IMotorFollowUpStore store) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<MotorFollowUpPage>> List(Guid patientId, CancellationToken ct,
        [FromQuery, Range(1, 30)] int page = 1)
    {
        if (!IsErp()) return Forbid();
        await access.EnsureAssignedAsync(patientId, writing: false, ct);
        return Ok(await store.ReadAsync(patientId, page, ct));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<MotorFollowUpItem>> Get(Guid patientId, Guid id, CancellationToken ct)
    {
        if (!IsErp()) return Forbid();
        await access.EnsureAssignedAsync(patientId, writing: false, ct);
        var item = await store.GetAsync(patientId, id, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost]
    public async Task<ActionResult<MotorFollowUpItem>> Create(Guid patientId, MotorFollowUpInput input,
        [FromHeader(Name = "Idempotency-Key")] Guid? requestId, CancellationToken ct)
    {
        if (!IsErp()) return Forbid();
        var actorId = await access.EnsureAssignedAsync(patientId, writing: true, ct);
        if (requestId is not { } key || key == Guid.Empty || input.Validate() is not { } validated)
            return BadRequest();
        var result = await store.CreateAsync(patientId, actorId, key, validated, ct);
        if (result.Item is not { } item) return Conflict();
        return result.Created ? CreatedAtAction(nameof(Get), new { patientId, id = item.Id }, item) : Ok(item);
    }

    private bool IsErp() => User.HasClaim("aud", "erp") && !User.HasClaim("aud", "app");
}
