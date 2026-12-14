using CoppAddresd.Domain.Entities.ProgramProgress;
using CoppAddresd.Application.Features.Wellness365;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Features.Medications;
using CoppAddresd.Application.Features.ProgramProgress.Commands.RecordWeight;
using CoppAddresd.Application.Features.ProgramProgress.Commands.LogNutrition;
using CoppAddresd.Application.Features.ProgramProgress.DTOs.Nutrition;
using CoppAddresd.Application.Features.ProgramProgress.Events;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Exceptions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;

namespace CoppAddresd.Application.Features.Agents.Vita;

public sealed record ProposeVitaCaptureRequest(string Tool, string Channel, string TurnId, DateTimeOffset ObservedAt,
    string? MetricCode = null, decimal? Value = null, string? UnitCode = null, Guid? SupersedesId = null,
    Guid? DoseId = null, DateTimeOffset? ScheduledAt = null, string? Status = null,
    VitaMealCapture? Meal = null, short? MoodScore = null,
    string? Symptom = null, string? Severity = null, int? SnoozeMinutes = null,
    string? Step = null, bool Yesterday = false, VitaMealEstimate? Estimate = null, VitaDayInput? Closure = null, string? PrnName = null);

public sealed record ConfirmVitaCaptureRequest(string Token, string Channel, string TurnId,
    bool Confirmed, bool ConfirmedUnusual = false);

public sealed record VitaCaptureData(string Tool, string? MetricCode, decimal? Value, string? UnitCode,
    DateTimeOffset ObservedAt, Guid? SupersedesId, Guid? DoseId, DateTimeOffset? ScheduledAt, string? Status,
    VitaProgramCapture? Program = null, string? Symptom = null, string? Severity = null, int? SnoozeMinutes = null,
    VitaProtocolCapture? Protocol = null, bool Estimated = false, VitaDayInput? Closure = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PrnName = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? PrnRegimenId = null);

public sealed record VitaDayInput(decimal? Adherence, decimal? SleepHours, int? Energy, int? Pain,
    bool? CompletedExercise, string[]? Symptoms)
{
    public WellnessLogInput RequireValid()
    {
        if (Adherence is { } adherence && SleepHours is { } sleep && Energy is { } energy
            && Pain is { } pain && CompletedExercise is { } exercise && Symptoms is not null)
        {
            var input = new WellnessLogInput(adherence, sleep, energy, pain, null, null, exercise, Symptoms);
            if (input.IsValid()) return input;
        }
        throw VitaCaptureRules.Invalid("closure", "VITA_CAPTURE_INVALID_CLOSURE");
    }
}

public sealed record VitaProtocolCapture(string Step, DateOnly LocalDate, int? Day = null, int? Minutes = null);

public sealed record VitaMealCapture(string MealCode, decimal? Calories = null, decimal? ProteinG = null,
    decimal? CarbsG = null, decimal? FatG = null, decimal? FiberG = null, int? AmountMl = null,
    NutritionIntakeItem[]? Items = null)
{
    public NutritionIntakePayload ToIntake(string? source) => new(Calories, ProteinG, CarbsG, FatG, FiberG, AmountMl, source, null, Items);
}

public sealed record VitaProgramCapture(Guid EnrollmentId, DateOnly LocalDate, VitaMealCapture? Meal, short? MoodScore);

public sealed record VitaCaptureProposal(Guid PatientId, Guid UserId, string Channel, string TurnId,
    VitaCaptureData Data, DateTimeOffset ExpiresAt, Guid Nonce);

public sealed record VitaCaptureProposalDto(string Token, DateTimeOffset ExpiresAt,
    bool RequiresAdditionalConfirmation, VitaCaptureData Data);

public sealed record VitaCaptureReceiptDto(Guid ReceiptId, string EntityType, Guid EntityId);
public sealed record VitaProgramCaptureEffects(DateOnly LocalDate, string? CompletedTask, string XpReason, int XpAwarded);
public sealed record VitaCaptureCommit(VitaCaptureReceiptDto Receipt, bool Created, VitaProgramCaptureEffects? Effects = null);

public interface IVitaCaptureProposalTokens
{
    string Protect(VitaCaptureProposal proposal);
    VitaCaptureProposal Unprotect(string token);
}

