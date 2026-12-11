using CoppAddresd.Application.DTOs.ProgramProgress;
using CoppAddresd.Application.Features.ProgramProgress.Events;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Enums.ProgramProgress;
using CoppAddresd.Domain.Exceptions;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CoppAddresd.Application.Features.ProgramProgress.Commands.CompleteTask;

/// <summary>
/// Orquesta la completación de una tarea (SPEC §6.2):
/// 1. Rechaza <c>emocional</c> sin <c>moodScore</c> (nunca fabrica datos
///    clínicos; el repositorio también lo exige, defensa en profundidad).
/// 2. Chequea "due today": la fecha no puede ser futura en la zona del
///    paciente (SPEC §6.1); completaciones pasadas (offline) se permiten.
/// 3. Delega la persistencia idempotente a <c>IProgramRepository</c>.
/// 4. Mapea el resultado tipado (primera escritura vs replay) al shape §7.2;
///    una clave de idempotencia reutilizada con otra tarea/fecha es 409 (AC-04).
/// El actor (para auditoría) llega en <paramref name="CompleteTaskCommand.ActorId"/>;
/// la capa API lo resuelve desde <c>ICurrentContext</c> (precedente del repo).
/// </summary>
public sealed class CompleteTaskCommandHandler(
    IProgramRepository repository,
    IProgramMetricsQueue? metricsQueue,
    IBiometriaMetricsQueue? biometriaQueue,
    ILogger<CompleteTaskCommandHandler> logger,
    CoppAddresd.Application.WhatsApp.IWhatsAppReminderHooks? whatsappReminders = null,
    CoppAddresd.Application.Features.VitaProactive.IVitaProactiveEventQueue? proactiveQueue = null) : IRequestHandler<CompleteTaskCommand, CompleteTaskResponseDto>
{
    public CompleteTaskCommandHandler(
        IProgramRepository repository,
        ILogger<CompleteTaskCommandHandler> logger)
        : this(repository, null, null, logger)
    {
    }

    public CompleteTaskCommandHandler(
        IProgramRepository repository,
        IProgramMetricsQueue? metricsQueue,
        ILogger<CompleteTaskCommandHandler> logger)
        : this(repository, metricsQueue, null, logger)
    {
    }

    public async Task<CompleteTaskResponseDto> Handle(CompleteTaskCommand request, CancellationToken ct)
    {
        if (request.TaskCode == TaskCode.emocional && !request.MoodScore.HasValue)
        {
            throw new UnprocessableEntityException(
                "MOOD_SCORE_REQUIRED: la tarea emocional requiere moodScore (1..5).");
        }

        var todayLocal = await repository.GetPatientLocalTodayAsync(request.EnrollmentId, ct)
            ?? throw new NotFoundException(
                $"NO_ACTIVE_ENROLLMENT: no existe la inscripción {request.EnrollmentId}.");

        if (request.LocalDate > todayLocal)
        {
            throw new UnprocessableEntityException(
                $"DATE_OUTSIDE_ACTIVE_WEEK: la fecha {request.LocalDate:yyyy-MM-dd} es futura " +
                $"(hoy local de la persona: {todayLocal:yyyy-MM-dd}).");
        }

        var input = new CompleteTaskInput(
            request.EnrollmentId,
            request.LocalDate,
            request.TaskCode,
            request.ClientRequestId,
            request.ClientCompletedAt,
            request.MoodScore,
            request.Barriers,
            request.ContentFingerprint,
            Vitals: request.Vitals,
            ActorId: request.ActorId,
            Emotional: request.Emotional);

        var result = await repository.CompleteTaskAsync(input, ct);

        if (result.Outcome == CompleteTaskOutcome.IdempotencyKeyReused)
        {
            throw new BusinessRuleViolationException(
                "IDEMPOTENCY_KEY_REUSED: la clave clientRequestId ya fue usada para otra tarea o fecha.");
        }

        if (result.Outcome == CompleteTaskOutcome.Created)
        {
            if (metricsQueue is not null)
            {
                await metricsQueue.EnqueueAsync(
                    new TaskCompletedMetricEvent(request.LocalDate, request.TaskCode.ToString(), result.PointsAwarded), ct);

                if (result.PointsAwarded > 0)
                {
                    await metricsQueue.EnqueueAsync(
                        new XpAwardedMetricEvent(request.LocalDate, $"TASK_{request.TaskCode}", result.PointsAwarded), ct);
                }
            }

            if (request.TaskCode == TaskCode.vitals && request.Vitals is not null && biometriaQueue is not null)
            {
                var patientInfo = await repository.GetPatientBiometriaInfoAsync(request.EnrollmentId, ct);
                if (patientInfo is not null)
                {
                    await biometriaQueue.EnqueueAsync(
                        new BiometriaMeasuredEvent(
                            PatientId: patientInfo.PatientId,
                            Gender: patientInfo.Gender,
                            CityId: patientInfo.CityId?.ToString(),
                            ObservedDate: request.LocalDate,
                            Imc: null,
                            BodyFatPct: null,
                            GlucosaFasting: request.Vitals.Glucose,
                            Waist: null,
                            Hip: null
                        ), ct);
                }
            }
        }

        logger.LogInformation(
            "Program.CompleteTask: enrollment={EnrollmentId} fecha={LocalDate} tarea={TaskCode} " +
            "outcome={Outcome} puntos={Points} balance={Balance}",
            request.EnrollmentId, request.LocalDate, request.TaskCode,
            result.Outcome, result.PointsAwarded, result.XpBalanceAfter);

        // CompleteTaskAsync ya confirmó su transacción: resolver racha/podcast con las fuentes actuales.
        if (whatsappReminders is not null)
        {
            try { await whatsappReminders.RefreshEnrollmentAsync(request.EnrollmentId, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogWarning("WhatsApp: reconciliación de tareas diferida; causa={Cause}", ex.GetType().Name); }
        }

        // Check-in emocional de hoy recién creado → cierre de Vita proactiva (best-effort, tras el commit).
        if (proactiveQueue is not null && result.Outcome == CompleteTaskOutcome.Created
            && request.TaskCode == TaskCode.emocional && request.LocalDate == todayLocal)
        {
            try
            {
                if (await repository.GetPatientBiometriaInfoAsync(request.EnrollmentId, ct) is { } patient)
                    await proactiveQueue.EnqueueAsync(patient.PatientId,
                        CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog.CheckinWrap, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogWarning("Vita proactiva: no se encoló checkin_wrap; causa={Cause}", ex.GetType().Name); }
        }

        return CompleteTaskResponseDto.FromResult(result);
    }
}
