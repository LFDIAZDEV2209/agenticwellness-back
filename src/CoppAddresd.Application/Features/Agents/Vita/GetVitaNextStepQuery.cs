using System.Data.Common;
using CoppAddresd.Application.Features.Medications;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Enums.HealthTests;
using CoppAddresd.Domain.Enums.ProgramProgress;
using CoppAddresd.Domain.Exceptions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CoppAddresd.Application.Features.Agents.Vita;

public sealed record GetVitaNextStepQuery(Guid UserId, string? ResourceVersion = null) : IRequest<VitaContextDto>
{
    public const string Scope = "next_step";
}

public sealed class GetVitaNextStepQueryValidator : AbstractValidator<GetVitaNextStepQuery>
{
    public GetVitaNextStepQueryValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.ResourceVersion).MaximumLength(64);
    }
}

/// <summary>One factual, read-only next step. Codes are a closed set, not clinical instructions.</summary>
public sealed record VitaNextStepDto(string Kind, string Basis);

public sealed class GetVitaNextStepQueryHandler(VitaPatientAccess access, IProgramRepository programs,
    IHealthTestRepository tests, IVitaClinicalReader clinical, MedicationControlService medications,
    IMotorDayCheckinReader motor, TimeProvider clock, ILogger<GetVitaNextStepQueryHandler> logger)
    : IRequestHandler<GetVitaNextStepQuery, VitaContextDto>
{
    public async Task<VitaContextDto> Handle(GetVitaNextStepQuery request, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        DateOnly? today = null;
        try
        {
            var patient = await access.RequireAsync(request.UserId, "chat", ct);
            var zone = TimeZoneInfo.FindSystemTimeZoneById(patient.Timezone);
            var patientDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            today = patientDay;

            // A recorded, due occurrence is a request to log what happened, never to take a product.
            if (medications.Enabled)
            {
                MedicationCurrentDayDto? day = null;
                try { day = await medications.ReadCurrentDayAsync(patient.Id, today.Value, zone, now, ct); }
                catch (ForbiddenException) { /* This optional module is not enabled for the patient. */ }

                if (day is not null)
                {
                    var products = day.Treatments.ToDictionary(t => t.Id, t => t.ProductType);
                    var dose = day.Doses.Where(d => d.Status == "pending" && d.ScheduledAt <= now.UtcDateTime
                            && !(d.SnoozedUntil > now.UtcDateTime) && products.ContainsKey(d.TreatmentId))
                        .OrderBy(d => d.ScheduledAt).ThenBy(d => d.Id).FirstOrDefault();
                    if (dose is not null)
                        return Match(new(products[dose.TreatmentId] is "supplement" or "vitamin"
                            ? "log_supplement" : "log_medication", "due_dose"), "MedicationControl.ReadCurrentDay",
                            versionResourceId: dose.Id);
                }
            }

            var assignments = await tests.ListActiveAssignmentsByPatientAsync(patient.Id, ct);
            var assessment = assignments.Where(a => a.PatientId == patient.Id && a.AssignedAt <= now.UtcDateTime
                    && (a.Status is HealthTestAssignmentStatus.pending or HealthTestAssignmentStatus.in_progress)
                    && (a.ExpiresAt is null || a.ExpiresAt > now.UtcDateTime))
                .OrderBy(a => a.DueDate ?? DateTime.MaxValue).ThenByDescending(a => a.Priority).ThenBy(a => a.Id)
                .FirstOrDefault();
            if (assessment is not null)
                return Match(new("complete_assessment", "pending_assignment"),
                    "HealthTests.ListActiveAssignments", assessment.Id);

            // La app paga usa Motor 365. No se reemplaza un día bloqueado o cerrado con tareas legadas.
            var motorDay = await motor.ReadAsync(patient.Id, request.UserId, now, ct);
            if (motorDay is not null)
                return motorDay.Pending
                    ? Match(new("complete_checkin", "pending_motor_checkin"), "Motor365.CurrentDay")
                    : Empty();

            var enrollment = await programs.GetActiveEnrollmentForPatientAsync(patient.Id, ct);
            if (enrollment is null) return Empty();
            if (enrollment.PatientId != patient.Id) return Result("forbidden");

            var programDay = await programs.GetPatientLocalTodayAsync(enrollment.Id, ct);
            if (programDay is null) return Result("unavailable");
            var snapshot = await programs.GetSnapshotAsync(enrollment.Id, programDay.Value, ct);
            if (snapshot is null) return Empty();
            if (snapshot.EnrollmentId != enrollment.Id || snapshot.TodayLocalDate != programDay)
                return Result("stale");
            if (snapshot.Template.CurrentWeekStatus != ProgramWeekStatus.Active ||
                programDay < snapshot.Template.CurrentWeekStartDateLocal || programDay > snapshot.Template.CurrentWeekEndDateLocal)
                return Empty();

            today = programDay;
            var pending = snapshot.TodayTasks.Where(t => t.Status == "Pending" && !t.ContentUnavailable &&
                t.Content?.ContentUnavailable != true && (t.TaskCode != TaskCode.ejercicio || snapshot.Rest != true))
                .ToLookup(t => t.TaskCode);

            if (pending[TaskCode.vitals].Any() && programDay == patientDay
                && !await clinical.HasWeightAsync(patient.Id, VitaClinicalReadQueries.StartOfDayUtc(today.Value, zone), now.UtcDateTime, ct))
                return Match(new("log_weight", "pending_vitals_without_weight"), "Program.GetSnapshot + VitaClinical.HasWeight", enrollment.Id);

            if (pending[TaskCode.emocional].Any())
                return Match(new("complete_checkin", "pending_task"), "Program.GetSnapshot", enrollment.Id);
            if (pending[TaskCode.nut].Any())
                return Match(new("log_meal", "pending_task"), "Program.GetSnapshot", enrollment.Id);
            if (pending[TaskCode.podcast].FirstOrDefault(t => t.Content?.MediaId is not null)?.Content?.MediaId is { } media)
                return Match(new("open_podcast", "pending_task"), "Program.GetSnapshot", media);
            if (pending[TaskCode.ejercicio].FirstOrDefault(t => t.Content?.ExerciseRoutineId is not null && t.Content.Rest != true)
                ?.Content?.ExerciseRoutineId is { } routine)
                return Match(new("open_exercise", "pending_task"), "Program.GetSnapshot", routine);
            if (pending[TaskCode.vitals].Any())
                return Match(new("review_vitals_task", "pending_task"), "Program.GetSnapshot", enrollment.Id);
            // El código nutraceutico no identifica un producto. No se prescribe ni se infiere uno.
            return Empty();
        }
        catch (ForbiddenException) { return Result("forbidden"); }
        catch (AiConsentException ex) { return Result(ex.StatusCode == 503 ? "unavailable" : "forbidden"); }
        catch (Exception ex) when (ex is DbException or HttpRequestException or TimeoutException or
            TimeZoneNotFoundException or InvalidTimeZoneException or NotFoundException or MotorException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Vita: siguiente paso no disponible ({ErrorType})", ex.GetType().Name);
            return Result("unavailable");
        }

        VitaContextDto Match(VitaNextStepDto step, string source, Guid? versionResourceId = null)
        {
            var data = new { NextStep = step };
            var version = VitaVersions.Hash(new { Scope = GetVitaNextStepQuery.Scope, LocalDate = today, Data = data, versionResourceId });
            var sources = new VitaSourceDto[] { new(GetVitaNextStepQuery.Scope, source) };
            return request.ResourceVersion is not null && request.ResourceVersion != version
                ? Result("stale", version, sources: sources)
                : Result("ok", version, VitaVersions.Json(data), sources);
        }

        VitaContextDto Empty() => Result(request.ResourceVersion is null ? "empty" : "stale");
        VitaContextDto Result(string status, string? version = null, System.Text.Json.JsonElement? data = null,
            IReadOnlyList<VitaSourceDto>? sources = null)
            => new(status, now, today, version, data, [], sources ?? []);
    }
}
