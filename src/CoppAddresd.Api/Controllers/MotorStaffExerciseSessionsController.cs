using System.ComponentModel.DataAnnotations;
using CoppAddresd.Application.Features.Motor365;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[ApiController, Authorize]
[Route("api/v1/program/erp/patients/{patientId:guid}/motor-timeline/sessions")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MotorStaffExerciseSessionsController(MotorFollowUpAccess access,
    IStaffExerciseDayReader days, IStaffExerciseSessionStore sessions) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<StaffExerciseSessionPage>> List(Guid patientId, CancellationToken ct,
        [FromQuery] DateOnly? from, [FromQuery] DateOnly? to, [FromQuery, Range(1, 30)] int page = 1)
    {
        if (!IsErp()) return Forbid();
        await access.EnsureExerciseSessionAsync(patientId, writing: false, ct);
        return from > to ? BadRequest() : Ok(await sessions.ListAsync(patientId, from, to, page, ct));
    }

    [HttpGet("day")]
    public async Task<ActionResult<StaffExerciseDayView>> Day(Guid patientId, CancellationToken ct,
        [FromQuery, Range(1, 365)] int? day)
    {
        if (!IsErp()) return Forbid();
        await access.EnsureExerciseSessionAsync(patientId, writing: false, ct);
        var plan = await days.ReadAsync(patientId, day, ct);
        if (plan is null || plan.Day > plan.Today) return Conflict(new { code = "session_unavailable" });
        var history = await sessions.HistoryAsync(patientId, plan.Day, ct);
        return Ok(new StaffExerciseDayView(plan.Day, plan.Today, plan.LocalDate, plan.PlanVersion,
            plan.Exercise, plan.AppLog, history.FirstOrDefault(), history));
    }

    [HttpPost("{day:int}")]
    [RequestSizeLimit(32_768)]
    public async Task<ActionResult<StaffExerciseSession>> Save(Guid patientId, [Range(1, 365)] int day, StaffExerciseInput input,
        [FromHeader(Name = "Idempotency-Key")] Guid? requestId, CancellationToken ct)
    {
        if (!IsErp()) return Forbid();
        var author = await access.EnsureExerciseSessionAsync(patientId, writing: true, ct);
        if (requestId is not { } key || key == Guid.Empty || input.Normalize() is not { } normalized) return BadRequest();
        if (await sessions.ReplayAsync(patientId, author, key, day, normalized, ct) is { } replay) return Reply(replay, patientId, day);

        var plan = await days.ReadAsync(patientId, day, ct);
        if (plan is null || plan.Day > plan.Today || plan.Exercise is null)
            return Conflict(new { code = "session_unavailable" });
        if (plan.PlanVersion != normalized.PlanVersion)
            return Conflict(new { code = "session_day_changed" });
        var allowed = plan.Exercise.Items.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        if (normalized.ExerciseIds!.Any(id => !allowed.Contains(id)))
            return BadRequest(new { code = "session_exercise_invalid" });
        return Reply(await sessions.WriteAsync(patientId, author, key, plan, normalized, ct), patientId, day);
    }

    private ActionResult<StaffExerciseSession> Reply(StaffExerciseSaveResult result, Guid patientId, int day) =>
        result.Conflict is { } code ? Conflict(new { code })
        : result.Created ? CreatedAtAction(nameof(Day), new { patientId, day }, result.Session)
        : Ok(result.Session);

    private bool IsErp() => User.HasClaim("aud", "erp") && !User.HasClaim("aud", "app");
}
