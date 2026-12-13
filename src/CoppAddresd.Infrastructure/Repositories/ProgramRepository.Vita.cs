using CoppAddresd.Domain.Entities.ProgramProgress;
using CoppAddresd.Infrastructure.Persistence;
using System.Data;
using CoppAddresd.Application.DTOs.ProgramProgress;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.ProgramProgress.DTOs.Nutrition;
using CoppAddresd.Domain.Enums.ProgramProgress;
using CoppAddresd.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

// Extensión aislada: no altera contratos ni fuentes de Bienestar. Comparar revisión fuera
// de la transacción de CompleteTask permitiría completar contenido cambiado entre ambos pasos.
public sealed partial class ProgramRepository : IVitaTaskWriter
{
    internal async Task<NutritionLogResultDto> RecordVitaMealAsync(VitaCaptureProposal proposal, CancellationToken ct)
    {
        var program = proposal.Data.Program!;
        var meal = program.Meal!;
        var intake = meal.ToIntake(proposal.Channel);
        if (proposal.Data.Tool == VitaCaptureRules.Water)
        {
            if (dbContext.Database.CurrentTransaction is null)
                throw new InvalidOperationException("El agua requiere la transacción de la propuesta.");
            // La app escribe el acumulado. Sumar el incremento una sola vez bajo su mismo bloqueo.
            var enrollment = await dbContext.ProgramEnrollments.FromSqlInterpolated(
                $"SELECT * FROM app.program_enrollments WHERE id = {program.EnrollmentId} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (enrollment?.PatientId != proposal.PatientId || enrollment.Status != ProgramEnrollmentStatus.Active)
                throw new BusinessRuleViolationException("VITA_CAPTURE_ENROLLMENT_CHANGED");
            var current = await (from check in dbContext.HabitChecks
                                 join template in dbContext.HabitTemplates on check.HabitTemplateId equals template.Id
                                 join row in dbContext.NutritionIntakeLogs on check.Id equals row.HabitCheckId
                                 where check.PatientId == proposal.PatientId && check.LocalDate == program.LocalDate
                                     && template.Code == "agua"
                                 select row.WaterMl).SingleOrDefaultAsync(ct) ?? 0;
            var total = checked(current + meal.AmountMl!.Value);
            if (total > 5000) throw VitaCaptureRules.Invalid("amountMl", "VITA_CAPTURE_INVALID_WATER");
            intake = intake with { WaterMl = total };
        }
        return await LogNutritionCoreAsync(proposal.PatientId, Enum.Parse<MealCode>(meal.MealCode), program.LocalDate,
            intake, proposal.UserId, $"vita:{proposal.Nonce:N}", ct, program.EnrollmentId);
    }

    private async Task<bool> UsesProtocolRewardsAsync(Guid patientId, CancellationToken ct) =>
        await dbContext.Motor365People.AsNoTracking().AnyAsync(p => p.PatientId == patientId, ct)
            || await dbContext.Database.SqlQuery<bool>($"""
                SELECT EXISTS(SELECT 1 FROM app.protocol_reward_entries WHERE patient_id = {patientId}) AS "Value"
                """).SingleAsync(ct);

    internal sealed record VitaMood(DateTime CreatedAt, SavedEmotionalAssessmentDto Assessment);

    internal static Task<VitaMood?> ReadVitaMoodAsync(AppDbContext db, Guid patient, Guid enrollment,
        DateOnly date, CancellationToken ct) =>
        db.EmotionalRecords.AsNoTracking()
            .Where(x => x.PatientId == patient && x.ProgramEnrollmentId == enrollment && x.RecordedLocalDate == date)
            .Select(x => new VitaMood(x.CreatedAt, new SavedEmotionalAssessmentDto(x.MoodScore, x.Barriers,
                new EmotionalAssessmentPayload(x.StressScore, x.MotivationScore, x.SleepMinutes, x.SleepSource,
                    x.SleepRecordedAt, x.Notes, x.SleepDeviceId, x.SleepNightDate, x.SleepQuality))))
            .SingleOrDefaultAsync(ct);

    internal static EmotionalRecord VitaMoodRecord(VitaCaptureProposal proposal)
    {
        if (proposal.Data.Tool != VitaCaptureRules.CheckIn ||
            proposal.Data.Program is not { MoodScore: >= 1 and <= 5 } program)
            throw new UnprocessableEntityException("VITA_CAPTURE_INVALID_MOOD");
        return new EmotionalRecord
        {
            Id = Guid.NewGuid(), PatientId = proposal.PatientId, ProgramEnrollmentId = program.EnrollmentId,
            RecordedLocalDate = program.LocalDate, MoodScore = program.MoodScore.Value
        };
    }

    internal async Task<(Guid Id, CompleteTaskResult? Legacy)> RecordVitaCheckInAsync(VitaCaptureProposal proposal, CancellationToken ct)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El check-in de Vita requiere la transacción de la persona.");
        var program = proposal.Data.Program!;
        var enrollment = await dbContext.ProgramEnrollments.FromSqlInterpolated(
            $"SELECT * FROM app.program_enrollments WHERE id = {program.EnrollmentId} FOR UPDATE").FirstOrDefaultAsync(ct);
        if (enrollment is null || enrollment.PatientId != proposal.PatientId || enrollment.Status != ProgramEnrollmentStatus.Active)
            throw new BusinessRuleViolationException("VITA_CAPTURE_ENROLLMENT_CHANGED");
        if (program.LocalDate < enrollment.StartLocalDate || program.LocalDate > PatientLocalToday(enrollment.Timezone))
            throw new UnprocessableEntityException("VITA_CAPTURE_INVALID_DATE");
        if (await dbContext.EmotionalRecords.AnyAsync(r => r.ProgramEnrollmentId == enrollment.Id
                && r.RecordedLocalDate == program.LocalDate, ct))
            throw new BusinessRuleViolationException("VITA_CAPTURE_CHECKIN_ALREADY_RECORDED");

        if (await UsesProtocolRewardsAsync(proposal.PatientId, ct))
        {
            var mood = VitaMoodRecord(proposal);
            dbContext.EmotionalRecords.Add(mood);
            // VitaCaptureStore commits the mood, protocol step and receipt together.
            return (mood.Id, null);
        }

        var result = await CompleteTaskCoreAsync(new(enrollment.Id, program.LocalDate, TaskCode.emocional,
            $"vita:{proposal.Nonce:N}", proposal.Data.ObservedAt.UtcDateTime,
            program.MoodScore, null, null, SourceRefType: proposal.Channel, ActorId: proposal.UserId), ct);
        if (result.Outcome != CompleteTaskOutcome.Created)
            throw new BusinessRuleViolationException("VITA_CAPTURE_CHECKIN_ALREADY_RECORDED");
        var id = await dbContext.TaskCompletions.AsNoTracking().Where(x => x.Id == result.TaskCompletionId)
            .Select(x => x.DailyCheckinId).SingleAsync(ct);
        return (id, result);
    }