public interface IVitaCaptureStore
{
    /// <summary>Recupera el comprobante de la operación sin repetir la escritura.</summary>
    Task<VitaCaptureReceiptDto?> FindReceiptAsync(VitaCaptureProposal proposal, CancellationToken ct);
    Task ValidateMeasurementAsync(Guid patientId, VitaCaptureData data, CancellationToken ct);
    Task<VitaCaptureCommit> ConfirmAsync(VitaCaptureProposal proposal, CancellationToken ct);
}

public sealed record ProposeVitaCaptureCommand(Guid UserId, ProposeVitaCaptureRequest Input) : IRequest<VitaCaptureProposalDto>;
public sealed record ConfirmVitaCaptureCommand(Guid UserId, ConfirmVitaCaptureRequest Input) : IRequest<VitaCaptureReceiptDto>;

public sealed class ProposeVitaCaptureValidator : AbstractValidator<ProposeVitaCaptureCommand>
{
    public ProposeVitaCaptureValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Input.Tool).Must(x => x is VitaCaptureRules.Measurement or VitaCaptureRules.Exercise or VitaCaptureRules.ProtocolStep
            or VitaCaptureRules.CloseDay || VitaCaptureRules.RequiresMedicationAccess(x)
            || VitaCaptureRules.IsProgramTool(x));
        RuleFor(x => x.Input.Channel).Must(VitaCaptureRules.IsChannel);
        RuleFor(x => x.Input.TurnId).Must(VitaCaptureRules.IsTurnId);
        RuleFor(x => x.Input.ObservedAt).NotEmpty();
    }
}

public sealed class ConfirmVitaCaptureValidator : AbstractValidator<ConfirmVitaCaptureCommand>
{
    public ConfirmVitaCaptureValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Input.Token).NotEmpty().MaximumLength(VitaCaptureRules.MaxTokenLength);
        RuleFor(x => x.Input.Channel).Must(VitaCaptureRules.IsChannel);
        RuleFor(x => x.Input.TurnId).Must(VitaCaptureRules.IsTurnId);
        RuleFor(x => x.Input.Confirmed).Equal(true);
    }
}

public static class VitaCaptureRules
{
    // Encrypted proposals carry the confirmed portion details, including non-ASCII labels.
    public const int MaxTokenLength = 32768;
    public const string CloseDay = "close_day";
    public const string Exercise = "complete_exercise";
    public const string ProtocolStep = "complete_protocol_step";
    public const string Measurement = "record_measurement";
    public const string Medication = "record_medication_dose";
    public const string Symptom = "record_symptom";
    public const string Prn = "record_prn_dose";
    public const string Snooze = "snooze_dose";
    public static bool RequiresMedicationAccess(string? tool) => tool is Symptom or Snooze or Medication or Prn;
    public const string Water = "record_water";
    public const string Meal = "record_meal";
    public const string CheckIn = "record_checkin";
    private static readonly NutritionIntakePayloadValidator IntakeValidator = new();

    public static bool IsChannel(string? value) => value is "vita_chat" or "vita_voice" or "vita_whatsapp";
    public static bool IsProgramTool(string? value) => value is Meal or Water or CheckIn;
    public static bool IsTurnId(string? value) => value is { Length: > 0 and <= 256 }
        && value == value.Trim() && !value.Any(char.IsControl);

    public static bool RequiresAdditionalConfirmation(VitaCaptureData data) =>
        data is { Tool: Measurement, MetricCode: "temperature_c", Value: 45m };

    public static ValidationException Invalid(string field, string code) => new([new ValidationFailure(field, code)]);

