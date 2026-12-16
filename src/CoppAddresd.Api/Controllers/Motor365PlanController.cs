using CoppAddresd.Api.Configuration;
using Microsoft.AspNetCore.RateLimiting;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using CoppAddresd.Api.Features.Wellness365;
using CoppAddresd.Application.Features.Wellness365;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[ApiController, Authorize, Route("api/v1/people/{personId}")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class Motor365PlanController(IPatientScopeGuard scope, IPatientScopeActor actor,
    MotorPeople people, IWellnessPlanGate gate, MotorWeightProgressReader weight, MotorAiAdjustments? ai = null) : ControllerBase
{
    public const string PatientWritePolicy = "Motor365PatientWrite";

    [HttpGet("plan"), HttpGet("plan/{day}")]
    [EndpointSummary("Consultar el día y estado del plan de Motor 365")]
    [ProducesResponseType<Motor365DayResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IResult> Get(string personId, string? day, CancellationToken ct, [FromQuery] bool includeSync = false,
        [FromQuery, Range(1, 365)] int historyDays = 28, [FromQuery] bool includeMenu = false)
    {
        var (patientId, failure) = await ResolveAsync(personId, write: false, ct);
        if (failure is not null) return failure;
        var block = await gate.CheckAsync(patientId, ct);
        if (block is not null) return Locked(block);
        int? requested = null;
        if (day is not null)
        {
            if (!int.TryParse(day, out var number)) return new WellnessPlanError(WellnessPlanErrorCode.BadDay).ToHttpResult();
            requested = number;
        }
        try
        {
            var window = includeSync ? historyDays : (int?)null;
            var result = ai is { Enabled: true }
                ? await ai.ReadDayAsync(patientId, requested, window, includeMenu, ct)
                : await people.ReadCalendarDayAsync(patientId, requested, ct, window, includeMenu);
            var response = Motor365DayResponse.From(result);
            if (personId == "me" && day is null && User.HasClaim("aud", "app"))
                response = response with { Objective = result.Objective };
            return Results.Ok(response);
        }
        catch (MotorException ex) { return MotorError(ex); }
    }

    [HttpGet("plan/upcoming")]
    [EndpointSummary("Consultar los días que siguen a hoy, como proyección, para compartir el plan")]
    [ProducesResponseType<MotorUpcomingPlan>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IResult> GetUpcoming(string personId, CancellationToken ct, [FromQuery, Range(1, 30)] int days = 6)
    {
        var (patientId, failure) = await ResolveAsync(personId, write: false, ct);
        if (failure is not null) return failure;
        var block = await gate.CheckAsync(patientId, ct);
        if (block is not null) return Locked(block);
        try { return Results.Ok(await people.ReadUpcomingDaysAsync(patientId, days, ct)); }
        catch (MotorException ex) { return MotorError(ex); }
    }

    [HttpGet("plan/overview")]
    [EndpointSummary("Consultar el panel del Motor 365 para una persona autorizada del ERP")]
    [ProducesResponseType<Motor365DayResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IResult> GetOverview(string personId, CancellationToken ct)
    {
        if (!User.HasClaim("aud", "erp") || User.HasClaim("aud", "app")) return Results.Forbid();
        var (patientId, failure) = await ResolveAsync(personId, write: false, ct);
        if (failure is not null) return failure;
        var block = await gate.CheckAsync(patientId, ct);
        if (block is not null) return Locked(block);
        try
        {
            var (day, overview) = await people.ReadOverviewAsync(patientId, ct);
            return Results.Ok(Motor365DayResponse.From(day) with { Overview = overview });
        }
        catch (MotorException ex) { return MotorError(ex); }
    }

    [HttpGet("plan/parameter-impact/{draftId:guid}"), Authorize(Policy = Motor365Api.ReadContentDrafts)]
    [EndpointSummary("Previsualizar el impacto de un borrador de parámetros en un plan activo autorizado")]
    [ProducesResponseType<MotorParameterImpactPreview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IResult> GetParameterImpact(string personId, Guid draftId, CancellationToken ct)
    {
        if (!User.HasClaim("aud", "erp") || User.HasClaim("aud", "app")) return Results.Forbid();
        var (patientId, failure) = await ResolveAsync(personId, write: false, ct);
        if (failure is not null) return failure;
        var block = await gate.CheckAsync(patientId, ct);
        if (block is not null) return Locked(block);
        try { return Results.Ok(await people.PreviewParameterImpactAsync(patientId, draftId, ct)); }
        catch (MotorException ex) { return MotorError(ex); }
    }

    [HttpPost("plan/{day:int}/ai-adjustment"), Authorize(Policy = PatientWritePolicy)]
    [EnableRateLimiting(Motor365Api.AiAdjustmentRate)]
    [RequestSizeLimit(0)]
    [EndpointSummary("Solicitar un ajuste acotado del plan propio")]
    public async Task<IResult> RequestAiAdjustment(string personId, [Range(1, 365)] int day, CancellationToken ct)
    {
        if (ai is not { Enabled: true }) return Results.NotFound();
        var (patientId, failure) = await ResolveAsync(personId, write: true, ct);
        if (failure is not null) return failure;
        try { return Results.Ok(await ai.RequestAsync(patientId, day, ct)); }
        catch (MotorException ex) { return MotorError(ex); }
    }

    [HttpDelete("plan/{day:int}/ai-adjustment"), Authorize(Policy = PatientWritePolicy)]
    [EndpointSummary("Revertir el ajuste del plan propio sin borrar su auditoría")]
    public async Task<IResult> RevertAiAdjustment(string personId, [Range(1, 365)] int day, CancellationToken ct)
    {
        if (ai is null) return Results.NotFound();
        var (patientId, failure) = await ResolveAsync(personId, write: true, ct);
        if (failure is not null) return failure;
        try
        {
            return await ai.RevertAsync(patientId, day, ct) is { } result ? Results.Ok(result) : Results.NotFound();
        }
        catch (MotorException ex) { return MotorError(ex); }
    }

    [HttpGet("plan/{day:int}/ai-adjustment/audit"), Authorize(Policy = Motor365Api.People)]
    [EndpointSummary("Consultar las decisiones del ajuste para un paciente autorizado")]
    public async Task<IResult> GetAiAdjustmentAudit(string personId, [Range(1, 365)] int day, CancellationToken ct,
        [FromQuery, Range(0, long.MaxValue)] long after = 0, [FromQuery, Range(1, 100)] int limit = 20)
    {
        if (!User.HasClaim("aud", "erp")) return Results.Forbid();
        if (ai is null) return Results.NotFound();
        var (patientId, failure) = await ResolveAsync(personId, write: false, ct);
        if (failure is not null) return failure;
        return Results.Ok(await ai.ReadAuditAsync(patientId, day, after, limit, ct));
    }

    [HttpGet("plan/pace")]
    [EndpointSummary("Revisar el ritmo del plan: calorías y fecha estimada de la meta con cada ritmo posible")]
    [ProducesResponseType<MotorPaceReview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IResult> GetPace(string personId, CancellationToken ct)
    {
        var (patientId, failure) = await ResolveAsync(personId, write: false, ct);
        if (failure is not null) return failure;
        var block = await gate.CheckAsync(patientId, ct);
        if (block is not null) return Locked(block);
        try { return Results.Ok(await people.ReviewPaceAsync(patientId, ct)); }
        catch (MotorException ex) { return MotorError(ex); }
    }

    [HttpGet("plan/weight")]
    [EndpointSummary("Consultar el progreso de peso: pesajes, promedios por semana, ritmo, avance a la meta y proyección")]
    [ProducesResponseType<MotorWeightProgress>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IResult> GetWeight(string personId, CancellationToken ct)
    {
        var (patientId, failure) = await ResolveAsync(personId, write: false, ct);
        if (failure is not null) return failure;
        var block = await gate.CheckAsync(patientId, ct);
        if (block is not null) return Locked(block);
        try { return Results.Ok(await weight.ReadAsync(patientId, ct)); }
        catch (MotorException ex) { return MotorError(ex); }
    }

    [HttpPost("plan/pace"), Authorize(Policy = PatientWritePolicy)]
    [EnableRateLimiting(Motor365Api.AiAdjustmentRate)]
    [RequestSizeLimit(1024)]
    [EndpointSummary("Cambiar el ritmo del plan propio desde mañana, con confirmación explícita")]
    [ProducesResponseType<MotorPaceReview>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IResult> ChangePace(string personId, [FromBody] Motor365PaceRequest request, CancellationToken ct)
    {
        var (patientId, failure) = await ResolveAsync(personId, write: true, ct);
        if (failure is not null) return failure;
        var block = await gate.CheckAsync(patientId, ct);
        if (block is not null) return Locked(block);
        if (request is not { To: { } to, Ver: { } ver, Acknowledged: { } acknowledged })
            return Results.BadRequest(new { error = "invalid_request" });
        try { return Results.Ok(await people.ChangePaceAsync(patientId, new(to, ver, acknowledged), ct)); }
        catch (MotorException ex) when (ex.Code is "acknowledgement_required" or "invalid_request")
        {
            return Results.BadRequest(new { error = ex.Code });
        }
        catch (MotorException ex) when (ex.Code == "pace_blocked")
        {
            return Results.UnprocessableEntity(new { error = ex.Code, blockers = ex.Issues.Select(issue => issue.Code) });
        }
        catch (MotorException ex) { return MotorError(ex); }
    }

    [HttpGet("weekly-events")]
    [EndpointSummary("Consultar las decisiones semanales del Motor 365")]
    [ProducesResponseType<IReadOnlyList<MotorEventDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IResult> GetWeeklyEvents(string personId, CancellationToken ct)
    {
        var (patientId, failure) = await ResolveAsync(personId, write: false, ct);
        if (failure is not null) return failure;
        var block = await gate.CheckAsync(patientId, ct);
        if (block is not null) return Locked(block);
        try
        {
            return Results.Ok(await people.ReadEventsAsync(patientId, ct, weeklyOnly: true));
        }
        catch (MotorException ex) { return MotorError(ex); }
    }

    [HttpPut("logs/{day}"), Authorize(Policy = PatientWritePolicy)]
    [EndpointSummary("Guardar el cierre de un día del Motor 365 para la persona autenticada")]
    [RequestSizeLimit(4096)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IResult> Close(string personId, string day, [FromBody] Motor365ClosureRequest request,
        CancellationToken ct, [FromQuery] bool createIfAbsent = false)
    {
        var (patientId, failure) = await ResolveAsync(personId, write: true, ct);
        if (failure is not null) return failure;
        var block = await gate.CheckAsync(patientId, ct);
        if (block is not null) return Locked(block);
        if (!int.TryParse(day, out var number) || number is < 1 or > 365)
            return new WellnessPlanError(WellnessPlanErrorCode.BadDay).ToHttpResult();

        var input = request.ToInput();
        if (!input.IsValid()) return new WellnessPlanError(WellnessPlanErrorCode.BadLog).ToHttpResult();
        try
        {
            await people.CloseDayAsync(new(patientId, number,
                new(input.Adherence, input.SleepHours, input.Energy, input.Pain, input.Symptoms.ToArray(),
                    input.WeightKg, input.WaistCm, input.CompletedExercise ? 1 : 0), createIfAbsent), ct);
            return Results.NoContent();
        }
        catch (MotorException ex) { return MotorError(ex); }
    }

    private async Task<(Guid Patient, IResult? Failure)> ResolveAsync(string personId, bool write, CancellationToken ct)
    {
        try
        {
            if (actor.UserId is not { } user) return (default, Results.Forbid());
            if (User.HasClaim("aud", "app"))
            {
                var self = await scope.EnsureSelfAsync(user, ct);
                return personId == "me" || (Guid.TryParse(personId, out var requested) && requested == self)
                    ? (self, null) : Missing();
            }
            if (write || !User.HasClaim("aud", "erp") || personId == "me") return (default, Results.Forbid());
            if (!Guid.TryParse(personId, out var patient)) return Missing();
            await scope.EnsureAsync(patient, "Program.Profile360View", ct);
            return (patient, null);
        }
        catch (NotFoundException) { return Missing(); }
        catch (ForbiddenException) { return (default, Results.Forbid()); }
    }

    private static IResult Locked(CoppAddresd.Domain.Wellness365.WellnessBlock block) =>
        new WellnessPlanError(WellnessPlanErrorCode.PlanLocked, new("locked", block.Code, block.Message)).ToHttpResult();

    private IResult MotorError(MotorException ex) => ex.Code switch
    {
        "bad_day" => new WellnessPlanError(WellnessPlanErrorCode.BadDay).ToHttpResult(),
        "future_day" => new WellnessPlanError(WellnessPlanErrorCode.FutureDay).ToHttpResult(),
        "person_not_found" => Missing().Item2,
        "draft_not_found" => Results.NotFound(),
        "plan_locked" when ex.Status is { Code: { } code, Message: { } message } =>
            Locked(new(code, new(message.Es, message.En))),
        "forbidden" => Results.Forbid(),
        "version_conflict" or "draft_not_previewable" or "log_already_recorded" or "adjustment_not_available" =>
            Results.Conflict(new { error = ex.Code }),
        "service_unavailable" => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
        _ => throw ex
    };

    private static (Guid, IResult) Missing() =>
        (default, new WellnessPlanError(WellnessPlanErrorCode.PersonNotFound).ToHttpResult());
}

public sealed record Motor365DayResponse(int Day, int Today, DateOnly TodayLocalDate, DateOnly StartDate,
    string TimeZoneId, bool Real, WellnessPlanStatus Status, string LogStatus, double? Adherence,
    double? MeasuredWeightKg, int Streak, MotorExerciseSessionDto? Exercise, MotorNutritionTargets Nutrition,
    [property: JsonPropertyName("engine_ver")] string EngineVersion,
    [property: JsonPropertyName("params_version")] int ParametersVersion)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MotorSyncSnapshot? Sync { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MotorMealPlanDto? MealPlan { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MotorPlanOverview? Overview { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MotorPlanObjective? Objective { get; init; }

    public IReadOnlyList<MotorText> Why { get; init; } = [];
    public bool LighterDinner { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AiAdjustmentAvailable { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresLiveContentReview { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, int>? ContentVersions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnavailableContent { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MotorAiDecision? AiAdjustment { get; init; }

    internal static Motor365DayResponse From(MotorCalendarDay day) =>
        new Motor365DayResponse(day.Day, day.Today, day.TodayLocalDate, day.StartDate, day.TimeZoneId, true, new(day.State), day.LogStatus,
            day.Adherence, day.MeasuredWeightKg, day.Streak, day.Exercise, day.Nutrition,
            CoppAddresd.Domain.Wellness365.WellnessEngine.ReferenceVersion,
            day.ParametersVersion)
        {
            Sync = day.Sync, MealPlan = day.MealPlan, Why = day.Why, LighterDinner = day.LighterDinner,
            RequiresLiveContentReview = day.RequiresLiveContentReview,
            ContentVersions = day.ContentVersions, UnavailableContent = day.UnavailableContent,
            AiAdjustmentAvailable = day.AiAdjustmentAvailable, AiAdjustment = day.AiAdjustment,
        };
}

public sealed record Motor365PaceRequest(
    [Required, StringLength(3)] string? To,
    [Required, Range(1, int.MaxValue)] int? Ver,
    [Required] bool? Acknowledged);

public sealed record Motor365ClosureRequest(
    [Required] [property: JsonPropertyName("adh")] decimal? Adherence,
    [Required] [property: JsonPropertyName("sleep")] decimal? SleepHours,
    [Required] int? Energy,
    [Required] int? Pain,
    [property: JsonPropertyName("sym")] string[]? Symptoms,
    [property: JsonPropertyName("w")] decimal? WeightKg,
    [property: JsonPropertyName("waist")] decimal? WaistCm,
    [Required] [property: JsonPropertyName("ex")] bool? CompletedExercise)
{
    internal WellnessLogInput ToInput() =>
        new(Adherence!.Value, SleepHours!.Value, Energy!.Value, Pain!.Value, WeightKg, WaistCm,
            CompletedExercise!.Value, Symptoms ?? []);
}