    public Task<CompleteTaskResult> CompleteAsync(VitaTaskProposal proposal,
        Func<CancellationToken, Task> validate, CancellationToken ct) =>
        dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            dbContext.ChangeTracker.Clear();
            await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            // Mismo orden que consentimiento; su retirada no puede intercalarse con la escritura.
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({proposal.UserId.ToString()}, 0))", ct);
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM app.program_enrollments WHERE id = {proposal.EnrollmentId} FOR UPDATE", ct);
            var owned = await dbContext.ProgramEnrollments.AsNoTracking().AnyAsync(e => e.Id == proposal.EnrollmentId
                && e.Status == ProgramEnrollmentStatus.Active && e.Patient != null && e.Patient.UserId == proposal.UserId
                && e.Patient.Status == "Activo" && e.Patient.DeletedAt == null, ct);
            if (!owned) throw new ForbiddenException("VITA_PROPOSAL_OWNER_MISMATCH");
            var today = await GetPatientLocalTodayAsync(proposal.EnrollmentId, ct);
            if (today != proposal.LocalDate) throw new BusinessRuleViolationException("VITA_STALE");
            await validate(ct);
            var clientId = $"vita:{proposal.ProposalId:N}";
            var existing = await dbContext.TaskCompletions.AsNoTracking().FirstOrDefaultAsync(t =>
                t.EnrollmentId == proposal.EnrollmentId && t.LocalDate == proposal.LocalDate && t.TaskCode == proposal.TaskCode, ct);
            CompleteTaskResult result;
            if (existing is not null)
            {
                if (existing.ClientRequestId != clientId) throw new BusinessRuleViolationException("VITA_STALE");
                result = await BuildReplayResultAsync(proposal.EnrollmentId, existing, ct);
            }
            else
            {
                // Núcleo canónico: tareas programadas, contenido efectivo, XP, descanso y constraints.
                result = await CompleteTaskCoreAsync(new(proposal.EnrollmentId, proposal.LocalDate,
                    proposal.TaskCode, clientId, null, null, null, proposal.ResourceVersion, ActorId: proposal.UserId), ct);
            }
            await transaction.CommitAsync(ct);
            return result;
        });
}