    public static void Validate(VitaCaptureData data, DateTimeOffset now)
    {
        if (data.ObservedAt == default || data.ObservedAt > now)
            throw Invalid("observedAt", "VITA_CAPTURE_INVALID_DATE");

        if (data.Tool == Prn)
        {
            if (data.PrnRegimenId is not { } regimen || regimen == Guid.Empty
                || string.IsNullOrWhiteSpace(data.PrnName) || data.PrnName.Length > 150
                || data is not { Program: null, MetricCode: null, UnitCode: null, Value: null, DoseId: null,
                    Status: null, ScheduledAt: null, SupersedesId: null, SnoozeMinutes: null, Severity: null,
                    Symptom: null, Protocol: null, Closure: null, Estimated: false })
                throw Invalid("prnName", "VITA_CAPTURE_PRN_INVALID");
            return;
        }
        if (data.PrnName is not null || data.PrnRegimenId is not null)
            throw Invalid("prnName", "VITA_CAPTURE_PRN_INVALID");
        if ((data.Tool == CloseDay) != (data.Closure is not null))
            throw Invalid("closure", "VITA_CAPTURE_INVALID_CLOSURE");
        data.Closure?.RequireValid();
        if (data.Tool is Exercise or ProtocolStep or CloseDay)
        {
            if (data is not { Program: null, MetricCode: null, UnitCode: null, Value: null, DoseId: null,
                    Status: null, ScheduledAt: null, SupersedesId: null, SnoozeMinutes: null, Severity: null, Symptom: null }
                || data.Protocol is not { } step || step.LocalDate == default
                || (data.Tool == CloseDay
                    ? step is not { Step: "close", Day: >= 1 and <= 365, Minutes: null }
                    : data.Tool == Exercise
                    ? step is not { Step: "exercise", Day: >= 1 and <= 365, Minutes: > 0 }
                    : step is not { Step: "diet" or "vitals" or "chest", Day: null, Minutes: null }))
                throw Invalid("step", "VITA_CAPTURE_INVALID_STEP");
            return;
        }
        if (data.Protocol is not null) throw Invalid("step", "VITA_CAPTURE_INVALID_STEP");
        if (data.Tool == Symptom)
        {
            if (string.IsNullOrWhiteSpace(data.Symptom) || data.Symptom.Length > 200 || data.Symptom.Any(char.IsControl)
                || data.Severity is not ("mild" or "moderate" or "severe") || data.ObservedAt < now.AddDays(-366)
                || data is not { Program: null, MetricCode: null, UnitCode: null, Value: null, DoseId: null,
                    Status: null, ScheduledAt: null, SupersedesId: null, SnoozeMinutes: null })
                throw Invalid("symptom", "VITA_CAPTURE_INVALID_SYMPTOM");
            return;
        }
        if (data.Symptom is not null || data.Severity is not null || data.Tool != Snooze && data.SnoozeMinutes is not null)
            throw Invalid("tool", "VITA_CAPTURE_INVALID_ARGUMENTS");
        if (IsProgramTool(data.Tool))
        {
            ValidateProgramCapture(data);
            return;
        }
        if (data.Program is not null)
            throw Invalid("tool", "VITA_CAPTURE_INVALID_PROGRAM");

        if (data.Tool is Medication or Snooze)
        {
            if (data.DoseId is null || data.DoseId == Guid.Empty || data.ScheduledAt is null || data.ScheduledAt == default(DateTimeOffset)
                || (data.Tool == Snooze ? !MedicationSnooze.Supported(data.SnoozeMinutes) || data.Status is not null
                    : data.Status is not ("taken" or "omitted")) || data.SupersedesId is not null
                || data.MetricCode is not null || data.UnitCode is not null || data.Value is not null)
                throw Invalid("doseId", "VITA_CAPTURE_INVALID_DOSE");
            return;
        }

        if (data.Tool != Measurement || data.DoseId is not null || data.ScheduledAt is not null
            || data.Status is not null || data.SupersedesId == Guid.Empty)
            throw Invalid("tool", "VITA_CAPTURE_INVALID_MEASUREMENT");

        (string? Unit, decimal Min, decimal Max, int Scale) limits = data.MetricCode switch
        {
            "weight" => ("kg", WeightInputLimits.Min, WeightInputLimits.Max, 2),
            "heart_rate" => ("bpm", VitalCaptureLimits.HeartRateMin, VitalCaptureLimits.HeartRateMax, 0),
            "systolic_bp" => ("mmhg", VitalCaptureLimits.SystolicMin, VitalCaptureLimits.SystolicMax, 0),
            "diastolic_bp" => ("mmhg", VitalCaptureLimits.DiastolicMin, VitalCaptureLimits.DiastolicMax, 0),
            "o2_saturation" => ("pct", VitalCaptureLimits.OxygenMin, VitalCaptureLimits.OxygenMax, 0),
            "temperature_c" => ("celsius", VitalCaptureLimits.TemperatureMin, VitalCaptureLimits.TemperatureMax, 2),
            _ => default,
        };
        if (limits.Unit is null || data.UnitCode != limits.Unit)
            throw Invalid("unitCode", "VITA_CAPTURE_INVALID_METRIC_OR_UNIT");
        if (data.Value is not { } value || value < limits.Min || value > limits.Max || decimal.Round(value, limits.Scale) != value)
            throw Invalid("value", "VITA_CAPTURE_VALUE_OUT_OF_RANGE");
    }

