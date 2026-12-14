using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Features.Wellness365;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using CoppAddresd.Infrastructure.Services;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Medications;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Exceptions;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

/// <summary>Serializa las confirmaciones por paciente y guarda el recibo junto al resultado canónico.</summary>
public sealed class VitaCaptureStore(AppDbContext db, IClinicalMeasurementRepository measurements,
    MedicationControlStore medications, ILegalConsentService consent, TimeProvider clock, ProgramRepository programs,
    IConfiguration? configuration = null, MotorPeople? motor = null, IWellnessPlanGate? gate = null) : IVitaCaptureStore
{
    public async Task ValidateMeasurementAsync(Guid patientId, VitaCaptureData data, CancellationToken ct)
        => await ResolveMeasurementAsync(patientId, data, ct);

    /// <summary>Consulta sin efectos. Solo una propuesta con la misma carga puede acreditar el paso.</summary>
    public async Task<VitaCaptureReceiptDto?> FindReceiptAsync(VitaCaptureProposal proposal, CancellationToken ct)
    {
        if (VitaCaptureRules.RequiresMedicationAccess(proposal.Data.Tool) &&
            !(await medications.GetAccessAsync(proposal.PatientId, ct)).Enabled)
            throw new ForbiddenException("VITA_MEDICATIONS_FORBIDDEN");
        var receipt = await db.VitaWriteReceipts.AsNoTracking().SingleOrDefaultAsync(r =>
            r.PatientId == proposal.PatientId && r.Channel == proposal.Channel &&
            r.TurnId == proposal.TurnId && r.ToolName == proposal.Data.Tool, ct);
        if (receipt is null) return null;
        if (receipt.RequestHash != RequestHash(proposal.Data))
            throw new BusinessRuleViolationException("VITA_CAPTURE_IDEMPOTENCY_CONFLICT");
        return ToResult(receipt);
    }

    private static string RequestHash(VitaCaptureData data)
    {
        var hash = data.Protocol is not null || data.Tool is VitaCaptureRules.Symptom or VitaCaptureRules.Snooze or VitaCaptureRules.Prn
            ? VitaVersions.Hash(data) : data.Tool == VitaCaptureRules.Water ? VitaVersions.Hash(new
        {
            data.Tool, data.ObservedAt, data.Program!.EnrollmentId, data.Program.LocalDate, data.Program.Meal!.AmountMl
        }) : data.Program is { } program ? VitaVersions.Hash(new
        {
            data.Tool, data.ObservedAt, program.EnrollmentId, program.LocalDate, program.MoodScore, program.Meal?.MealCode,
            Calories = FingerprintValue(program.Meal?.Calories), Protein = FingerprintValue(program.Meal?.ProteinG),
            Carbs = FingerprintValue(program.Meal?.CarbsG), Fat = FingerprintValue(program.Meal?.FatG),
            Fiber = FingerprintValue(program.Meal?.FiberG),
        }) : VitaVersions.Hash(new
        {
            data.Tool, data.MetricCode, Value = data.Value?.ToString("G29", CultureInfo.InvariantCulture), data.UnitCode,
            data.ObservedAt, data.SupersedesId, data.DoseId, data.ScheduledAt, data.Status,
        });
        if (data.Program?.Meal?.Items is { Length: > 0 } items)
            hash = VitaVersions.Hash(new { hash, items });
        return hash;
    }

    public async Task<VitaCaptureCommit> ConfirmAsync(VitaCaptureProposal proposal, CancellationToken ct)
    {
        var data = proposal.Data;
        var patientId = proposal.PatientId;
        var hash = RequestHash(data);
        int? adjustments = null;
        var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = data.Tool == VitaCaptureRules.CloseDay
                ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token)
                : await db.Database.BeginTransactionAsync(token);
            // Misma exclusión que la aceptación y revocación de consentimiento.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT pg_advisory_xact_lock(hashtextextended({proposal.UserId.ToString()}, 0))
                """, token);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT id FROM app.patient_profiles WHERE id = {patientId} FOR UPDATE
                """, token);
            var ownsProfile = await db.PatientProfiles.AsNoTracking().AnyAsync(p => p.Id == patientId
                && p.UserId == proposal.UserId && p.DeletedAt == null && p.Status == "Activo", token);
            if (!ownsProfile) throw new ForbiddenException("VITA_CAPTURE_OWNER_MISMATCH");
            await consent.EnsureUserAsync(proposal.UserId, "chat", token);
            if (data.Estimated) await consent.EnsureUserAsync(proposal.UserId, "food", token);
            var now = clock.GetUtcNow();
            if (proposal.ExpiresAt <= now) throw VitaCaptureRules.Invalid("token", "VITA_CAPTURE_EXPIRED");
            if (VitaCaptureRules.RequiresMedicationAccess(data.Tool) && !(await medications.GetAccessAsync(patientId, token)).Enabled)
                throw new ForbiddenException("VITA_MEDICATIONS_FORBIDDEN");

            var receipt = await db.VitaWriteReceipts.AsNoTracking().SingleOrDefaultAsync(r => r.PatientId == patientId
                && r.Channel == proposal.Channel && r.TurnId == proposal.TurnId && r.ToolName == data.Tool, token);
            if (receipt is not null)
            {
                if (receipt.RequestHash != hash) throw new BusinessRuleViolationException("VITA_CAPTURE_IDEMPOTENCY_CONFLICT");
                await transaction.CommitAsync(token);
                return new VitaCaptureCommit(ToResult(receipt), Created: false);
            }

            (string entityType, Guid entityId, VitaProgramCaptureEffects? effects) entity;
            if (data.Tool == VitaCaptureRules.CloseDay)
            {
                if (motor is null || gate is null) throw new NotFoundException("VITA_CAPTURE_DAY_UNAVAILABLE");
                var day = data.Protocol!;
                adjustments = await motor.CloseVitaDayInTransactionAsync(patientId, proposal.UserId,
                    day.LocalDate, day.Day!.Value, data.Closure!.RequireValid(), gate, token);
                entity = ("motor_day", proposal.Nonce, null);
            }
            else entity = await WriteEntityAsync(proposal, now, token);
            var (entityType, entityId, effects) = entity;
            receipt = new VitaWriteReceipt
            {
                Id = Guid.NewGuid(), PatientId = patientId, Channel = proposal.Channel, TurnId = proposal.TurnId,
                ToolName = data.Tool, RequestHash = hash, EntityType = entityType, EntityId = entityId,
                CreatedAt = now.UtcDateTime,
            };
            db.VitaWriteReceipts.Add(receipt);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return new VitaCaptureCommit(ToResult(receipt), Created: true, effects);
        }, ct);
        if (result.Created && data.Tool == VitaCaptureRules.CloseDay)
            await motor!.VitaDayCommittedAsync(patientId, adjustments, ct);
        return result;
    }

    private async Task<(string EntityType, Guid EntityId, VitaProgramCaptureEffects? Effects)> WriteEntityAsync(
        VitaCaptureProposal proposal, DateTimeOffset now, CancellationToken ct)
    {
        switch (proposal.Data.Tool)
        {
            case VitaCaptureRules.ProtocolStep:
            case VitaCaptureRules.Exercise:
                var step = proposal.Data.Protocol!;
                await new ProtocolRewardsRepository(db, clock).CompleteVitaStepAsync(proposal.PatientId, step.LocalDate,
                    step.Step, step.Day, ct);
                return ("protocol_" + step.Step, proposal.Nonce, null);
            case VitaCaptureRules.Symptom:
                var effect = await medications.ReportEffectInTransactionAsync(proposal.PatientId, proposal.UserId,
                    "patient_reported", new MedicationEffectRequest(proposal.Nonce, null, proposal.Data.Symptom!.Trim(),
                        proposal.Data.Severity!, OccurredAt: proposal.Data.ObservedAt), ct);
                return ("medication_effect_report", effect.Id, null);
            case VitaCaptureRules.Prn:
                var prn = await medications.RecordPrnInTransactionAsync(proposal.PatientId, proposal.UserId,
                    proposal.Data.PrnRegimenId!.Value, new(proposal.Nonce, proposal.Data.ObservedAt), proposal.Channel, ct);
                return ("prn_intake", prn.Id, null);
            case VitaCaptureRules.Snooze:
                if (!MedicationReminderTestScope.AppEnabledForUser(configuration, proposal.UserId, proposal.PatientId))
                    throw new NotFoundException("VITA_CAPTURE_SNOOZE_UNAVAILABLE");
                var doseId = proposal.Data.DoseId!.Value;
                if (!await medications.SnoozeInTransactionAsync(proposal.PatientId, doseId,
                    proposal.Data.ScheduledAt!.Value.UtcDateTime, proposal.Data.SnoozeMinutes!.Value,
                    MedicationControlStore.AppReminderChannel, ct))
                    throw new BusinessRuleViolationException("VITA_CAPTURE_DOSE_CHANGED");
                return ("medication_reminder", doseId, null);
            case VitaCaptureRules.Measurement:
                return ("clinical_measurement", await InsertMeasurementAsync(proposal, now.UtcDateTime, ct), null);
            case VitaCaptureRules.Medication:
                return ("medication_dose", await RecordDoseAsync(proposal, now, ct), null);
            case VitaCaptureRules.Water:
            case VitaCaptureRules.Meal:
                var meal = await programs.RecordVitaMealAsync(proposal, ct);
                var intakeId = await db.NutritionIntakeLogs.AsNoTracking().Where(x => x.HabitCheckId == meal.HabitCheckId)
                    .Select(x => x.Id).SingleAsync(ct);
                var water = proposal.Data.Tool == VitaCaptureRules.Water;
                return (water ? "water" : "nutrition_intake_log", intakeId, new(meal.LocalDate, null,
                    water ? "NUTRITION_HYDRATION" : $"NUTRITION_{meal.MealCode}", meal.XpAwarded));
            case VitaCaptureRules.CheckIn:
                var (id, legacy) = await programs.RecordVitaCheckInAsync(proposal, ct);
                if (legacy is not null)
                    return ("daily_checkin", id, new(proposal.Data.Program!.LocalDate,
                        "emocional", "TASK_emocional", legacy.PointsAwarded));
                await new ProtocolRewardsRepository(db, clock).CompleteVitaStepAsync(proposal.PatientId,
                    proposal.Data.Program!.LocalDate, "emotional", null, ct);
                return ("emotional_record", id, null);
            default:
                throw VitaCaptureRules.Invalid("tool", "VITA_CAPTURE_INVALID_PROGRAM");
        }
    }

    private static string? FingerprintValue(decimal? value) => value?.ToString("G29", CultureInfo.InvariantCulture);

    private async Task<Guid> InsertMeasurementAsync(VitaCaptureProposal proposal, DateTime now, CancellationToken ct)
    {
        var data = proposal.Data;
        var catalog = await ResolveMeasurementAsync(proposal.PatientId, data, ct);
        var measurement = new ClinicalMeasurement
        {
            Id = Guid.NewGuid(), PatientId = proposal.PatientId, MetricId = catalog.MetricId, UnitId = catalog.UnitId,
            Value = data.Value!.Value, ObservedAt = data.ObservedAt.UtcDateTime, RecordedAt = now, CreatedAt = now,
            CreatedBy = proposal.UserId, Source = "patient", SourceChannel = proposal.Channel,
            ReportedBy = "patient", Status = "confirmed", SupersedesId = data.SupersedesId,
            IdempotencyKey = VitaVersions.Hash(new { proposal.Channel, proposal.TurnId, data.Tool }),
            Notes = VitaCaptureRules.RequiresAdditionalConfirmation(data) ? "VITA_REVIEW_REQUIRED" : null,
        };
        await measurements.AddBatchAsync([measurement], ct);
        return measurement.Id;
    }

    private async Task<MeasurementCatalog> ResolveMeasurementAsync(Guid patientId, VitaCaptureData data, CancellationToken ct)
    {
        var catalog = await db.MeasurementMetrics.AsNoTracking()
            .Where(m => m.IsActive && m.Code == data.MetricCode && m.DefaultUnit!.IsActive && m.DefaultUnit.Code == data.UnitCode)
            .Select(m => new MeasurementCatalog(m.Id, m.DefaultUnitId))
            .SingleOrDefaultAsync(ct) ?? throw VitaCaptureRules.Invalid("unitCode", "VITA_CAPTURE_CATALOG_UNAVAILABLE");

        if (data.SupersedesId is not { } previousId) return catalog;
        var previous = await db.ClinicalMeasurements.AsNoTracking().Where(m => m.Id == previousId && m.PatientId == patientId)
            .Select(m => new { m.Source, m.ReportedBy, m.SourceChannel, m.Status, m.MetricId, m.UnitId })
            .SingleOrDefaultAsync(ct);
        if (previous is null || previous.Source != "patient" || previous.ReportedBy is not (null or "patient")
            || previous.SourceChannel is "professional" or "lab" or "device")
            throw new ForbiddenException("VITA_CAPTURE_CORRECTION_FORBIDDEN");
        if (previous.MetricId != catalog.MetricId || previous.UnitId != catalog.UnitId)
            throw VitaCaptureRules.Invalid("supersedesId", "VITA_CAPTURE_CORRECTION_METRIC_MISMATCH");
        if (previous.Status != "confirmed" || !await db.EffectiveClinicalMeasurements(patientId)
            .AnyAsync(m => m.Id == previousId, ct))
            throw new BusinessRuleViolationException("VITA_CAPTURE_ALREADY_REPLACED");
        return catalog;
    }

    private async Task<Guid> RecordDoseAsync(VitaCaptureProposal proposal, DateTimeOffset now, CancellationToken ct)
    {
        var data = proposal.Data;
        var request = MedicationControlService.ValidateRecord(new RecordMedicationDoseRequest(
            proposal.Nonce, data.Status!, data.ObservedAt, ScheduledAt: data.ScheduledAt), now);
        var dose = await medications.RecordWithinPatientTransactionAsync(proposal.PatientId, proposal.UserId,
            "patient_reported", data.DoseId!.Value, request, ct,
            proposal.Channel == "vita_whatsapp" ? "whatsapp" : proposal.Channel);
        return dose.Id;
    }

    private static VitaCaptureReceiptDto ToResult(VitaWriteReceipt receipt) => new(receipt.Id, receipt.EntityType, receipt.EntityId);

    private sealed record MeasurementCatalog(Guid MetricId, Guid UnitId);
}