    private static void ValidateProgramCapture(VitaCaptureData data)
    {
        if (data.Program is not { } program || program.EnrollmentId == Guid.Empty || program.LocalDate == default
            || data.MetricCode is not null || data.Value is not null || data.UnitCode is not null
            || data.SupersedesId is not null || data.DoseId is not null || data.ScheduledAt is not null || data.Status is not null)
            throw Invalid("tool", "VITA_CAPTURE_INVALID_PROGRAM");

        if (data.Tool == CheckIn)
        {
            if (program.Meal is not null || program.MoodScore is not (>= 1 and <= 5))
                throw Invalid("moodScore", "VITA_CAPTURE_INVALID_MOOD");
            return;
        }

        if (data.Tool == Water)
        {
            if (program.MoodScore is not null || program.Meal is not { MealCode: "agua", Items: null, AmountMl: >= 1 and <= 5000,
                Calories: null, ProteinG: null, CarbsG: null, FatG: null, FiberG: null })
                throw Invalid("amountMl", "VITA_CAPTURE_INVALID_WATER");
            return;
        }
        if (program.MoodScore is not null || program.Meal is not { AmountMl: null, MealCode: "des" or "alm" or "mer" or "cen" } meal)
            throw Invalid("meal", "VITA_CAPTURE_INVALID_MEAL");
        var values = new[] { meal.Calories, meal.ProteinG, meal.CarbsG, meal.FatG, meal.FiberG };
        if (!IntakeValidator.Validate(meal.ToIntake(null)).IsValid
            || values.Any(v => v is { } number && decimal.Round(number, 2) != number))
            throw Invalid("meal", "VITA_CAPTURE_INVALID_NUTRIENT");
    }

    public static DateTimeOffset NormalizeInstant(DateTimeOffset value)
    {
        var utcTicks = value.UtcTicks;
        return new(utcTicks - utcTicks % 10, TimeSpan.Zero);
    }
}

public sealed class VitaCaptureHandlers(VitaPatientAccess access, IVitaCaptureProposalTokens tokens,
    IVitaCaptureStore store, MedicationControlService medications, ICacheService cache, TimeProvider clock,
    IProgramRepository programs, IProgramMetricsQueue? metrics = null, IBiometriaMetricsQueue? biometria = null,
    IVitaMotorReader? motor = null, VitaMealEstimator? estimator = null)
    : IRequestHandler<ProposeVitaCaptureCommand, VitaCaptureProposalDto>,
      IRequestHandler<ConfirmVitaCaptureCommand, VitaCaptureReceiptDto>
{
    public async Task<VitaCaptureProposalDto> Handle(ProposeVitaCaptureCommand request, CancellationToken ct)
    {
        var patient = await access.RequireAsync(request.UserId, "chat", ct);
        var input = request.Input;
        var now = clock.GetUtcNow();
        var observedAt = VitaCaptureRules.NormalizeInstant(input.ObservedAt);
        if (input.ObservedAt == default || input.ObservedAt > now)
            throw VitaCaptureRules.Invalid("observedAt", "VITA_CAPTURE_INVALID_DATE");
        // The internal caller supplies source foods or a photo, never computed item values.
        if (input.Meal?.Items is not null)
            throw VitaCaptureRules.Invalid("items", "VITA_CAPTURE_INVALID_MEAL");
        if (input.Estimate is { } estimate)
        {
            if (estimator is null || input.Tool != VitaCaptureRules.Meal || input.Meal is not { } meal
                || meal != new VitaMealCapture(meal.MealCode))
                throw VitaCaptureRules.Invalid("estimate", "VITA_CAPTURE_INVALID_MEAL");
            await access.RequireAsync(request.UserId, "food", ct);
            input = input with { Meal = await estimator.EstimateAsync(request.UserId, meal.MealCode, estimate, ct) };
        }
        VitaProgramCapture? program = null;
        if (VitaCaptureRules.IsProgramTool(input.Tool))
        {
            var enrollment = await programs.GetActiveEnrollmentForPatientAsync(patient.Id, ct)
                ?? throw new NotFoundException("VITA_CAPTURE_ENROLLMENT_UNAVAILABLE");
            var zone = TimeZoneInfo.FindSystemTimeZoneById(enrollment.Timezone);
            var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(observedAt, zone).DateTime);
            if (localDate < enrollment.StartLocalDate)
                throw VitaCaptureRules.Invalid("observedAt", "VITA_CAPTURE_INVALID_DATE");
            program = new VitaProgramCapture(enrollment.Id, localDate, input.Meal, input.MoodScore);
        }
        else if (input.Meal is not null || input.MoodScore is not null)
            throw VitaCaptureRules.Invalid("tool", "VITA_CAPTURE_INVALID_PROGRAM");

        if (input.Step is not null && input.Tool != VitaCaptureRules.ProtocolStep
            || input.Yesterday && input.Tool != VitaCaptureRules.Exercise)
            throw VitaCaptureRules.Invalid("step", "VITA_CAPTURE_INVALID_STEP");
        VitaProtocolCapture? protocol = null;
        if (input.Tool == VitaCaptureRules.ProtocolStep)
        {
            var zone = MedicationControlService.Zone(patient.Timezone);
            protocol = new(input.Step ?? "", DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime));
        }
        if (input.Tool == VitaCaptureRules.CloseDay)
        {
            if (motor is null || await motor.ReadAsync(patient.Id, request.UserId, "day", ct) is not { } plan
                || plan.LogStatus == "recorded")
                throw new BusinessRuleViolationException("VITA_CAPTURE_DAY_UNAVAILABLE");
            protocol = new("close", plan.TodayLocalDate, plan.Day);
        }
        if (input.Tool == VitaCaptureRules.Exercise)
        {
            var scope = input.Yesterday ? "exercise_yesterday" : "exercise";
            if (motor is null || await motor.ReadAsync(patient.Id, request.UserId, scope, ct) is not { } plan
                || plan.State == "paused" || plan.Exercise is not MotorExerciseSessionDto { Minutes: > 0 } session)
                throw new NotFoundException("VITA_SESSION_UNAVAILABLE");
            protocol = new("exercise", plan.TodayLocalDate.AddDays(input.Yesterday ? -1 : 0), plan.Day, session.Minutes);
        }
        PrnDto? prn = null;
        if (input.Tool == VitaCaptureRules.Prn)
        {
            if (string.IsNullOrWhiteSpace(input.PrnName) || input.PrnName.Length > 150)
                throw VitaCaptureRules.Invalid("prnName", "VITA_CAPTURE_PRN_INVALID");
            prn = await medications.RequireVitaPrnAsync(patient.Id, input.PrnName, observedAt.UtcDateTime, ct);
        }
        var data = new VitaCaptureData(input.Tool, input.MetricCode, input.Value,
            input.UnitCode, observedAt, input.SupersedesId,
            input.DoseId, input.ScheduledAt?.ToUniversalTime(), input.Status, program,
            input.Symptom, input.Severity, input.SnoozeMinutes, protocol, input.Estimate is not null, input.Closure,
            prn?.Name ?? input.PrnName, prn?.Id);
        VitaCaptureRules.Validate(data, now);
        // Las unidades y códigos vienen del catálogo canónico. Nunca se convierten por inferencia.
        if (data.Tool == VitaCaptureRules.Measurement)
            await store.ValidateMeasurementAsync(patient.Id, data, ct);
        else if (data.Tool == VitaCaptureRules.Symptom)
            await medications.EnsureVitaAccessAsync(patient.Id, ct);
        else if (data.Tool is VitaCaptureRules.Medication or VitaCaptureRules.Snooze)
        {
            var zone = MedicationControlService.Zone(patient.Timezone);
            var instant = data.Tool == VitaCaptureRules.Snooze ? data.ScheduledAt!.Value : now;
            if (instant < now - MedicationSnooze.Window || instant > now)
                throw new BusinessRuleViolationException("VITA_CAPTURE_DOSE_CHANGED");
            var localDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
            var day = await medications.ReadCurrentDayAsync(patient.Id, localDate, zone, now, ct);
            var dose = day.Doses.SingleOrDefault(x => x.Id == data.DoseId && x.ScheduledAt == data.ScheduledAt!.Value.UtcDateTime)
                ?? throw new NotFoundException("VITA_CAPTURE_DOSE_UNAVAILABLE");
            if (dose.ScheduledAt > now.UtcDateTime || dose.Status != "pending" && dose.Status != data.Status)
                throw new BusinessRuleViolationException("VITA_CAPTURE_DOSE_CHANGED");
        }

        var expiresAt = now.AddMinutes(5);
        var proposal = new VitaCaptureProposal(patient.Id, request.UserId, input.Channel, input.TurnId, data, expiresAt, Guid.NewGuid());
        var token = tokens.Protect(proposal);
        if (token.Length > VitaCaptureRules.MaxTokenLength)
            throw VitaCaptureRules.Invalid("items", "VITA_CAPTURE_TOO_LARGE");
        return new(token, expiresAt, VitaCaptureRules.RequiresAdditionalConfirmation(data), data);
    }

    public async Task<VitaCaptureReceiptDto> Handle(ConfirmVitaCaptureCommand request, CancellationToken ct)
    {
        var input = request.Input;
        if (!input.Confirmed)
            throw VitaCaptureRules.Invalid("confirmed", "VITA_CAPTURE_CONFIRMATION_REQUIRED");
        var proposal = tokens.Unprotect(input.Token);
        var patient = await access.RequireAsync(request.UserId, "chat", ct);
        if (patient.Id != proposal.PatientId || request.UserId != proposal.UserId)
            throw new ForbiddenException("VITA_CAPTURE_OWNER_MISMATCH");
        if (input.Channel != proposal.Channel || input.TurnId != proposal.TurnId)
            throw new BusinessRuleViolationException("VITA_CAPTURE_TURN_MISMATCH");
        var now = clock.GetUtcNow();
        if (proposal.ExpiresAt <= now)
            throw VitaCaptureRules.Invalid("token", "VITA_CAPTURE_EXPIRED");
        VitaCaptureRules.Validate(proposal.Data, now);
        if (VitaCaptureRules.RequiresAdditionalConfirmation(proposal.Data) && !input.ConfirmedUnusual)
            throw new BusinessRuleViolationException("VITA_CAPTURE_ADDITIONAL_CONFIRMATION_REQUIRED");
        if (VitaCaptureRules.RequiresMedicationAccess(proposal.Data.Tool))
            medications.EnsureEnabled();

        var result = await store.ConfirmAsync(proposal, ct);
        if (proposal.Data.Tool == VitaCaptureRules.Measurement)
        {
            if (result.Created && biometria is not null)
            {
                var observed = TimeZoneInfo.ConvertTime(proposal.Data.ObservedAt, MedicationControlService.Zone(patient.Timezone));
                await biometria.EnqueueAsync(new BiometriaMeasuredEvent(patient.Id, patient.Gender, patient.CityId?.ToString(),
                    DateOnly.FromDateTime(observed.DateTime), null, null, null, null, null), ct);
            }
            await cache.RemoveAsync(CacheKeys.MetricsHistory(patient.Id), ct);
            await cache.RemoveAsync(CacheKeys.MyMetricsHistory(patient.Id), ct);
        }
        if (metrics is not null && result.Effects is { } effects)
        {
            if (effects.CompletedTask is { } task)
                await metrics.EnqueueAsync(new TaskCompletedMetricEvent(effects.LocalDate, task, effects.XpAwarded), ct);
            if (effects.XpAwarded > 0)
                await metrics.EnqueueAsync(new XpAwardedMetricEvent(effects.LocalDate, effects.XpReason, effects.XpAwarded), ct);
        }
        return result.Receipt;
    }
}
