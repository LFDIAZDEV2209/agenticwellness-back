using CoppAddresd.Application.Features.ProgramProgress.Commands.LogNutrition;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CoppAddresd.Application.DTOs.ProgramProgress;
using CoppAddresd.Application.Features.Media;
using CoppAddresd.Application.Features.ProgramProgress.Commands.BulkAssignProgramContent;
using CoppAddresd.Application.Features.ProgramProgress;
using CoppAddresd.Application.Features.ProgramProgress.Commands.ReconcileStreaks;
using CoppAddresd.Application.Features.ProgramProgress.DTOs.ActivityLog;
using CoppAddresd.Application.Features.ProgramProgress.DTOs.ClinicalXp;
using CoppAddresd.Application.Features.ProgramProgress.DTOs.Erp;
using CoppAddresd.Application.Features.ProgramProgress.DTOs.Interventions;
using CoppAddresd.Application.Features.ProgramProgress.DTOs.Nutrition;
using CoppAddresd.Application.Features.ProgramProgress.DTOs.Scores;
using CoppAddresd.Application.Features.ProgramProgress.DTOs.Weaknesses;
using CoppAddresd.Application.Features.ProgramProgress.Queries.ExportEnrollments;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Application.Services.ProgramProgress;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Entities.ProgramProgress;
using CoppAddresd.Domain.Enums;
using CoppAddresd.Domain.Enums.ProgramProgress;
using CoppAddresd.Domain.Exceptions;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace CoppAddresd.Infrastructure.Repositories;

/// <summary>
/// Repositorio del módulo Progreso del Programa. Implementa el contrato
/// <see cref="IProgramRepository"/> sobre PostgreSQL (schema <c>app</c>).
///
/// Decisiones de implementación (TASKS T-07):
/// - Completar una tarea es una transacción única con la fila de la inscripción
///   bloqueada <c>FOR UPDATE</c>, envuelta en <c>CreateExecutionStrategy()</c>
///   (NpgsqlRetryingExecutionStrategy no soporta transacciones manuales fuera
///   de su unidad retriable; mismo patrón que <c>WellnessRepository</c>).
/// - Idempotencia por <c>(enrollment_id, local_date, task_code)</c> (índice
///   único) + clave <c>client_request_id</c>: replay nunca otorga XP dos veces.
/// - Racha/congelamientos se actualizan con <c>ExecuteUpdate</c> (evita el
///   pitfall de tracking de navegaciones documentado en AGENTS.md).
/// - Toda lectura es <c>AsNoTracking</c>; solo la inscripción bloqueada se
///   rastrea durante <c>CompleteTaskAsync</c>.
/// - Matemática de semanas/días en fecha local del paciente: las fechas llegan
///   ya en zona del paciente; el repositorio solo hace aritmética de
///   <see cref="DateOnly"/> (SPEC §6.11).
///
/// Motor de puntajes (TASKS T-37, SPEC §13): los calculadores
/// (<see cref="IHealthScoreCalculator"/> / <see cref="ITransformationScoreCalculator"/>)
/// son funciones puras sobre los datos de ventana que este repositorio reúne;
/// aquí vive TODO el acceso a BD (lecturas set-based sin N+1 + persistencia
/// compute-on-read). Los parámetros son opcionales para no romper los call
/// sites de tests que construyen el repositorio sin DI.
/// </summary>
public sealed partial class ProgramRepository(
    AppDbContext dbContext,
    IConfiguration configuration,
    IHealthScoreCalculator? healthScoreCalculator = null,
    ITransformationScoreCalculator? transformationScoreCalculator = null,
    IGamifiedNotificationService? gamifiedNotificationService = null,
    IProgramContentResolver? programContentResolver = null,
    IProgramAdaptationEngine? programAdaptationEngine = null,
    IProgramAssignmentNoticeRepository? assignmentNotices = null,
    IPatientScopeGuard? patientScope = null,
    IEffectiveDayContentStore? effectiveStore = null,
    IEffectiveDayContentResolver? effectiveResolver = null,
    Microsoft.Extensions.Logging.ILogger<ProgramRepository>? contentLogger = null,
    TimeProvider? clock = null
) : IProgramRepository
{
    private const int MaxFreezes = 3;

    private readonly IHealthScoreCalculator _healthScoreCalculator =
        healthScoreCalculator
        ?? new HealthScoreCalculator(NullLogger<HealthScoreCalculator>.Instance);

    private readonly ITransformationScoreCalculator _transformationScoreCalculator =
        transformationScoreCalculator
        ?? new TransformationScoreCalculator(NullLogger<TransformationScoreCalculator>.Instance);

    /// <summary>
    /// Notificaciones gamificadas (SPEC §20, "Paso 7b"): opcional para no romper
    /// los call sites de tests que construyen el repositorio sin DI (mismo
    /// patrón que los calculadores). Null → las notificaciones se omiten sin
    /// error; el servicio es best-effort y nunca lanza (AC-42).
    /// </summary>
    private readonly IGamifiedNotificationService? _gamifiedNotificationService =
        gamifiedNotificationService;

    /// <summary>
    /// Resolvedor de contenido del programa (T-74/T-75/T-76): determina el plan
    /// de alimentación activo y la rutina de ejercicio activa para un paciente
    /// en una fecha local. Opcional para no romper call sites de tests.
    /// </summary>
    private readonly IProgramContentResolver? _programContentResolver = programContentResolver;

    /// <summary>
    /// Motor de reglas de adaptación (SPEC §6.8, T-23): funciones puras y
    /// deterministas evaluadas tras cada completación dentro de la misma
    /// transacción. Opcional para no romper call sites de tests; sin DI cae
    /// a la implementación real sin estado.
    /// </summary>
    private readonly IProgramAdaptationEngine _programAdaptationEngine =
        programAdaptationEngine ?? new ProgramAdaptationEngine();

    /// <summary>Cada N días perfectos consecutivos se otorga un congelamiento (OQ-3, default 7).</summary>
    private readonly int _freezeGrantEveryPerfectDays =
        int.TryParse(
            configuration["Program:Streak:FreezeGrantEveryPerfectDays"],
            out var configured
        )
        && configured > 0
            ? configured
            : 7;

    /// <summary>
    /// Umbral de significancia de la XP clínica (SPEC §15, C): |Δ%| favorable
    /// mayor o igual a este valor crea una revisión clínica <c>pending</c> (en
    /// vez de auto-otorgar CLINICAL_IMPROVE). Configurable vía
    /// <c>Program:ClinicalXp:SignificantThresholdPct</c> (default 5).
    /// </summary>
    private readonly decimal _clinicalSignificantThresholdPct =
        decimal.TryParse(
            configuration["Program:ClinicalXp:SignificantThresholdPct"],
            out var configuredThreshold
        )
        && configuredThreshold > 0m
            ? configuredThreshold
            : 5m;

    // ---------------------------------------------------------------- Inscripciones

    public async Task<ProgramEnrollment> EnrollAsync(
        Guid patientId,
        Guid templateId,
        string timezone,
        DateOnly startLocalDate,
        Guid? createdBy = null,
        CancellationToken ct = default
    )
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                _ = await dbContext.PatientProfiles.FromSqlInterpolated(
                    $"SELECT * FROM app.patient_profiles WHERE id = {patientId} FOR UPDATE").SingleAsync(ct);
                if (await dbContext.ProgramEnrollments.AsNoTracking().AnyAsync(e => e.PatientId == patientId
                    && (e.Status == ProgramEnrollmentStatus.Active || e.Status == ProgramEnrollmentStatus.PendingAssignment), ct))
                    throw new BusinessRuleViolationException("PATIENT_ALREADY_ENROLLED: la persona ya tiene una inscripción activa o pendiente.");
                var template =
                    await dbContext
                        .ProgramTemplates.AsNoTracking()
                        .Include(t => t.DayTemplates)
                        .FirstOrDefaultAsync(t => t.Id == templateId, ct)
                    ?? throw new NotFoundException($"Plantilla {templateId} no encontrada.");

                if (template.Status != TemplateStatus.Active)
                {
                    throw new BusinessRuleViolationException(
                        $"TEMPLATE_NOT_ACTIVE: la plantilla {template.Code} no está activa."
                    );
                }

                var now = DateTime.UtcNow;
                var enrollment = new ProgramEnrollment
                {
                    Id = Guid.NewGuid(),
                    PatientId = patientId,
                    TemplateId = templateId,
                    Timezone = timezone,
                    Status = ProgramEnrollmentStatus.Active,
                    StartedAt = now,
                    StartLocalDate = startLocalDate,
                    CurrentWeekNumber = 1,
                    CreatedBy = createdBy,
                    CreatedAt = now,
                };
                dbContext.ProgramEnrollments.Add(enrollment);

                dbContext.StreakStates.Add(
                    new StreakState
                    {
                        EnrollmentId = enrollment.Id,
                        CurrentStreak = 0,
                        LongestStreak = 0,
                        FreezesRemaining = 0,
                        FreezesUsedTotal = 0,
                    }
                );

                // Semanas 1..N: la 1 nace Active con su snapshot; el resto nacen
                // Locked con snapshot vacío que se toma al activar (SPEC §4.5:
                // ediciones de la plantilla aplican a la próxima semana).
                var snapshot = await BuildSnapshotFromTemplateAsync(template.Id, 1, ct);
                for (var weekNumber = 1; weekNumber <= template.TotalWeeks; weekNumber++)
                {
                    var start = startLocalDate.AddDays((weekNumber - 1) * 7);
                    dbContext.ProgramWeeks.Add(
                        new ProgramWeek
                        {
                            Id = Guid.NewGuid(),
                            EnrollmentId = enrollment.Id,
                            WeekNumber = weekNumber,
                            Status =
                                weekNumber == 1
                                    ? ProgramWeekStatus.Active
                                    : ProgramWeekStatus.Locked,
                            WeekStartDateLocal = start,
                            WeekEndDateLocal = start.AddDays(Math.Min(7, EffectiveDayContentResolver.DurationDays(template) - (weekNumber - 1) * 7) - 1),
                            TasksSnapshot = weekNumber == 1 ? snapshot : EmptySnapshot(),
                            TemplateVersionAtStart = template.Version,
                            ActivatedAt = weekNumber == 1 ? now : null,
                            CreatedAt = now,
                        }
                    );
                }

                // PURGA de puntajes de la corrida anterior (re-inscripción
                // tras retiro/completación): health_scores y
                // transformation_scores son POR PACIENTE (no por inscripción)
                // y sus semanas colisionarían con las de la nueva corrida —
                // las filas viejas de las semanas 3..N mapearían a semanas
                // FUTURAS del nuevo historial con puntajes viejos. "Nueva
                // inscripción = historia nueva" (mismo espíritu que
                // streak_states, por inscripción): la purga es deliberada y
                // se documenta en SPEC §13.7.3. Sin filas previas → no-op.
                await dbContext
                    .HealthScores.Where(h => h.PatientId == patientId)
                    .ExecuteDeleteAsync(ct);
                await dbContext
                    .TransformationScores.Where(t => t.PatientId == patientId)
                    .ExecuteDeleteAsync(ct);

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return enrollment;
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                await transaction.RollbackAsync(ct);
                throw new BusinessRuleViolationException(
                    "PATIENT_ALREADY_ENROLLED: la persona ya tiene una inscripción activa."
                );
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    public async Task<ProgramEnrollment> CreatePendingAssignmentAsync(Guid patientId, string templateCode, CancellationToken ct)
    {
        if (dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La inscripción pendiente requiere la transacción del evento.");
        var patient = await dbContext.PatientProfiles.AsNoTracking().SingleAsync(p => p.Id == patientId, ct);
        var template = await dbContext.ProgramTemplates.AsNoTracking()
            .SingleAsync(t => t.Code == templateCode && t.Status == TemplateStatus.Active, ct);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(patient.Timezone);
        var now = DateTime.UtcNow;
        var start = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone));
        var enrollment = new ProgramEnrollment
        {
            Id = Guid.NewGuid(), PatientId = patientId, TemplateId = template.Id,
            Timezone = patient.Timezone, Status = ProgramEnrollmentStatus.PendingAssignment,
            CurrentWeekNumber = 0, StartLocalDate = start, StartedAt = now, CreatedAt = now,
        };
        dbContext.ProgramEnrollments.Add(enrollment);
        dbContext.StreakStates.Add(new StreakState { EnrollmentId = enrollment.Id });
        for (var week = 1; week <= template.TotalWeeks; week++)
        {
            var date = start.AddDays((week - 1) * 7);
            dbContext.ProgramWeeks.Add(new ProgramWeek
            {
                Id = Guid.NewGuid(), EnrollmentId = enrollment.Id, WeekNumber = week,
                Status = ProgramWeekStatus.Locked, WeekStartDateLocal = date,
                WeekEndDateLocal = date.AddDays(Math.Min(7, EffectiveDayContentResolver.DurationDays(template) - (week - 1) * 7) - 1), TasksSnapshot = EmptySnapshot(),
                TemplateVersionAtStart = template.Version, CreatedAt = now,
            });
        }
        await dbContext.HealthScores.Where(h => h.PatientId == patientId).ExecuteDeleteAsync(ct);
        await dbContext.TransformationScores.Where(h => h.PatientId == patientId).ExecuteDeleteAsync(ct);
        await dbContext.SaveChangesAsync(ct);
        return enrollment;
    }

    public async Task<ProgramEnrollment> PauseAsync(
        Guid enrollmentId,
        Guid? actorId = null,
        CancellationToken ct = default
    )
    {
        var now = DateTime.UtcNow;
        var updated = await dbContext
            .ProgramEnrollments.Where(e =>
                e.Id == enrollmentId && e.Status == ProgramEnrollmentStatus.Active
            )
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(e => e.Status, ProgramEnrollmentStatus.Paused)
                        .SetProperty(e => e.PausedAt, now)
                        .SetProperty(e => e.UpdatedBy, actorId)
                        .SetProperty(e => e.UpdatedAt, now),
                ct
            );

        if (updated == 0)
        {
            await EnsureEnrollmentExistsAsync(enrollmentId, ct);
            throw new BusinessRuleViolationException(
                "INVALID_ENROLLMENT_STATE: solo se puede pausar una inscripción activa."
            );
        }

        return await dbContext
            .ProgramEnrollments.AsNoTracking()
            .SingleAsync(e => e.Id == enrollmentId, ct);
    }

    public async Task<ProgramEnrollment> ResumeAsync(
        Guid enrollmentId,
        Guid? actorId = null,
        CancellationToken ct = default
    )
    {
        var now = DateTime.UtcNow;
        var updated = await dbContext
            .ProgramEnrollments.Where(e =>
                e.Id == enrollmentId && e.Status == ProgramEnrollmentStatus.Paused
            )
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(e => e.Status, ProgramEnrollmentStatus.Active)
                        .SetProperty(e => e.PausedAt, (DateTime?)null)
                        .SetProperty(e => e.UpdatedBy, actorId)
                        .SetProperty(e => e.UpdatedAt, now),
                ct
            );

        if (updated == 0)
        {
            await EnsureEnrollmentExistsAsync(enrollmentId, ct);
            throw new BusinessRuleViolationException(
                "INVALID_ENROLLMENT_STATE: solo se puede reanudar una inscripción pausada."
            );
        }

        return await dbContext
            .ProgramEnrollments.AsNoTracking()
            .SingleAsync(e => e.Id == enrollmentId, ct);
    }

    public async Task<ProgramEnrollment> WithdrawAsync(
        Guid enrollmentId,
        Guid? actorId = null,
        CancellationToken ct = default
    )
    {
        return await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async strategyCt =>
        {
            await using var tx = await dbContext.Database.BeginTransactionAsync(strategyCt);
            var enrollment = await dbContext.ProgramEnrollments.AsNoTracking().SingleOrDefaultAsync(e => e.Id == enrollmentId, strategyCt)
                ?? throw new NotFoundException("Inscripción no encontrada.");
            // Mismo orden de lock que publicación de nutrición: paciente antes de inscripción.
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM app.patient_profiles WHERE id={enrollment.PatientId} FOR UPDATE", strategyCt);
            var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            var updated = await dbContext
                .ProgramEnrollments.Where(e =>
                    e.Id == enrollmentId
                    && e.Status != ProgramEnrollmentStatus.Completed
                    && e.Status != ProgramEnrollmentStatus.Withdrawn
                )
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(e => e.Status, ProgramEnrollmentStatus.Withdrawn)
                            .SetProperty(e => e.WithdrawnAt, now)
                            .SetProperty(e => e.UpdatedBy, actorId)
                            .SetProperty(e => e.UpdatedAt, now),
                    strategyCt
                );

            if (updated == 0)
            {
                await EnsureEnrollmentExistsAsync(enrollmentId, strategyCt);
                throw new BusinessRuleViolationException(
                    "INVALID_ENROLLMENT_STATE: la inscripción ya está retirada o completada."
                );
            }

            var today = CoppAddresd.Application.Features.Nutrition.Cases.NutritionStateMachine.Today(new DateTimeOffset(now), enrollment.Timezone);
            var currentCycle = await dbContext.NutritionCycles.AsNoTracking()
                .Where(c => c.PatientId == enrollment.PatientId && c.Number != null && c.StartDate <= today)
                .OrderByDescending(c => c.StartDate).ThenByDescending(c => c.Number).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(strategyCt);
            await dbContext.NutritionCycles.Where(c => c.Id == currentCycle && (c.State == "en_curso" || c.State == "por_revisar"))
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.State, "interrumpido").SetProperty(c => c.InterruptedAt, now), strategyCt);
            var result = await dbContext.ProgramEnrollments.AsNoTracking().SingleAsync(e => e.Id == enrollmentId, strategyCt);
            await tx.CommitAsync(strategyCt);
            return result;
        }, ct);
    }

    // ---------------------------------------------------------------- Lecturas de inscripciones

    public async Task<ProgramEnrollmentDto?> GetEnrollmentAsync(
        Guid enrollmentId,
        CancellationToken ct = default
    )
    {
        var row = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Id == enrollmentId)
            .Select(e => new
            {
                e.Id,
                e.PatientId,
                e.TemplateId,
                e.Timezone,
                e.Status,
                e.StartedAt,
                e.StartLocalDate,
                e.CurrentWeekNumber,
                TotalWeeks = (int?)e.Template!.TotalWeeks ?? 0,
                XpBalance = (int?)
                    e
                        .XpLedgerEntries.Where(x =>
                            x.ValidatedBy != null || x.Rule == null || !x.Rule.RequiresValidation
                        )
                        .OrderByDescending(x => x.BalanceAfter)
                        .Select(x => (int?)x.BalanceAfter)
                        .FirstOrDefault()
                    ?? 0,
                StreakCurrent = (int?)e.StreakState!.CurrentStreak ?? 0,
                StreakLastActive = e.StreakState.LastActiveDate,
                StreakLongest = (int?)e.StreakState.LongestStreak ?? 0,
                FreezesRemaining = (int?)e.StreakState.FreezesRemaining ?? 0,
                e.CompletedAt,
                e.PausedAt,
                e.WithdrawnAt,
                e.CreatedAt,
                PatientFullName = e.Patient != null
                    ? (e.Patient.FirstName + " " + e.Patient.LastName).Trim()
                    : null,
                PatientDocumentNumber = e.Patient != null
                    ? (e.Patient.DocumentNumber ?? e.Patient.MedicalRecordNumber)
                    : null,
                TemplateName = e.Template != null ? e.Template.Name : null,
            })
            .FirstOrDefaultAsync(ct);

        if (row is null)
        {
            return null;
        }

        // Nivel derivado de la XP con la MISMA escalera del snapshot
        // (XpLevels.ForBalance): nunca se duplican umbrales.
        var level = XpLevels.ForBalance(row.XpBalance).Level;

        // Racha EFECTIVA a la fecha de lectura (misma regla que
        // ComputeStreakRuns): racha vencida → 0 aunque el escalar esté stale.
        var todayLocal = PatientLocalToday(row.Timezone);

        return new ProgramEnrollmentDto(
            row.Id,
            row.PatientId,
            row.TemplateId,
            row.Timezone,
            row.Status,
            row.StartedAt,
            row.StartLocalDate,
            row.CurrentWeekNumber,
            row.TotalWeeks,
            row.XpBalance,
            EffectiveCurrentStreak(row.StreakCurrent, row.StreakLastActive, todayLocal),
            row.StreakLongest,
            row.FreezesRemaining,
            row.CompletedAt,
            row.PausedAt,
            row.WithdrawnAt,
            row.CreatedAt,
            row.PatientFullName,
            row.PatientDocumentNumber,
            row.TemplateName,
            CurrentLevel: level
        );
    }

    public async Task<(IReadOnlyList<ProgramEnrollmentDto> Items, int Total)> ListEnrollmentsAsync(
        Guid? patientId,
        ProgramEnrollmentStatus? status,
        int page,
        int pageSize,
        IReadOnlyList<Guid>? scopedPatientIds = null,
        CancellationToken ct = default,
        string? search = null
    )
    {
        var query = dbContext.ProgramEnrollments.AsNoTracking().AsQueryable();
        if (patientScope is not null) query = await patientScope.FilterAsync(query, x => x.PatientId, "Program.Profile360View", ct);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(e => e.Patient != null &&
                (EF.Functions.ILike(e.Patient.FirstName + " " + e.Patient.LastName, pattern)
                 || EF.Functions.ILike(e.Patient.DocumentNumber ?? "", pattern)));
        }

        if (patientId.HasValue)
        {
            query = query.Where(e => e.PatientId == patientId.Value);
        }

        // T-81: scoping del actor — solo inscripciones de pacientes visibles.
        // Lista vacía nunca llega aquí (el handler la deniega antes).
        if (scopedPatientIds is { Count: > 0 })
        {
            query = query.Where(e => scopedPatientIds.Contains(e.PatientId));
        }

        if (status.HasValue)
        {
            query = query.Where(e => e.Status == status.Value);
        }

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => new
            {
                e.Id,
                e.PatientId,
                e.TemplateId,
                e.Timezone,
                e.Status,
                e.StartedAt,
                e.StartLocalDate,
                e.CurrentWeekNumber,
                TotalWeeks = (int?)e.Template!.TotalWeeks ?? 0,
                XpBalance = (int?)
                    e
                        .XpLedgerEntries.Where(x =>
                            x.ValidatedBy != null || x.Rule == null || !x.Rule.RequiresValidation
                        )
                        .OrderByDescending(x => x.BalanceAfter)
                        .Select(x => (int?)x.BalanceAfter)
                        .FirstOrDefault()
                    ?? 0,
                StreakCurrent = (int?)e.StreakState!.CurrentStreak ?? 0,
                StreakLastActive = e.StreakState.LastActiveDate,
                StreakLongest = (int?)e.StreakState.LongestStreak ?? 0,
                FreezesRemaining = (int?)e.StreakState.FreezesRemaining ?? 0,
                e.CompletedAt,
                e.PausedAt,
                e.WithdrawnAt,
                e.CreatedAt,
                PatientFullName = e.Patient != null
                    ? (e.Patient.FirstName + " " + e.Patient.LastName).Trim()
                    : null,
                PatientDocumentNumber = e.Patient != null
                    ? (e.Patient.DocumentNumber ?? e.Patient.MedicalRecordNumber)
                    : null,
                TemplateName = e.Template != null ? e.Template.Name : null,
            })
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 100))
            .ToListAsync(ct);

        // Nivel derivado de la XP con la MISMA escalera del snapshot
        // (XpLevels.ForBalance): nunca se duplican umbrales. La racha se
        // reporta EFECTIVA a la fecha de lectura (misma regla que
        // ComputeStreakRuns): racha vencida → 0 aunque el escalar esté stale.
        var items = rows.Select(r =>
            {
                var todayLocal = PatientLocalToday(r.Timezone);
                return new ProgramEnrollmentDto(
                    r.Id,
                    r.PatientId,
                    r.TemplateId,
                    r.Timezone,
                    r.Status,
                    r.StartedAt,
                    r.StartLocalDate,
                    r.CurrentWeekNumber,
                    r.TotalWeeks,
                    r.XpBalance,
                    EffectiveCurrentStreak(r.StreakCurrent, r.StreakLastActive, todayLocal),
                    r.StreakLongest,
                    r.FreezesRemaining,
                    r.CompletedAt,
                    r.PausedAt,
                    r.WithdrawnAt,
                    r.CreatedAt,
                    r.PatientFullName,
                    r.PatientDocumentNumber,
                    r.TemplateName,
                    CurrentLevel: XpLevels.ForBalance(r.XpBalance).Level
                );
            })
            .ToList();

        return (items, total);
    }

    // ---------------------------------------------------------------- Completación

    public async Task<CompleteTaskResult> CompleteTaskAsync(
        CompleteTaskInput input,
        CancellationToken ct = default
    )
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var result = await CompleteTaskCoreAsync(input, ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Backstop de concurrencia: otro request insertó la misma
                // completación mientras este esperaba el lock. Replay limpio.
                await transaction.RollbackAsync(ct);
                dbContext.ChangeTracker.Clear();
                var winner = await dbContext
                    .TaskCompletions.AsNoTracking()
                    .FirstOrDefaultAsync(
                        t =>
                            t.EnrollmentId == input.EnrollmentId
                            && t.LocalDate == input.LocalDate
                            && t.TaskCode == input.TaskCode,
                        ct
                    );
                if (winner is not null)
                {
                    return await BuildReplayResultAsync(input.EnrollmentId, winner, ct);
                }

                throw;
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    private async Task<CompleteTaskResult> CompleteTaskCoreAsync(
        CompleteTaskInput input,
        CancellationToken ct
    )
    {
        // 1. Bloqueo pesimista de la inscripción + validación de estado.
        //    Npgsql 10 ya no expone .ForUpdate(); el lock se toma por SQL
        //    directo (SELECT ... FOR UPDATE) dentro de la transacción.
        var enrollment =
            await dbContext
                .ProgramEnrollments.FromSqlInterpolated(
                    $"SELECT * FROM app.program_enrollments WHERE id = {input.EnrollmentId} FOR UPDATE"
                )
                .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Inscripción {input.EnrollmentId} no encontrada.");

        var template =
            await dbContext
                .ProgramTemplates.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == enrollment.TemplateId, ct)
            ?? throw new NotFoundException($"Plantilla {enrollment.TemplateId} no encontrada.");

        // 2. Idempotencia (app-layer, dentro del lock): misma (inscripción, fecha, tarea).
        var existing = await dbContext
            .TaskCompletions.AsNoTracking()
            .FirstOrDefaultAsync(
                t =>
                    t.EnrollmentId == input.EnrollmentId
                    && t.LocalDate == input.LocalDate
                    && t.TaskCode == input.TaskCode,
                ct
            );
        if (existing is not null)
        {
            return await BuildReplayResultAsync(input.EnrollmentId, existing, ct);
        }

        // 2b. Clave de idempotencia reutilizada con otra tarea/fecha → AC-04.
        if (!string.IsNullOrWhiteSpace(input.ClientRequestId))
        {
            var sameKey = await dbContext
                .TaskCompletions.AsNoTracking()
                .FirstOrDefaultAsync(
                    t =>
                        t.EnrollmentId == input.EnrollmentId
                        && t.ClientRequestId == input.ClientRequestId,
                    ct
                );
            if (
                sameKey is not null
                && (sameKey.LocalDate != input.LocalDate || sameKey.TaskCode != input.TaskCode)
            )
            {
                var conflicted = await BuildReplayResultAsync(input.EnrollmentId, sameKey, ct);
                return conflicted with { Outcome = CompleteTaskOutcome.IdempotencyKeyReused };
            }
        }

        // Un reintento de la última tarea sigue siendo replay después del cierre.
        if (enrollment.Status != ProgramEnrollmentStatus.Active)
            throw new BusinessRuleViolationException("ENROLLMENT_INACTIVE: la inscripción no está activa.");
        // Las cuentas migradas no deben otorgar XP doble por la ruta legada.
        // Los replays históricos se devuelven antes de este corte.
        await dbContext.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM app.patient_profiles WHERE id = {enrollment.PatientId} FOR SHARE
            """).SingleAsync(ct);
        var rewardProtocol = await UsesProtocolRewardsAsync(enrollment.PatientId, ct);
        if (rewardProtocol)
            throw new UnprocessableEntityException("PROTOCOL_REWARDS_ONLY: este perfil usa los cinco pasos del protocolo.");
        if (input.LocalDate < enrollment.StartLocalDate || input.LocalDate >= enrollment.StartLocalDate.AddDays(EffectiveDayContentResolver.DurationDays(template)))
            throw new UnprocessableEntityException("DATE_OUTSIDE_ACTIVE_WEEK: la fecha no pertenece al programa.");

        // 3. Semana del programa para la fecha (auto-activación por rollover).
        var weekday = ToIsoWeekday(input.LocalDate);
        var week = await dbContext.ProgramWeeks.FirstOrDefaultAsync(
            w =>
                w.EnrollmentId == enrollment.Id
                && w.WeekStartDateLocal <= input.LocalDate
                && input.LocalDate <= w.WeekEndDateLocal,
            ct
        );

        if (week is null)
        {
            throw new UnprocessableEntityException(
                "DATE_OUTSIDE_ACTIVE_WEEK: la fecha no pertenece a ninguna semana del programa."
            );
        }

        if (week.Status == ProgramWeekStatus.Completed)
        {
            throw new BusinessRuleViolationException(
                "TASK_NOT_SCHEDULED: la semana ya fue completada."
            );
        }

        if (week.Status == ProgramWeekStatus.Locked)
        {
            await ActivateWeekAsync(enrollment, template, week, input.LocalDate, ct);
        }

        // 4. La tarea debe estar en el snapshot de la semana (SPEC §6.1).
        var snapshotTasks = ParseSnapshot(week.TasksSnapshot);
        var dayContent = _programContentResolver is not null || effectiveResolver is not null
            ? await ResolveEnrollmentContentAsync(enrollment.Id, enrollment.PatientId, input.LocalDate, ct) : null;
        var scheduledForDay = ProgramDayMissionPolicy.ForDay(snapshotTasks, weekday, dayContent?.Rest == true
            || snapshotTasks.Any(t => t.Weekday == weekday && t.TaskCode == "ejercicio" && t.Rest == true));
        var scheduled = scheduledForDay.FirstOrDefault(t => t.TaskCode == input.TaskCode.ToString());
        if (scheduled is null)
        {
            throw new BusinessRuleViolationException(
                $"TASK_NOT_SCHEDULED: la tarea {input.TaskCode} no está programada para el día {weekday}."
            );
        }

        // 5. Check-in diario (rollup).
        var checkin = await dbContext.DailyCheckIns.FirstOrDefaultAsync(
            c => c.EnrollmentId == enrollment.Id && c.LocalDate == input.LocalDate,
            ct
        );
        if (checkin is null)
        {
            checkin = new DailyCheckIn
            {
                Id = Guid.NewGuid(),
                EnrollmentId = enrollment.Id,
                ProgramWeekId = week.Id,
                LocalDate = input.LocalDate,
                Weekday = weekday,
                MoodScore = input.MoodScore,
                Barriers = input.Barriers,
            };
            dbContext.DailyCheckIns.Add(checkin);
        }
        else
        {
            if (input.MoodScore.HasValue)
            {
                checkin.MoodScore = input.MoodScore;
            }

            if (input.Barriers is not null)
            {
                checkin.Barriers = input.Barriers;
            }
        }

        // 6. Registro emocional de primera clase (SPEC §3.10) para la tarea emocional.
        Guid? emotionalRecordId = null;
        if (input.TaskCode == TaskCode.emocional)
        {
            var emotional = await dbContext.EmotionalRecords.FirstOrDefaultAsync(
                r =>
                    r.ProgramEnrollmentId == enrollment.Id
                    && r.RecordedLocalDate == input.LocalDate,
                ct
            );
            if (emotional is null)
            {
                // SPEC §3.10: el registro emocional exige un mood_score real
                // (1..5, NOT NULL). El repositorio NUNCA fabrica datos
                // clínicos: sin moodScore la tarea emocional no puede
                // persistirse (el validador B4 lo exigirá client-side).
                if (!input.MoodScore.HasValue)
                {
                    throw new UnprocessableEntityException(
                        "MOOD_SCORE_REQUIRED: la tarea emocional requiere moodScore (1..5)."
                    );
                }

                emotional = new EmotionalRecord
                {
                    Id = Guid.NewGuid(),
                    PatientId = enrollment.PatientId,
                    ProgramEnrollmentId = enrollment.Id,
                    RecordedLocalDate = input.LocalDate,
                    MoodScore = input.MoodScore.Value,
                    Barriers = input.Barriers,
                    Notes = CoppAddresd.Application.Services.ProgramProgress.EmotionalAssessmentNotes.Format(input.Emotional),
                };
                dbContext.EmotionalRecords.Add(emotional);
            }
            else
            {
                if (input.MoodScore.HasValue)
                {
                    emotional.MoodScore = input.MoodScore.Value;
                }

                if (input.Barriers is not null)
                {
                    emotional.Barriers = input.Barriers;
                }
                if (input.Emotional is not null)
                {
                    var assessmentNote = CoppAddresd.Application.Services.ProgramProgress.EmotionalAssessmentNotes.Format(input.Emotional);
                    if (!string.IsNullOrWhiteSpace(assessmentNote))
                        emotional.Notes = string.IsNullOrWhiteSpace(emotional.Notes)
                            ? assessmentNote
                            : $"{emotional.Notes}{Environment.NewLine}{assessmentNote}";
                }
            }

            if (input.Emotional is { } answers)
            {
                emotional.StressScore = answers.StressScore;
                emotional.MotivationScore = answers.MotivationScore;
                emotional.SleepMinutes = answers.SleepMinutes;
                emotional.SleepSource = answers.SleepSource;
                emotional.SleepRecordedAt = answers.SleepSource == "wearable" && answers.SleepRecordedAt is { } captured
                    ? captured.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(captured, DateTimeKind.Utc) : captured.ToUniversalTime()
                    : null;
                emotional.SleepDeviceId = answers.SleepSource == "wearable" ? answers.SleepDeviceId : null;
                emotional.SleepNightDate = answers.SleepNightDate ?? (answers.SleepMinutes.HasValue ? input.LocalDate : null);
                emotional.SleepQuality = answers.SleepQuality;
            }
            // Save intermedio: la completación referencia el Id del registro.
            await dbContext.SaveChangesAsync(ct);
            emotionalRecordId = emotional.Id;
        }

        // 6b. Signos vitales (SPEC vital-signs-tracking): si la tarea es
        // `vitals` y el payload trae al menos un valor, persiste una fila
        // `ClinicalMeasurement` por campo en app.clinical_measurements, anclada
        // a la primera fila (heart_rate, orden fijo). Fail-closed: si algún
        // código provisto no está sembrado → 422 antes de cualquier Add.
        Guid? vitalSignsBatchId = input.VitalSignsBatchId;
        if (
            input.TaskCode == TaskCode.vitals
            && input.Vitals is not null
            && HasAnyVitalValue(input.Vitals)
        )
        {
            vitalSignsBatchId = await PersistVitalsAsync(
                enrollment.PatientId,
                input.Vitals,
                input.ActorId,
                ct
            );
        }

        // 6c-pre (hoisted 7b). T-76: resolver content FKs ANTES de la
        // completación — se sube por encima del gate 6c para que el gate de
        // adherencia nutricional reutilice el MISMO resultado (una sola
        // llamada al resolvedor, sin llamada extra). El resolvedor corre
        // dentro de la transacción (consistente con el FOR UPDATE del
        // enrollment). Si no hay resolver (tests) o no hay contenido activo,
        // los FKs quedan null (el input los trae null por defecto). XP se
        // otorga siempre (default MVP: sin contenido no bloquea).
        Guid? resolvedSourcePrescriptionId = null;
        int? resolvedPrescriptionDayNumber = null;
        Guid? resolvedNutritionPlanId = input.NutritionPlanId;
        short? resolvedNutritionPlanDayNumber = input.NutritionPlanDayNumber;
        Guid? resolvedExerciseRoutineId = input.ExerciseRoutineId;
        Guid? resolvedMediaId = input.MediaId;

        if (_programContentResolver is not null || effectiveResolver is not null)
        {
            var resolution = dayContent;

            if (resolution is { })
            {
                // nut: nutrition_plan_id y day_number del resolvedor.
                // Si el plan no tiene día para el weekday → ambos null (AC-13).
                resolvedSourcePrescriptionId = resolution.SourcePrescriptionId;
                resolvedPrescriptionDayNumber = resolution.PrescriptionDayNumber;
                // Las FKs de wellness nunca reciben IDs de prescripción; su día 1..30 se guarda aparte.
                resolvedNutritionPlanId = resolution.SourcePrescriptionId is null ? resolution.NutritionPlanId : null;
                resolvedNutritionPlanDayNumber = resolution.SourcePrescriptionId is null && resolution.NutritionPlanDayNumber.HasValue
                    ? (short?)resolution.NutritionPlanDayNumber.Value
                    : null;

                // ejercicio: exercise_routine_id del resolvedor.
                resolvedExerciseRoutineId = resolution.ExerciseRoutineId;
                if (input.TaskCode == TaskCode.podcast && resolution.HasEffectiveContent)
                    resolvedMediaId = resolution.PodcastMediaId;
            }
            else
            {
                // Sin contenido activo → FKs null.
                resolvedNutritionPlanId = null;
                resolvedNutritionPlanDayNumber = null;
                resolvedExerciseRoutineId = null;
            }
        }

        // 6c. Gate de adherencia nutricional (SPEC nutrition-intake-adherence,
        //     D1/D2/D4/D5): para `nut`, con plan activo Y día resuelto, exige
        //     intake logs de TODAS las comidas del plan-day (100%, códigos
        //     únicos vía NutritionMealCodeMapping). Los macros nunca gatean
        //     (D2); `agua` es hidratación y nunca entra (D4). Sin plan o sin
        //     día → free completion (cero regresión). Día de plan sin comidas
        //     con código → gate vacuo (W1). Replays idempotentes (pasos 2-2b)
        //     ya retornaron antes de llegar aquí.
        if (
            input.TaskCode == TaskCode.nut
            && ((resolvedSourcePrescriptionId is not null && resolvedPrescriptionDayNumber is >= 1 and <= 30)
                || (resolvedNutritionPlanId is not null && resolvedNutritionPlanDayNumber is not null))
        )
        {
            // Expected: tipos de comida DISTINTOS del plan-day (D4).
            var expectedMealTypes = resolvedSourcePrescriptionId is { } prescriptionId
                ? (await dbContext.NutritionPrescriptionMeals.AsNoTracking()
                    .Where(m => m.PrescriptionId == prescriptionId && m.DayNumber == resolvedPrescriptionDayNumber
                        && m.Prescription!.PatientId == enrollment.PatientId)
                    .Select(m => m.MealType).Distinct().ToListAsync(ct)).Select(PrescriptionMealType).ToList()
                : await dbContext.NutritionPlanDays.AsNoTracking()
                .Where(d =>
                    d.PlanId == resolvedNutritionPlanId
                    && d.DayNumber == resolvedNutritionPlanDayNumber
                )
                .Select(d => d.MealType)
                .Distinct()
                .ToListAsync(ct);

            var expectedCodes = expectedMealTypes
                .Select(NutritionMealCodeMapping.For)
                .Where(code => code is not null)
                .Select(code => code!.Value)
                .ToHashSet();

            // Logged: códigos de comida DISTINTOS logueados hoy, sin agua.
            // Determinismo (pinned): todo filtrado por input.LocalDate, la
            // misma fecha que resolvió el weekday — nunca el reloj.
            var loggedCodes = (
                await dbContext
                    .NutritionIntakeLogs.AsNoTracking()
                    .Where(l =>
                        l.PatientId == enrollment.PatientId
                        && l.LocalDate == input.LocalDate
                        && l.MealCode != MealCode.agua
                    )
                    .Select(l => l.MealCode)
                    .Distinct()
                    .ToListAsync(ct)
            ).ToHashSet();

            var missing = expectedCodes
                .Where(code => !loggedCodes.Contains(code))
                .OrderBy(code => code) // orden del enum = orden canónico de comidas (des<alm<mer<cen)
                .Select(code => code.ToString())
                .ToList();

            if (missing.Count > 0)
            {
                // Antes de cualquier Add/XP (pasos 7-8): la transacción nunca
                // abre escrituras de completación con evidencia incompleta.
                throw new NutritionEvidenceRequiredException(missing);
            }
        }

        // 7. Completación (puntos congelados del snapshot; la regla del
        // catálogo puede ajustarlos en el paso 8).
        var now = DateTime.UtcNow;
        JsonElement? exerciseDetail = null;
        if (input.TaskCode == TaskCode.ejercicio)
        {
            var routine = resolvedExerciseRoutineId is { } routineId
                ? await dbContext.ExerciseRoutines.AsNoTracking().Include(r => r.Exercises).FirstOrDefaultAsync(r => r.Id == routineId, ct)
                : null;
            exerciseDetail = CompletedExerciseDetail.Capture(routine, now);
        }
        var completion = new TaskCompletion
        {
            Id = Guid.NewGuid(),
            EnrollmentId = enrollment.Id,
            ProgramWeekId = week.Id,
            DailyCheckinId = checkin.Id,
            LocalDate = input.LocalDate,
            Weekday = weekday,
            TaskCode = input.TaskCode,
            PointsAwarded = 0, // se fija en el paso 8 con la resolución de la regla
            ClientRequestId = input.ClientRequestId,
            CompletedAt = now,
            ClientCompletedAt = input.ClientCompletedAt,
            SourceRefType = input.SourceRefType,
            ContentFingerprint = input.ContentFingerprint,
            DetailSnapshot = exerciseDetail,
            // T-76: FKs de contenido resueltos por el resolvedor (o null si no
            // hay contenido activo). Si el input ya traía valores, se preservan
            // (backwards-compatible); si el resolvedor los calculó, prevalecen.
            NutritionPlanId = resolvedNutritionPlanId,
            NutritionPlanDayNumber = resolvedNutritionPlanDayNumber,
            ExerciseRoutineId = resolvedExerciseRoutineId,
            MediaId = resolvedMediaId,
            VitalSignsBatchId = vitalSignsBatchId,
            NutribioticProductId = input.NutribioticProductId,
            EmotionalRecordId = emotionalRecordId,
        };
        dbContext.TaskCompletions.Add(completion);

        // 8. XP exactamente una vez (SPEC §6.4). La regla del catálogo se
        // resuelve ANTES de otorgar (SPEC §14.3): con regla TASK_* activa y
        // vigente → puntos = regla.BaseXp ?? puntos del snapshot (las TASK_*
        // tienen BaseXp null → se conservan los puntos de la plantilla), se
        // aplica el multiplier y se verifican los topes MaxPerDay/MaxPerWeek.
        // Sin regla o regla inactiva/vencida → fallback al comportamiento
        // actual (puntos del snapshot, sin límites, rule_code null).
        var (taskPoints, taskRuleCode, taskMultiplierUsed) = await ResolveXpAwardAsync(
            enrollment.Id,
            enrollment.Timezone,
            XpRuleCodes.ForTask(input.TaskCode),
            scheduled.Points,
            input.LocalDate,
            ct
        );

        completion.PointsAwarded = taskPoints;

        var balance = await CurrentBalanceAsync(enrollment.Id, ct);
        var newBalance = balance + taskPoints;
        dbContext.XpLedgerEntries.Add(
            new XpLedgerEntry
            {
                Id = Guid.NewGuid(),
                EnrollmentId = enrollment.Id,
                Amount = taskPoints,
                Reason = XpReason.TaskCompletion,
                SourceRefType = input.SourceRefType,
                SourceRefId = completion.Id,
                RuleCode = taskRuleCode,
                MultiplierUsed = taskMultiplierUsed,
                BalanceAfter = newBalance,
                AwardedAt = now,
            }
        );

        await dbContext.SaveChangesAsync(ct);

        // 9. Día perfecto: todas las tareas programadas del día completadas
        //    (SPEC §6.3); el bonus se otorga una única vez (dedupe parcial de
        //    xp_ledger con source_ref_id = daily_checkin.id).
        var completedForDay = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(t => t.EnrollmentId == enrollment.Id && t.LocalDate == input.LocalDate)
            .Select(t => t.TaskCode.ToString())
            .ToListAsync(ct);

        // El seguimiento de medicamentos no concede XP por dosis. En cuentas opt-in,
        // nutracéutico es adicional; sus registros históricos y XP se conservan.
        var requiredForDay = await HasMedicationProtocolAsync(enrollment.PatientId, ct)
            ? scheduledForDay.Where(t => t.TaskCode != "nutraceutico").ToArray()
            : scheduledForDay.ToArray();
        var isPerfect = requiredForDay.Length > 0
            && requiredForDay.All(t => completedForDay.Contains(t.TaskCode));

        // Umbral de racha configurable (SPEC §17, B): un día "cumple el umbral"
        // si completó al menos <c>template.StreakMinTasks</c> tareas (default 1
        // → cualquier día con ≥1 tarea mantiene la racha; con umbral 3, un día
        // de 2 tareas no la mantiene). El día perfecto sigue siendo "todas las
        // tareas programadas" y se usa sin cambios para el bonus y la concesión
        // de congelamientos (SPEC §6.3/§6.6).
        var requiredCompleted = requiredForDay.Count(t => completedForDay.Contains(t.TaskCode));
        var meetsThreshold = ProgramDayMissionPolicy.QualifiesForStreak(requiredCompleted, requiredForDay.Length, template.StreakMinTasks);

        checkin.TotalPoints += taskPoints;
        checkin.UpdatedAt = now;

        var dailyBonus = 0;

        // Estado de racha tras el día (0/false si hoy no cumplió el umbral):
        // lo usa el motor de hitos (SPEC §16, B) solo cuando la racha creció.
        (var newStreak, var streakGrewToday) = (0, false);

        if (isPerfect && !checkin.IsPerfectDay)
        {
            // SPEC §14: el bonus de día perfecto también pasa por el catálogo
            // (regla DAY_BONUS, base DefaultDayBonusBase si no existe/está
            // inactiva).
            var (bonusPoints, bonusRuleCode, bonusMultiplierUsed) = await ResolveXpAwardAsync(
                enrollment.Id,
                enrollment.Timezone,
                XpRuleCodes.DayBonus,
                DefaultDayBonusBase,
                input.LocalDate,
                ct
            );

            checkin.IsPerfectDay = true;
            checkin.BonusAwarded = bonusPoints;
            newBalance += bonusPoints;
            dailyBonus = bonusPoints;

            dbContext.XpLedgerEntries.Add(
                new XpLedgerEntry
                {
                    Id = Guid.NewGuid(),
                    EnrollmentId = enrollment.Id,
                    Amount = bonusPoints,
                    Reason = XpReason.DailyBonus,
                    SourceRefType = "DailyBonus",
                    SourceRefId = checkin.Id,
                    RuleCode = bonusRuleCode,
                    MultiplierUsed = bonusMultiplierUsed,
                    BalanceAfter = newBalance,
                    AwardedAt = now,
                }
            );

            // Notificación gamificada de día perfecto (SPEC §20, C.5): best-
            // effort — el servicio nunca lanza ni rompe la transacción (AC-42).
            if (_gamifiedNotificationService is not null)
            {
                await _gamifiedNotificationService.NotifyAsync(
                    enrollment.PatientId,
                    "day_complete",
                    "✅ Día perfecto",
                    $"✅ Día perfecto · +{bonusPoints} XP",
                    "normal",
                    ct
                );
            }
        }

        // Racha por umbral (SPEC §17, B): el día aporta a la racha si cumple el
        // umbral (antes: solo días perfectos, SPEC §6.6). Re-ejecutar el mismo
        // día es no-op (<see cref="UpdateStreakAsync"/> guarda
        // last_active_date == hoy).
        if (meetsThreshold)
        {
            (newStreak, streakGrewToday) = await UpdateStreakAsync(
                enrollment.Id,
                input.LocalDate,
                template.EssentialTaskCodes,
                Math.Max(1, (int)template.StreakMinTasks),
                enrollment.StartLocalDate,
                ct
            );
        }

        // Flush del check-in recién actualizado: MaybeCompleteWeekAsync consulta
        // la BD (la query de conteo no materializa entidades, no hay fix-up del
        // change tracker) y el día perfecto de HOY debe estar visible.
        await dbContext.SaveChangesAsync(ct);

        // Hito de racha (SPEC §16, B): si la racha creció hoy hasta un día
        // hito (7/11/22/50) se otorga la XP del hito UNA vez por inscripción
        // (dedupe parcial del libro mayor) y se activa el multiplicador x2
        // (hitos 11/22/50). Corre DESPUÉS del flush para que el balance del
        // libro mayor incluya el bonus de día perfecto recién escrito.
        if (streakGrewToday && newStreak > 0)
        {
            await AwardStreakMilestoneIfReachedAsync(
                enrollment.Id,
                enrollment.PatientId,
                enrollment.Timezone,
                newStreak,
                input.LocalDate,
                ct
            );
        }

        // Racha propia del nutracéutico (SPEC §19, B — "Paso 7a"): la tarea
        // nutraceutico mantiene su PROPIA racha consecutiva, independiente de
        // la racha general (un día perdido la rompe; los congelamientos NO la
        // protegen — AC-38). Corre SOLO en la primera escritura de la tarea
        // (el replay idempotente ya retornó arriba), dentro de la transacción
        // con la inscripción bloqueada FOR UPDATE, y después del flush para
        // que el balance del libro mayor incluya la tarea y el bonus de día.
        if (input.TaskCode == TaskCode.nutraceutico)
        {
            await UpdateNbStreakAsync(
                enrollment.Id,
                enrollment.PatientId,
                enrollment.Timezone,
                input.LocalDate,
                completion.Id,
                ct
            );
        }

        // 10. Semana perfecta → avance (SPEC §6.7).
        await MaybeCompleteWeekAsync(enrollment, template, week, ct);

        await dbContext.SaveChangesAsync(ct);

        // Notificación gamificada de subida de nivel (SPEC §20, C.4): se
        // compara el nivel ANTES y DESPUÉS de todos los otorgamientos del día
        // (tarea + bonus de día perfecto + hitos de racha/nutracéutico). Corre
        // DESPUÉS del flush para que <see cref="CurrentBalanceAsync"/> vea el
        // libro mayor completo (las filas recién añadidas no están en BD hasta
        // el SaveChanges). Best-effort — nunca lanza (AC-42).
        if (_gamifiedNotificationService is not null)
        {
            var levelBefore = XpLevels.ForBalance(balance).Level;
            var levelAfter = XpLevels
                .ForBalance(await CurrentBalanceAsync(enrollment.Id, ct))
                .Level;
            if (levelBefore != levelAfter)
            {
                await _gamifiedNotificationService.NotifyAsync(
                    enrollment.PatientId,
                    "level_up",
                    $"⭐ ¡Nivel {levelAfter}!",
                    $"⭐ ¡Subiste a Nivel {levelAfter}!",
                    "high",
                    ct
                );
            }
        }

        // Motor de adaptaciones (SPEC §6.8, T-23): reglas deterministas
        // evaluadas tras cada completación dentro de la misma transacción.
        // El balance "anterior" es el previo a esta escritura; el actual lo
        // relee el motor (incluye tarea + bonus + hitos del mismo flujo).
        await EvaluateAdaptationsAsync(enrollment.Id, input.LocalDate, balance, ct);

        var streak = await dbContext
            .StreakStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.EnrollmentId == enrollment.Id, ct);

        return new CompleteTaskResult(
            CompleteTaskOutcome.Created,
            completion.Id,
            taskPoints,
            newBalance,
            checkin.IsPerfectDay,
            dailyBonus,
            streak?.CurrentStreak ?? 0,
            streak?.FreezesRemaining ?? 0,
            checkin.TotalPoints + checkin.BonusAwarded,
            // Máximo del día: misma computación que el replay (SPEC §7.2). La
            // base del bonus sale de la regla DAY_BONUS del catálogo (50 de
            // fallback), NO del otorgamiento efectivo: el grant puede incluir
            // el multiplicador de regla/paciente, mientras el máximo histórico
            // siempre usó la base plana — mantener la base evita cambiar la
            // semántica de la respuesta más allá de quitar el literal. La
            // equivalencia con el replay es condicional a que la regla no
            // cambie entre las dos lecturas (ver ComputeDayPointsMax).
            ComputeDayPointsMax(scheduledForDay, await ResolveDayBonusBaseAsync(input.LocalDate, enrollment.Timezone, ct))
        );
    }

    // ----------------------------------------------- Signos vitales (vital-signs-tracking)

    /// <summary>
    /// Códigos de métrica del catálogo para los 7 campos del payload de signos
    /// vitales, en orden fijo (heart_rate primero → ancla determinista del lote).
    /// </summary>
    private static readonly string[] VitalsMetricCodes =
    [
        "heart_rate",
        "systolic_bp",
        "diastolic_bp",
        "o2_saturation",
        "glucose_fasting",
        "weight",
        "temperature_c",
        "step_count",
        "sleep_minutes",
    ];

    private static bool HasAnyVitalValue(VitalsPayload v) =>
        v.HeartRate.HasValue
        || v.Systolic.HasValue
        || v.Diastolic.HasValue
        || v.O2Saturation.HasValue
        || v.Glucose.HasValue
        || v.WeightKg.HasValue
        || v.TemperatureC.HasValue
        || v.Steps.HasValue
        || v.SleepMinutes.HasValue;

    /// <summary>
    /// Construye las filas (código, valor) en orden fijo a partir de los campos
    /// provistos del payload. Solo se incluyen los campos con valor.
    /// </summary>
    private static IReadOnlyList<(string Code, decimal Value)> BuildVitalsRows(VitalsPayload v)
    {
        var rows = new List<(string Code, decimal Value)>(9);
        if (v.HeartRate.HasValue)
            rows.Add(("heart_rate", v.HeartRate.Value));
        if (v.Systolic.HasValue)
            rows.Add(("systolic_bp", v.Systolic.Value));
        if (v.Diastolic.HasValue)
            rows.Add(("diastolic_bp", v.Diastolic.Value));
        if (v.O2Saturation.HasValue)
            rows.Add(("o2_saturation", v.O2Saturation.Value));
        if (v.Glucose.HasValue)
            rows.Add(("glucose_fasting", v.Glucose.Value));
        if (v.WeightKg.HasValue)
            rows.Add(("weight", v.WeightKg.Value));
        if (v.TemperatureC.HasValue)
            rows.Add(("temperature_c", v.TemperatureC.Value));
        if (v.Steps.HasValue)
            rows.Add(("step_count", v.Steps.Value));
        if (v.SleepMinutes.HasValue)
            rows.Add(("sleep_minutes", v.SleepMinutes.Value));
        return rows;
    }

    /// <summary>
    /// Persiste los signos vitales del payload como filas <c>ClinicalMeasurement</c>
    /// en app.clinical_measurements (SPEC vital-signs-tracking). Una sola consulta
    /// de catálogo; fail-closed si falta algún código provisto (→ 422 antes de
    /// insertar). El ancla del lote es la primera fila (heart_rate). Todas las
    /// filas comparten PatientId, EncounterId=null, Source='mobile',
    /// CreatedBy=ActorId y ObservedAt=MeasuredAt ?? now. Corre DENTRO de la
    /// transacción de <c>CompleteTaskAsync</c>.
    /// </summary>
    private async Task<Guid> PersistVitalsAsync(
        Guid patientId,
        VitalsPayload vitals,
        Guid? actorId,
        CancellationToken ct
    )
    {
        var metrics = await dbContext
            .MeasurementMetrics.AsNoTracking()
            .Where(m => m.IsActive && VitalsMetricCodes.Contains(m.Code))
            .Select(m => new
            {
                m.Code,
                m.Id,
                m.DefaultUnitId,
            })
            .ToListAsync(ct);
        var metricByCode = metrics.ToDictionary(m => m.Code, m => (m.Id, m.DefaultUnitId));

        // Fail-closed: cualquier campo provisto cuya métrica no esté sembrada →
        // 422 y 0 filas (no se abre ninguna escritura).
        foreach (var (code, _) in BuildVitalsRows(vitals))
        {
            if (!metricByCode.ContainsKey(code))
            {
                throw new UnprocessableEntityException(
                    $"VITALS_METRIC_NOT_SEEDED: la métrica '{code}' no está sembrada en el catálogo."
                );
            }
        }

        var observedAt = vitals.MeasuredAt ?? DateTime.UtcNow;
        ClinicalMeasurement? anchor = null;
        foreach (var (code, value) in BuildVitalsRows(vitals))
        {
            var (metricId, unitId) = metricByCode[code];
            var measurement = new ClinicalMeasurement
            {
                Id = Guid.NewGuid(),
                PatientId = patientId,
                MetricId = metricId,
                EncounterId = null,
                Value = value,
                UnitId = unitId,
                ObservedAt = observedAt,
                Source = "mobile",
                CreatedBy = actorId,
            };
            dbContext.ClinicalMeasurements.Add(measurement);
            // Save intermedio: materializa el Id del ancla (primera fila) antes de
            // referenciarlo en TaskCompletion.vital_signs_batch_id.
            await dbContext.SaveChangesAsync(ct);
            anchor ??= measurement;
        }

        return anchor!.Id;
    }

    // ---------------------------------------------------------------- Racha

    /// <summary>
    /// Actualiza la racha al completar un día que cumple el umbral (SPEC §17, B).
    /// El MODELO DE CORRIDAS del reconciliador nocturno es la fuente de verdad
    /// (<see cref="ComputeStreakRuns"/>): día calificado = completaciones ≥
    /// <c>streak_min_tasks</c> O día rescatado con congelamiento
    /// (<c>streak_freezes.used_on_local_date</c>); <c>current</c> = corrida
    /// consecutiva de días calificados que termina hoy o ayer (zona local).
    /// - Día consecutivo al último activo → <c>current_streak + 1</c>.
    /// - Hueco (días perdidos) con congelamiento disponible Y una tarea
    ///   esencial completada en el día perdido → consume uno y el día
    ///   rescatado cuenta como calificado (AYER es la única ventana evaluada
    ///   en v1): hueco de EXACTAMENTE 1 día → <c>current = stored + 2</c> (el
    ///   día rescatado extiende la corrida almacenada y hoy la continúa);
    ///   hueco mayor → <c>current = 2</c> (corrida nueva: rescatado + hoy).
    ///   Regla "el rescate requiere una tarea esencial" (SPEC §17, C,
    ///   referencia ADRED): sin tarea esencial el congelamiento NO se consume
    ///   (queda en inventario) y la racha se reinicia (AC-32).
    /// - Hueco sin rescate → <c>current = 1</c> (el día de vuelta inicia
    ///   corrida nueva — el modelo de corridas no deja la racha en 0) y
    ///   <c>last_break_date = ayer</c> (el día que quebró la racha). Antes
    ///   este branch guardaba 0; el reconciliador computaba 1 y el job
    ///   nocturno reescribía el valor cada 3 UTC (deriva permanente
    ///   live↔job) — la paridad se cubre en la parity suite de
    ///   ProgramRepositoryTests.
    /// - Mismo día → sin cambios (idempotente).
    /// Otorga 1 congelamiento cada <c>FreezeGrantEveryPerfectDays</c> días
    /// perfectos consecutivos (tope 3, OQ-3) — sin cambios (SPEC §17, C). Un
    /// salto por rescate (p. ej. 5→7) puede saltarse múltiplos intermedios
    /// (una corrida 6→8 no otorga el 7) — aceptado y documentado; el
    /// reconciliador no otorga congelamientos (la paridad se define solo
    ///     sobre current/longest/lastActive).
    /// Los writes de racha usan <c>ExecuteUpdate</c> para no pisar FKs vía
    /// tracking de navegaciones. Devuelve el valor nuevo de
    /// <c>current_streak</c> y si creció HOY (lo usa el motor de hitos de
    /// racha, SPEC §16, B: solo un día que crece puede alcanzar un hito).
    ///
    /// <b>Derivación del current (enmienda F1/F4)</b>: el escalar almacenado
    /// SOLO se confía en el fast path contiguo con <c>stored &gt; 0</c>. En el
    /// rescate y en filas legadas/job-zeroed (stored = 0 con <c>lastActive</c>
    /// vigente) el current se deriva del MODELO
    /// (<see cref="ComputeModelRunEndingAtAsync"/>): el job nocturno puede
    /// haber zeroeado el current conservando lastActive (corrida vieja) y
    /// <c>stored + 2</c> subestimaría la corrida real (perdiendo STREAK_7
    /// para siempre — una vez por inscripción). Notas: <c>last_break_date</c>
    /// es estado SOLO-ESCRITURA (no tiene lectores); el KPI ERP "En riesgo
    /// (streak = 0)" ahora cuenta solo pacientes AUSENTES (los que vuelven
    /// reinician en 1 y ya no se cuentan) — cambio de semántica aceptado.
    /// </summary>
    private async Task<(int Current, bool GrewToday)> UpdateStreakAsync(
        Guid enrollmentId,
        DateOnly today,
        IReadOnlyList<string> essentialTaskCodes,
        int minTasks,
        DateOnly windowStart,
        CancellationToken ct
    )
    {
        var streak = await dbContext
            .StreakStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.EnrollmentId == enrollmentId, ct);

        if (streak is null)
        {
            dbContext.StreakStates.Add(
                new StreakState
                {
                    EnrollmentId = enrollmentId,
                    CurrentStreak = 1,
                    LongestStreak = 1,
                    LastActiveDate = today,
                }
            );
            return (1, true);
        }

        var current = streak.CurrentStreak;
        var longest = streak.LongestStreak;
        var lastActive = streak.LastActiveDate;
        var freezesRemaining = streak.FreezesRemaining;
        var freezesUsedTotal = streak.FreezesUsedTotal;
        DateOnly? lastBreak = streak.LastBreakDate;
        var streakGrewToday = false;

        if (lastActive is null)
        {
            current = 1;
            streakGrewToday = true;
        }
        else if (today == lastActive.Value.AddDays(1))
        {
            // Fast path contiguo: stored + 1 — válido SOLO si stored refleja
            // la corrida real (stored > 0). Con stored == 0 (fila legada del
            // path pre-fix o zeroeada por el job con lastActive vigente) el
            // current se DERIVA del modelo: corrida que termina en lastActive
            // + 1 (hoy la continúa). Cero queries extra en el camino normal.
            current =
                current > 0
                    ? current + 1
                    : await ComputeModelRunEndingAtAsync(
                        enrollmentId,
                        lastActive.Value,
                        windowStart,
                        minTasks,
                        ct
                    ) + 1;
            streakGrewToday = true;
        }
        else if (today == lastActive.Value)
        {
            return (current, false); // mismo día: no hay nada que actualizar
        }
        else
        {
            var missedDay = today.AddDays(-1);

            // Rescate con congelamiento (SPEC §17, C): solo si el día perdido
            // completó al menos una tarea esencial de la plantilla. Sin tarea
            // esencial el congelamiento NO se consume (permanece en inventario)
            // y la racha se reinicia (AC-32). Política v1: la ventana evaluada
            // es SOLO ayer (huecos mayores rescatan únicamente el último día).
            var rescued = false;
            if (
                freezesRemaining > 0
                && await HadEssentialTaskAsync(enrollmentId, missedDay, essentialTaskCodes, ct)
            )
            {
                freezesRemaining -= 1;
                freezesUsedTotal += 1;
                dbContext.StreakFreezes.Add(
                    new StreakFreeze
                    {
                        Id = Guid.NewGuid(),
                        EnrollmentId = enrollmentId,
                        Kind = StreakFreezeKind.Consumed,
                        UsedOnLocalDate = missedDay,
                        GrantedReason = "StreakFreeze",
                        CreatedAt = DateTime.UtcNow,
                    }
                );
                rescued = true;
            }
            else
            {
                lastBreak = missedDay;
            }

            // Sin rescate → el día de vuelta inicia corrida nueva (1); el
            // reconciliador coincide (ayer no calificó).
            if (!rescued)
            {
                current = 1;
            }
            else
            {
                // current DERIVADO DEL MODELO (paridad con el reconciliador,
                // enmienda F1): el día rescatado (ayer) ya cuenta como
                // calificado → corrida que termina en ayer + 1 (hoy la
                // continúa). El stored scalar NO es confiable: el job
                // nocturno pudo zeroearlo conservando lastActive (corrida
                // vieja) → stored + 2 subestimaría la corrida real (p. ej.
                // D0..D4 + D5 rescatado + D6 → el modelo dice 7, stored+2
                // decía 2) y el motor de hitos perdería STREAK_7 para
                // siempre (una vez por inscripción). Se flushea el Consumed
                // ANTES de la query del modelo para que la vea.
                await dbContext.SaveChangesAsync(ct);
                var modelRun = await ComputeModelRunEndingAtAsync(
                    enrollmentId,
                    missedDay,
                    windowStart,
                    minTasks,
                    ct
                );
                current = modelRun + 1;
            }

            streakGrewToday = current > streak.CurrentStreak;
        }

        lastActive = today;

        if (current > longest)
        {
            longest = current;
        }

        // Otorga 1 congelamiento al alcanzar un múltiplo de N días perfectos
        // CONSECUTIVOS, solo si la racha creció HOY (SPEC §6.6: "cada 7 días
        // perfectos consecutivos"). Si un congelamiento se consumió preservando
        // la racha en un múltiplo (AC-09), no se re-otorga en el mismo valor:
        // el inventario sí decrementa. Un salto por rescate (p. ej. 5→7) puede
        // saltarse múltiplos intermedios (una corrida 6→8 no otorga el 7) —
        // aceptado y documentado; el reconciliador no otorga congelamientos.
        if (
            ShouldGrantFreeze(
                current,
                streakGrewToday,
                _freezeGrantEveryPerfectDays,
                freezesRemaining,
                MaxFreezes
            )
        )
        {
            freezesRemaining += 1;
            dbContext.StreakFreezes.Add(
                new StreakFreeze
                {
                    Id = Guid.NewGuid(),
                    EnrollmentId = enrollmentId,
                    Kind = StreakFreezeKind.Granted,
                    GrantedAt = DateTime.UtcNow,
                    GrantedReason = "PerfectWeekBonus",
                    CreatedAt = DateTime.UtcNow,
                }
            );
        }

        await dbContext
            .StreakStates.Where(s => s.EnrollmentId == enrollmentId)
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.CurrentStreak, current)
                        .SetProperty(x => x.LongestStreak, longest)
                        .SetProperty(x => x.LastActiveDate, lastActive)
                        .SetProperty(x => x.FreezesRemaining, freezesRemaining)
                        .SetProperty(x => x.FreezesUsedTotal, freezesUsedTotal)
                        .SetProperty(x => x.LastBreakDate, lastBreak)
                        .SetProperty(x => x.UpdatedAt, DateTime.UtcNow),
                ct
            );

        return (current, streakGrewToday);
    }

    /// <summary>
    /// Corrida de días calificados consecutivos que termina en
    /// <paramref name="anchorDate"/> (espejo del modelo del reconciliador,
    /// <see cref="ComputeStreakRuns"/>): camina hacia atrás desde el ancla
    /// contando días calificados contiguos; devuelve 0 si el ancla mismo no
    /// califica. Pura y determinista — unit-testable sin BD. La ventana
    /// arranca en la inscripción (una corrida no puede precederla).
    /// </summary>
    internal static int CountModelRunEndingAt(
        IReadOnlySet<DateOnly> qualifyingDays,
        DateOnly anchorDate,
        DateOnly windowStart
    )
    {
        if (!qualifyingDays.Contains(anchorDate))
        {
            return 0;
        }

        var run = 1;
        for (
            var d = anchorDate.AddDays(-1);
            d >= windowStart && qualifyingDays.Contains(d);
            d = d.AddDays(-1)
        )
        {
            run++;
        }

        return run;
    }

    /// <summary>
    /// Corrida del modelo que termina en <paramref name="anchorDate"/> (enmienda
    /// F1/F4): días calificados en la ventana [windowStart, anchorDate] con la
    /// MISMA definición que <see cref="ReconcileStreaksAsync"/> (completaciones
    /// con conteo ≥ umbral UNION días perfectos UNION congelamientos consumidos) y la corrida
    /// consecutiva desde el ancla. Set-based, sin N+1 (3 queries, como el
    /// reconciliador). Lo usan el rescate y el fast path contiguo con stored 0
    /// para derivar el current del modelo en vez del escalar almacenado.
    /// </summary>
    private async Task<int> ComputeModelRunEndingAtAsync(
        Guid enrollmentId,
        DateOnly anchorDate,
        DateOnly windowStart,
        int minTasks,
        CancellationToken ct
    )
    {
        var minCount = Math.Max(1, minTasks);

        // Espejo de ReconcileStreaksAsync: completionCounts (conteo por
        // fecha local ≥ umbral) — acotado a la ventana de la inscripción.
        var completionDates = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(t =>
                t.EnrollmentId == enrollmentId
                && t.LocalDate >= windowStart
                && t.LocalDate <= anchorDate
            )
            .GroupBy(t => t.LocalDate)
            .Select(g => new { Date = g.Key, Count = g.Count() })
            .Where(g => g.Count >= minCount)
            .Select(g => g.Date)
            .ToListAsync(ct);

        // Espejo de ReconcileStreaksAsync: consumedFreezes (días rescatados).
        var consumedDates = await dbContext
            .StreakFreezes.AsNoTracking()
            .Where(f =>
                f.EnrollmentId == enrollmentId
                && f.Kind == StreakFreezeKind.Consumed
                && f.UsedOnLocalDate != null
                && f.UsedOnLocalDate >= windowStart
                && f.UsedOnLocalDate <= anchorDate
            )
            .Select(f => f.UsedOnLocalDate!.Value)
            .ToListAsync(ct);

        // Un día perfecto con menos misiones (descanso) también califica para el modelo y sus rescates.
        var perfectDates = await dbContext.DailyCheckIns.AsNoTracking().Where(d => d.EnrollmentId == enrollmentId
                && d.LocalDate >= windowStart && d.LocalDate <= anchorDate && d.IsPerfectDay)
            .Select(d => d.LocalDate).ToListAsync(ct);
        var qualifying = completionDates.Concat(consumedDates).Concat(perfectDates).ToHashSet();
        return CountModelRunEndingAt(qualifying, anchorDate, windowStart);
    }

    /// <summary>
    /// Cadencia de concesión de congelamientos (SPEC §6.6/OQ-3): 1 cada
    /// <paramref name="grantEvery"/> días perfectos consecutivos, solo si la
    /// racha creció hoy y el inventario está bajo el tope. Un salto por
    /// rescate (p. ej. 5→7) puede saltarse múltiplos intermedios (6→8 no
    /// otorga el 7) — aceptado; el reconciliador no otorga congelamientos
    /// (la paridad se define solo sobre current/longest/lastActive).
    /// </summary>
    internal static bool ShouldGrantFreeze(
        int current,
        bool grewToday,
        int grantEvery,
        int freezesRemaining,
        int maxFreezes
    ) => grewToday && current > 0 && current % grantEvery == 0 && freezesRemaining < maxFreezes;

    /// <summary>
    /// Regla "el rescate requiere una tarea esencial" (SPEC §17, C, referencia
    /// ADRED): un día bajo el umbral solo puede rescatarse con un congelamiento
    /// si se completó al menos una tarea cuyo código está en el catálogo
    /// esencial de la plantilla (default <c>nut</c> / <c>ejercicio</c> /
    /// <c>nutraceutico</c>). Lista esencial vacía = sin restricción
    /// (comportamiento previo: cualquier día perdido puede rescatarse con
    /// congelamiento).
    /// </summary>
    private async Task<bool> HadEssentialTaskAsync(
        Guid enrollmentId,
        DateOnly localDate,
        IReadOnlyList<string> essentialTaskCodes,
        CancellationToken ct
    )
    {
        if (essentialTaskCodes.Count == 0)
        {
            return true;
        }

        return await dbContext
            .TaskCompletions.AsNoTracking()
            .AnyAsync(
                t =>
                    t.EnrollmentId == enrollmentId
                    && t.LocalDate == localDate
                    && essentialTaskCodes.Contains(t.TaskCode.ToString()),
                ct
            );
    }

    // ---------------------------------------------------------------- Semanas

    /// <summary>
    /// Activa una semana Locked cuyo rango contiene la fecha (rollover por
    /// fecha, default OQ-5). Marca Completed las semanas anteriores vencidas
    /// (terminaron sin semana perfecta, SPEC §6.7) y toma el snapshot desde la
    /// plantilla vigente (AC-15: las ediciones de plantilla aplican a la
    /// próxima semana, no a la actual).
    /// </summary>
    private async Task ActivateWeekAsync(
        ProgramEnrollment enrollment,
        ProgramTemplate template,
        ProgramWeek week,
        DateOnly localDate,
        CancellationToken ct
    )
    {
        // Rollover de semanas vencidas (end < fecha): se completan TODAS las
        // anteriores sin importar su estado (Locked o Active). La semana 1 nace
        // Active (SPEC §5.2) y una semana imperfecta debe igualmente completarse
        // al avanzar (SPEC §6.7); el filtro anterior (solo Locked) dejaba la
        // semana 1 colgada en Active y bloqueaba el avance con
        // DATE_OUTSIDE_ACTIVE_WEEK. Las ya Completed se excluyen (idempotencia).
        await dbContext
            .ProgramWeeks.Where(w =>
                w.EnrollmentId == enrollment.Id
                && w.WeekNumber < week.WeekNumber
                && w.WeekEndDateLocal < localDate
                && w.Status != ProgramWeekStatus.Completed
            )
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(w => w.Status, ProgramWeekStatus.Completed)
                        .SetProperty(w => w.CompletedAt, DateTime.UtcNow)
                        .SetProperty(w => w.UpdatedAt, DateTime.UtcNow),
                ct
            );

        // Defensa: solo cuentan como pendientes las semanas anteriores cuyo
        // rango aún no venció (WeekEndDateLocal >= fecha). Con semanas
        // contiguas esto no ocurre; protege contra saltos de fecha inválidos.
        var priorIncomplete = await dbContext.ProgramWeeks.AnyAsync(
            w =>
                w.EnrollmentId == enrollment.Id
                && w.WeekNumber < week.WeekNumber
                && w.WeekEndDateLocal >= localDate
                && w.Status != ProgramWeekStatus.Completed,
            ct
        );
        if (priorIncomplete)
        {
            throw new UnprocessableEntityException(
                "DATE_OUTSIDE_ACTIVE_WEEK: la fecha corresponde a una semana futura aún bloqueada."
            );
        }

        var now = DateTime.UtcNow;
        week.Status = ProgramWeekStatus.Active;
        week.ActivatedAt = now;
        week.TasksSnapshot = await MergeActivationSnapshotAsync(template.Id, week, ct);
        await MaterializeEffectiveWeekAsync(enrollment.Id, week, ct);
        week.TemplateVersionAtStart = template.Version;
        week.UpdatedAt = now;

        enrollment.CurrentWeekNumber = week.WeekNumber;
        enrollment.UpdatedAt = now;
    }

    /// <summary>
    /// Si los días reales de la semana quedaron perfectos, la semana pasa a
    /// Completed, el puntero avanza y la siguiente se activa (SPEC §6.7);
    /// en la última semana la inscripción se completa.
    /// </summary>
    private async Task MaybeCompleteWeekAsync(
        ProgramEnrollment enrollment,
        ProgramTemplate template,
        ProgramWeek week,
        CancellationToken ct
    )
    {
        var programEnd = enrollment.StartLocalDate.AddDays(EffectiveDayContentResolver.DurationDays(template) - 1);
        var weekEnd = week.WeekEndDateLocal < programEnd ? week.WeekEndDateLocal : programEnd;
        var requiredDays = weekEnd.DayNumber - week.WeekStartDateLocal.DayNumber + 1;
        var perfectDays = await dbContext
            .DailyCheckIns.AsNoTracking()
            .Where(c => c.ProgramWeekId == week.Id && c.IsPerfectDay
                && c.LocalDate >= week.WeekStartDateLocal && c.LocalDate <= weekEnd)
            .Select(c => c.LocalDate)
            .Distinct()
            .CountAsync(ct);

        if (requiredDays <= 0 || perfectDays < requiredDays)
        {
            return;
        }

        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        week.Status = ProgramWeekStatus.Completed;
        week.CompletedAt = now;
        week.UpdatedAt = now;

        if (week.WeekNumber < template.TotalWeeks)
        {
            var nextWeek = await dbContext.ProgramWeeks.FirstOrDefaultAsync(
                w => w.EnrollmentId == enrollment.Id && w.WeekNumber == week.WeekNumber + 1,
                ct
            );
            if (nextWeek is { Status: ProgramWeekStatus.Locked })
            {
                nextWeek.Status = ProgramWeekStatus.Active;
                nextWeek.ActivatedAt = now;
                nextWeek.TasksSnapshot = await MergeActivationSnapshotAsync(template.Id, nextWeek, ct);
                await MaterializeEffectiveWeekAsync(enrollment.Id, nextWeek, ct);
                nextWeek.TemplateVersionAtStart = template.Version;
                nextWeek.UpdatedAt = now;
                enrollment.CurrentWeekNumber = nextWeek.WeekNumber;
            }
        }
        else
        {
            enrollment.Status = ProgramEnrollmentStatus.Completed;
            enrollment.CompletedAt = now;
        }

        enrollment.UpdatedAt = now;
    }

    // ---------------------------------------------------------------- Lecturas

    // An active Motor profile may outlive its enrollment template. Keep the local
    // intake and mood read models without recycling a past day's missions or XP.
    internal async Task<IReadOnlyList<WeekSnapshotTaskRow>?> MotorSnapshotRowsAsync(
        Guid patientId, DateOnly start, int weeks, DateOnly today, CancellationToken ct)
    {
        var elapsed = today.DayNumber - start.DayNumber;
        if (weeks <= 0 || elapsed < EffectiveDayContentResolver.DurationDays(new ProgramTemplate { TotalWeeks = weeks })
            || !await dbContext.Motor365People.AsNoTracking().AnyAsync(p => p.PatientId == patientId, ct))
            return null;
        var weekday = ToIsoWeekday(today);
        return [new(weekday, "nut", 0, 1), new(weekday, "emocional", 0, 2)];
    }

    public async Task<ProgramSnapshotDto?> GetSnapshotAsync(
        Guid enrollmentId,
        DateOnly todayLocalDate,
        CancellationToken ct = default
    )
    {
        // Proyección única: inscripción + plantilla + racha + balance (sin N+1).
        var row = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Id == enrollmentId)
            .Select(e => new
            {
                e.Id,
                e.PatientId,
                e.StartLocalDate,
                e.Status,
                e.CurrentWeekNumber,
                Timezone = e.Timezone,
                TemplateId = e.Template!.Id,
                TemplateCode = e.Template.Code,
                TemplateName = e.Template.Name,
                TemplateTotalWeeks = e.Template.TotalWeeks,
                // Umbral de racha + tareas esenciales de la plantilla (SPEC §17, D):
                // campos aditivos del snapshot para la UI del móvil.
                TemplateStreakMinTasks = e.Template.StreakMinTasks,
                TemplateEssentialTaskCodes = e.Template.EssentialTaskCodes,
                StreakCurrent = (int?)e.StreakState!.CurrentStreak,
                StreakLastActive = e.StreakState.LastActiveDate,
                StreakLongest = (int?)e.StreakState.LongestStreak,
                FreezesRemaining = (int?)e.StreakState.FreezesRemaining,
                MultiplierActive = (decimal?)e.StreakState.MultiplierActive,
                MultiplierEndsAt = e.StreakState.MultiplierEndsAt,
                // Racha propia del nutracéutico (SPEC §19, D): campos aditivos
                // del snapshot para la UI del móvil (Paso 7a).
                NbStreak = (int?)e.StreakState.NbCurrentStreak,
                NbLongestStreak = (int?)e.StreakState.NbLongestStreak,
                XpBalance = e
                    .XpLedgerEntries
                    // Excluye las XP pendientes de validación (SPEC §15, E): una
                    // fila cuya regla requiere_validation = true y aún no tiene
                    // validated_by no cuenta en el total hasta aprobarse. Las
                    // CLINICAL_IMPROVE/STABLE/ALL_UP tienen validated_by null
                    // pero requires_validation = false → sí cuentan.
                    .Where(x =>
                        x.ValidatedBy != null || x.Rule == null || !x.Rule.RequiresValidation
                    )
                    .OrderByDescending(x => x.BalanceAfter)
                    .Select(x => (int?)x.BalanceAfter)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);

        if (row is null)
        {
            return null;
        }

        var week = await dbContext
            .ProgramWeeks.AsNoTracking()
            .FirstOrDefaultAsync(
                w => w.EnrollmentId == enrollmentId && w.WeekNumber == row.CurrentWeekNumber,
                ct
            );
        if (week is null)
        {
            return null;
        }

        var weekday = ToIsoWeekday(todayLocalDate);
        var motorRows = row.Status == ProgramEnrollmentStatus.Active
            ? await MotorSnapshotRowsAsync(row.PatientId, row.StartLocalDate, row.TemplateTotalWeeks, todayLocalDate, ct)
            : null;
        var snapshotTasks = motorRows ?? ParseSnapshot(week.TasksSnapshot);
        if (snapshotTasks.Count == 0)
            snapshotTasks = ParseSnapshot(await BuildSnapshotFromTemplateAsync(row.TemplateId, week.WeekNumber, ct));

        // Motor365 stores mood independently of legacy task completions.
        var mood = await ReadVitaMoodAsync(dbContext, row.PatientId, enrollmentId, todayLocalDate, ct);

        var todayCompletions = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(t => t.EnrollmentId == enrollmentId && t.LocalDate == todayLocalDate)
            .Select(t => new
            {
                t.TaskCode,
                t.CompletedAt,
                t.MediaId,
                t.DetailSnapshot,
                EmotionalAssessment = t.EmotionalRecord == null ? null : new SavedEmotionalAssessmentDto(
                    t.EmotionalRecord.MoodScore, t.EmotionalRecord.Barriers,
                    new EmotionalAssessmentPayload(t.EmotionalRecord.StressScore, t.EmotionalRecord.MotivationScore,
                        t.EmotionalRecord.SleepMinutes, t.EmotionalRecord.SleepSource, t.EmotionalRecord.SleepRecordedAt,
                        t.EmotionalRecord.Notes, t.EmotionalRecord.SleepDeviceId, t.EmotionalRecord.SleepNightDate,
                        t.EmotionalRecord.SleepQuality)),
            })
            .ToListAsync(ct);

        // Contenido multimedia del snapshot (SPEC §7.1): título/duración/
        // miniatura de app.media_items para los mediaId de las tareas de hoy
        // (podcast). Una sola query set por los ids distintos (sin N+1); los
        // medios no publicados se omiten (SPEC §6.9: el móvil muestra
        // content_unavailable). P1: ThumbnailUrl transporta la storage key; la
        // URL final la resuelve la capa API (B5).
        //
        // Fallback template-level (SPEC §4.4): las tareas PENDIENTES de hoy
        // muestran el media_id de weekly_day_templates (una sola query set por
        // (template, weekday)); así el móvil ve el contenido del podcast del
        // día antes de completarlo. La completación (media_id real del cliente)
        // tiene prioridad sobre el fallback.
        var fallbackByTask = (await LoadTemplateDaysAsync(row.TemplateId, week.WeekNumber, ct))
            .Where(d => d.Weekday == weekday)
            .Select(d => new { TaskCode = d.TaskCode.ToString(), d.MediaId }).ToList();

        // T-75: resolver contenido de nutrición y rutina para hoy.
        // Una sola llamada al resolver (anti N+1): el resultado se reutiliza
        // para todas las tareas nut/ejercicio del día.
        ProgramContentResolution? contentResolution = null;
        if (motorRows is null && (_programContentResolver is not null || effectiveResolver is not null))
        {
            contentResolution = await ResolveEnrollmentContentAsync(enrollmentId, row.PatientId, todayLocalDate, ct);
        }
        var todayScheduled = ProgramDayMissionPolicy.ForDay(snapshotTasks, weekday, contentResolution?.Rest == true
            || snapshotTasks.Any(t => t.Weekday == weekday && t.TaskCode == "ejercicio" && t.Rest == true));

        var mediaIds = todayCompletions
            .Where(c => c.MediaId.HasValue)
            .Select(c => c.MediaId!.Value)
            .Concat(contentResolution?.PodcastMediaId is { } effectivePodcast ? new[] { effectivePodcast } : Array.Empty<Guid>())
            .Concat(todayScheduled.Where(s => s.MediaId.HasValue).Select(s => s.MediaId!.Value))
            .Concat(fallbackByTask.Where(f => f.MediaId.HasValue).Select(f => f.MediaId!.Value))
            .Distinct()
            .ToList();
        var mediaById =
            mediaIds.Count == 0
                ? new Dictionary<
                    Guid,
                    (
                        string Title,
                        string? Description,
                        string Author,
                        int? DurationSecs,
                        string? ThumbnailKey,
                        string StorageKey,
                        List<MediaChapterDto> Chapters,
                        List<string> Takeaways
                    )
                >()
                : (
                    await dbContext
                        .MediaItems.AsNoTracking()
                        .Where(m =>
                            mediaIds.Contains(m.Id)
                            && m.Status == MediaStatus.Published
                            && m.StorageKey.Trim().ToLower() != MediaPublishRules.DemoStorageKey
                        )
                        .Select(m => new
                        {
                            m.Id,
                            m.Title,
                            m.Description,
                            m.Author,
                            m.DurationSecs,
                            m.ThumbnailKey,
                            m.StorageKey,
                            m.Chapters,
                            m.Takeaways,
                        })
                        .ToListAsync(ct)
                ).ToDictionary(
                    m => m.Id,
                    m =>
                        (
                            m.Title,
                            m.Description,
                            m.Author,
                            m.DurationSecs,
                            m.ThumbnailKey,
                            m.StorageKey,
                            m.Chapters,
                            m.Takeaways
                        )
                );

        var fallbackMediaByTask = fallbackByTask
            .Where(f => f.MediaId.HasValue)
            .GroupBy(f => f.TaskCode)
            .ToDictionary(g => g.Key, g => g.First().MediaId!.Value);

        // Pre-cargar nombres de plan/rutina para el contenido del snapshot
        // (anti N+1: batch por IDs resueltos).
        string? resolvedPlanName = null;
        int? resolvedCalorieTarget = null;
        decimal? resolvedProteinTarget = null;
        decimal? resolvedCarbsTarget = null;
        decimal? resolvedFatTarget = null;
        decimal? resolvedFiberTarget = null;
        IReadOnlyList<NutritionMealDto>? resolvedMeals = null;

        string? resolvedRoutineName = null;
        IReadOnlyList<ExerciseItemDto>? resolvedExercises = null;

        if (contentResolution is { })
        {
            if (contentResolution.SourcePrescriptionId is { } prescriptionId && contentResolution.PrescriptionDayNumber is { } prescriptionDay)
            {
                var prescription = await ReadMissionPrescriptionAsync(row.PatientId, prescriptionId, prescriptionDay, ct);
                if (prescription is null)
                    contentResolution = contentResolution with { SourcePrescriptionId = null, PrescriptionDayNumber = null };
                else
                {
                    resolvedPlanName = "Plan nutricional";
                    resolvedCalorieTarget = prescription.CalorieTarget is { } calories
                        ? (int)CoppAddresd.Application.Features.Nutrition.Engine.NutritionEngine.R0(calories) : null;
                    resolvedProteinTarget = (decimal?)prescription.ProteinTarget;
                    resolvedCarbsTarget = (decimal?)prescription.CarbsTarget;
                    resolvedFatTarget = (decimal?)prescription.FatTarget;
                    resolvedFiberTarget = (decimal?)prescription.FiberTarget;
                    resolvedMeals = PrescriptionMeals(prescription);
                }
            }
            else if (contentResolution.NutritionPlanId is { } planId)
            {
                var dayNumber = contentResolution.NutritionPlanDayNumber ?? 1;

                var planData = await dbContext
                    .NutritionPlans.AsNoTracking()
                    .Where(p => p.Id == planId && p.Status == NutritionPlanStatus.Active
                        && (p.IsTemplate && p.PatientId == null || p.PatientId == row.PatientId
                            && p.ApprovedAt != null && p.ApprovedBy != null && p.ReviewStatus == "approved"))
                    .Select(p => new
                    {
                        p.Name,
                        p.DailyCalorieTarget,
                        p.DailyProteinTarget,
                        p.DailyCarbsTarget,
                        p.DailyFatTarget,
                        p.DailyFiberTarget,
                        Meals = dbContext
                            .NutritionPlanDays.AsNoTracking()
                            .Where(d => d.PlanId == planId && d.DayNumber == dayNumber)
                            .OrderBy(d => d.SortOrder)
                            .Select(d => new NutritionMealDto(
                                d.MealType.ToString(),
                                d.Description,
                                d.Foods,
                                d.Calories,
                                d.ProteinG,
                                d.CarbsG,
                                d.FatG,
                                d.FiberG,
                                d.WaterMl,
                                CoppAddresd.Application.Features.Nutrition.PatientNutritionInstructions.ForPatient(d.Notes),
                                d.SortOrder
                            ))
                            .ToList(),
                    })
                    .FirstOrDefaultAsync(ct);

                if (planData is null)
                    contentResolution = contentResolution with { NutritionPlanId = null, NutritionPlanDayNumber = null };
                resolvedPlanName = planData?.Name;
                resolvedCalorieTarget = planData?.DailyCalorieTarget;
                resolvedProteinTarget = planData?.DailyProteinTarget;
                resolvedCarbsTarget = planData?.DailyCarbsTarget;
                resolvedFatTarget = planData?.DailyFatTarget;
                resolvedFiberTarget = planData?.DailyFiberTarget;
                resolvedMeals = planData?.Meals;
            }
            if (contentResolution.ExerciseRoutineId is { } routineId)
            {
                var routineData = await dbContext
                    .ExerciseRoutines.AsNoTracking()
                    .Where(r => r.Id == routineId)
                    .Select(r => new
                    {
                        r.Name,
                        Exercises = r
                            .Exercises.OrderBy(e => e.SortOrder)
                            .Select(e => new
                            {
                                HasConfiguredMedia = e.MediaId != null,
                                ExternalUrl = e.Media != null && e.Media.Status == MediaStatus.Published
                                    && e.Media.MediaType == MediaType.Video && e.Media.SourceKind == "external" ? e.Media.ExternalUrl : null,
                                ExternalAuthor = e.Media != null ? e.Media.Author : "",
                                Content = new ExerciseItemDto(
                                    e.Name,
                                    e.Description,
                                    e.Sets,
                                    e.Repetitions,
                                    e.DurationSecs,
                                    e.RestSeconds,
                                    e.TargetMuscle,
                                    e.Equipment,
                                    e.Tips,
                                    e.SortOrder,
                                    e.Media != null && e.Media.Status == MediaStatus.Published
                                        && (e.Media.MediaType == MediaType.Video || e.Media.MediaType == MediaType.Image) ? e.MediaId : null,
                                    e.Media != null && e.Media.Status == MediaStatus.Published
                                        && e.Media.SourceKind != "external"
                                        && (e.Media.MediaType == MediaType.Video || e.Media.MediaType == MediaType.Image) ? e.Media.StorageKey : null,
                                    e.Media != null && e.Media.Status == MediaStatus.Published
                                        && (e.Media.MediaType == MediaType.Video || e.Media.MediaType == MediaType.Image) ? e.Media.ThumbnailKey : null,
                                    e.Media != null && e.Media.Status == MediaStatus.Published
                                        && (e.Media.MediaType == MediaType.Video || e.Media.MediaType == MediaType.Image) ? e.Media.MediaType.ToString() : null,
                                    e.WeightKg,
                                    e.Tempo,
                                    e.Rpe
                                )
                            })
                            .ToList(),
                    })
                    .FirstOrDefaultAsync(ct);

                resolvedRoutineName = routineData?.Name;
                resolvedExercises = routineData?.Exercises.Select(e => e.Content with
                {
                    ReferenceVideo = e.ExternalUrl is not null
                        ? CoppAddresd.Application.DTOs.ExerciseReferenceVideo.FromExternal(e.Content.Name, e.ExternalUrl, e.ExternalAuthor)
                        : !e.HasConfiguredMedia ? CoppAddresd.Application.DTOs.ExerciseReferenceVideo.ForExercise(e.Content.Name) : null,
                }).ToList();
            }
        }

        // Logs de intake de hoy (SPEC nutrition-intake-adherence): una sola
        // query set-based por (paciente, fecha) — sin N+1. Para el contenido
        // nut la lista SIEMPRE se materializa ([] sin logs), nunca null.
        var intakeLogs = await dbContext
            .NutritionIntakeLogs.AsNoTracking()
            .Where(l => l.PatientId == row.PatientId && l.LocalDate == todayLocalDate)
            .OrderBy(l => l.CreatedAt)
            .Select(l => new NutritionIntakeLogDto(
                l.MealCode.ToString(),
                l.LocalDate,
                l.Calories,
                l.ProteinG,
                l.CarbsG,
                l.FatG,
                l.FiberG,
                l.WaterMl,
                l.Source,
                l.FoodAnalysisId,
                l.CreatedAt,
                l.Items
            ))
            .ToListAsync(ct);

        // RecentVitals (SPEC vital-signs-tracking): la fuente canónica es
        // app.clinical_measurements (D2), no el legacy app.vital_signs. Se toma
        // la última medición por métrica en la ventana de 90 días; glucosa viene
        // de glucose_fasting. Sin mediciones → null (el móvil cae a sus mocks).
        RecentVitalsDto? recentVitals = null;
        var vitalsByCode = await LoadLatestVitalsAsync(
            row.PatientId,
            row.Timezone,
            todayLocalDate,
            ct
        );
        if (vitalsByCode.Count > 0)
        {
            decimal? Val(string code) => vitalsByCode.TryGetValue(code, out var v) ? v.Value : null;
            DateTime? At(string code) =>
                vitalsByCode.TryGetValue(code, out var v) ? v.ObservedAt : null;

            // RecordedAt = max ObservedAt de los contribuyentes.
            var maxObserved = new[]
            {
                At("heart_rate"),
                At("systolic_bp"),
                At("diastolic_bp"),
                At("o2_saturation"),
                At("glucose_fasting"),
                At("weight"),
                At("temperature_c"),
            }
                .Where(d => d.HasValue)
                .Select(d => d!.Value)
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();

            recentVitals = new RecentVitalsDto(
                HeartRate: Val("heart_rate").HasValue
                    ? (int?)Math.Round(Val("heart_rate")!.Value)
                    : null,
                Systolic: Val("systolic_bp").HasValue
                    ? (int?)Math.Round(Val("systolic_bp")!.Value)
                    : null,
                Diastolic: Val("diastolic_bp").HasValue
                    ? (int?)Math.Round(Val("diastolic_bp")!.Value)
                    : null,
                O2Saturation: Val("o2_saturation").HasValue
                    ? (int?)Math.Round(Val("o2_saturation")!.Value)
                    : null,
                Glucose: Val("glucose_fasting"),
                WeightKg: Val("weight"),
                TemperatureC: Val("temperature_c"),
                RecordedAt: maxObserved == DateTime.MinValue ? null : maxObserved
            );
        }

        var checkin = await dbContext
            .DailyCheckIns.AsNoTracking()
            .FirstOrDefaultAsync(
                c => c.EnrollmentId == enrollmentId && c.LocalDate == todayLocalDate,
                ct
            );

        var calendar = await BuildCalendarDaysAsync(
            enrollmentId,
            todayLocalDate.AddDays(-6),
            todayLocalDate,
            todayLocalDate,
            ct
        );

        var completedExercise = CompletedExerciseDetail.Read(todayCompletions.FirstOrDefault(t => t.TaskCode == TaskCode.ejercicio)?.DetailSnapshot);
        IReadOnlyList<ExerciseItemDto>? historicalExercises = completedExercise?.ToExercises();
        if (historicalExercises is not null)
        {
            var ids = historicalExercises.Where(e => e.MediaId.HasValue).Select(e => e.MediaId!.Value).Distinct().ToArray();
            var media = await dbContext.MediaItems.AsNoTracking().Where(m => ids.Contains(m.Id) && m.Status == MediaStatus.Published
                && (m.MediaType == MediaType.Video || m.MediaType == MediaType.Image))
                .Select(m => new { m.Id, m.SourceKind, m.ExternalUrl, m.Author, m.StorageKey, m.ThumbnailKey, m.MediaType }).ToDictionaryAsync(m => m.Id, ct);
            historicalExercises = historicalExercises.Select(e => e.MediaId is { } id && media.TryGetValue(id, out var m)
                ? e with { MediaUrl = m.SourceKind == "external" ? null : m.StorageKey, ThumbnailUrl = m.ThumbnailKey,
                    MediaType = m.MediaType.ToString(), ReferenceVideo = m.SourceKind == "external"
                        ? CoppAddresd.Application.DTOs.ExerciseReferenceVideo.FromExternal(e.Name, m.ExternalUrl, m.Author) : null }
                : e with { MediaId = null }).ToArray();
        }
        var todayTasks = todayScheduled
            .Select(t =>
            {
                var taskCode = ParseTaskCode(t.TaskCode);
                var done = todayCompletions.FirstOrDefault(c => c.TaskCode == taskCode);
                var catalog = ProgramTaskCatalog.For(taskCode);

                TodayTaskContentDto? content = null;
                bool contentUnavailable = false;

                if (taskCode == TaskCode.podcast)
                {
                    var activeMediaId =
                        done?.MediaId
                        ?? (contentResolution?.HasEffectiveContent == true ? contentResolution.PodcastMediaId
                            : t.MediaId ?? (fallbackMediaByTask.TryGetValue(t.TaskCode, out var fbId) ? fbId : (Guid?)null));
                    if (
                        activeMediaId.HasValue
                        && mediaById.TryGetValue(activeMediaId.Value, out var media)
                    )
                    {
                        var chapters = media.Chapters
                            .Select(c => new PodcastChapterDto(c.AtSeconds, c.Label)).ToList();
                        var takeaways = media.Takeaways;

                        content = new TodayTaskContentDto(
                            MediaId: activeMediaId.Value,
                            Title: media.Title,
                            DurationSecs: media.DurationSecs,
                            ThumbnailUrl: media.ThumbnailKey,
                            Author: media.Author,
                            Description: media.Description,
                            MediaUrl: media.StorageKey,
                            Chapters: chapters,
                            Takeaways: takeaways,
                            ContentUnavailable: false
                        );
                    }
                    else
                    {
                        contentUnavailable = true;
                        content = new TodayTaskContentDto(activeMediaId, null, null, null, ContentUnavailable: true);
                    }
                }
                else if (taskCode == TaskCode.nut)
                {
                    // T-75: nut → campos nutritionPlan* del resolvedor.
                    if (contentResolution is { } nutrition && (nutrition.SourcePrescriptionId is not null || nutrition.NutritionPlanId is not null))
                    {
                        content = new TodayTaskContentDto(
                            MediaId: null,
                            Title: resolvedPlanName,
                            DurationSecs: null,
                            ThumbnailUrl: null,
                            NutritionPlanId: nutrition.NutritionPlanId,
                            NutritionPlanName: resolvedPlanName,
                            NutritionPlanDayNumber: nutrition.PrescriptionDayNumber ?? nutrition.NutritionPlanDayNumber,
                            DailyCalorieTarget: resolvedCalorieTarget,
                            DailyProteinTarget: resolvedProteinTarget,
                            DailyCarbsTarget: resolvedCarbsTarget,
                            DailyFatTarget: resolvedFatTarget,
                            DailyFiberTarget: resolvedFiberTarget,
                            NutritionMeals: resolvedMeals,
                            ExerciseRoutineId: null,
                            ExerciseRoutineName: null,
                            ContentUnavailable: false,
                            NutritionIntakeLogs: intakeLogs,
                            SourcePrescriptionId: nutrition.SourcePrescriptionId
                        );
                    }
                    else
                    {
                        // Sin plan activo para hoy → contentUnavailable.
                        contentUnavailable = true;
                        content = new TodayTaskContentDto(
                            MediaId: null,
                            Title: null,
                            DurationSecs: null,
                            ThumbnailUrl: null,
                            ContentUnavailable: true,
                            NutritionIntakeLogs: intakeLogs
                        );
                    }
                }
                else if (taskCode == TaskCode.ejercicio)
                {
                    var historical = CompletedExerciseDetail.Read(done?.DetailSnapshot);
                    if (historical is { RoutineId: null }) contentUnavailable = true;
                    // T-75: ejercicio → campos exerciseRoutine* del resolvedor.
                    if (historical is not null)
                        content = new TodayTaskContentDto(null, historical.Name, null, null,
                            ExerciseRoutineId: historical.RoutineId, ExerciseRoutineName: historical.Name,
                            ContentUnavailable: historical.RoutineId is null, Exercises: historicalExercises, DetailSnapshot: done!.DetailSnapshot);
                    else if (contentResolution is { Rest: true })
                        content = new TodayTaskContentDto(null, null, null, null, Rest: true);
                    else if (contentResolution is { ExerciseRoutineId: { } routineId })
                    {
                        content = new TodayTaskContentDto(
                            MediaId: null,
                            Title: resolvedRoutineName,
                            DurationSecs: null,
                            ThumbnailUrl: null,
                            NutritionPlanId: null,
                            NutritionPlanName: null,
                            NutritionPlanDayNumber: null,
                            ExerciseRoutineId: routineId,
                            ExerciseRoutineName: resolvedRoutineName,
                            ContentUnavailable: false,
                            Exercises: resolvedExercises
                        );
                    }
                    else
                    {
                        // Sin rutina activa para hoy → contentUnavailable.
                        contentUnavailable = true;
                        content = new TodayTaskContentDto(
                            MediaId: null,
                            Title: null,
                            DurationSecs: null,
                            ThumbnailUrl: null,
                            ContentUnavailable: true
                        );
                    }
                }
                else if (taskCode == TaskCode.vitals)
                {
                    content = new TodayTaskContentDto(
                        MediaId: null,
                        Title: null,
                        DurationSecs: null,
                        ThumbnailUrl: null,
                        RecentVitals: recentVitals,
                        ContentUnavailable: false
                    );
                }

                var standaloneMood = taskCode == TaskCode.emocional ? mood : null;
                return new TodayTaskDto(
                    taskCode,
                    catalog.Title,
                    catalog.Short,
                    t.Points,
                    done is null && standaloneMood is null ? "Pending" : "Completed",
                    done?.CompletedAt ?? standaloneMood?.CreatedAt,
                    content,
                    contentUnavailable,
                    done?.EmotionalAssessment ?? standaloneMood?.Assessment
                );
            })
            .ToList();

        var xpBalance = row.XpBalance ?? 0;
        var level = XpLevels.ForBalance(xpBalance);
        // Racha EFECTIVA a la fecha de lectura (misma regla que
        // ComputeStreakRuns): si el último día calificado no es hoy/ayer local,
        // los días perdidos ya rompieron la racha → 0. El escalar almacenado
        // solo se actualiza al completar o en el job nocturno; sin este decay
        // el móvil muestra una racha vencida.
        var streakCurrent = EffectiveCurrentStreak(
            row.StreakCurrent ?? 0,
            row.StreakLastActive,
            todayLocalDate
        );
        var nextMilestone = streakCurrent > 0 ? 7 - (streakCurrent % 7) : 7;
        if (nextMilestone == 0)
        {
            nextMilestone = 7;
        }

        // Multiplicador x2 del snapshot (SPEC §16, D): vigente → valor real
        // (2.0) con su fin y horas restantes (floor); vencido o nunca activado
        // → 1.0, null y 0. La lectura NUNCA escribe (el reset lazy del estado
        // ocurre en el próximo otorgamiento, SPEC §16, C.1).
        var now = DateTime.UtcNow;
        DateTime? multiplierEndsAt = row.MultiplierEndsAt is { } ends && ends > now ? ends : null;
        var multiplierActive = multiplierEndsAt is null ? 1.0m : (row.MultiplierActive ?? 1.0m);
        var multiplierRemainingHours = multiplierEndsAt is null
            ? 0
            : (int)Math.Floor((multiplierEndsAt.Value - now).TotalHours);

        // Próximo hito de la racha del nutracéutico (SPEC §19, D): el primer
        // hito de la tabla (7/14/30/60/90) por encima de la racha actual; null
        // cuando ya se llegó a 90 (no hay hito siguiente). La lectura nunca
        // escribe.
        var nbStreak = row.NbStreak ?? 0;
        var nbLongestStreak = row.NbLongestStreak ?? 0;
        var nextNbMilestone = FindNextNbMilestone(nbStreak) is { } next
            ? new NbNextMilestoneDto(next.Days, next.BaseXp, next.Days - nbStreak)
            : null;

        // Historial de 7 días del nutribiótico para la semana actual
        var weekStart = week.WeekStartDateLocal;
        var weekEnd = week.WeekEndDateLocal;
        var nbCompletionsThisWeek = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(c =>
                c.EnrollmentId == enrollmentId
                && c.TaskCode == TaskCode.nutraceutico
                && c.LocalDate >= weekStart
                && c.LocalDate <= weekEnd
            )
            .Select(c => c.LocalDate)
            .ToListAsync(ct);

        var nbCompletedDatesSet = nbCompletionsThisWeek.ToHashSet();
        var nbWeekDays = new List<bool>(7);
        for (var d = 0; d < 7; d++)
        {
            var date = weekStart.AddDays(d);
            nbWeekDays.Add(nbCompletedDatesSet.Contains(date));
        }

        // Cofres de racha (módulo "cofres"): definiciones del catálogo
        // STREAK_* (ordenadas por día) cruzadas con los otorgamientos reales
        // del libro mayor (source_ref_type = 'streak_milestone'). XP mostrada:
        // el monto real del libro mayor para cofres otorgados; base_xp de la
        // regla activa (o fallback de semilla) para los pendientes. Dos
        // queries indexadas adicionales, AsNoTracking; la lectura nunca
        // escribe.
        var streakRuleCodes = StreakMilestones.Select(m => m.RuleCode).ToList();
        var streakRules = await dbContext
            .XpRules.AsNoTracking()
            .Where(r => streakRuleCodes.Contains(r.Code) && r.Active)
            .ToDictionaryAsync(r => r.Code, r => r, ct);
        var streakMilestoneGrants = await dbContext
            .XpLedgerEntries.AsNoTracking()
            .Where(x =>
                x.EnrollmentId == enrollmentId && x.SourceRefType == StreakMilestoneSourceRefType
            )
            .Select(x => new
            {
                x.Reason,
                x.Amount,
                x.AwardedAt,
            })
            .ToListAsync(ct);
        var grantsByReason = streakMilestoneGrants
            .GroupBy(x => x.Reason)
            .ToDictionary(g => g.Key, g => g.First());

        var streakChests = new List<StreakChestDto>(StreakMilestones.Count);
        foreach (var milestone in StreakMilestones)
        {
            var catalogXp =
                streakRules.TryGetValue(milestone.RuleCode, out var rule)
                && rule.BaseXp is { } ruleXp
                    ? ruleXp
                    : milestone.BaseXp;
            streakChests.Add(
                grantsByReason.TryGetValue(milestone.Reason, out var grant)
                    ? new StreakChestDto(milestone.Day, grant.Amount, true, grant.AwardedAt)
                    : new StreakChestDto(milestone.Day, catalogXp, false)
            );
        }

        // Bonus de día perfecto gobernado por el catálogo (SPEC §14): la base
        // de la regla DAY_BONUS (50 si no existe/está inactiva) alimenta el
        // máximo del día y se expone para la tarjeta de bonus del móvil (sin
        // multiplicador: el máximo histórico siempre usó la base plana).
        var dayBonusBase = await ResolveDayBonusBaseAsync(todayLocalDate, row.Timezone, ct);

        return new ProgramSnapshotDto(
            enrollmentId,
            new ProgramSnapshotTemplateDto(
                row.TemplateId,
                row.TemplateCode,
                row.TemplateName,
                row.TemplateTotalWeeks,
                row.CurrentWeekNumber,
                week.Status,
                week.WeekStartDateLocal,
                week.WeekEndDateLocal,
                row.TemplateStreakMinTasks,
                row.TemplateEssentialTaskCodes
            ),
            todayLocalDate,
            todayTasks,
            (checkin?.TotalPoints ?? 0) + (checkin?.BonusAwarded ?? 0),
            checkin?.IsPerfectDay != true,
            // Máximo alcanzable del día: puntos base + base del bonus de día
            // perfecto de la regla DAY_BONUS (SPEC §7.1/§14).
            ComputeDayPointsMax(todayScheduled, dayBonusBase),
            new XpInfoDto(xpBalance, level.Level, level.NextLevelAt),
            new StreakInfoDto(
                streakCurrent,
                row.StreakLongest ?? 0,
                row.FreezesRemaining ?? 0,
                multiplierActive,
                multiplierEndsAt,
                multiplierRemainingHours,
                nbStreak,
                nbLongestStreak,
                nextNbMilestone,
                nbWeekDays
            ),
            nextMilestone,
            calendar,
            streakChests,
            dayBonusBase,
            await BuildUpcomingAsync(enrollmentId, todayLocalDate, ct),
            contentResolution?.Rest == true || snapshotTasks.Any(t => t.Weekday == weekday && t.TaskCode == "ejercicio" && t.Rest == true) ? true : null,
            await HasMedicationProtocolAsync(row.PatientId, ct) ? new[] { "nutraceutico" } : null
        );
    }

    private Task<bool> HasMedicationProtocolAsync(Guid patientId, CancellationToken ct) =>
        configuration.GetValue<bool>("Medications:Enabled")
            ? MedicationAccessQuery.Resolve(dbContext).AnyAsync(a => a.PatientId == patientId && a.Enabled, ct)
            : Task.FromResult(false);

    public async Task<DateOnly?> GetPatientLocalTodayAsync(
        Guid enrollmentId,
        CancellationToken ct = default
    )
    {
        var timezone = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Id == enrollmentId)
            .Select(e => (string?)e.Timezone)
            .FirstOrDefaultAsync(ct);

        return timezone is null ? null : PatientLocalToday(timezone);
    }

    public async Task<ProgramCalendarDto> GetCalendarAsync(
        Guid enrollmentId,
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default
    )
    {
        var enrollment =
            await dbContext
                .ProgramEnrollments.AsNoTracking()
                .Where(e => e.Id == enrollmentId)
                .Select(e => new
                {
                    e.StartLocalDate,
                    e.Timezone,
                    TotalWeeks = e.Template!.TotalWeeks,
                })
                .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Inscripción {enrollmentId} no encontrada.");

        var checkins = await dbContext
            .DailyCheckIns.AsNoTracking()
            .Where(c => c.EnrollmentId == enrollmentId && c.LocalDate >= from && c.LocalDate <= to)
            .Select(c => new
            {
                c.LocalDate,
                c.IsPerfectDay,
                c.TotalPoints,
                c.BonusAwarded,
            })
            .ToListAsync(ct);

        var completions = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(t => t.EnrollmentId == enrollmentId && t.LocalDate >= from && t.LocalDate <= to)
            .OrderBy(t => t.LocalDate)
            .ThenBy(t => t.TaskCode)
            .Select(t => new { t.LocalDate, TaskCode = t.TaskCode.ToString() })
            .ToListAsync(ct);

        var todayLocal = PatientLocalToday(enrollment.Timezone);
        var days = new List<CalendarDayDetailDto>();
        var perfectDays = 0;
        var missedDays = 0;
        var totalXp = 0;

        for (var date = from; date <= to; date = date.AddDays(1))
        {
            var checkin = checkins.FirstOrDefault(c => c.LocalDate == date);
            var dayCodes = completions
                .Where(t => t.LocalDate == date)
                .Select(t => t.TaskCode)
                .ToList();

            var weekNumber = ((date.DayNumber - enrollment.StartLocalDate.DayNumber) / 7) + 1;
            if (weekNumber < 1)
            {
                weekNumber = 1;
            }
            else if (weekNumber > enrollment.TotalWeeks)
            {
                weekNumber = enrollment.TotalWeeks;
            }

            if (checkin?.IsPerfectDay == true)
            {
                perfectDays++;
            }
            else if (dayCodes.Count == 0 && date < todayLocal)
            {
                missedDays++;
            }

            var points = (checkin?.TotalPoints ?? 0) + (checkin?.BonusAwarded ?? 0);
            totalXp += points;

            days.Add(
                new CalendarDayDetailDto(
                    date,
                    ToIsoWeekday(date),
                    weekNumber,
                    checkin?.IsPerfectDay ?? false,
                    points,
                    checkin?.BonusAwarded ?? 0,
                    dayCodes
                )
            );
        }

        return new ProgramCalendarDto(
            from,
            to,
            days,
            new CalendarSummaryDto(perfectDays, missedDays, totalXp)
        );
    }

    public async Task<ProgramPathDto> GetPathAsync(
        Guid enrollmentId,
        CancellationToken ct = default
    )
    {
        var enrollment =
            await dbContext
                .ProgramEnrollments.AsNoTracking()
                .Where(e => e.Id == enrollmentId)
                .Select(e => new { e.StartLocalDate, TotalWeeks = e.Template!.TotalWeeks })
                .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException($"Inscripción {enrollmentId} no encontrada.");

        var weeks = await dbContext
            .ProgramWeeks.AsNoTracking()
            .Where(w => w.EnrollmentId == enrollmentId)
            .Select(w => new
            {
                w.Id,
                w.WeekNumber,
                w.Status,
            })
            .ToListAsync(ct);

        var weekRollups = await dbContext
            .DailyCheckIns.AsNoTracking()
            .Where(c => c.EnrollmentId == enrollmentId)
            .GroupBy(c => c.ProgramWeekId)
            .Select(g => new
            {
                WeekId = g.Key,
                Points = g.Sum(c => c.TotalPoints + c.BonusAwarded),
                PerfectWeekdays = g.Count(c => c.IsPerfectDay),
            })
            .ToListAsync(ct);

        var rollupByWeekId = weekRollups.ToDictionary(r => r.WeekId);
        var weekByNumber = weeks.ToDictionary(w => w.WeekNumber);

        var result = new List<ProgramPathWeekDto>(enrollment.TotalWeeks);
        for (var weekNumber = 1; weekNumber <= enrollment.TotalWeeks; weekNumber++)
        {
            var start = enrollment.StartLocalDate.AddDays((weekNumber - 1) * 7);
            var hasWeek = weekByNumber.TryGetValue(weekNumber, out var week);
            var status = hasWeek ? week!.Status : ProgramWeekStatus.Locked;
            bool? isPerfectWeek = null;
            var points = 0;

            if (hasWeek && rollupByWeekId.TryGetValue(week!.Id, out var rollup))
            {
                points = rollup.Points;
                if (week.Status == ProgramWeekStatus.Completed)
                {
                    isPerfectWeek = rollup.PerfectWeekdays == 7;
                }
            }

            result.Add(
                new ProgramPathWeekDto(
                    weekNumber,
                    status,
                    isPerfectWeek,
                    points,
                    start,
                    start.AddDays(6)
                )
            );
        }

        return new ProgramPathDto(result);
    }

    // ---------------------------------------------------------------- Plantillas

    public async Task<(IReadOnlyList<ProgramTemplate> Items, int Total)> ListTemplatesAsync(
        string? search,
        string? status,
        int page,
        int pageSize,
        CancellationToken ct = default
    )
    {
        var query = dbContext.ProgramTemplates.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(t => t.Name.Contains(search) || t.Code.Contains(search));
        }

        if (
            !string.IsNullOrWhiteSpace(status)
            && Enum.TryParse<TemplateStatus>(status, ignoreCase: true, out var parsedStatus)
        )
        {
            query = query.Where(t => t.Status == parsedStatus);
        }

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderByDescending(t => t.CreatedAt)
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 100))
            .ToListAsync(ct);

        return (items, total);
    }

    public async Task<ProgramTemplate?> GetTemplateAsync(Guid id, CancellationToken ct = default) =>
        await dbContext
            .ProgramTemplates.AsNoTracking()
            .Include(t => t.DayTemplates.OrderBy(d => d.Weekday).ThenBy(d => d.SortOrder))
            .FirstOrDefaultAsync(t => t.Id == id, ct);

    public async Task<ProgramTemplate?> GetTemplateByCodeAsync(
        string code,
        CancellationToken ct = default
    ) =>
        await dbContext
            .ProgramTemplates.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Code == code, ct);

    public async Task<ProgramTemplate> UpsertTemplateAsync(
        ProgramTemplate template,
        IReadOnlyList<WeeklyDayTemplate> dayTemplates,
        Guid? actorId = null,
        CancellationToken ct = default
    )
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var existing = await dbContext
                    .ProgramTemplates.Include(t => t.DayTemplates)
                    .FirstOrDefaultAsync(t => t.Id == template.Id, ct);

                var now = DateTime.UtcNow;
                if (existing is null)
                {
                    template.Id = template.Id == Guid.Empty ? Guid.NewGuid() : template.Id;
                    template.CreatedBy = actorId ?? template.CreatedBy;
                    template.CreatedAt = now;
                    // El parámetro dayTemplates es la fuente de verdad: si el
                    // caller precargó la colección, se ignora para no duplicar.
                    template.DayTemplates.Clear();
                    dbContext.ProgramTemplates.Add(template);
                    AddDayTemplates(template.Id, dayTemplates, actorId);
                }
                else
                {
                    existing.Code = template.Code;
                    existing.Name = template.Name;
                    existing.Description = template.Description;
                    existing.TotalWeeks = template.TotalWeeks;
                    existing.Status = template.Status;
                    existing.Version = template.Version;
                    existing.PublishedAt = template.PublishedAt;
                    existing.UpdatedBy = actorId;
                    existing.UpdatedAt = now;

                    // El editor anterior solo reemplaza genéricas; conserva las semanas específicas.
                    // El índice con COALESCE no permite insertar la nueva genérica antes de retirar la anterior.
                    await dbContext.WeeklyDayTemplates.Where(d => d.TemplateId == existing.Id && d.WeekNumber == null).ExecuteDeleteAsync(ct);
                    foreach (var prior in existing.DayTemplates.Where(d => d.WeekNumber == null).ToArray())
                    {
                        dbContext.Entry(prior).State = EntityState.Detached;
                        existing.DayTemplates.Remove(prior);
                    }
                    // Publicar recibe también específicas desde GetTemplate; ya existen y no se duplican.
                    AddDayTemplates(existing.Id, dayTemplates.Where(d => d.WeekNumber == null).ToList(), actorId);
                }

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return existing ?? template;
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                await transaction.RollbackAsync(ct);
                throw new BusinessRuleViolationException(
                    "TEMPLATE_CODE_EXISTS: ya existe una plantilla con ese código."
                );
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    public async Task<IReadOnlyList<WeeklyDayTemplate>> ReplaceWeekdayTasksAsync(
        Guid templateId,
        IReadOnlyList<WeeklyDayTemplate> tasks,
        Guid? actorId = null,
        CancellationToken ct = default,
        int? weekNumber = null
    )
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var template = await dbContext
                    .ProgramTemplates.AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == templateId, ct);
                if (template is null)
                {
                    throw new NotFoundException($"Plantilla {templateId} no encontrada.");
                }

                ProgramTemplateWeekRules.ValidateWeek(template.TotalWeeks, weekNumber);
                if (tasks.Any(t => !ProgramTemplateWeekRules.IsAllowedDay(template.TotalWeeks, weekNumber, t.Weekday)))
                    throw new UnprocessableEntityException("PROGRAM_DAY_OUT_OF_RANGE: el día 84 no pertenece al programa de 83 días.");
                if (tasks.GroupBy(t => (t.Weekday, t.TaskCode)).Any(g => g.Count() > 1))
                    throw new UnprocessableEntityException("DUPLICATE_WEEKDAY_TASK: día/tarea duplicados.");
                foreach (var task in tasks) task.WeekNumber = weekNumber;
                var codes = tasks.Select(t => t.TaskCode).Distinct().ToArray();
                await dbContext
                    .WeeklyDayTemplates.Where(d => d.TemplateId == templateId && d.WeekNumber == weekNumber && codes.Contains(d.TaskCode))
                    .ExecuteDeleteAsync(ct);

                AddDayTemplates(templateId, tasks, actorId);
                await dbContext.ProgramTemplates.Where(t => t.Id == templateId)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.UpdatedAt, DateTime.UtcNow).SetProperty(t => t.UpdatedBy, actorId), ct);
                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                // Las clases omitidas por el editor conservan sus filas y referencias.
                return await dbContext.WeeklyDayTemplates.AsNoTracking()
                    .Where(d => d.TemplateId == templateId && d.WeekNumber == weekNumber)
                    .OrderBy(d => d.Weekday).ThenBy(d => d.SortOrder).ToListAsync(ct);
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    public async Task<EnrollmentWeekDetailDto> ReplaceEnrollmentWeekTasksAsync(
        Guid enrollmentId,
        int weekNumber,
        IReadOnlyList<WeeklyDayTemplate> tasks,
        Guid? actorId = null,
        CancellationToken ct = default,
        EnrollmentWeekTaskEdits? edits = null
    )
    {
        ProgramRestDayPolicy.EnsureAllowed(configuration[ProgramRestDayPolicy.ConfigurationKey], edits?.RestDays.Count > 0);
        var strategy = dbContext.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var enrollment = await dbContext
                    .ProgramEnrollments.FromSqlInterpolated($"SELECT * FROM app.program_enrollments WHERE id = {enrollmentId} FOR UPDATE").AsNoTracking()
                    .Include(e => e.Template)
                    .FirstOrDefaultAsync(e => e.Id == enrollmentId, ct);
                if (enrollment is null)
                {
                    return null;
                }

                var totalWeeks = enrollment.Template?.TotalWeeks ?? 83;
                if (weekNumber < 1 || weekNumber > totalWeeks)
                {
                    throw new UnprocessableEntityException(
                        $"WEEK_NUMBER_OUT_OF_RANGE: el número de semana {weekNumber} está fuera del rango [1..{totalWeeks}]."
                    );
                }

                var week = await dbContext.ProgramWeeks.FromSqlInterpolated($"SELECT * FROM app.program_weeks WHERE enrollment_id = {enrollmentId} AND week_number = {weekNumber} FOR UPDATE").FirstOrDefaultAsync(
                    w => w.EnrollmentId == enrollmentId && w.WeekNumber == weekNumber,
                    ct
                );
                if (week is null)
                {
                    throw new NotFoundException(
                        $"Semana {weekNumber} de la inscripción {enrollmentId} no encontrada."
                    );
                }

                if (edits?.Transaction is { } associated && !await associated.BeforeAsync(enrollment, week, ct))
                {
                    // Replay autorizado: sin volver a personalizar ni duplicar la bitácora.
                    await transaction.CommitAsync(ct);
                    return await GetEnrollmentWeekDetailAsync(enrollmentId, weekNumber, actorId ?? Guid.Empty, ct);
                }

                var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                var today = PatientLocalToday(enrollment.Timezone, now);
                var hasHistory = await dbContext.TaskCompletions.AnyAsync(c => c.ProgramWeekId == week.Id, ct)
                    || await dbContext.DailyCheckIns.AnyAsync(c => c.ProgramWeekId == week.Id, ct);
                var weekStart = ProgramWeekTaskEditor.EditableWeekStart(enrollment.StartLocalDate, week, today, hasHistory);
                var last = enrollment.StartLocalDate.AddDays(EffectiveDayContentResolver.DurationDays(enrollment.Template!) - 1);
                var allowed = Enumerable.Range(0, Math.Max(0, Math.Min(7, last.DayNumber - weekStart.DayNumber + 1)))
                    .Select(offset => (short)(weekStart.AddDays(offset).DayOfWeek == DayOfWeek.Sunday ? 7 : (int)weekStart.AddDays(offset).DayOfWeek)).ToHashSet();
                if (tasks.Any(t => !allowed.Contains(t.Weekday)) || tasks.GroupBy(t => (t.Weekday, t.TaskCode)).Any(g => g.Count() > 1))
                    throw new UnprocessableEntityException("PROGRAM_DAY_INVALID: día fuera del programa o celda duplicada.");
                var routineIds = tasks.Where(t => t.RoutineId.HasValue).Select(t => t.RoutineId!.Value).Distinct().ToArray();
                if (await dbContext.ExerciseRoutines.CountAsync(r => routineIds.Contains(r.Id) && r.Status == NutritionPlanStatus.Active, ct) != routineIds.Length)
                    throw new UnprocessableEntityException("ROUTINE_NOT_ACTIVE: rutina inexistente o no activa.");
                var defaults = ParseSnapshot(await BuildSnapshotFromTemplateAsync(enrollment.TemplateId, weekNumber, ct));
                var before = JsonSerializer.SerializeToElement(new { tasks_snapshot = week.TasksSnapshot });
                week.TasksSnapshot = WeekSnapshotJson.Serialize(ProgramWeekTaskEditor.Apply(defaults,
                    ParseSnapshot(week.TasksSnapshot), tasks, edits, actorId, now));
                week.UpdatedAt = now;
                await dbContext.SaveChangesAsync(ct);
                var editMetadata = JsonSerializer.SerializeToElement(new { @event = "ProgramWeekTasksChanged", enrollment_id = enrollmentId, week_number = weekNumber,
                    operations = tasks.Select(t => new { weekday = t.Weekday, task_code = t.TaskCode.ToString(),
                        operation = edits?.ResetCells?.Contains((t.Weekday, t.TaskCode)) == true ? "restablecer"
                            : t.TaskCode == TaskCode.ejercicio && edits?.RestDays.Contains(t.Weekday) == true ? "descanso" : "asignar" }) });
                if (edits?.Transaction is { } context)
                {
                    var metadata = System.Text.Json.Nodes.JsonNode.Parse(editMetadata.GetRawText())!;
                    metadata["ai_application"] = System.Text.Json.Nodes.JsonNode.Parse(context.AuditMetadata.GetRawText());
                    editMetadata = JsonSerializer.SerializeToElement(metadata);
                }
                await WriteAuditRowAsync(nameof(AuditAction.Update), "app", "program_weeks", week.Id, actorId, ct,
                    before, JsonSerializer.SerializeToElement(new { tasks_snapshot = week.TasksSnapshot }),
                    editMetadata);
                if (edits?.Transaction is { } completion) await completion.CompleteAsync(enrollment, week, ct);
                await transaction.CommitAsync(ct);

                var detail = await GetEnrollmentWeekDetailAsync(
                    enrollmentId,
                    weekNumber,
                    actorId ?? Guid.Empty,
                    ct
                );
                return detail!;
            }
            catch
            {
                // La auditoría puede fallar después del Save: no reutilizar el estado que se revirtió.
                foreach (var entry in dbContext.ChangeTracker.Entries<ProgramWeek>().Where(e => e.Entity.EnrollmentId == enrollmentId && e.Entity.WeekNumber == weekNumber).ToArray())
                    entry.State = EntityState.Detached;
                await transaction.RollbackAsync(ct);
                throw;
            }
        });

        // La inscripción inexistente devuelve null (el controller responde sin contenido);
        // aquí se cierra el contrato no nulo del método.
        return result!;
    }

    private void AddDayTemplates(
        Guid templateId,
        IEnumerable<WeeklyDayTemplate> tasks,
        Guid? actorId
    )
    {
        foreach (var task in tasks)
        {
            task.Id = Guid.NewGuid();
            task.TemplateId = templateId;
            task.CreatedBy = actorId;
            task.CreatedAt = DateTime.UtcNow;
            // Evita el fix-up de la navegación Template al re-agregar filas
            // desmaterializadas (identity conflict si la plantilla ya está
            // rastreada por el contexto).
            task.Template = null;
            dbContext.WeeklyDayTemplates.Add(task);
        }
    }

    // ---------------------------------------------------------------- Adaptaciones

    public async Task<(
        IReadOnlyList<AdaptationRecommendation> Items,
        int Total
    )> ListAdaptationsAsync(
        Guid? enrollmentId,
        AdaptationStatus? status,
        int page,
        int pageSize,
        CancellationToken ct = default
    )
    {
        var query = dbContext.AdaptationRecommendations.AsNoTracking().AsQueryable();
        if (patientScope is not null) query = await patientScope.FilterAsync(query, x => x.Enrollment!.PatientId, "Program.Profile360View", ct);

        if (enrollmentId.HasValue)
        {
            query = query.Where(a => a.EnrollmentId == enrollmentId.Value);
        }

        if (status.HasValue)
        {
            query = query.Where(a => a.Status == status.Value);
        }

        var total = await query.CountAsync(ct);
        var items = await query
            .Include(a => a.Enrollment)
                .ThenInclude(e => e!.Patient)
            .OrderByDescending(a => a.CreatedAt)
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 100))
            .ToListAsync(ct);

        return (items, total);
    }

    public async Task<AdaptationRecommendation?> GetAdaptationAsync(
        Guid id,
        CancellationToken ct = default
    ) =>
        await dbContext
            .AdaptationRecommendations.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == id, ct);

    /// <summary>
    /// Transiciones de la máquina de estados (SPEC §5.6). Cuando la transición
    /// deja la recomendación en <c>Applied</c> y <paramref name="auditActionOnApply"/>
    /// no es nulo, la fila semántica (p. ej. <c>AdaptationApplied</c>) se escribe
    /// en <c>audit.activity_logs</c> DENTRO de la misma transacción que el cambio
    /// de estado (AC-17): todo-o-nada. NpgsqlRetryingExecutionStrategy no soporta
    /// transacciones manuales fuera de su unidad retriable (mismo patrón que
    /// <c>CompleteTaskAsync</c>).
    /// </summary>
    public async Task<AdaptationRecommendation> DecideAdaptationAsync(
        Guid adaptationId,
        AdaptationDecisionAction action,
        Guid? actorId = null,
        string? auditActionOnApply = null,
        CancellationToken ct = default
    )
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var adaptation =
                    await dbContext.AdaptationRecommendations.FirstOrDefaultAsync(
                        a => a.Id == adaptationId,
                        ct
                    )
                    ?? throw new NotFoundException(
                        $"Recomendación de adaptación {adaptationId} no encontrada."
                    );

                var now = DateTime.UtcNow;
                switch (action)
                {
                    case AdaptationDecisionAction.Approve
                        when adaptation.Status == AdaptationStatus.Pending:
                        adaptation.Status = AdaptationStatus.Approved;
                        adaptation.DecidedBy = actorId;
                        adaptation.DecidedAt = now;
                        break;
                    case AdaptationDecisionAction.Approve:
                        throw new BusinessRuleViolationException(
                            "ADAPTATION_STATE: solo las recomendaciones Pending pueden aprobarse."
                        );
                    case AdaptationDecisionAction.Reject
                        when adaptation.Status == AdaptationStatus.Pending:
                        adaptation.Status = AdaptationStatus.Rejected;
                        adaptation.DecidedBy = actorId;
                        adaptation.DecidedAt = now;
                        break;
                    case AdaptationDecisionAction.Reject:
                        throw new BusinessRuleViolationException(
                            "ADAPTATION_STATE: solo las recomendaciones Pending pueden rechazarse."
                        );
                    case AdaptationDecisionAction.Apply
                        when adaptation.Status == AdaptationStatus.Approved:
                        adaptation.Status = AdaptationStatus.Applied;
                        adaptation.AppliedAt = now;
                        break;
                    case AdaptationDecisionAction.Apply:
                        throw new BusinessRuleViolationException(
                            "ADAPTATION_STATE: solo las recomendaciones Approved pueden aplicarse."
                        );
                    default:
                        throw new BusinessRuleViolationException(
                            "ADAPTATION_STATE: transición no permitida."
                        );
                }

                adaptation.UpdatedAt = now;
                await dbContext.SaveChangesAsync(ct);

                // AC-17: fila semántica en la misma transacción que la transición
                // (ExecuteSqlInterpolatedAsync se enlista en la transacción activa).
                // Si el commit falla, ni la transición ni la fila quedan a medias.
                if (
                    action == AdaptationDecisionAction.Apply
                    && adaptation.Status == AdaptationStatus.Applied
                    && !string.IsNullOrWhiteSpace(auditActionOnApply)
                )
                {
                    await WriteAuditRowAsync(
                        auditActionOnApply,
                        "app",
                        "adaptation_recommendations",
                        adaptation.Id,
                        actorId,
                        ct
                    );
                }

                await transaction.CommitAsync(ct);
                return adaptation;
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    /// <summary>
    /// Marca como <c>Superseded</c> las recomendaciones <c>Pending</c> previas
    /// del mismo <c>(kind, target_entity_id)</c> al crear una nueva (SPEC §5.6:
    /// "una Pending nueva reemplaza a la anterior en la misma transacción").
    /// La fila recién creada se excluye explícitamente para no auto-superarla;
    /// el caller crea la nueva y llama a este método dentro de su transacción
    /// (ExecuteUpdate = una sola escritura atómica). Devuelve cuántas quedaron
    /// superadas. Transición automática del motor: no registra decided_by.
    /// </summary>
    public async Task<int> SupersedePendingAsync(
        Guid enrollmentId,
        AdaptationKind kind,
        Guid targetEntityId,
        Guid newRecommendationId,
        CancellationToken ct = default
    )
    {
        var now = DateTime.UtcNow;
        return await dbContext
            .AdaptationRecommendations.Where(a =>
                a.EnrollmentId == enrollmentId
                && a.Kind == kind
                && a.TargetEntityId == targetEntityId
                && a.Status == AdaptationStatus.Pending
                && a.Id != newRecommendationId
            )
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(a => a.Status, AdaptationStatus.Superseded)
                        .SetProperty(a => a.UpdatedAt, now),
                ct
            );
    }

    /// <summary>
    /// Motor de adaptaciones (SPEC §6.8, T-23): evalúa las reglas deterministas
    /// tras cada completación y persiste las propuestas DENTRO de la misma
    /// transacción de la escritura que las disparó.
    ///
    /// - Propuestas con aprobación clínica (<c>DifficultyChange</c>) → quedan
    ///   <c>Pending</c> para la cola del ERP y superan las <c>Pending</c>
    ///   previas del mismo (kind, target) (SPEC §5.6).
    /// - Refrescos de contenido (<c>RequiresApproval = false</c>) → se
    ///   auto-aplican (<c>Applied</c> + <c>applied_at</c>) y escriben la fila
    ///   semántica <c>AdaptationApplied</c> en <c>audit.activity_logs</c> (AC-17)
    ///   en la misma transacción.
    /// - Dedupe temporal de 7 días por (kind, target, inscripción): una regla ya
    ///   atendida no vuelve a dispararse en cada completación.
    /// </summary>
    private async Task EvaluateAdaptationsAsync(
        Guid enrollmentId,
        DateOnly todayLocalDate,
        int previousBalance,
        CancellationToken ct
    )
    {
        // Ventana de 7 días calendario (incluye hoy): los días sin check-in
        // entran como no perfectos/sin mood; el motor es una función pura.
        var from = todayLocalDate.AddDays(-6);
        var checkins = await dbContext
            .DailyCheckIns.AsNoTracking()
            .Where(c =>
                c.EnrollmentId == enrollmentId
                && c.LocalDate >= from
                && c.LocalDate <= todayLocalDate
            )
            .Select(c => new
            {
                c.LocalDate,
                c.IsPerfectDay,
                c.MoodScore,
            })
            .ToListAsync(ct);

        var window = new List<AdaptationDayWindow>(7);
        for (var date = from; date <= todayLocalDate; date = date.AddDays(1))
        {
            var checkin = checkins.FirstOrDefault(c => c.LocalDate == date);
            window.Add(
                new AdaptationDayWindow(date, checkin?.IsPerfectDay ?? false, checkin?.MoodScore)
            );
        }

        var currentBalance = await CurrentBalanceAsync(enrollmentId, ct);
        var proposals = _programAdaptationEngine.Evaluate(
            new AdaptationEvaluationInput(
                enrollmentId,
                todayLocalDate,
                previousBalance,
                currentBalance,
                window
            )
        );

        if (proposals.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var dedupeWindowStart = now.AddDays(-7);

        foreach (var proposal in proposals)
        {
            // Dedupe: la misma regla ya fue atendida recientemente.
            var alreadyAttended = await dbContext
                .AdaptationRecommendations.AsNoTracking()
                .AnyAsync(
                    a =>
                        a.EnrollmentId == enrollmentId
                        && a.Kind == proposal.Kind
                        && a.TargetEntityId == proposal.TargetEntityId
                        && a.CreatedAt >= dedupeWindowStart
                        && a.Status != AdaptationStatus.Superseded
                        && a.Status != AdaptationStatus.Rejected,
                    ct
                );
            if (alreadyAttended)
            {
                continue;
            }

            var recommendation = new AdaptationRecommendation
            {
                Id = Guid.NewGuid(),
                EnrollmentId = enrollmentId,
                Kind = proposal.Kind,
                TargetEntityType = proposal.TargetEntityType,
                TargetEntityId = proposal.TargetEntityId,
                Payload = proposal.Payload,
                Reason = proposal.Reason,
                Status = proposal.RequiresApproval
                    ? AdaptationStatus.Pending
                    : AdaptationStatus.Applied,
                RequiresApproval = proposal.RequiresApproval,
                RequestedBy = null, // motor de reglas: sin actor (auditoría)
                AppliedAt = proposal.RequiresApproval ? null : now,
                CreatedAt = now,
            };
            dbContext.AdaptationRecommendations.Add(recommendation);

            // Las que requieren aprobación superan las Pending previas del
            // mismo (kind, target) en la misma transacción (SPEC §5.6).
            if (proposal.RequiresApproval)
            {
                await SupersedePendingAsync(
                    enrollmentId,
                    proposal.Kind,
                    proposal.TargetEntityId,
                    recommendation.Id,
                    ct
                );
            }

            await dbContext.SaveChangesAsync(ct);

            // AC-17: fila semántica en la misma transacción que la aplicación.
            if (!proposal.RequiresApproval)
            {
                await WriteAuditRowAsync(
                    "AdaptationApplied",
                    "app",
                    "adaptation_recommendations",
                    recommendation.Id,
                    null,
                    ct
                );
            }
        }
    }

    public async Task WriteAuditRowAsync(
        string action,
        string schemaName,
        string tableName,
        Guid recordId,
        Guid? actorId = null,
        CancellationToken ct = default,
        JsonElement? before = null,
        JsonElement? after = null,
        JsonElement? metadata = null
    )
    {
        // El trigger de auditoría cubre el DML de las tablas del módulo; esta
        // fila es un evento semántico explícito (AC-17) y se inserta por SQL
        // parametrizado (precedente: FOR UPDATE en CompleteTaskAsync). El rol
        // app_user tiene INSERT sobre audit.activity_logs (migración inicial).
        // actor_type: USER cuando hay actor, SYSTEM en transiciones automáticas.
        var actorType = actorId.HasValue ? "USER" : "SYSTEM";
        var oldJson = before?.GetRawText(); var newJson = after?.GetRawText(); var metadataJson = metadata?.GetRawText();
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO audit.activity_logs
                (occurred_at, action, schema_name, table_name, record_id,
                 actor_type, user_id, old_data, new_data, metadata)
            VALUES
                (now(), {action}, {schemaName}, {tableName}, {recordId.ToString()},
                 {actorType}, {actorId}, {oldJson}::jsonb, {newJson}::jsonb, {metadataJson}::jsonb)
            """,
            ct
        );
    }

    // ---------------------------------------------------------------- Helpers

    public async Task<WeekPlanChangesDto> GetWeekPlanChangesAsync(Guid enrollmentId, int weekNumber, int page, int pageSize, CancellationToken ct)
    {
        var weekId = await dbContext.ProgramWeeks.AsNoTracking().Where(w => w.EnrollmentId == enrollmentId && w.WeekNumber == weekNumber)
            .Select(w => w.Id).SingleOrDefaultAsync(ct);
        if (weekId == Guid.Empty) throw new NotFoundException("Semana no encontrada.");
        var recordId = weekId.ToString();
        var query = dbContext.ActivityLogs.AsNoTracking().Where(a => a.SchemaName == "app" && a.TableName == "program_weeks"
            && a.RecordId == recordId && a.Action == AuditAction.Update && a.Metadata.HasValue
            && a.Metadata.Value.GetProperty("event").GetString() == "ProgramWeekTasksChanged");
        var total = await query.CountAsync(ct);
        var offset = ((long)page - 1) * pageSize;
        var items = offset >= total ? [] : await query.OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id)
            .Skip((int)offset).Take(pageSize).Select(a => new WeekPlanChangeDto(a.Id, a.OccurredAt, a.UserId, a.OldData, a.NewData, a.Metadata)).ToArrayAsync(ct);
        return new(items, total, page, pageSize, (int)Math.Ceiling((double)total / pageSize));
    }

    private async Task<CompleteTaskResult> BuildReplayResultAsync(
        Guid enrollmentId,
        TaskCompletion existing,
        CancellationToken ct
    )
    {
        var balance = await CurrentBalanceAsync(enrollmentId, ct);
        var streak = await dbContext
            .StreakStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.EnrollmentId == enrollmentId, ct);
        var checkin = await dbContext
            .DailyCheckIns.AsNoTracking()
            .FirstOrDefaultAsync(
                c => c.EnrollmentId == enrollmentId && c.LocalDate == existing.LocalDate,
                ct
            );

        var dayMax = await DayPointsMaxAsync(enrollmentId, existing.LocalDate, ct);

        return new CompleteTaskResult(
            CompleteTaskOutcome.Replay,
            existing.Id,
            existing.PointsAwarded,
            balance,
            checkin?.IsPerfectDay ?? false,
            checkin?.BonusAwarded ?? 0,
            streak?.CurrentStreak ?? 0,
            streak?.FreezesRemaining ?? 0,
            (checkin?.TotalPoints ?? 0) + (checkin?.BonusAwarded ?? 0),
            dayMax
        );
    }

    private async Task<int> CurrentBalanceAsync(Guid enrollmentId, CancellationToken ct) =>
        await dbContext
            .XpLedgerEntries.AsNoTracking()
            .Where(x => x.EnrollmentId == enrollmentId)
            .OrderByDescending(x => x.BalanceAfter)
            .Select(x => (int?)x.BalanceAfter)
            .FirstOrDefaultAsync(ct)
        ?? 0;

    private async Task<int> DayPointsMaxAsync(
        Guid enrollmentId,
        DateOnly localDate,
        CancellationToken ct
    )
    {
        var week = await dbContext
            .ProgramWeeks.AsNoTracking()
            .FirstOrDefaultAsync(
                w =>
                    w.EnrollmentId == enrollmentId
                    && w.WeekStartDateLocal <= localDate
                    && localDate <= w.WeekEndDateLocal,
                ct
            );
        if (week is null)
        {
            return 0;
        }

        var weekday = ToIsoWeekday(localDate);
        var snapshot = ParseSnapshot(week.TasksSnapshot);
        var timezone = await dbContext.ProgramEnrollments.Where(e => e.Id == enrollmentId)
            .Select(e => e.Timezone).SingleAsync(ct);
        return ComputeDayPointsMax(
            ProgramDayMissionPolicy.ForDay(snapshot, weekday, snapshot.Any(t => t.Weekday == weekday && t.TaskCode == "ejercicio" && t.Rest == true)),
            await ResolveDayBonusBaseAsync(localDate, timezone, ct)
        );
    }

    /// <summary>
    /// Máximo de puntos alcanzable del día: suma de la base del snapshot + la
    /// base del bonus de día perfecto (regla DAY_BONUS, SPEC §6.5/§14; 50 de
    /// fallback si no existe/está inactiva). Única computación compartida por
    /// la primera escritura y el replay (SPEC §7.2).
    ///
    /// Ambos caminos resuelven la regla que estaba vigente al inicio del
    /// mismo día local, incluso si el ERP editó su valor después.
    /// </summary>
    private static int ComputeDayPointsMax(IEnumerable<WeekSnapshotTaskRow> dayTasks, int bonusAmount)
    {
        var tasks = dayTasks.ToArray();
        return tasks.Length == 0 ? 0 : tasks.Sum(t => t.Points) + bonusAmount;
    }

    // ---------------------------------------------------------------- Catálogo de reglas XP (SPEC §14)

    /// <summary>
    /// Resuelve la regla del catálogo vigente para un código (SPEC §14.3): una
    /// regla <c>Active</c> dentro de su ventana <see cref="XpRule.ValidFrom"/>..
    /// <see cref="XpRule.ValidUntil"/> gana sobre el comportamiento por defecto.
    /// El catálogo es global, pero cada edición aplica desde el siguiente
    /// día en la zona horaria de la persona.
    /// </summary>
    private Task<XpRule?> ResolveActiveRuleAsync(string ruleCode, DateOnly date, string timezone, CancellationToken ct)
    {
        // Mantiene las fechas aceptadas por la API legada sin habilitar
        // anticipadamente una edición del ERP al enviar una fecha futura.
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var today = PatientLocalToday(timezone, now);
        // Las ventanas de vigencia del catálogo legado eran globales en UTC.
        // El protocolo nuevo usa la fecha local también para esa ventana.
        return XpRuleTimeline.ResolveAsync(dbContext, ruleCode, date > today ? today : date,
            ResolveTimeZone(timezone), ct, DateOnly.FromDateTime(now));
    }

    private Task<XpRule?> ResolveActiveRuleTodayAsync(string ruleCode, string timezone, CancellationToken ct) =>
        ResolveActiveRuleAsync(ruleCode, PatientLocalToday(timezone, (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime), timezone, ct);

    /// <summary>
    /// Base por defecto del bonus de día perfecto (SPEC §6.5): fallback cuando
    /// la regla <c>DAY_BONUS</c> del catálogo no existe/está inactiva/vencida
    /// y <c>defaultPoints</c> del otorgamiento. Única fuente del literal en
    /// este repositorio; el seeder (<c>ProgramProgressSeeder</c>) siembra el
    /// mismo valor en otra capa y se mantiene en sincronía manualmente.
    /// </summary>
    private const int DefaultDayBonusBase = 50;

    /// <summary>
    /// Base del bonus de día perfecto (regla <c>DAY_BONUS</c>, SPEC §6.5/§14):
    /// <c>base_xp</c> de la regla vigente, o <see cref="DefaultDayBonusBase"/>
    /// cuando la regla no existe/está inactiva/vencida (mismo fallback que
    /// <see cref="ResolveXpAwardAsync"/>).
    /// SIN multiplicadores (de regla ni del paciente): alimenta
    /// <c>TodayPointsMax</c> (el máximo histórico siempre usó la base plana) y
    /// el <c>DailyBonusAmount</c> del snapshot para la tarjeta de bonus móvil.
    /// </summary>
    private async Task<int> ResolveDayBonusBaseAsync(DateOnly date, string timezone, CancellationToken ct)
    {
        var rule = await ResolveActiveRuleAsync(XpRuleCodes.DayBonus, date, timezone, ct);
        return rule?.BaseXp ?? DefaultDayBonusBase;
    }

    /// <summary>
    /// Aplica la precedencia del catálogo de reglas XP a un otorgamiento
    /// (SPEC §14.3): puntos = <c>regla.BaseXp ?? defaultPoints</c> (para las
    /// reglas <c>TASK_*</c> el BaseXp es null → se conservan los puntos del
    /// snapshot/plantilla), total = floor(base × multiplier × multiplicador del
    /// paciente, SPEC §16, C.2), y se verifican los topes anti-fraude
    /// <see cref="XpRule.MaxPerDay"/> / <see cref="XpRule.MaxPerWeek"/>
    /// contando las entradas previas de <c>app.xp_ledger</c> para la misma
    /// inscripción + regla en la ventana (fecha local del paciente → rango UTC,
    /// respetando DST).
    ///
    /// <b>Fallback explícito</b>: si la regla no existe o está inactiva/vencida,
    /// devuelve (<paramref name="defaultPoints"/> × multiplicador del paciente,
    /// null, multiplicador del paciente) — comportamiento actual sin límites y
    /// sin <c>rule_code</c> en el libro mayor (el multiplicador del paciente
    /// aplica a TODOS los otorgamientos, sin excepciones, SPEC §16, C.4). La
    /// llamada ocurre dentro de la transacción de completación (inscripción
    /// bloqueada FOR UPDATE), por lo que los conteos son consistentes bajo
    /// concurrencia; las filas previas a la existencia del catálogo tienen
    /// <c>rule_code</c> null y no cuentan para los topes (prospective only).
    /// </summary>
    private async Task<(int Points, string? RuleCode, decimal MultiplierUsed)> ResolveXpAwardAsync(
        Guid enrollmentId,
        string timezone,
        string ruleCode,
        int defaultPoints,
        DateOnly localDate,
        CancellationToken ct
    )
    {
        // Multiplicador del paciente (SPEC §16, C.1): vigente → aplica a todo
        // otorgamiento; vencido/null → 1.0 con reset lazy (ExecuteUpdate en la
        // misma transacción del otorgamiento).
        var patientMultiplier = await ResolvePatientMultiplierAsync(enrollmentId, ct);

        var rule = await ResolveActiveRuleAsync(ruleCode, localDate, timezone, ct);
        if (rule is null)
        {
            // Fallback (SPEC §14.3): sin regla o regla inactiva/vencida →
            // comportamiento actual (puntos por defecto, sin límites) + el
            // multiplicador del paciente vigente.
            return ((int)Math.Floor(defaultPoints * patientMultiplier), null, patientMultiplier);
        }

        var basePoints = rule.BaseXp ?? defaultPoints;
        var effectiveMultiplier = rule.Multiplier * patientMultiplier;
        var total = (int)Math.Floor(basePoints * effectiveMultiplier);

        if (rule.MaxPerDay.HasValue || rule.MaxPerWeek.HasValue)
        {
            var tz = ResolveTimeZone(timezone);
            var dayStartUtc = LocalDateToUtcStart(localDate, tz);
            var dayEndUtc = LocalDateToUtcStart(localDate.AddDays(1), tz);
            var weekStart = localDate.AddDays(-(ToIsoWeekday(localDate) - 1));
            var weekStartUtc = LocalDateToUtcStart(weekStart, tz);
            var weekEndUtc = LocalDateToUtcStart(weekStart.AddDays(7), tz);

            if (rule.MaxPerDay.HasValue)
            {
                var usedToday = await dbContext
                    .XpLedgerEntries.AsNoTracking()
                    .CountAsync(
                        x =>
                            x.EnrollmentId == enrollmentId
                            && x.RuleCode == rule.Code
                            && x.AwardedAt >= dayStartUtc
                            && x.AwardedAt < dayEndUtc,
                        ct
                    );
                if (usedToday >= rule.MaxPerDay.Value)
                {
                    throw new BusinessRuleViolationException(
                        $"XP_DAILY_LIMIT_REACHED: la regla {rule.Code} permite máximo "
                            + $"{rule.MaxPerDay.Value} otorgamiento(s) por día."
                    );
                }
            }

            if (rule.MaxPerWeek.HasValue)
            {
                var usedThisWeek = await dbContext
                    .XpLedgerEntries.AsNoTracking()
                    .CountAsync(
                        x =>
                            x.EnrollmentId == enrollmentId
                            && x.RuleCode == rule.Code
                            && x.AwardedAt >= weekStartUtc
                            && x.AwardedAt < weekEndUtc,
                        ct
                    );
                if (usedThisWeek >= rule.MaxPerWeek.Value)
                {
                    throw new BusinessRuleViolationException(
                        $"XP_WEEKLY_LIMIT_REACHED: la regla {rule.Code} permite máximo "
                            + $"{rule.MaxPerWeek.Value} otorgamiento(s) por semana."
                    );
                }
            }
        }

        return (total, rule.Code, effectiveMultiplier);
    }

    /// <summary>
    /// Multiplicador de XP activo del paciente (SPEC §16, C.1): si
    /// <c>multiplier_ends_at</c> es null o ya venció (comparado contra el reloj
    /// del servidor), se trata como 1.0 y se resetea lazy (<c>ExecuteUpdate</c>
    /// a <c>multiplier_active = 1.0</c> / <c>multiplier_ends_at = null</c>) en
    /// la misma transacción del otorgamiento. Si está vigente, devuelve el
    /// valor almacenado (2.0). Solo se invoca dentro de transacciones de
    /// otorgamiento (completación con FOR UPDATE, XP clínica, hitos de racha).
    /// </summary>
    private async Task<decimal> ResolvePatientMultiplierAsync(
        Guid enrollmentId,
        CancellationToken ct
    )
    {
        var state = await dbContext
            .StreakStates.AsNoTracking()
            .Where(s => s.EnrollmentId == enrollmentId)
            .Select(s => new { s.MultiplierActive, s.MultiplierEndsAt })
            .FirstOrDefaultAsync(ct);

        if (state is null)
        {
            return 1.0m;
        }

        if (state.MultiplierEndsAt is null || state.MultiplierEndsAt <= DateTime.UtcNow)
        {
            // Reset lazy del multiplicador vencido (SPEC §16, C.1): el estado
            // vuelve a 1.0 sin esperar a que una lectura lo detecte.
            await dbContext
                .StreakStates.Where(s => s.EnrollmentId == enrollmentId)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.MultiplierActive, 1.0m)
                            .SetProperty(x => x.MultiplierEndsAt, (DateTime?)null)
                            .SetProperty(x => x.UpdatedAt, DateTime.UtcNow),
                    ct
                );
            return 1.0m;
        }

        return state.MultiplierActive >= 1.0m ? state.MultiplierActive : 1.0m;
    }

    // ------------------------------------------------------- Hitos de racha + multiplicador (SPEC §16)

    /// <summary>
    /// Tabla de hitos de racha (SPEC §16, B + catálogo extendido del módulo
    /// "cofres"): día hito → razón del libro mayor (= código de regla), regla
    /// del catálogo, XP base (semilla §14.2 + extendido 14/30/75/100) y
    /// duración en horas del multiplicador x2 activado al alcanzarlo (0 = el
    /// hito no activa multiplicador). Día 7 → sin multiplicador; 11 → 24h;
    /// 22 → 48h; 50 → 72h. Los hitos extendidos (14/30/75/100) NUNCA activan
    /// multiplicador.
    /// </summary>
    private static readonly IReadOnlyList<StreakMilestone> StreakMilestones =
    [
        new(7, XpReason.STREAK_7, XpRuleCodes.Streak7, 100, 0),
        new(11, XpReason.STREAK_11, XpRuleCodes.Streak11, 200, 24),
        new(14, XpReason.STREAK_14, XpRuleCodes.Streak14, 300, 0),
        new(22, XpReason.STREAK_22, XpRuleCodes.Streak22, 500, 48),
        new(30, XpReason.STREAK_30, XpRuleCodes.Streak30, 800, 0),
        new(50, XpReason.STREAK_50, XpRuleCodes.Streak50, 1500, 72),
        new(75, XpReason.STREAK_75, XpRuleCodes.Streak75, 2500, 0),
        new(100, XpReason.STREAK_100, XpRuleCodes.Streak100, 5000, 0),
    ];

    /// <summary>Hito de racha cuyo día coincide exactamente con la racha actual (null si no es hito).</summary>
    private static StreakMilestone? FindStreakMilestone(int streakDay) =>
        StreakMilestones.FirstOrDefault(m => m.Day == streakDay);

    /// <summary>
    /// Motor de hitos de racha (SPEC §16, B): cuando la racha creció HOY hasta
    /// un día hito (7/11/22/50) otorga la XP del hito UNA vez por inscripción y
    /// activa el multiplicador x2 en los hitos que lo definen (11/22/50):
    ///
    /// 1. La XP del hito se otorga con la resolución del catálogo
    ///    (<c>rule_code = STREAK_{days}</c>, <c>source_ref_type =
    ///    'streak_milestone'</c>, <c>source_ref_id = streak_states.enrollment_id</c>,
    ///    <c>reason = 'STREAK_{days}'</c>); el dedupe parcial
    ///    <c>(source_ref_type, source_ref_id, reason)</c> del libro mayor la
    ///    hace idempotente (si la racha se rompió y se reconstruyó, no se
    ///    vuelve a otorgar).
    /// 2. Si el hito define multiplicador, se activa ANTES del otorgamiento
    ///    (<c>multiplier_active = 2.0</c>, <c>multiplier_ends_at = now + horas</c>):
    ///    la XP del hito se otorga con el x2 recién activado (SPEC §16, C.4: el
    ///    multiplicador aplica a todo, sin excepciones). Si ya había un
    ///    multiplicador vigente, el nuevo lo SOBRESCRIBE (se extiende desde
    ///    ahora, SPEC §16, B.2).
    /// 3. El mismo chequeo (XP del hito ya otorgada) guarda la activación: un
    ///    hito repetido no re-activa el multiplicador.
    ///
    /// Corre dentro de la transacción de completación (inscripción bloqueada
    /// FOR UPDATE); el <c>ExecuteUpdate</c> del multiplicador y la inserción
    /// del libro mayor son atómicos con el resto del día perfecto.
    /// </summary>
    private async Task AwardStreakMilestoneIfReachedAsync(
        Guid enrollmentId,
        Guid patientId,
        string timezone,
        int currentStreak,
        DateOnly localDate,
        CancellationToken ct
    )
    {
        var milestone = FindStreakMilestone(currentStreak);
        if (milestone is null)
        {
            return;
        }

        // Guardia de idempotencia compartida (SPEC §16, B.3): si la XP del
        // hito ya se otorgó en esta inscripción, tampoco se re-activa el
        // multiplicador.
        var alreadyAwarded = await dbContext
            .XpLedgerEntries.AsNoTracking()
            .AnyAsync(
                x =>
                    x.EnrollmentId == enrollmentId
                    && x.SourceRefType == StreakMilestoneSourceRefType
                    && x.SourceRefId == enrollmentId
                    && x.Reason == milestone.Reason,
                ct
            );
        if (alreadyAwarded)
        {
            return;
        }

        var now = DateTime.UtcNow;

        if (milestone.MultiplierHours > 0)
        {
            await dbContext
                .StreakStates.Where(s => s.EnrollmentId == enrollmentId)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(x => x.MultiplierActive, 2.0m)
                            .SetProperty(
                                x => x.MultiplierEndsAt,
                                now.AddHours(milestone.MultiplierHours)
                            )
                            .SetProperty(x => x.UpdatedAt, now),
                    ct
                );
        }

        var (points, ruleCode, multiplierUsed) = await ResolveXpAwardAsync(
            enrollmentId,
            timezone,
            milestone.RuleCode,
            milestone.BaseXp,
            localDate,
            ct
        );
        var balance = await CurrentBalanceAsync(enrollmentId, ct);

        dbContext.XpLedgerEntries.Add(
            new XpLedgerEntry
            {
                Id = Guid.NewGuid(),
                EnrollmentId = enrollmentId,
                Amount = points,
                Reason = milestone.Reason,
                SourceRefType = StreakMilestoneSourceRefType,
                SourceRefId = enrollmentId,
                RuleCode = ruleCode,
                MultiplierUsed = multiplierUsed,
                BalanceAfter = balance + points,
                AwardedAt = now,
            }
        );

        // Notificación gamificada del hito de racha (SPEC §20, C.1): best-
        // effort (nunca lanza, AC-42). En los hitos con multiplicador (11/22/50)
        // la activación x2 se pliega en el mensaje (SPEC §20, C.2 —
        // "multiplier_expiring" es FUTURO y necesita scheduler, no se implementa).
        if (_gamifiedNotificationService is not null)
        {
            var message =
                milestone.MultiplierHours > 0
                    ? $"🏆 ¡{milestone.Day} días! +{points} XP · ¡x2 por {milestone.MultiplierHours}h!"
                    : $"🏆 ¡{milestone.Day} días! +{points} XP";

            await _gamifiedNotificationService.NotifyAsync(
                patientId,
                "milestone_reached",
                $"🏆 ¡{milestone.Day} días!",
                message,
                "high",
                ct
            );
        }
    }

    private const string StreakMilestoneSourceRefType = "streak_milestone";

    private sealed record StreakMilestone(
        int Day,
        XpReason Reason,
        string RuleCode,
        int BaseXp,
        int MultiplierHours
    );

    // ------------------------------------------------- Racha propia del nutracéutico (SPEC §19, "Paso 7a")

    /// <summary>
    /// Tabla de hitos de la racha propia del nutracéutico (SPEC §19, B): día
    /// hito → razón del libro mayor (= código de regla) y XP base de la semilla
    /// §19.2 (<c>NB_STREAK_7/14/30/60/90</c>, categoría <c>nutriobiotic</c>,
    /// topes 1/día y 1/semana). A diferencia de los hitos de la racha general
    /// (SPEC §16, una vez por inscripción), cada corrida de 7/14/... días
    /// RE-OTORGA su hito al alcanzarlo (AC-39): el dedupe parcial usa la
    /// completación que dispara el hito (única por corrida), no la inscripción.
    /// </summary>
    private static readonly IReadOnlyList<NbMilestone> NbMilestones =
    [
        new(7, XpReason.NB_STREAK_7, XpRuleCodes.NbStreak7, 50),
        new(14, XpReason.NB_STREAK_14, XpRuleCodes.NbStreak14, 100),
        new(30, XpReason.NB_STREAK_30, XpRuleCodes.NbStreak30, 250),
        new(60, XpReason.NB_STREAK_60, XpRuleCodes.NbStreak60, 500),
        new(90, XpReason.NB_STREAK_90, XpRuleCodes.NbStreak90, 1000),
    ];

    /// <summary>Hito de la racha del nutracéutico cuyo día coincide exactamente con la racha actual (null si no es hito).</summary>
    private static NbMilestone? FindNbMilestone(short streakDay) =>
        NbMilestones.FirstOrDefault(m => m.Days == streakDay);

    /// <summary>Próximo hito de la racha del nutracéutico por encima de la racha actual (null si ya llegó a 90).</summary>
    private static NbMilestone? FindNextNbMilestone(int currentStreak) =>
        NbMilestones.FirstOrDefault(m => m.Days > currentStreak);

    /// <summary>
    /// Motor de la racha propia del nutracéutico (SPEC §19, B): actualiza la
    /// racha CONSECUTIVA de la tarea nutraceutico en <c>streak_states</c> y,
    /// si el nuevo conteo cae exactamente en un hito (7/14/30/60/90), otorga la
    /// XP del hito por el camino de resolución del catálogo.
    ///
    /// Reglas (SPEC §19):
    /// 1. Consecutivo al último día con nutraceutico → <c>nb_current_streak + 1</c>;
    ///    cualquier hueco (día perdido) → se reinicia a 1. Los congelamientos
    ///    NO protegen esta racha (AC-38): es independiente de la racha general
    ///    y de su rescate (SPEC §17, C).
    /// 2. Se actualiza SIEMPRE en la primera escritura de la tarea
    ///    (<c>ExecuteUpdate</c>, convención del repositorio); el replay
    ///    idempotente nunca llega acá.
    /// 3. Hito alcanzado → <c>rule_code = NB_STREAK_{days}</c>,
    ///    <c>source_ref_type = 'nb_milestone'</c>, <c>source_ref_id =
    ///    task_completions.id</c> (la completación que disparó el hito) y
    ///    <c>reason = 'NB_STREAK_{days}'</c>. El dedupe parcial del libro mayor
    ///    es idempotente POR CORRIDA: cada nueva corrida re-otorga su hito al
    ///    alcanzarlo (AC-39), porque la completación es única por corrida.
    ///    El multiplicador del paciente (SPEC §16, C) aplica como en todo
    ///    otorgamiento.
    /// 4. Los topes <c>max_per_day = 1</c>/<c>max_per_week = 1</c> de las
    ///    reglas pueden rechazar un re-otorgamiento (nueva corrida dentro de la
    ///    misma semana): el hito se omite sin romper la completación (la racha
    ///    y la tarea quedan intactas).
    /// </summary>
    private async Task UpdateNbStreakAsync(
        Guid enrollmentId,
        Guid patientId,
        string timezone,
        DateOnly today,
        Guid completionId,
        CancellationToken ct
    )
    {
        var state = await dbContext
            .StreakStates.AsNoTracking()
            .Where(s => s.EnrollmentId == enrollmentId)
            .Select(s => new
            {
                s.NbCurrentStreak,
                s.NbLongestStreak,
                s.NbLastCompletedDate,
            })
            .FirstOrDefaultAsync(ct);

        if (state is null)
        {
            // Sin fila de racha (no debería ocurrir: se crea al inscribir).
            return;
        }

        // Consecutivo vs reinicio: la racha del nutracéutico NO distingue
        // días perfectos ni usa congelamientos — solo pregunta si ayer se
        // completó la tarea. Un día perdido rompe la corrida (AC-38).
        var newCount =
            state.NbLastCompletedDate == today.AddDays(-1)
                ? (short)(state.NbCurrentStreak + 1)
                : (short)1;

        var newLongest = Math.Max(state.NbLongestStreak, newCount);

        await dbContext
            .StreakStates.Where(s => s.EnrollmentId == enrollmentId)
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.NbCurrentStreak, newCount)
                        .SetProperty(x => x.NbLongestStreak, newLongest)
                        .SetProperty(x => x.NbLastCompletedDate, today)
                        .SetProperty(x => x.UpdatedAt, DateTime.UtcNow),
                ct
            );

        var milestone = FindNbMilestone(newCount);
        if (milestone is null)
        {
            return;
        }

        // Otorgamiento del hito (SPEC §19, B.3): el camino del catálogo
        // (ResolveXpAwardAsync) aplica la regla NB_STREAK_{days}, el
        // multiplicador del paciente y los topes 1/día y 1/semana. Un tope
        // alcanzado omite el hito (nunca rompe la completación).
        int points;
        string? ruleCode;
        decimal multiplierUsed;
        try
        {
            (points, ruleCode, multiplierUsed) = await ResolveXpAwardAsync(
                enrollmentId,
                timezone,
                milestone.RuleCode,
                milestone.BaseXp,
                today,
                ct
            );
        }
        catch (BusinessRuleViolationException ex) when (IsXpLimitViolation(ex))
        {
            return;
        }

        if (points <= 0)
        {
            return;
        }

        var balance = await CurrentBalanceAsync(enrollmentId, ct);
        dbContext.XpLedgerEntries.Add(
            new XpLedgerEntry
            {
                Id = Guid.NewGuid(),
                EnrollmentId = enrollmentId,
                Amount = points,
                Reason = milestone.Reason,
                SourceRefType = NbMilestoneSourceRefType,
                SourceRefId = completionId,
                RuleCode = ruleCode,
                MultiplierUsed = multiplierUsed,
                BalanceAfter = balance + points,
                AwardedAt = DateTime.UtcNow,
            }
        );

        // Notificación gamificada del hito de la racha del nutracéutico
        // (SPEC §20, C.3): best-effort (nunca lanza, AC-42).
        if (_gamifiedNotificationService is not null)
        {
            await _gamifiedNotificationService.NotifyAsync(
                patientId,
                "nb_milestone",
                "💊 ¡Nutriobiótico!",
                $"💊 ¡{milestone.Days} días tomando tu Nutriobiótico!",
                "high",
                ct
            );
        }
    }

    private const string NbMilestoneSourceRefType = "nb_milestone";

    /// <summary>
    /// Los topes anti-fraude del catálogo (SPEC §14.3) rechazan con 409 un
    /// otorgamiento que excede <c>max_per_day</c>/<c>max_per_week</c>. Para los
    /// hitos del nutracéutico ese rechazo es un "no-otorgar" esperado (nueva
    /// corrida dentro de la misma semana, SPEC §19, B.4), no un error de la
    /// completación.
    /// </summary>
    private static bool IsXpLimitViolation(BusinessRuleViolationException ex) =>
        ex.Message.StartsWith("XP_DAILY_LIMIT_REACHED")
        || ex.Message.StartsWith("XP_WEEKLY_LIMIT_REACHED");

    private sealed record NbMilestone(int Days, XpReason Reason, string RuleCode, int BaseXp);

    // --- T-77: Helpers para el configurador de contenido ---

    public async Task<(string Code, string Name)?> GetPlanNameAsync(
        Guid planId,
        CancellationToken ct = default
    )
    {
        var name = await dbContext
            .NutritionPlans.AsNoTracking()
            .Where(p => p.Id == planId)
            .Select(p => (string?)p.Name)
            .FirstOrDefaultAsync(ct);
        return name is not null ? (name, name) : null;
    }

    public async Task<(string Code, string Name)?> GetRoutineNameAsync(
        Guid routineId,
        CancellationToken ct = default
    )
    {
        var name = await dbContext
            .ExerciseRoutines.AsNoTracking()
            .Where(r => r.Id == routineId)
            .Select(r => (string?)r.Name)
            .FirstOrDefaultAsync(ct);
        return name is not null ? (name, name) : null;
    }

    private async Task<ProgramContentResolution?> ResolveEnrollmentContentAsync(Guid enrollmentId, Guid patientId, DateOnly date, CancellationToken ct)
    {
        // Las rutas de inscripción conservan su identidad aunque exista otro programa solapado.
        if (effectiveResolver is not null)
            return ProgramContentResolver.ToProgramResolution(await effectiveResolver.ResolveAsync(enrollmentId, date, ct));
        return _programContentResolver is null ? null : await _programContentResolver.ResolveAsync(patientId, date, ct);
    }

    private async Task MaterializeEffectiveWeekAsync(Guid enrollmentId, ProgramWeek week, CancellationToken ct)
    {
        if (effectiveStore is null || effectiveResolver is null) return;
        var data = await effectiveStore.LoadAsync([enrollmentId], week.WeekStartDateLocal, week.WeekEndDateLocal, ct);
        var enrollment = data.Enrollments.Single(e => e.Id == enrollmentId);
        var materialized = EffectiveWeekMaterializer.Build(data, enrollment, week, effectiveResolver, ct);
        week.TasksSnapshot = materialized.Snapshot;
        if (materialized.Gaps > 0)
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(contentLogger ?? NullLogger<ProgramRepository>.Instance,
                "Program.ActivationContentGaps EnrollmentId={EnrollmentId} Week={Week} Days={Days}", enrollmentId, week.WeekNumber, materialized.Gaps);
        if (materialized.ReplacedProgramItems > 0)
            Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(contentLogger ?? NullLogger<ProgramRepository>.Instance,
                "Program.ActivationFallback EnrollmentId={EnrollmentId} Week={Week} Items={Items}", enrollmentId, week.WeekNumber, materialized.ReplacedProgramItems);
    }

    private async Task<IReadOnlyList<WeeklyDayTemplate>> LoadTemplateDaysAsync(
        Guid templateId, int weekNumber, CancellationToken ct)
    {
        var days = await dbContext.WeeklyDayTemplates.AsNoTracking()
            .Where(d => d.TemplateId == templateId && (d.WeekNumber == null || d.WeekNumber == weekNumber))
            .ToListAsync(ct);
        // La específica sustituye a la genérica por día/tarea, sin duplicar misiones.
        var totalWeeks = await dbContext.ProgramTemplates.Where(t => t.Id == templateId).Select(t => t.TotalWeeks).SingleAsync(ct);
        return days.Where(d => ProgramTemplateWeekRules.IsAllowedDay(totalWeeks, weekNumber, d.Weekday))
            .GroupBy(d => (d.Weekday, d.TaskCode))
            .Select(g => g.OrderByDescending(d => d.WeekNumber.HasValue).First())
            .OrderBy(d => d.Weekday).ThenBy(d => d.SortOrder).ToList();
    }

    private async Task<JsonElement> BuildSnapshotFromTemplateAsync(
        Guid templateId, int weekNumber, CancellationToken ct) =>
        BuildSnapshot(await LoadTemplateDaysAsync(templateId, weekNumber, ct));

    private async Task<JsonElement> MergeActivationSnapshotAsync(
        Guid templateId, ProgramWeek week, CancellationToken ct)
    {
        var merged = ProgramWeekSnapshotMerge.Merge(ParseSnapshot(await BuildSnapshotFromTemplateAsync(templateId, week.WeekNumber, ct)),
            ParseSnapshot(week.TasksSnapshot));
        return WeekSnapshotJson.Serialize(merged);
    }

    /// <summary>Serialize el snapshot con el shape de la SPEC §3.4 (jsonb).</summary>
    private static JsonElement BuildSnapshot(IEnumerable<WeeklyDayTemplate> days,
        string origin = "program", Guid? actorId = null) =>
        WeekSnapshotJson.Serialize(days.Select(d => new WeekSnapshotTaskRow(
            d.Weekday, d.TaskCode.ToString(), d.Points, d.SortOrder,
            d.RoutineId, d.NutritionPlanId, d.MediaId, origin,
            EditedBy: actorId, EditedAt: origin == "individual" ? DateTimeOffset.UtcNow : null)).ToList());

    private static JsonElement EmptySnapshot() =>
        JsonSerializer.SerializeToElement(Array.Empty<object>());

    private static string NormalizeTaskCode(string? code)
    {
        if (string.Equals(code, "nutribiotico", StringComparison.OrdinalIgnoreCase))
        {
            return "nutraceutico";
        }

        return code ?? string.Empty;
    }

    private static IReadOnlyList<WeekSnapshotTaskRow> ParseSnapshot(JsonElement snapshot) =>
        WeekSnapshotJson.Parse(snapshot).Select(row => row with { TaskCode = NormalizeTaskCode(row.TaskCode) }).ToList();

    private async Task<IReadOnlyList<CalendarDayDto>> BuildCalendarDaysAsync(
        Guid enrollmentId,
        DateOnly from,
        DateOnly to,
        DateOnly today,
        CancellationToken ct
    )
    {
        var checkins = await dbContext
            .DailyCheckIns.AsNoTracking()
            .Where(c => c.EnrollmentId == enrollmentId && c.LocalDate >= from && c.LocalDate <= to)
            .Select(c => new
            {
                c.LocalDate,
                c.IsPerfectDay,
                c.TotalPoints,
                c.BonusAwarded,
            })
            .ToListAsync(ct);

        var completedDates = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(t => t.EnrollmentId == enrollmentId && t.LocalDate >= from && t.LocalDate <= to)
            .Select(t => t.LocalDate)
            .Distinct()
            .ToListAsync(ct);

        var result = new List<CalendarDayDto>();
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            var checkin = checkins.FirstOrDefault(c => c.LocalDate == date);
            var hasCompletions = completedDates.Contains(date);

            string status;
            if (checkin?.IsPerfectDay == true)
            {
                status = "Completed";
            }
            else if (hasCompletions)
            {
                status = "InProgress";
            }
            else if (date < today)
            {
                status = "Missed";
            }
            else
            {
                status = "Pending";
            }

            result.Add(
                new CalendarDayDto(
                    date,
                    ToIsoWeekday(date),
                    checkin?.IsPerfectDay ?? false,
                    (checkin?.TotalPoints ?? 0) + (checkin?.BonusAwarded ?? 0),
                    status
                )
            );
        }

        return result;
    }

    // ---------------------------------------------------------------- Motor de puntajes (SPEC §13)

    public async Task<HealthScoreDto?> GetOrComputeHealthScoreAsync(
        Guid patientId,
        ScoreTrigger trigger,
        bool force = false,
        DateOnly? periodEndLocalDate = null,
        CancellationToken ct = default
    )
    {
        var enrollment = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.PatientId == patientId && e.Status == ProgramEnrollmentStatus.Active)
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => new EnrollmentWindow(e.Id, e.PatientId, e.Timezone))
            .FirstOrDefaultAsync(ct);
        if (enrollment is null)
        {
            return null;
        }

        // Período (SPEC §13.2): los últimos 7 días locales, ampliados hacia
        // atrás hasta la semana del programa si esta extiende más allá.
        var todayLocal = PatientLocalToday(enrollment.Timezone);

        // Recálculo manual clínico (SPEC §13.7.2): el fin del período puede
        // venir en el body. Una fecha futura respecto del hoy local del
        // paciente es 422 INVALID_PERIOD (la autoridad del tiempo local es
        // este repositorio, nunca DateTime.UtcNow del handler).
        if (periodEndLocalDate is { } overrideEnd && overrideEnd > todayLocal)
        {
            throw new UnprocessableEntityException(
                $"INVALID_PERIOD: periodEndLocalDate {overrideEnd:yyyy-MM-dd} es futura "
                    + $"(hoy local de la persona: {todayLocal:yyyy-MM-dd})."
            );
        }

        var periodEnd = periodEndLocalDate ?? todayLocal;
        var rollingStart = periodEnd.AddDays(-6);
        var week = await ResolveLatestWeekAsync(enrollment.EnrollmentId, ct);
        var periodStart =
            week is not null && week.WeekStartDateLocal < rollingStart
                ? week.WeekStartDateLocal
                : rollingStart;

        var existing = await dbContext
            .HealthScores.AsNoTracking()
            .FirstOrDefaultAsync(
                h =>
                    h.PatientId == patientId
                    && h.PeriodStart == periodStart
                    && h.PeriodEnd == periodEnd,
                ct
            );

        // Fila fresca del período (period_end == hoy): cache hit, sin recalcular
        // (SPEC §13.3). force = recálculo manual clínico → siempre recalcula.
        // dimensions_previous requiere la fila del período anterior: se relee
        // con una query indexada extra SOLO si la fila actual conserva un
        // score_previous (si es null, no existe fila previa → null, sin query).
        if (existing is not null && !force)
        {
            var cachedPreviousRow = existing.ScorePrevious is null
                ? null
                : await LoadPreviousScoreRowAsync(patientId, periodStart, ct);
            return ToHealthScoreDto(existing, cachedPreviousRow);
        }

        var input = await BuildHealthScoreInputAsync(enrollment, periodStart, periodEnd, ct);
        var context = new ScoreCalculationContext(patientId, periodStart, periodEnd, trigger);
        var result = _healthScoreCalculator.Calculate(input, context);

        // score_previous: el de la fila existente (historial conservado) o el
        // del período anterior persistido (la fila que NO es la actual). La
        // fila previa se proyecta COMPLETA (total + 5 dimensiones) para
        // alimentar también dimensions_previous — misma query indexada
        // (patient_id, period_end DESC), sin N+1 adicional.
        var previousRow = await LoadPreviousScoreRowAsync(patientId, periodStart, ct);
        var previousScore = existing?.ScorePrevious ?? previousRow?.Score;

        var trend = DeriveTrend(result.Total, previousScore);
        var now = DateTime.UtcNow;

        var strategy = dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            if (existing is not null)
            {
                existing.Score = result.Total;
                existing.ScoreAdherence = result.Adherence;
                existing.ScoreClinical = result.Clinical;
                existing.ScoreNutrition = result.Nutrition;
                existing.ScorePsychology = result.Psychology;
                existing.ScoreExercise = result.Exercise;
                existing.Trend = trend;
                existing.CalculatedAt = now;
                existing.UpdatedAt = now;
                dbContext.HealthScores.Update(existing);
                await dbContext.SaveChangesAsync(ct);
            }
            else
            {
                dbContext.HealthScores.Add(
                    new HealthScore
                    {
                        Id = Guid.NewGuid(),
                        PatientId = patientId,
                        Score = result.Total,
                        ScorePrevious = previousScore,
                        ScoreAdherence = result.Adherence,
                        ScoreClinical = result.Clinical,
                        ScoreNutrition = result.Nutrition,
                        ScorePsychology = result.Psychology,
                        ScoreExercise = result.Exercise,
                        Trend = trend,
                        PeriodStart = periodStart,
                        PeriodEnd = periodEnd,
                        CalculatedAt = now,
                        CreatedAt = now,
                    }
                );
                try
                {
                    await dbContext.SaveChangesAsync(ct);
                }
                catch (DbUpdateException ex) when (IsUniqueViolation(ex))
                {
                    // Carrera: otra petición persistió la fila del período;
                    // la unicidad (patient_id, period_start, period_end) la
                    // protege. Se devuelve el valor recién calculado (correcto).
                }
            }
        });

        return new HealthScoreDto(
            result.Total,
            previousScore,
            trend.ToString(),
            new HealthScoreDimensionsDto(
                result.Adherence,
                result.Clinical,
                result.Nutrition,
                result.Psychology,
                result.Exercise
            ),
            // Integridad del par (previous, dimensions_previous): previous viene del
            // ScorePrevious almacenado (existing) o de la fila releída; las
            // dimensiones solo se exponen cuando la fila releída coincide en
            // Score con el valor que se devuelve como previous (tras backfill/
            // borrado/recálculo de un período anterior pueden divergir).
            previousRow is not null
            && previousRow.Score == previousScore
                ? new HealthScoreDimensionsDto(
                    previousRow.ScoreAdherence,
                    previousRow.ScoreClinical,
                    previousRow.ScoreNutrition,
                    previousRow.ScorePsychology,
                    previousRow.ScoreExercise
                )
                : null
        );
    }

    public async Task<TransformationScoreDto?> GetOrComputeTransformationScoreAsync(
        Guid patientId,
        ScoreTrigger trigger,
        bool force = false,
        CancellationToken ct = default
    )
    {
        var enrollment = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.PatientId == patientId && e.Status == ProgramEnrollmentStatus.Active)
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => new EnrollmentWindow(e.Id, e.PatientId, e.Timezone))
            .FirstOrDefaultAsync(ct);
        if (enrollment is null)
        {
            return null;
        }

        // Semana vigente: la más reciente de la inscripción (la actual si está
        // activa; si ya pasó a Completed, la más reciente Completed, SPEC §13.2).
        var week = await ResolveLatestWeekAsync(enrollment.EnrollmentId, ct);
        if (week is null)
        {
            return null;
        }

        var weekNumber = week.WeekNumber;
        var existing = await dbContext
            .TransformationScores.AsNoTracking()
            .FirstOrDefaultAsync(t => t.PatientId == patientId && t.WeekNumber == weekNumber, ct);

        if (existing is not null && !force)
        {
            return ToTransformationScoreDto(existing);
        }

        var indicators = await LoadTransformationIndicatorsAsync(
            enrollment.PatientId,
            enrollment.Timezone,
            week.WeekStartDateLocal,
            week.WeekEndDateLocal,
            ct
        );
        var context = new ScoreCalculationContext(
            patientId,
            week.WeekStartDateLocal,
            week.WeekEndDateLocal,
            trigger
        );
        var result = _transformationScoreCalculator.Calculate(indicators, context);

        var previousScore =
            existing?.ScorePrevious
            ?? await dbContext
                .TransformationScores.AsNoTracking()
                .Where(t => t.PatientId == patientId && t.WeekNumber < weekNumber)
                .OrderByDescending(t => t.WeekNumber)
                .Select(t => (int?)t.Score)
                .FirstOrDefaultAsync(ct);

        var trend = DeriveTrend(result.Score, previousScore);
        var detail = result.Detail.ToDictionary(d => d.Key, d => ToIndicatorDetailDto(d.Value));
        var now = DateTime.UtcNow;

        var strategy = dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            if (existing is not null)
            {
                existing.Score = result.Score;
                existing.Detail = JsonSerializer.SerializeToElement(detail);
                existing.OverallTrend = trend;
                existing.CalculatedAt = now;
                existing.UpdatedAt = now;
                dbContext.TransformationScores.Update(existing);
                await dbContext.SaveChangesAsync(ct);
            }
            else
            {
                dbContext.TransformationScores.Add(
                    new TransformationScore
                    {
                        Id = Guid.NewGuid(),
                        PatientId = patientId,
                        Score = result.Score,
                        ScorePrevious = previousScore,
                        WeekNumber = weekNumber,
                        Detail = JsonSerializer.SerializeToElement(detail),
                        OverallTrend = trend,
                        CalculatedAt = now,
                        CreatedAt = now,
                    }
                );
                await dbContext.SaveChangesAsync(ct);
            }
        });

        return new TransformationScoreDto(
            result.Score,
            previousScore,
            trend.ToString(),
            weekNumber,
            detail
        );
    }

    public async Task<IReadOnlyList<ClinicalBaselineDto>> ListClinicalBaselinesAsync(
        Guid patientId,
        CancellationToken ct = default
    ) =>
        await dbContext
            .ClinicalBaselines.AsNoTracking()
            .Where(b => b.PatientId == patientId)
            .OrderBy(b => b.Metric!.Code)
            .Select(b => new ClinicalBaselineDto(
                b.Id,
                b.PatientId,
                b.MetricId,
                b.Metric!.Code,
                b.Value,
                b.UnitId,
                b.Unit!.Symbol,
                b.FavorableDirection,
                b.TargetValue,
                b.MeasuredAt,
                b.SetBy,
                b.CreatedAt
            ))
            .ToListAsync(ct);

    public async Task<ClinicalBaselineDto> UpsertClinicalBaselineAsync(
        ClinicalBaselineWrite input,
        IReadOnlyList<string> callerRoles,
        CancellationToken ct = default
    )
    {
        // AC-22: set_by es obligatorio (nunca se infiere ni se auto-asigna).
        if (input.SetBy == Guid.Empty)
        {
            throw new UnprocessableEntityException(
                "SET_BY_REQUIRED: la línea base clínica exige un set_by (usuario clínico de auth.users)."
            );
        }

        // AC-22: el llamador debe tener un rol clínico; un paciente auto-
        // asignándose una línea base → 403 FORBIDDEN (semántica exacta).
        if (!callerRoles.Any(role => ClinicianRoles.Contains(role)))
        {
            throw new ForbiddenException(
                "BASELINE_SET_BY_REQUIRES_CLINICIAN: solo un clínico puede fijar una línea base "
                    + "(Physician, Nutritionist, Psychologist, ClinicalDirector o Admin)."
            );
        }

        var metric =
            await dbContext
                .MeasurementMetrics.AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == input.MetricId, ct)
            ?? throw new NotFoundException($"Métrica {input.MetricId} no encontrada.");

        if (input.Value <= 0m)
        {
            throw new UnprocessableEntityException(
                "BASELINE_VALUE_MUST_BE_POSITIVE: el valor de la línea base debe ser mayor que 0."
            );
        }

        // target_value: positivo y dentro de límites razonables (rango de
        // referencia de la métrica en la misma unidad, con tolerancia ±10%).
        if (input.TargetValue is { } target)
        {
            if (target <= 0m)
            {
                throw new UnprocessableEntityException(
                    "TARGET_VALUE_MUST_BE_POSITIVE: el target clínico debe ser mayor que 0."
                );
            }

            if (target > 1_000_000m)
            {
                throw new UnprocessableEntityException(
                    "TARGET_VALUE_OUT_OF_BOUNDS: el target clínico excede los límites razonables."
                );
            }

            var range = await dbContext
                .MeasurementReferenceRanges.AsNoTracking()
                .Where(r =>
                    r.MetricId == input.MetricId
                    && r.IsActive
                    && r.UnitId == input.UnitId
                    && r.MinValue.HasValue
                    && r.MaxValue.HasValue
                )
                .OrderByDescending(r => r.Priority)
                .FirstOrDefaultAsync(ct);
            if (
                range is not null
                && (target < range.MinValue!.Value * 0.9m || target > range.MaxValue!.Value * 1.1m)
            )
            {
                throw new UnprocessableEntityException(
                    "TARGET_VALUE_OUT_OF_BOUNDS: el target clínico está fuera de los límites razonables de la métrica."
                );
            }
        }

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var existing = await dbContext.ClinicalBaselines.FirstOrDefaultAsync(
                b => b.PatientId == input.PatientId && b.MetricId == input.MetricId,
                ct
            );

            if (existing is not null)
            {
                existing.Value = input.Value;
                existing.UnitId = input.UnitId;
                existing.FavorableDirection = input.FavorableDirection;
                existing.TargetValue = input.TargetValue;
                existing.MeasuredAt = input.MeasuredAt;
                existing.SetBy = input.SetBy;
                existing.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                existing = new ClinicalBaseline
                {
                    Id = Guid.NewGuid(),
                    PatientId = input.PatientId,
                    MetricId = input.MetricId,
                    Value = input.Value,
                    UnitId = input.UnitId,
                    FavorableDirection = input.FavorableDirection,
                    TargetValue = input.TargetValue,
                    MeasuredAt = input.MeasuredAt,
                    SetBy = input.SetBy,
                    CreatedAt = DateTime.UtcNow,
                };
                dbContext.ClinicalBaselines.Add(existing);
            }

            await dbContext.SaveChangesAsync(ct);

            return await dbContext
                .ClinicalBaselines.AsNoTracking()
                .Where(b => b.Id == existing.Id)
                .Select(b => new ClinicalBaselineDto(
                    b.Id,
                    b.PatientId,
                    b.MetricId,
                    b.Metric!.Code,
                    b.Value,
                    b.UnitId,
                    b.Unit!.Symbol,
                    b.FavorableDirection,
                    b.TargetValue,
                    b.MeasuredAt,
                    b.SetBy,
                    b.CreatedAt
                ))
                .FirstAsync(ct);
        });
    }

    public async Task<decimal?> GetLatestMeasurementAsync(
        Guid patientId,
        Guid metricId,
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct = default
    )
    {
        var timezone = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.PatientId == patientId && e.Status == ProgramEnrollmentStatus.Active)
            .Select(e => (string?)e.Timezone)
            .FirstOrDefaultAsync(ct);
        if (timezone is null)
        {
            return null;
        }

        var tz = ResolveTimeZone(timezone);
        var fromUtc = LocalDateToUtcStart(fromDate, tz);
        var toExclusiveUtc = LocalDateToUtcStart(toDate.AddDays(1), tz);

        return await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Where(m =>
                m.PatientId == patientId
                && m.MetricId == metricId
                && m.ObservedAt >= fromUtc
                && m.ObservedAt < toExclusiveUtc
            )
            .OrderByDescending(m => m.ObservedAt)
            .Select(m => (decimal?)m.Value)
            .FirstOrDefaultAsync(ct);
    }

    // ------------------------------------------------------- XP clínica (SPEC §15)

    /// <summary>
    /// Motor de XP clínica (SPEC §15, C). Se invoca SOLO desde
    /// <c>POST /scores/calculate</c> (el GET /scores nunca otorga XP clínica):
    /// tras persistir la fila de <c>health_scores</c> del período, evalúa cada
    /// línea base con medición en la misma ventana que el Índice de
    /// Transformación y clasifica por dirección favorable + |Δ%|:
    ///
    /// - favorable y |Δ%| ≥ umbral (default 5%) → revisión <c>pending</c> en
    ///   <c>app.clinical_xp_reviews</c> (NO otorga XP aún; la decide un clínico).
    /// - favorable y 1% ≤ |Δ%| &lt; umbral → auto-otorga <c>CLINICAL_IMPROVE</c>.
    /// - |Δ%| &lt; 1% → auto-otorga <c>CLINICAL_STABLE</c>.
    /// - desfavorable → NO otorga nada (0 XP; nunca penaliza, SPEC §15, AC-27).
    /// - todas las métricas con medición favorables → auto-otorga
    ///   <c>CLINICAL_WEEKLY_ALL_UP</c> una vez por período.
    ///
    /// Idempotencia (SPEC §15, C.3): el dedupe parcial
    /// <c>uq_xp_ledger_source_dedupe (source_ref_type, source_ref_id, reason)</c>
    /// con <c>source_ref_type = 'clinical_period'</c> y <c>source_ref_id =
    /// health_scores.id</c> limita a un otorgamiento por regla y período; ante
    /// violación de unicidad (carrera) se omite (nunca doble XP).
    /// </summary>
    public async Task<ClinicalXpEvaluationResult> EvaluateClinicalXpAwardsAsync(
        Guid patientId,
        DateOnly? periodEndLocalDate = null,
        CancellationToken ct = default
    )
    {
        var enrollment = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.PatientId == patientId && e.Status == ProgramEnrollmentStatus.Active)
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => new EnrollmentWindow(e.Id, e.PatientId, e.Timezone))
            .FirstOrDefaultAsync(ct);
        if (enrollment is null)
        {
            return ClinicalXpEvaluationResult.Empty;
        }

        // Mismo período que el Índice de Salud (SPEC §13.2): la fila de
        // health_scores ya fue persistida por GetOrComputeHealthScoreAsync
        // (force) justo antes de esta llamada.
        var todayLocal = PatientLocalToday(enrollment.Timezone);
        if (periodEndLocalDate is { } overrideEnd && overrideEnd > todayLocal)
        {
            throw new UnprocessableEntityException(
                $"INVALID_PERIOD: periodEndLocalDate {overrideEnd:yyyy-MM-dd} es futura "
                    + $"(hoy local de la persona: {todayLocal:yyyy-MM-dd})."
            );
        }

        var periodEnd = periodEndLocalDate ?? todayLocal;
        var rollingStart = periodEnd.AddDays(-6);
        var week = await ResolveLatestWeekAsync(enrollment.EnrollmentId, ct);
        var periodStart =
            week is not null && week.WeekStartDateLocal < rollingStart
                ? week.WeekStartDateLocal
                : rollingStart;

        var healthScore = await dbContext
            .HealthScores.AsNoTracking()
            .FirstOrDefaultAsync(
                h =>
                    h.PatientId == patientId
                    && h.PeriodStart == periodStart
                    && h.PeriodEnd == periodEnd,
                ct
            );
        if (healthScore is null)
        {
            return ClinicalXpEvaluationResult.Empty;
        }

        // Pares (línea base, medición más reciente del período) con el id y
        // nombre de la métrica (misma data que el calculador de Transformación).
        var indicators = await LoadClinicalPeriodIndicatorsAsync(
            enrollment.PatientId,
            enrollment.Timezone,
            periodStart,
            periodEnd,
            ct
        );
        if (indicators.Count == 0)
        {
            return ClinicalXpEvaluationResult.Empty;
        }

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var reviewsCreated = 0;
                var awardedRules = new List<string>();
                var totalXp = 0;
                var anyMeasuredMetric = false;
                var allFavorable = true;

                foreach (var indicator in indicators)
                {
                    var delta = indicator.Current - indicator.Baseline;
                    // baseline > 0 siempre (validación de la línea base: value > 0).
                    var deltaPct =
                        indicator.Baseline == 0m ? 0m : delta / indicator.Baseline * 100m;
                    var magnitude = Math.Abs(deltaPct);
                    var favorable = deltaPct * (int)indicator.FavorableDirection > 0m;

                    // Desfavorable → 0 XP (nunca penaliza, AC-27) y rompe el
                    // "all up" del período.
                    if (!favorable || magnitude < 1m)
                    {
                        allFavorable = false;
                    }

                    if (!favorable)
                    {
                        continue;
                    }

                    anyMeasuredMetric = true;

                    if (magnitude >= _clinicalSignificantThresholdPct)
                    {
                        // Mejoría significativa: revisión pending (una por
                        // período × métrica, único (patient, health_score,
                        // metric)); NO se otorga XP hasta la decisión clínica.
                        var exists = await dbContext
                            .ClinicalXpReviews.AsNoTracking()
                            .AnyAsync(
                                r =>
                                    r.PatientId == patientId
                                    && r.HealthScoreId == healthScore.Id
                                    && r.MetricId == indicator.MetricId,
                                ct
                            );
                        if (!exists)
                        {
                            dbContext.ClinicalXpReviews.Add(
                                new ClinicalXpReview
                                {
                                    Id = Guid.NewGuid(),
                                    PatientId = patientId,
                                    HealthScoreId = healthScore.Id,
                                    MetricId = indicator.MetricId,
                                    RuleCode = XpRuleCodes.ClinicalSignificant,
                                    DeltaPct = Math.Round(
                                        deltaPct,
                                        3,
                                        MidpointRounding.AwayFromZero
                                    ),
                                    Status = ClinicalXpReviewStatus.pending,
                                    CreatedAt = DateTime.UtcNow,
                                }
                            );
                            reviewsCreated++;
                        }
                    }
                    else if (magnitude >= 1m)
                    {
                        // Mejoría favorable moderada: auto-otorga CLINICAL_IMPROVE.
                        var awarded = await AwardPeriodXpAsync(
                            enrollment.EnrollmentId,
                            enrollment.Timezone,
                            healthScore.Id,
                            XpRuleCodes.ClinicalImprove,
                            XpReason.CLINICAL_IMPROVE,
                            50,
                            null,
                            ct
                        );
                        if (awarded > 0)
                        {
                            totalXp += awarded;
                            awardedRules.Add(XpRuleCodes.ClinicalImprove);
                        }
                    }
                    else
                    {
                        // Estable (< 1%): auto-otorga CLINICAL_STABLE.
                        var awarded = await AwardPeriodXpAsync(
                            enrollment.EnrollmentId,
                            enrollment.Timezone,
                            healthScore.Id,
                            XpRuleCodes.ClinicalStable,
                            XpReason.CLINICAL_STABLE,
                            20,
                            null,
                            ct
                        );
                        if (awarded > 0)
                        {
                            totalXp += awarded;
                            awardedRules.Add(XpRuleCodes.ClinicalStable);
                        }
                    }
                }

                // Semana clínica "todo en verde": TODAS las métricas con
                // medición en el período son favorables (mejoraron). Una sola
                // vez por período (dedupe del libro mayor).
                if (anyMeasuredMetric && allFavorable)
                {
                    var awarded = await AwardPeriodXpAsync(
                        enrollment.EnrollmentId,
                        enrollment.Timezone,
                        healthScore.Id,
                        XpRuleCodes.ClinicalWeeklyAllUp,
                        XpReason.CLINICAL_WEEKLY_ALL_UP,
                        150,
                        null,
                        ct
                    );
                    if (awarded > 0)
                    {
                        totalXp += awarded;
                        awardedRules.Add(XpRuleCodes.ClinicalWeeklyAllUp);
                    }
                }

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                return new ClinicalXpEvaluationResult(
                    reviewsCreated,
                    totalXp,
                    awardedRules.Distinct().ToList()
                );
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Carrera (otra petición ya evaluó el período): el dedupe
                // parcial del libro mayor y el único de revisión protegen;
                // se omite sin doble otorgamiento (SPEC §15, C.3).
                await transaction.RollbackAsync(ct);
                return ClinicalXpEvaluationResult.Empty;
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    public async Task<(
        IReadOnlyList<ClinicalReviewDto> Items,
        int Total
    )> ListPendingClinicalReviewsAsync(int page, int pageSize, CancellationToken ct = default)
    {
        var query = dbContext
            .ClinicalXpReviews.AsNoTracking()
            .Where(r => r.Status == ClinicalXpReviewStatus.pending);
        if (patientScope is not null) query = await patientScope.FilterAsync(query, x => x.PatientId, "Program.View", ct);

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderBy(r => r.CreatedAt)
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 100))
            .Select(r => new ClinicalReviewDto(
                r.Id,
                r.PatientId,
                r.MetricId,
                r.Metric!.Code,
                r.Metric!.Name,
                r.DeltaPct,
                r.RuleCode,
                r.Status,
                r.HealthScore!.PeriodStart,
                r.HealthScore!.PeriodEnd,
                r.CreatedAt,
                r.DecidedBy,
                r.DecidedAt
            ))
            .ToListAsync(ct);

        // B3: Batch-resolve patient names
        var patientIds = items.Select(r => r.PatientId).Distinct().ToList();
        var patientNames = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => patientIds.Contains(p.Id))
            .Select(p => new { p.Id, Name = (p.FirstName + " " + p.LastName).Trim() })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        var result = items
            .Select(r =>
                r with
                {
                    PatientName = patientNames.TryGetValue(r.PatientId, out var name) ? name : null,
                }
            )
            .ToList();

        return (result, total);
    }

    /// <summary>
    /// Decisión de una revisión clínica de XP (SPEC §15, D). Guardia clínica
    /// AC-22 (misma que <see cref="UpsertClinicalBaselineAsync"/>): el actor
    /// debe existir y tener un rol clínico; un paciente decidiendo su propia XP
    /// significativa → <see cref="ForbiddenException"/> (403). Aprobada → se
    /// otorga <c>CLINICAL_SIGNIFICANT</c> con <c>validated_by</c>/<c>validated_at</c>
    /// (cuenta en los totales desde la aprobación); rechazada → sin XP. Ya
    /// decidida → 409 <c>REVIEW_ALREADY_DECIDED</c>.
    /// </summary>
    public async Task<ClinicalReviewDto> DecideClinicalXpReviewAsync(
        Guid reviewId,
        bool approve,
        Guid? actorId,
        IReadOnlyList<string> callerRoles,
        CancellationToken ct = default
    )
    {
        // Guardia AC-22: rol clínico obligatorio (nunca un paciente).
        if (actorId is null || !callerRoles.Any(role => ClinicianRoles.Contains(role)))
        {
            throw new ForbiddenException(
                "CLINICAL_REVIEW_REQUIRES_CLINICIAN: solo un clínico puede decidir una "
                    + "revisión de XP (Physician, Nutritionist, Psychologist, ClinicalDirector o Admin)."
            );
        }

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var review =
                    await dbContext.ClinicalXpReviews.FirstOrDefaultAsync(r => r.Id == reviewId, ct)
                    ?? throw new NotFoundException(
                        $"Revisión clínica de XP {reviewId} no encontrada."
                    );

                if (review.Status != ClinicalXpReviewStatus.pending)
                {
                    throw new BusinessRuleViolationException(
                        "REVIEW_ALREADY_DECIDED: la revisión clínica de XP ya fue decidida."
                    );
                }

                var now = DateTime.UtcNow;
                review.DecidedBy = actorId;
                review.DecidedAt = now;
                review.UpdatedAt = now;

                if (approve)
                {
                    review.Status = ClinicalXpReviewStatus.approved;

                    // Inscripción activa del paciente (destino del otorgamiento).
                    // Si ya no existe inscripción activa (p. ej. retirada tras
                    // crear la revisión), la revisión se aprueba igual pero sin
                    // XP: no hay libro mayor al que acreditar.
                    var enrollment = await dbContext
                        .ProgramEnrollments.AsNoTracking()
                        .Where(e =>
                            e.PatientId == review.PatientId
                            && e.Status == ProgramEnrollmentStatus.Active
                        )
                        .OrderByDescending(e => e.CreatedAt)
                        .Select(e => new EnrollmentWindow(e.Id, e.PatientId, e.Timezone))
                        .FirstOrDefaultAsync(ct);

                    if (enrollment is not null)
                    {
                        // Otorgamiento validado: validated_by/validated_at =
                        // decisión del clínico (SPEC §15, E: cuenta en totales).
                        await AwardPeriodXpAsync(
                            enrollment.EnrollmentId,
                            enrollment.Timezone,
                            review.HealthScoreId,
                            XpRuleCodes.ClinicalSignificant,
                            XpReason.CLINICAL_SIGNIFICANT,
                            100,
                            actorId,
                            ct
                        );
                    }
                }
                else
                {
                    review.Status = ClinicalXpReviewStatus.rejected;
                }

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                var dto = await dbContext
                    .ClinicalXpReviews.AsNoTracking()
                    .Where(r => r.Id == review.Id)
                    .Select(r => new ClinicalReviewDto(
                        r.Id,
                        r.PatientId,
                        r.MetricId,
                        r.Metric!.Code,
                        r.Metric!.Name,
                        r.DeltaPct,
                        r.RuleCode,
                        r.Status,
                        r.HealthScore!.PeriodStart,
                        r.HealthScore!.PeriodEnd,
                        r.CreatedAt,
                        r.DecidedBy,
                        r.DecidedAt
                    ))
                    .FirstAsync(ct);

                // B3: Resolve patient name
                var patientName = await dbContext
                    .PatientProfiles.AsNoTracking()
                    .Where(p => p.Id == dto.PatientId)
                    .Select(p => (p.FirstName + " " + p.LastName).Trim())
                    .FirstOrDefaultAsync(ct);

                return dto with
                {
                    PatientName = patientName,
                };
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    // ------------------------------------------------------- Nutrición granular (SPEC §18)

    /// <summary>
    /// Fuente de referencia del libro mayor para la XP granular por log de
    /// comida/hidratación (SPEC §18, B): <c>source_ref_type = 'habit_log'</c> y
    /// <c>source_ref_id = habit_check.id</c> — un otorgamiento por log (dedupe
    /// parcial <c>(source_ref_type, source_ref_id, reason)</c>).
    /// </summary>
    private const string HabitLogSourceRefType = "habit_log";

    /// <summary>
    /// Fuente de referencia del libro mayor para los otorgamientos semanales de
    /// nutrición (SPEC §18, C): <c>source_ref_type = 'nutrition_period'</c> y
    /// <c>source_ref_id = health_scores.id</c> — un otorgamiento por regla y
    /// período clínico, misma idempotencia que la XP clínica.
    /// </summary>
    private const string NutritionPeriodSourceRefType = "nutrition_period";

    /// <summary>Puntos base por defecto del log granular de comida (SPEC §18, A).</summary>
    private const int NutritionMealDefaultPoints = 10;

    /// <summary>Puntos base por defecto del log granular de hidratación (SPEC §18, A).</summary>
    private const int NutritionHydrationDefaultPoints = 5;

    /// <summary>Puntos base por defecto de la adherencia semanal ≥ 85% (SPEC §18, A).</summary>
    private const int NutritionWeek85BaseXp = 75;

    /// <summary>Puntos base por defecto de la recuperación nutricional (+20pp, SPEC §18, A).</summary>
    private const int NutritionRecoveryBaseXp = 50;

    /// <summary>Umbral de adherencia semanal para <c>NUTRITION_WEEK_85</c> (85%).</summary>
    private const int NutritionWeekThresholdPct = 85;

    /// <summary>Mejora mínima de adherencia vs el período anterior para <c>NUTRITION_RECOVERY</c> (+20 puntos).</summary>
    private const int NutritionRecoveryMinImprovementPct = 20;

    /// <summary>
    /// Registra una comida/hidratación del paciente (SPEC §18, B): dentro de
    /// una transacción con la inscripción activa bloqueada <c>FOR UPDATE</c>
    /// (serializa los otorgamientos de XP), crea el <c>app.habit_checks</c> de
    /// <c>(paciente, plantilla de hábito, fecha local)</c> y otorga la XP
    /// granular por el camino de resolución del catálogo (SPEC §14.3 + §16:
    /// multiplicador del paciente y topes <c>max_per_day</c>/<c>max_per_week</c>
    /// — 4/día para comidas, 1/día para hidratación, sembrados en §18, A).
    ///
    /// El <c>localDate</c> opcional se resuelve contra el hoy local del paciente
    /// (una fecha futura → 422 <c>INVALID_DATE</c>, misma autoridad de tiempo
    /// que el resto del módulo). Un log duplicado de una COMIDA (des/alm/mer/
    /// cen) → 409 <c>HABIT_ALREADY_LOGGED</c> (semántica
    /// de "ya registrado" del módulo, precedente <c>REVIEW_ALREADY_DECIDED</c>);
    /// el AGUA es acumulable: la repetición del mismo día responde 200 con
    /// XP 0 y actualiza el total acumulado <c>waterMl</c> de la fila de intake
    /// anclada al habit_check existente (solo sube — monotónico; payload
    /// menor/igual o sin <c>waterMl</c> → no-op idempotente; fila faltante,
    /// anomalía pre-SPEC, → se crea sin XP). La XP de hidratación
    /// (<c>NUTRITION_HYDRATION</c>) se otorga exactamente 1/día, en el primer
    /// log; la XP nunca se duplica — el único de <c>habit_checks</c> y el dedupe
    /// parcial <c>('habit_log', habit_check.id, reason)</c> del libro mayor son
    /// el backstop de carrera. La tarea <c>nut</c> del programa NO se
    /// auto-completa aquí: el log granular es aditivo y su flujo queda intacto
    /// en <c>CompleteTaskAsync</c>.
    /// </summary>
    public Task<NutritionLogResultDto> LogNutritionAsync(Guid patientId, MealCode mealCode, DateOnly? localDate = null,
        NutritionIntakePayload? intake = null, Guid? actorId = null, CancellationToken ct = default)
        => LogNutritionCoreAsync(patientId, mealCode, localDate, intake, actorId, null, ct);

    public Task<NutritionLogResultDto> LogNutritionAsync(Guid patientId, MealCode mealCode, DateOnly? localDate,
        NutritionIntakePayload? intake, Guid? actorId, string clientRequestId, CancellationToken ct)
        => LogNutritionCoreAsync(patientId, mealCode, localDate, intake, actorId, clientRequestId, ct);

    private async Task<NutritionLogResultDto> LogNutritionCoreAsync(Guid patientId, MealCode mealCode, DateOnly? localDate,
        NutritionIntakePayload? intake, Guid? actorId, string? clientRequestId, CancellationToken ct,
        Guid? expectedEnrollmentId = null)
    {
        ct.ThrowIfCancellationRequested();
        if (clientRequestId is not null && (string.IsNullOrWhiteSpace(clientRequestId) || clientRequestId.Length > 128))
            throw new UnprocessableEntityException("CLIENT_REQUEST_ID_INVALID: clave de reintento inválida.");
        var fingerprint = clientRequestId is null ? null : NutritionIntakeRequestFingerprint.Create(mealCode, localDate, intake);
        var ownsTransaction = expectedEnrollmentId is null;
        if (!ownsTransaction && dbContext.Database.CurrentTransaction is null)
            throw new InvalidOperationException("El registro de Vita requiere la transacción de la persona.");
        return ownsTransaction
            ? await dbContext.Database.CreateExecutionStrategy().ExecuteAsync(_ => PersistAsync(), ct)
            : await PersistAsync();

        async Task<NutritionLogResultDto> PersistAsync()
        {
            await using var transaction = ownsTransaction ? await dbContext.Database.BeginTransactionAsync(ct) : null;
            var trackedBefore = dbContext.ChangeTracker.Entries().Select(e => e.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
            var rowsBefore = dbContext.ChangeTracker.Entries<NutritionIntakeLog>().Where(e => e.Entity.PatientId == patientId)
                .ToDictionary(e => e.Entity, e => e.CurrentValues.Clone());
            void RestoreTracking()
            {
                foreach (var row in rowsBefore)
                {
                    var entry = dbContext.Entry(row.Key); entry.CurrentValues.SetValues(row.Value); entry.State = EntityState.Unchanged;
                }
                foreach (var entry in dbContext.ChangeTracker.Entries().Where(e => !trackedBefore.Contains(e.Entity)).ToArray())
                    entry.State = EntityState.Detached;
            }

            try
            {
                await dbContext.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM app.patient_profiles WHERE id={patientId} FOR UPDATE", ct);
                await EnsureIntakeAnalysisOwnedAsync(patientId, actorId, intake?.FoodAnalysisId, ct);
                if (clientRequestId is not null)
                {
                    var request = await dbContext.NutritionIntakeRequests.AsNoTracking()
                        .SingleOrDefaultAsync(l => l.PatientId == patientId && l.ClientRequestId == clientRequestId, ct);
                    if (request is not null)
                    {
                        if (request.RequestHash != fingerprint)
                            throw new BusinessRuleViolationException("CLIENT_REQUEST_ID_REUSED: clave usada con otra comida, fecha o contenido.");
                        var previous = await dbContext.NutritionIntakeLogs.AsNoTracking().SingleAsync(l => l.HabitCheckId == request.HabitCheckId, ct);
                        var originalEnrollment = await dbContext.XpLedgerEntries.AsNoTracking()
                            .Where(x => x.SourceRefType == HabitLogSourceRefType && x.SourceRefId == previous.HabitCheckId)
                            .Select(x => (Guid?)x.EnrollmentId).FirstOrDefaultAsync(ct);
                        var priorBalance = originalEnrollment is { } enrollmentKey ? await CurrentBalanceAsync(enrollmentKey, ct) : 0;
                        if (transaction is not null) await transaction.CommitAsync(ct);
                        return new(previous.HabitCheckId, previous.MealCode.ToString(), previous.LocalDate, true, 0, priorBalance);
                    }
                }

                // Inscripción activa del paciente, bloqueada FOR UPDATE (misma
                // técnica que CompleteTaskCoreAsync: Npgsql 10 no expone
                // .ForUpdate(); el lock se toma por SQL directo).
                var enrollment =
                    await dbContext
                        .ProgramEnrollments.FromSqlInterpolated(
                            $"SELECT * FROM app.program_enrollments WHERE patient_id = {patientId} AND status = 'Active' ORDER BY created_at DESC LIMIT 1 FOR UPDATE"
                        )
                        .FirstOrDefaultAsync(ct);
                if (expectedEnrollmentId is { } expected && enrollment?.Id != expected)
                    throw new BusinessRuleViolationException("VITA_CAPTURE_ENROLLMENT_CHANGED");
                if (enrollment is null)
                    throw new NotFoundException(
                        $"NO_ACTIVE_ENROLLMENT: no existe una inscripción activa para la persona {patientId}."
                    );

                // Plantilla de hábito del código de comida (des/alm/mer/cen/agua).
                var template =
                    await dbContext
                        .HabitTemplates.AsNoTracking()
                        .FirstOrDefaultAsync(t => t.Code == mealCode.ToString(), ct)
                    ?? throw new UnprocessableEntityException(
                        $"MEAL_CODE_UNKNOWN: la plantilla de hábito {mealCode} no está sembrada."
                    );

                // Fecha local del paciente; una fecha futura es 422 INVALID_DATE
                // (el repositorio es la autoridad del tiempo local, nunca
                // DateTime.UtcNow del handler).
                var todayLocal = PatientLocalToday(enrollment.Timezone);
                var logDate = localDate ?? todayLocal;
                if (logDate > todayLocal)
                {
                    throw new UnprocessableEntityException(
                        $"INVALID_DATE: la fecha {logDate:yyyy-MM-dd} es futura "
                            + $"(hoy local de la persona: {todayLocal:yyyy-MM-dd})."
                    );
                }

                // Upsert idempotente (único por (paciente, plantilla, fecha)):
                // si la comida/hidratación de esa fecha ya está registrada, la
                // semántica depende del código: las COMIDAS son first-write-wins
                // → 409 HABIT_ALREADY_LOGGED; el AGUA es acumulable durante el
                // día (decisión de producto: tarjeta de 8 vasos del móvil) —
                // rama abajo.
                var existing = await dbContext
                    .HabitChecks.AsNoTracking()
                    .FirstOrDefaultAsync(
                        h =>
                            h.PatientId == patientId
                            && h.HabitTemplateId == template.Id
                            && h.LocalDate == logDate,
                        ct
                    );
                if (existing is not null)
                {
                    if (mealCode != MealCode.agua)
                    {
                        throw new BusinessRuleViolationException(
                            "HABIT_ALREADY_LOGGED: la comida/hidratación de esa fecha ya fue registrada."
                        );
                    }

                    // === Hidratación acumulable (agua) ===
                    // El paciente registra vasos PROGRESIVOS durante el día:
                    // cada tap envía el total ACUMULADO (vaso n → waterMl =
                    // n × 250, source manual). La repetición del mismo día NO
                    // es un duplicado: actualiza el total acumulado de la fila
                    // de intake anclada a este habit_check y responde 200 con
                    // XP 0 — NUTRITION_HYDRATION se otorga exactamente 1/día,
                    // en el primer log (sin segundo HabitCheck, sin entrada XP).
                    var intakeRow = await dbContext.NutritionIntakeLogs.FirstOrDefaultAsync(
                        l => l.HabitCheckId == existing.Id,
                        ct
                    );

                    if (intakeRow is null)
                    {
                        // Anomalía de datos pre-SPEC (habit_check sin fila de
                        // intake): créala anclada al habit_check existente con
                        // los campos del payload, SIN XP.
                        dbContext.NutritionIntakeLogs.Add(
                            new NutritionIntakeLog
                            {
                                Id = Guid.NewGuid(),
                                PatientId = patientId,
                                HabitCheckId = existing.Id,
                                LocalDate = logDate,
                                MealCode = mealCode,
                                Calories = intake?.Calories,
                                ProteinG = intake?.ProteinG,
                                CarbsG = intake?.CarbsG,
                                FatG = intake?.FatG,
                                FiberG = intake?.FiberG,
                                WaterMl = intake?.WaterMl,
                                Source = string.IsNullOrWhiteSpace(intake?.Source)
                                    ? "manual"
                                    : intake!.Source,
                                Items = intake?.Items,
                                FoodAnalysisId = intake?.FoodAnalysisId,
                            }
                        );
                    }
                    else
                    {
                        // Total acumulado MONOTÓNICO (solo sube): si el payload
                        // trae waterMl MAYOR que el actual — o la fila aún no
                        // tiene total (primer log sin intake) — se actualiza el
                        // total y el source si el payload trae uno no vacío;
                        // menor/igual o sin waterMl → no-op idempotente (el
                        // replay del mismo tap no cambia nada).
                        if (
                            intake?.WaterMl is { } waterMl
                            && (intakeRow.WaterMl is null || waterMl > intakeRow.WaterMl.Value)
                        )
                        {
                            intakeRow.WaterMl = waterMl;
                            if (!string.IsNullOrWhiteSpace(intake?.Source))
                            {
                                intakeRow.Source = intake!.Source;
                            }
                        }
                    }

                    var waterRepeatBalance = await CurrentBalanceAsync(enrollment.Id, ct);
                    await dbContext.SaveChangesAsync(ct);
                    await SaveIntakeRequestAsync(patientId, clientRequestId, fingerprint, existing.Id, ct);
                    if (transaction is not null) await transaction.CommitAsync(ct);

                    return new NutritionLogResultDto(
                        existing.Id,
                        template.Code,
                        logDate,
                        existing.IsDone,
                        0,
                        waterRepeatBalance
                    );
                }

                var check = new HabitCheck
                {
                    Id = Guid.NewGuid(),
                    PatientId = patientId,
                    HabitTemplateId = template.Id,
                    LocalDate = logDate,
                    IsDone = true,
                };
                dbContext.HabitChecks.Add(check);

                // === Intake enriquecido (SPEC nutrition-intake-adherence) ===
                // La fila de intake se persiste SIEMPRE, anclada 1:1 al
                // habit_check de la misma transacción — SPEC "Bare meal
                // marker": un log sin intake persiste la fila con campos null
                // (el gate de S3 y el snapshot leen app.nutrition_intake_logs,
                // no habit_checks; un log sin macros NO puede ser invisible al
                // gate). La dedup pre-insert ya garantizó first-write-wins para
                // las COMIDAS (409 HABIT_ALREADY_LOGGED; el repeat de agua se
                // manejó arriba, actualizando el total acumulado): aquí solo se
                // agrega la fila del PRIMER log del día; la XP granular queda
                // intacta (sin revocación, decisión 24).
                Guid? resolvedPlanId = null;
                short? resolvedPlanDayNumber = null;

                // (c) Resolución server-side del plan-day activo (D5): misma
                // resolución que el snapshot; sin resolver o sin resolver
                // DI → referencias null y no se eleva error (el cliente
                // nunca envía contexto de plan). Se resuelve para TODA fila
                // (bare marker incluido): la ref del plan-day va en cada row.
                if (_programContentResolver is not null)
                {
                    var resolution = await _programContentResolver.ResolveAsync(
                        patientId,
                        logDate,
                        ct
                    );
                    resolvedPlanId = resolution?.NutritionPlanId;
                    resolvedPlanDayNumber = resolution?.NutritionPlanDayNumber is { } dayNumber
                        ? (short)dayNumber
                        : null;
                }

                dbContext.NutritionIntakeLogs.Add(
                    new NutritionIntakeLog
                    {
                        Id = Guid.NewGuid(),
                        PatientId = patientId,
                        HabitCheckId = check.Id,
                        LocalDate = logDate,
                        MealCode = mealCode,
                        Calories = intake?.Calories,
                        ProteinG = intake?.ProteinG,
                        CarbsG = intake?.CarbsG,
                        FatG = intake?.FatG,
                        FiberG = intake?.FiberG,
                        WaterMl = intake?.WaterMl,
                        Source = string.IsNullOrWhiteSpace(intake?.Source)
                            ? "manual"
                            : intake!.Source,
                        Items = intake?.Items,
                        FoodAnalysisId = intake?.FoodAnalysisId,
                        NutritionPlanId = resolvedPlanId,
                        NutritionPlanDayNumber = resolvedPlanDayNumber,
                    }
                );

                // XP granular por el camino del catálogo: la categoría de la
                // plantilla decide la regla (comidas 'alimentacion' →
                // NUTRITION_MEAL_COMPLETE; agua → NUTRITION_HYDRATION). El
                // ResolveXpAwardAsync aplica el multiplicador del paciente y
                // los topes max_per_day/max_per_week (SPEC §14.3 + §16).
                var isMeal = template.Category == "alimentacion";
                var ruleCode = isMeal
                    ? XpRuleCodes.NutritionMealComplete
                    : XpRuleCodes.NutritionHydration;
                var defaultPoints = isMeal
                    ? NutritionMealDefaultPoints
                    : NutritionHydrationDefaultPoints;
                var (points, resolvedRuleCode, multiplierUsed) = await ResolveXpAwardAsync(
                    enrollment.Id,
                    enrollment.Timezone,
                    ruleCode,
                    defaultPoints,
                    logDate,
                    ct
                );

                var balance = await CurrentBalanceAsync(enrollment.Id, ct);
                var now = DateTime.UtcNow;
                dbContext.XpLedgerEntries.Add(
                    new XpLedgerEntry
                    {
                        Id = Guid.NewGuid(),
                        EnrollmentId = enrollment.Id,
                        Amount = points,
                        Reason = isMeal
                            ? XpReason.NUTRITION_MEAL_COMPLETE
                            : XpReason.NUTRITION_HYDRATION,
                        SourceRefType = HabitLogSourceRefType,
                        SourceRefId = check.Id,
                        RuleCode = resolvedRuleCode,
                        MultiplierUsed = multiplierUsed,
                        BalanceAfter = balance + points,
                        AwardedAt = now,
                    }
                );

                await dbContext.SaveChangesAsync(ct);
                await SaveIntakeRequestAsync(patientId, clientRequestId, fingerprint, check.Id, ct);
                if (transaction is not null) await transaction.CommitAsync(ct);

                return new NutritionLogResultDto(
                    check.Id,
                    template.Code,
                    logDate,
                    check.IsDone,
                    points,
                    balance + points
                );
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Carrera: otra petición registró la misma comida/hidratación.
                // El único de habit_checks y el dedupe parcial del libro mayor
                // protegen; el duplicado se reporta con la misma semántica 409.
                try { if (transaction is not null) await transaction.RollbackAsync(ct); } finally { RestoreTracking(); }
                throw new BusinessRuleViolationException(
                    "HABIT_ALREADY_LOGGED: la comida/hidratación de esa fecha ya fue registrada."
                );
            }
            catch
            {
                try { if (transaction is not null) await transaction.RollbackAsync(ct); } finally { RestoreTracking(); }
                throw;
            }
        }
    }

    public async Task<NutritionLogResultDto> UpdateNutritionIntakeAsync(
        Guid patientId,
        MealCode mealCode,
        DateOnly? localDate = null,
        NutritionIntakePayload? intake = null,
        Guid? actorId = null,
        CancellationToken ct = default
    )
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                await dbContext.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM app.patient_profiles WHERE id={patientId} FOR UPDATE", ct);
                await EnsureIntakeAnalysisOwnedAsync(patientId, actorId, intake?.FoodAnalysisId, ct);
                var enrollment =
                    await dbContext
                        .ProgramEnrollments.FromSqlInterpolated(
                            $"SELECT * FROM app.program_enrollments WHERE patient_id = {patientId} AND status = 'Active' ORDER BY created_at DESC LIMIT 1 FOR UPDATE"
                        )
                        .FirstOrDefaultAsync(ct)
                    ?? throw new NotFoundException(
                        $"NO_ACTIVE_ENROLLMENT: no existe una inscripción activa para la persona {patientId}."
                    );

                var template =
                    await dbContext
                        .HabitTemplates.AsNoTracking()
                        .FirstOrDefaultAsync(t => t.Code == mealCode.ToString(), ct)
                    ?? throw new UnprocessableEntityException(
                        $"MEAL_CODE_UNKNOWN: la plantilla de hábito {mealCode} no está sembrada."
                    );

                var todayLocal = PatientLocalToday(enrollment.Timezone);
                var logDate = localDate ?? todayLocal;
                if (logDate > todayLocal)
                {
                    throw new UnprocessableEntityException(
                        $"INVALID_DATE: la fecha {logDate:yyyy-MM-dd} es futura "
                            + $"(hoy local de la persona: {todayLocal:yyyy-MM-dd})."
                    );
                }

                var check =
                    await dbContext.HabitChecks.FirstOrDefaultAsync(
                        h =>
                            h.PatientId == patientId
                            && h.HabitTemplateId == template.Id
                            && h.LocalDate == logDate,
                        ct
                    )
                    ?? throw new NotFoundException(
                        $"NUTRITION_LOG_NOT_FOUND: no hay registro de {mealCode} para {logDate:yyyy-MM-dd}."
                    );

                // Ownership del análisis (D6, fail-closed): misma regla que el POST.
                // Reemplazo completo de la fila de intake anclada al MISMO
                // habit_check (sin duplicados, sin XP: la edición no otorga).
                var row = await dbContext.NutritionIntakeLogs.FirstOrDefaultAsync(
                    l => l.HabitCheckId == check.Id,
                    ct
                );
                if (row is null)
                {
                    row = new NutritionIntakeLog
                    {
                        Id = Guid.NewGuid(),
                        PatientId = patientId,
                        HabitCheckId = check.Id,
                        LocalDate = logDate,
                        MealCode = mealCode,
                    };
                    dbContext.NutritionIntakeLogs.Add(row);
                }

                row.LocalDate = logDate;
                row.MealCode = mealCode;
                row.Calories = intake?.Calories;
                row.ProteinG = intake?.ProteinG;
                row.CarbsG = intake?.CarbsG;
                row.FatG = intake?.FatG;
                row.FiberG = intake?.FiberG;
                row.WaterMl = intake?.WaterMl;
                row.Source = string.IsNullOrWhiteSpace(intake?.Source)
                    ? row.Source
                    : intake!.Source;
                row.Items = intake?.Items;
                row.FoodAnalysisId = intake?.FoodAnalysisId;

                var balance = await CurrentBalanceAsync(enrollment.Id, ct);
                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                return new NutritionLogResultDto(
                    check.Id,
                    template.Code,
                    logDate,
                    check.IsDone,
                    0,
                    balance
                );
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    /// <summary>
    /// Motor de otorgamientos semanales de nutrición (SPEC §18, C). Se invoca
    /// SOLO desde <c>POST /scores/calculate</c> (el GET /scores nunca otorga
    /// XP), tras persistir la fila de <c>health_scores</c> del período:
    ///
    /// 1. Adherencia del período = MISMA fuente que la dimensión de nutrición
    ///    del Índice de Salud (SPEC §13.4.3: <c>app.habit_checks</c> categoría
    ///    <c>alimentacion</c>); reutiliza <see cref="GetNutritionLogAsync"/> —
    ///    no duplica la query. Sin logs en el período → adherencia 0 (sin
    ///    otorgamiento, nunca penaliza, AC-35).
    /// 2. Adherencia ≥ 85% → auto-otorga <c>NUTRITION_WEEK_85</c> (75 XP) una
    ///    vez por período.
    /// 3. Adherencia − adherencia del período anterior ≥ 20 puntos porcentuales
    ///    (la fila previa de <c>health_scores</c>) → auto-otorga
    ///    <c>NUTRITION_RECOVERY</c> (50 XP) una vez por período.
    ///
    /// Idempotencia (SPEC §18, C): el dedupe parcial
    /// <c>uq_xp_ledger_source_dedupe (source_ref_type, source_ref_id, reason)</c>
    /// con <c>source_ref_type = 'nutrition_period'</c> y <c>source_ref_id =
    /// health_scores.id</c> limita a un otorgamiento por regla y período; ante
    /// violación de unicidad (carrera) se omite (nunca doble XP). Respeta el
    /// multiplicador del paciente (SPEC §16, C.4) vía
    /// <see cref="AwardPeriodXpAsync"/>.
    /// </summary>
    public async Task<NutritionWeeklyAwardsResult> EvaluateNutritionAwardsAsync(
        Guid patientId,
        DateOnly? periodEndLocalDate = null,
        CancellationToken ct = default
    )
    {
        var enrollment = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.PatientId == patientId && e.Status == ProgramEnrollmentStatus.Active)
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => new EnrollmentWindow(e.Id, e.PatientId, e.Timezone))
            .FirstOrDefaultAsync(ct);
        if (enrollment is null)
        {
            return NutritionWeeklyAwardsResult.Empty;
        }

        // Mismo período que el Índice de Salud (SPEC §13.2): la fila de
        // health_scores ya fue persistida por GetOrComputeHealthScoreAsync
        // (force) justo antes de esta llamada.
        var todayLocal = PatientLocalToday(enrollment.Timezone);
        if (periodEndLocalDate is { } overrideEnd && overrideEnd > todayLocal)
        {
            throw new UnprocessableEntityException(
                $"INVALID_PERIOD: periodEndLocalDate {overrideEnd:yyyy-MM-dd} es futura "
                    + $"(hoy local de la persona: {todayLocal:yyyy-MM-dd})."
            );
        }

        var periodEnd = periodEndLocalDate ?? todayLocal;
        var rollingStart = periodEnd.AddDays(-6);
        var week = await ResolveLatestWeekAsync(enrollment.EnrollmentId, ct);
        var periodStart =
            week is not null && week.WeekStartDateLocal < rollingStart
                ? week.WeekStartDateLocal
                : rollingStart;

        var healthScore = await dbContext
            .HealthScores.AsNoTracking()
            .FirstOrDefaultAsync(
                h =>
                    h.PatientId == patientId
                    && h.PeriodStart == periodStart
                    && h.PeriodEnd == periodEnd,
                ct
            );
        if (healthScore is null)
        {
            return NutritionWeeklyAwardsResult.Empty;
        }

        // Adherencia del período (SPEC §18, C): reutiliza GetNutritionLogAsync
        // (la misma fuente de la dimensión nutrition del Índice de Salud,
        // SPEC §13.4.3). Sin logs de alimentación en el período → adherencia 0
        // → no hay cumplimiento semanal que premiar (sin penalización).
        var nutrition = await GetNutritionLogAsync(patientId, periodStart, periodEnd, ct);
        if (nutrition is null || nutrition.Total == 0)
        {
            return NutritionWeeklyAwardsResult.Empty;
        }

        var adherence = (int)
            Math.Round(
                nutrition.Achieved * 100d / nutrition.Total,
                0,
                MidpointRounding.AwayFromZero
            );

        // Adherencia del período anterior = dimensión de nutrición de la fila
        // previa de health_scores (el período anterior persistido, SPEC §18, C.3).
        var previousAdherence = await dbContext
            .HealthScores.AsNoTracking()
            .Where(h => h.PatientId == patientId && h.PeriodEnd < periodStart)
            .OrderByDescending(h => h.PeriodEnd)
            .Select(h => (int?)h.ScoreNutrition)
            .FirstOrDefaultAsync(ct);

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var awardedRules = new List<string>();
                var totalXp = 0;

                // 85% de adherencia en el período → NUTRITION_WEEK_85 (AC-35).
                if (adherence >= NutritionWeekThresholdPct)
                {
                    var awarded = await AwardPeriodXpAsync(
                        enrollment.EnrollmentId,
                        enrollment.Timezone,
                        healthScore.Id,
                        XpRuleCodes.NutritionWeek85,
                        XpReason.NUTRITION_WEEK_85,
                        NutritionWeek85BaseXp,
                        null,
                        ct,
                        sourceRefType: NutritionPeriodSourceRefType
                    );
                    if (awarded > 0)
                    {
                        totalXp += awarded;
                        awardedRules.Add(XpRuleCodes.NutritionWeek85);
                    }
                }

                // Recuperación: adherencia ≥ +20pp vs el período anterior
                // (AC-36). Sin período anterior no hay recuperación que medir.
                if (
                    previousAdherence is not null
                    && adherence - previousAdherence.Value >= NutritionRecoveryMinImprovementPct
                )
                {
                    var awarded = await AwardPeriodXpAsync(
                        enrollment.EnrollmentId,
                        enrollment.Timezone,
                        healthScore.Id,
                        XpRuleCodes.NutritionRecovery,
                        XpReason.NUTRITION_RECOVERY,
                        NutritionRecoveryBaseXp,
                        null,
                        ct,
                        sourceRefType: NutritionPeriodSourceRefType
                    );
                    if (awarded > 0)
                    {
                        totalXp += awarded;
                        awardedRules.Add(XpRuleCodes.NutritionRecovery);
                    }
                }

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                return new NutritionWeeklyAwardsResult(totalXp, awardedRules.Distinct().ToList());
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Carrera (otra petición ya evaluó el período): el dedupe
                // parcial del libro mayor protege; se omite sin doble
                // otorgamiento (SPEC §18, C).
                await transaction.RollbackAsync(ct);
                return NutritionWeeklyAwardsResult.Empty;
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    // ------------------------------------------------------- Detección de debilidades (SPEC §21, "Paso 7c")

    /// <summary>
    /// Código canónico de la métrica de glucosa en <c>app.measurement_metrics</c>
    /// (SPEC §21, B.3 — WK_CLIN_GLUCOSE_HIGH). REQUIRES_CLINICAL_VALIDATION:
    /// umbral propuesto, pendiente de confirmación del comité clínico.
    /// D1 (vital-signs-tracking): el catálogo siembra únicamente
    /// <c>glucose_fasting</c>; se alinea la constante para que el rule de
    /// debilidad de glucosa alta disparé contra la métrica canónica.
    /// </summary>
    private const string GlucoseMetricCode = "glucose_fasting";

    /// <summary>
    /// Código canónico de la métrica de % grasa corporal (SPEC §21, B.4 —
    /// WK_CLIN_BODYFAT_UP).
    /// </summary>
    private const string BodyFatMetricCode = "body_fat";

    /// <summary>
    /// Código canónico de la métrica de hemoglobina glicosilada.
    /// </summary>
    private const string Hba1cMetricCode = "hba1c";

    /// <summary>
    /// Códigos de regla que el motor de detección considera "activas" para el
    /// dedupe AC-43: se omite la detección si ya existe una fila en cualquiera
    /// de estos estados con el mismo código del paciente.
    /// </summary>
    private static readonly WeaknessStatus[] ActiveWeaknessStatuses =
    [
        WeaknessStatus.open,
        WeaknessStatus.acknowledged,
        WeaknessStatus.in_intervention,
    ];

    /// <summary>
    /// Reúne el paquete semanal del paciente para el motor de detección
    /// (SPEC §21, B): MISMA ventana que el Índice de Salud (SPEC §13.2) con
    /// queries set-based (sin N+1). Los indicadores sin fuente física quedan
    /// null → sus reglas no disparan (nunca penaliza por ausencia de datos).
    /// Devuelve null si el paciente no tiene inscripción activa.
    /// </summary>
    public async Task<PatientWeeklyData?> BuildPatientWeeklyDataAsync(
        Guid patientId,
        DateOnly? periodEndLocalDate = null,
        CancellationToken ct = default
    )
    {
        var enrollment = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.PatientId == patientId && e.Status == ProgramEnrollmentStatus.Active)
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => new EnrollmentWindow(e.Id, e.PatientId, e.Timezone))
            .FirstOrDefaultAsync(ct);
        if (enrollment is null)
        {
            return null;
        }

        var todayLocal = PatientLocalToday(enrollment.Timezone);
        if (periodEndLocalDate is { } overrideEnd && overrideEnd > todayLocal)
        {
            throw new UnprocessableEntityException(
                $"INVALID_PERIOD: periodEndLocalDate {overrideEnd:yyyy-MM-dd} es futura "
                    + $"(hoy local de la persona: {todayLocal:yyyy-MM-dd})."
            );
        }

        var periodEnd = periodEndLocalDate ?? todayLocal;
        var rollingStart = periodEnd.AddDays(-6);
        var week = await ResolveLatestWeekAsync(enrollment.EnrollmentId, ct);
        var periodStart =
            week is not null && week.WeekStartDateLocal < rollingStart
                ? week.WeekStartDateLocal
                : rollingStart;

        // Adherencia nutricional (SPEC §21, B.1/B.2): MISMA fuente que la
        // dimensión nutrition del Health Score y que los premios semanales de
        // SPEC §18 — reutiliza GetNutritionLogAsync, no duplica la query.
        var nutrition = await GetNutritionLogAsync(
            enrollment.PatientId,
            periodStart,
            periodEnd,
            ct
        );
        decimal? nutritionAdherence = null;
        if (nutrition is { Total: > 0 })
        {
            nutritionAdherence = Math.Round(
                nutrition.Achieved * 100m / nutrition.Total,
                0,
                MidpointRounding.AwayFromZero
            );
        }

        // Indicadores clínicos (glucosa + % grasa) desde líneas base y la
        // última medición del período (misma data que los calculadores).
        var baselines = await dbContext
            .ClinicalBaselines.AsNoTracking()
            .Where(b => b.PatientId == patientId)
            .Select(b => new
            {
                b.MetricId,
                Code = b.Metric!.Code,
                b.Value,
            })
            .ToListAsync(ct);
        var latestByMetric = await LoadLatestMeasurementPerMetricAsync(
            enrollment.PatientId,
            enrollment.Timezone,
            periodStart,
            periodEnd,
            ct
        );

        decimal? glucoseCurrent = null;
        string? glucoseTrend = null;
        Guid? glucoseMetricId = null;
        var glucoseBaseline = baselines.FirstOrDefault(b => b.Code == GlucoseMetricCode);
        if (
            glucoseBaseline is not null
            && latestByMetric.TryGetValue(glucoseBaseline.MetricId, out var glucose)
        )
        {
            glucoseCurrent = glucose;
            glucoseMetricId = glucoseBaseline.MetricId;
            glucoseTrend =
                glucose > glucoseBaseline.Value ? "up"
                : glucose < glucoseBaseline.Value ? "down"
                : "stable";
        }

        decimal? bodyFatDelta = null;
        Guid? bodyFatMetricId = null;
        var bodyFatBaseline = baselines.FirstOrDefault(b => b.Code == BodyFatMetricCode);
        if (
            bodyFatBaseline is not null
            && latestByMetric.TryGetValue(bodyFatBaseline.MetricId, out var bodyFat)
        )
        {
            bodyFatDelta = bodyFat - bodyFatBaseline.Value;
            bodyFatMetricId = bodyFatBaseline.MetricId;
        }

        // Motivación reportada: nunca se infiere multiplicando el ánimo.
        // Consulta puntual por paciente/período, sin nueva agregación de dashboard.
        decimal? motivationScore = await dbContext.EmotionalRecords.AsNoTracking()
            .Where(r => r.PatientId == patientId && r.RecordedLocalDate >= periodStart
                && r.RecordedLocalDate <= periodEnd && r.MotivationScore.HasValue)
            .OrderByDescending(r => r.RecordedLocalDate).ThenByDescending(r => r.CreatedAt)
            .Select(r => (decimal?)r.MotivationScore).FirstOrDefaultAsync(ct);

        // Estrés y sueño (SPEC §21, B.6/B.7): sin fuente física en el esquema
        // actual → null → reglas latentes (no disparan). Se dejan en el paquete
        // para cuando una fuente futura alimente el dato (contrato forward).
        decimal? stressScore = null;
        decimal? avgSleepHours = null;

        // Adherencia semanal (SPEC §21, B.8): dimensión adherence de la fila de
        // health_scores del período (persistida por POST /scores/calculate
        // justo antes de la detección, SPEC §13.4.1).
        decimal? weeklyAdherence = null;
        var healthScoreAdherence = await dbContext
            .HealthScores.AsNoTracking()
            .Where(h =>
                h.PatientId == patientId && h.PeriodStart == periodStart && h.PeriodEnd == periodEnd
            )
            .Select(h => (int?)h.ScoreAdherence)
            .FirstOrDefaultAsync(ct);
        if (healthScoreAdherence is { } adherence)
        {
            weeklyAdherence = adherence;
        }

        // Constancia del nutracéutico a 7 días (SPEC §21, B.9): días con la
        // tarea completada en la ventana / 7.
        var nbDays = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(t =>
                t.EnrollmentId == enrollment.EnrollmentId
                && t.TaskCode == TaskCode.nutraceutico
                && t.LocalDate >= periodStart
                && t.LocalDate <= periodEnd
            )
            .Select(t => t.LocalDate)
            .Distinct()
            .CountAsync(ct);
        decimal? nbAdherence7d = Math.Round(nbDays * 100m / 7m, 0, MidpointRounding.AwayFromZero);

        // Cumplimiento de ejercicio (SPEC §21, B.10): días con la tarea en la
        // ventana / días del período.
        var exerciseDays = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(t =>
                t.EnrollmentId == enrollment.EnrollmentId
                && t.TaskCode == TaskCode.ejercicio
                && t.LocalDate >= periodStart
                && t.LocalDate <= periodEnd
            )
            .Select(t => t.LocalDate)
            .Distinct()
            .CountAsync(ct);
        var dayCount = periodEnd.DayNumber - periodStart.DayNumber + 1;
        decimal? exerciseCompletionPct = Math.Round(
            exerciseDays * 100m / dayCount,
            0,
            MidpointRounding.AwayFromZero
        );

        return new PatientWeeklyData(
            enrollment.PatientId,
            nutritionAdherence,
            glucoseCurrent,
            glucoseTrend,
            glucoseMetricId,
            bodyFatDelta,
            bodyFatMetricId,
            motivationScore,
            stressScore,
            avgSleepHours,
            weeklyAdherence,
            nbAdherence7d,
            exerciseCompletionPct
        );
    }

    /// <summary>
    /// Persiste las debilidades NUEVAS detectadas (SPEC §21, C — AC-43): omite
    /// los descriptores cuyo código ya tiene una fila
    /// <c>open</c>/<c>acknowledged</c>/<c>in_intervention</c> del mismo
    /// paciente (sin duplicados mientras estén abiertas). Las filas se crean
    /// con <c>source = 'ai'</c> y <c>status = 'open'</c>; si un clínico valida
    /// después, el origen permanece <c>ai</c> (SPEC §21, A). Devuelve cuántas
    /// filas nuevas se persistieron.
    /// </summary>
    public async Task<IReadOnlyList<Weakness>> PersistDetectedWeaknessesAsync(
        Guid patientId,
        IReadOnlyList<WeaknessDescriptor> descriptors,
        CancellationToken ct = default
    )
    {
        if (descriptors.Count == 0)
        {
            return [];
        }

        var activeCodes = await dbContext
            .Weaknesses.AsNoTracking()
            .Where(w => w.PatientId == patientId && ActiveWeaknessStatuses.Contains(w.Status))
            .Select(w => w.Code)
            .Distinct()
            .ToListAsync(ct);

        var fresh = descriptors.Where(d => !activeCodes.Contains(d.Code)).ToList();
        if (fresh.Count == 0)
        {
            return [];
        }

        var now = DateTime.UtcNow;
        var newWeaknesses = fresh
            .Select(d => new Weakness
            {
                Id = Guid.NewGuid(),
                PatientId = patientId,
                Code = d.Code,
                Category = d.Category,
                Severity = d.Severity,
                Title = d.Title,
                Description = d.Description,
                DetectedAt = now,
                MetricId = d.MetricId,
                IndicatorValue = d.IndicatorValue,
                Source = WeaknessSource.ai,
                Status = WeaknessStatus.open,
                CreatedAt = now,
            })
            .ToList();

        dbContext.Weaknesses.AddRange(newWeaknesses);
        await dbContext.SaveChangesAsync(ct);

        // Devolver las debilidades con sus IDs generados para que el servicio
        // de detección pueda crear intervenciones derivadas (SPEC §22, "Paso 7d").
        return newWeaknesses;
    }

    /// <summary>
    /// Debilidades del paciente (SPEC §21, D): listado paginado ordenado por
    /// <c>detected_at</c> descendente (la más reciente primero), con el total
    /// de la consulta.
    /// </summary>
    public async Task<(IReadOnlyList<WeaknessDto> Items, int Total)> ListWeaknessesAsync(
        Guid patientId,
        int page,
        int pageSize,
        CancellationToken ct = default
    )
    {
        var query = dbContext.Weaknesses.AsNoTracking().Where(w => w.PatientId == patientId);

        var total = await query.CountAsync(ct);
        var entities = await query
            .OrderByDescending(w => w.DetectedAt)
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 100))
            .ToListAsync(ct);

        // B3: Resolve patient name (single patient query)
        var patientName = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => p.Id == patientId)
            .Select(p => (p.FirstName + " " + p.LastName).Trim())
            .FirstOrDefaultAsync(ct);

        var items = entities
            .Select(w => ToWeaknessDto(w) with { PatientName = patientName })
            .ToList();
        return (items, total);
    }

    /// <summary>
    /// Cola clínica de debilidades abiertas (SPEC §21, D): listado paginado de
    /// las filas <c>status = 'open'</c> ordenadas por <c>detected_at</c>
    /// ascendente (FIFO de la cola clínica, la más antigua primero — misma
    /// semántica que las revisiones de XP pendientes).
    /// </summary>
    public async Task<(IReadOnlyList<WeaknessDto> Items, int Total)> ListOpenWeaknessesAsync(
        int page,
        int pageSize,
        CancellationToken ct = default
    )
    {
        var query = dbContext.Weaknesses.AsNoTracking().Where(w => w.Status == WeaknessStatus.open);
        if (patientScope is not null) query = await patientScope.FilterAsync(query, x => x.PatientId, "Program.View", ct);

        var total = await query.CountAsync(ct);
        var entities = await query
            .OrderBy(w => w.DetectedAt)
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 100))
            .ToListAsync(ct);

        // B3: Batch-resolve patient names
        var patientIds = entities.Select(w => w.PatientId).Distinct().ToList();
        var patientNames = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => patientIds.Contains(p.Id))
            .Select(p => new { p.Id, Name = (p.FirstName + " " + p.LastName).Trim() })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);

        var items = entities
            .Select(w =>
                ToWeaknessDto(w) with
                {
                    PatientName = patientNames.TryGetValue(w.PatientId, out var name) ? name : null,
                }
            )
            .ToList();
        return (items, total);
    }

    /// <summary>
    /// Tablas <c>app.*</c> del módulo programa que aparecen en la bitácora de
    /// actividad. Cualquier otra tabla del log de auditoría se excluye.
    /// </summary>
    private static readonly string[] ActivityLogProgramTables =
    [
        "program_templates",
        "weekly_day_templates",
        "program_enrollments",
        "program_weeks",
        "daily_checkins",
        "task_completions",
        "xp_rules",
        "xp_ledger",
        "streak_states",
        "streak_freezes",
        "clinical_baselines",
        "health_score_weights",
        "health_scores",
        "transformation_scores",
        "clinical_xp_reviews",
        "adaptation_recommendations",
        "habit_templates",
        "habit_checks",
        "emotional_records",
        "notifications",
        "weaknesses",
        "interventions",
    ];

    /// <summary>
    /// Bitácora de actividad del módulo (ERP): lectura <c>AsNoTracking</c> del
    /// log de auditoría trigger-based (<c>audit.activity_logs</c>) filtrada a
    /// las tablas <c>app.*</c> del módulo. Paginación (clamp 1..100, convención
    /// del módulo), filtros opcionales y orden descendente por
    /// <c>occurred_at</c>. Nunca expone <c>old_data</c>/<c>new_data</c> (posible
    /// PHI, convención §8.5). Un filtro de acción no reconocido se ignora
    /// (leniente) y un filtro de tabla fuera del módulo devuelve vacío de forma
    /// natural.
    /// </summary>
    public async Task<PaginatedActivityLogResult> ListActivityLogAsync(
        int page,
        int pageSize,
        string? tableName,
        string? action,
        DateTimeOffset? from,
        DateTimeOffset? to,
        string? actor,
        CancellationToken ct = default
    )
    {
        var effectivePage = Math.Max(1, page);
        var effectivePageSize = Math.Clamp(pageSize, 1, 100);

        var query = dbContext
            .ActivityLogs.AsNoTracking()
            .Where(x => x.SchemaName == "app" && ActivityLogProgramTables.Contains(x.TableName));

        if (!string.IsNullOrWhiteSpace(tableName))
        {
            var tableFilter = tableName.Trim();
            query = query.Where(x => x.TableName == tableFilter);
        }

        if (
            !string.IsNullOrWhiteSpace(action)
            && Enum.TryParse<AuditAction>(action.Trim(), ignoreCase: true, out var actionFilter)
        )
        {
            query = query.Where(x => x.Action == actionFilter);
        }

        if (from is { } fromFilter)
        {
            query = query.Where(x => x.OccurredAt >= fromFilter);
        }

        if (to is { } toFilter)
        {
            query = query.Where(x => x.OccurredAt <= toFilter);
        }

        if (!string.IsNullOrWhiteSpace(actor))
        {
            var actorFilter = actor.Trim().ToLower();
            query = query.Where(x =>
                x.UserEmail != null && x.UserEmail!.ToLower().Contains(actorFilter)
            );
        }

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(x => x.OccurredAt)
            .ThenByDescending(x => x.Id)
            .Skip((effectivePage - 1) * effectivePageSize)
            .Take(effectivePageSize)
            .Select(x => new ActivityLogEntryDto(
                x.Id,
                x.OccurredAt,
                x.Action.ToString().ToUpperInvariant(),
                x.TableName,
                x.RecordId,
                x.ActorType.ToString().ToUpperInvariant(),
                x.UserEmail,
                x.UserRole
            ))
            .ToListAsync(ct);

        return new PaginatedActivityLogResult(
            rows,
            total,
            effectivePage,
            effectivePageSize,
            (int)Math.Ceiling(total / (double)effectivePageSize)
        );
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<EnrollmentExportRow> StreamEnrollmentsForExportAsync(
        Guid? clinicId,
        DateTime? from,
        DateTime? to,
        IReadOnlyList<Guid>? scopedPatientIds,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        var query = dbContext.ProgramEnrollments.AsNoTracking().AsQueryable();
        if (patientScope is not null) query = await patientScope.FilterAsync(query, x => x.PatientId, "Program.Export", ct);

        if (clinicId.HasValue)
        {
            query = query.Where(e => e.Patient != null && e.Patient.ClinicId == clinicId.Value);
        }

        if (from.HasValue)
        {
            query = query.Where(e => e.CreatedAt >= from.Value);
        }

        if (to.HasValue)
        {
            query = query.Where(e => e.CreatedAt <= to.Value);
        }

        // T-81: scoping del actor (lista vacía = denegado → stream sin filas).
        if (scopedPatientIds is { Count: > 0 })
        {
            query = query.Where(e => scopedPatientIds.Contains(e.PatientId));
        }

        var rows = query
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => new EnrollmentExportRow(
                e.Id,
                e.PatientId,
                e.Patient != null ? (e.Patient.FirstName + " " + e.Patient.LastName).Trim() : null,
                e.Patient != null ? e.Patient.DocumentNumber : null,
                e.Status.ToString(),
                e.Timezone,
                e.StartLocalDate,
                e.CurrentWeekNumber,
                (int?)e.Template!.TotalWeeks ?? 0,
                (int?)
                    e
                        .XpLedgerEntries.Where(x =>
                            x.ValidatedBy != null || x.Rule == null || !x.Rule.RequiresValidation
                        )
                        .OrderByDescending(x => x.BalanceAfter)
                        .Select(x => (int?)x.BalanceAfter)
                        .FirstOrDefault()
                    ?? 0,
                (int?)e.StreakState!.CurrentStreak ?? 0,
                (int?)e.StreakState.LongestStreak ?? 0,
                (int?)e.StreakState.FreezesRemaining ?? 0,
                e.CreatedAt
            ))
            .AsAsyncEnumerable();

        await foreach (var row in rows.WithCancellation(ct))
        {
            yield return row;
        }
    }

    /// <inheritdoc />
    public async Task<StreakReconciliationSummary> ReconcileStreaksAsync(
        CancellationToken ct = default
    )
    {
        // 1. Inscripciones activas con su config de racha (umbral) y timezone.
        var enrollments = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Status == ProgramEnrollmentStatus.Active)
            .Select(e => new
            {
                e.Id,
                e.Timezone,
                MinTasks = (int?)e.Template!.StreakMinTasks ?? 1,
            })
            .ToListAsync(ct);

        // 2. Estados de racha actuales (PK = enrollment_id).
        var states = await dbContext
            .StreakStates.AsNoTracking()
            .ToDictionaryAsync(s => s.EnrollmentId, ct);

        // 3. Días que cumplen el umbral: conteo de completaciones por
        //    (inscripción, fecha local) >= streak_min_tasks (set-based, sin N+1).
        var completionCounts = await dbContext
            .TaskCompletions.AsNoTracking()
            .GroupBy(t => new { t.EnrollmentId, t.LocalDate })
            .Select(g => new
            {
                g.Key.EnrollmentId,
                g.Key.LocalDate,
                Count = g.Count(),
            })
            .ToListAsync(ct);

        // 4. Días rescatados: congelamientos consumidos (cuentan para la racha).
        var consumedFreezes = await dbContext
            .StreakFreezes.AsNoTracking()
            .Where(f => f.Kind == StreakFreezeKind.Consumed && f.UsedOnLocalDate != null)
            .Select(f => new { f.EnrollmentId, Date = f.UsedOnLocalDate!.Value })
            .ToListAsync(ct);

        var perfectDays = (await dbContext.DailyCheckIns.AsNoTracking().Where(d => d.IsPerfectDay)
            .Select(d => new { d.EnrollmentId, d.LocalDate }).ToListAsync(ct)).ToLookup(d => d.EnrollmentId, d => d.LocalDate);

        var scanned = 0;
        var fixedRows = 0;
        var discrepancies = new List<string>();

        foreach (var enrollment in enrollments)
        {
            scanned++;
            ct.ThrowIfCancellationRequested();

            var qualifying = new HashSet<DateOnly>(
                completionCounts
                    .Where(c =>
                        c.EnrollmentId == enrollment.Id
                        && c.Count >= Math.Max(1, enrollment.MinTasks)
                    )
                    .Select(c => c.LocalDate)
            );
            qualifying.UnionWith(
                consumedFreezes.Where(f => f.EnrollmentId == enrollment.Id).Select(f => f.Date)
            );
            qualifying.UnionWith(perfectDays[enrollment.Id]);

            var (expectedCurrent, expectedLongest) = ComputeStreakRuns(
                qualifying,
                enrollment.Timezone
            );
            var expectedLast = qualifying.Count > 0 ? qualifying.Max() : (DateOnly?)null;

            if (states.TryGetValue(enrollment.Id, out var state))
            {
                if (
                    state.CurrentStreak == expectedCurrent
                    && state.LongestStreak == expectedLongest
                    && state.LastActiveDate == expectedLast
                )
                {
                    continue; // Sin desviación: idempotente.
                }

                discrepancies.Add(
                    $"enrollment={enrollment.Id}: stored=(current={state.CurrentStreak}, "
                        + $"longest={state.LongestStreak}, last={state.LastActiveDate?.ToString("yyyy-MM-dd") ?? "null"}) "
                        + $"expected=(current={expectedCurrent}, longest={expectedLongest}, "
                        + $"last={expectedLast?.ToString("yyyy-MM-dd") ?? "null"})"
                );

                var affected = await dbContext
                    .StreakStates.Where(s => s.EnrollmentId == enrollment.Id)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(x => x.CurrentStreak, expectedCurrent)
                                .SetProperty(x => x.LongestStreak, expectedLongest)
                                .SetProperty(x => x.LastActiveDate, expectedLast)
                                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow),
                        ct
                    );
                if (affected > 0)
                {
                    fixedRows++;
                }
            }
            else
            {
                // Sin fila de estado (creada en enroll; falta solo en BDs viejas):
                // reconstruir. Carrera con enroll → violación única ignorada.
                var newState = new StreakState
                {
                    EnrollmentId = enrollment.Id,
                    CurrentStreak = expectedCurrent,
                    LongestStreak = expectedLongest,
                    LastActiveDate = expectedLast,
                };
                dbContext.StreakStates.Add(newState);
                try
                {
                    await dbContext.SaveChangesAsync(ct);
                    fixedRows++;
                }
                catch (DbUpdateException ex) when (IsUniqueViolation(ex))
                {
                    dbContext.Entry(newState).State = EntityState.Detached;
                }
            }
        }

        return new StreakReconciliationSummary(scanned, fixedRows, discrepancies);
    }

    /// <summary>
    /// Corridas de días calificados consecutivos: la más larga de la historia
    /// (longest) y la que termina en el último día calificado (current), válida
    /// solo si ese día es hoy o ayer local — días perdidos posteriores ya
    /// rompieron la racha.
    /// </summary>
    private static (int Current, int Longest) ComputeStreakRuns(
        HashSet<DateOnly> qualifying,
        string timezone
    )
    {
        if (qualifying.Count == 0)
        {
            return (0, 0);
        }

        var ordered = qualifying.OrderBy(d => d).ToList();

        var longest = 1;
        var run = 1;
        for (var i = 1; i < ordered.Count; i++)
        {
            run = ordered[i].AddDays(-1) == ordered[i - 1] ? run + 1 : 1;
            if (run > longest)
            {
                longest = run;
            }
        }

        var today = PatientLocalToday(timezone);
        var last = ordered[^1];
        var current = 0;
        if (last >= today.AddDays(-1))
        {
            // Corrida que termina en `last`: caminar hacia atrás.
            current = 1;
            for (var i = ordered.Count - 1; i > 0; i--)
            {
                if (ordered[i].AddDays(-1) == ordered[i - 1])
                {
                    current++;
                }
                else
                {
                    break;
                }
            }
        }

        return (current, Math.Max(longest, current));
    }

    /// <summary>
    /// Transición de estado de una debilidad (SPEC §21, D — AC-44). Guardia
    /// clínica AC-22 (misma que la línea base clínica y la revisión de XP): el
    /// actor debe existir y tener un rol clínico; un paciente cambiando el
    /// estado de su propia debilidad → 403 FORBIDDEN. Estados válidos:
    /// <c>acknowledged</c>, <c>in_intervention</c>, <c>resolved</c> (fija
    /// <c>resolved_at</c>) y <c>dismissed</c>. Transición idempotente: aplicar
    /// el mismo estado devuelve la fila sin error. Desconocida → 404.
    /// </summary>
    public async Task<WeaknessDto> UpdateWeaknessStatusAsync(
        Guid weaknessId,
        WeaknessStatus status,
        Guid? actorId,
        IReadOnlyList<string> callerRoles,
        CancellationToken ct = default
    )
    {
        // Guardia AC-22: rol clínico obligatorio (nunca un paciente).
        if (actorId is null || !callerRoles.Any(role => ClinicianRoles.Contains(role)))
        {
            throw new ForbiddenException(
                "WEAKNESS_STATUS_REQUIRES_CLINICIAN: solo un clínico puede cambiar el "
                    + "estado de una debilidad (Physician, Nutritionist, Psychologist, "
                    + "ClinicalDirector o Admin)."
            );
        }

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var weakness =
                    await dbContext.Weaknesses.FirstOrDefaultAsync(w => w.Id == weaknessId, ct)
                    ?? throw new NotFoundException($"Debilidad {weaknessId} no encontrada.");

                var now = DateTime.UtcNow;
                weakness.Status = status;
                weakness.UpdatedAt = now;
                weakness.ResolvedAt = status == WeaknessStatus.resolved ? now : null;

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                var dto = await dbContext
                    .Weaknesses.AsNoTracking()
                    .Where(w => w.Id == weakness.Id)
                    .Select(w => ToWeaknessDto(w))
                    .FirstAsync(ct);

                // B3: Resolve patient name
                var patientName = await dbContext
                    .PatientProfiles.AsNoTracking()
                    .Where(p => p.Id == weakness.PatientId)
                    .Select(p => (p.FirstName + " " + p.LastName).Trim())
                    .FirstOrDefaultAsync(ct);

                return dto with
                {
                    PatientName = patientName,
                };
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    private static WeaknessDto ToWeaknessDto(Weakness w) =>
        new(
            w.Id,
            w.PatientId,
            w.Code,
            w.Category.ToString(),
            w.Severity.ToString(),
            w.Title,
            w.Description,
            w.DetectedAt,
            w.MetricId,
            w.IndicatorValue,
            w.Source.ToString(),
            w.Status.ToString(),
            w.AssignedTo,
            w.ResolvedAt,
            w.CreatedAt,
            w.UpdatedAt
        );

    private static InterventionDto ToInterventionDto(Intervention i) =>
        new(
            i.Id,
            i.PatientId,
            i.WeaknessId,
            i.Type.ToString(),
            i.Title,
            i.Description,
            i.Status.ToString(),
            i.Severity,
            i.AssignedTo,
            i.RecommendedAt,
            i.AcceptedAt,
            i.CompletedAt,
            i.PatientAction,
            i.Result,
            i.XpAwardedTotal,
            i.CreatedAt,
            i.UpdatedAt
        );

    // --- Intervenciones (SPEC §22, "Paso 7d") ---

    /// <summary>
    /// Crea una intervención desde una debilidad (SPEC §22, C — AC-46): verifica
    /// que no exista ya una intervención vinculada a esa debilidad (una por
    /// debilidad). La debilidad se transiciona a <c>in_intervention</c> si estaba
    /// en <c>open</c>/<c>acknowledged</c>. Otorga <c>WEAKNESS_ASSESS</c> (+20)
    /// una vez (dedupe parcial <c>'intervention'</c>). Devuelve la intervención
    /// creada o la existente si ya había una.
    /// </summary>
    public async Task<Intervention> EnsureInterventionFromWeaknessAsync(
        Guid patientId,
        Guid weaknessId,
        InterventionType type,
        string title,
        string? description,
        Guid? actorId,
        CancellationToken ct = default
    )
    {
        // Verificar si ya existe una intervención para esta debilidad (AC-46).
        var existing = await dbContext
            .Interventions.AsNoTracking()
            .FirstOrDefaultAsync(i => i.WeaknessId == weaknessId, ct);
        if (existing is not null)
        {
            return existing;
        }

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var now = DateTime.UtcNow;

                // Transicionar la debilidad a in_intervention si estaba abierta.
                var weakness = await dbContext.Weaknesses.FirstOrDefaultAsync(
                    w => w.Id == weaknessId,
                    ct
                );
                if (
                    weakness is not null
                    && weakness.Status is WeaknessStatus.open or WeaknessStatus.acknowledged
                )
                {
                    weakness.Status = WeaknessStatus.in_intervention;
                    weakness.UpdatedAt = now;
                }

                // Determinar la severidad de la intervención desde la debilidad.
                var severity = weakness?.Severity.ToString() ?? "medium";

                var intervention = new Intervention
                {
                    Id = Guid.NewGuid(),
                    PatientId = patientId,
                    WeaknessId = weaknessId,
                    Type = type,
                    Title = title,
                    Description = description,
                    Status = InterventionStatus.detected,
                    Severity = severity,
                    CreatedAt = now,
                };

                dbContext.Interventions.Add(intervention);

                // Otorgar WEAKNESS_ASSESS (+20) una vez por intervención.
                // Necesitamos la inscripción activa del paciente para el
                // otorgamiento de XP.
                var enrollmentId = await dbContext
                    .ProgramEnrollments.Where(e =>
                        e.PatientId == patientId && e.Status == ProgramEnrollmentStatus.Active
                    )
                    .OrderByDescending(e => e.CreatedAt)
                    .Select(e => (Guid?)e.Id)
                    .FirstOrDefaultAsync(ct);

                if (enrollmentId is not null)
                {
                    var awardResult = await AwardInterventionXpAsync(
                        enrollmentId.Value,
                        intervention.Id,
                        XpRuleCodes.WeaknessAssess,
                        XpReason.WEAKNESS_ASSESS,
                        20,
                        validatedBy: null,
                        sourceRefType: "intervention",
                        ct
                    );
                    intervention.XpAwardedTotal += awardResult;
                }

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                return intervention;
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    /// <summary>
    /// Intervenciones del paciente (SPEC §22, D): listado paginado ordenado por
    /// <c>created_at</c> descendente.
    /// </summary>
    public async Task<(IReadOnlyList<InterventionDto> Items, int Total)> ListInterventionsAsync(
        Guid patientId,
        int page,
        int pageSize,
        CancellationToken ct = default
    )
    {
        var query = dbContext.Interventions.AsNoTracking().Where(i => i.PatientId == patientId);

        var total = await query.CountAsync(ct);
        var entities = await query
            .OrderByDescending(i => i.CreatedAt)
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 100))
            .ToListAsync(ct);

        // B3: Resolve patient name (single patient query)
        var patientName = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => p.Id == patientId)
            .Select(p => (p.FirstName + " " + p.LastName).Trim())
            .FirstOrDefaultAsync(ct);

        var items = entities
            .Select(i => ToInterventionDto(i) with { PatientName = patientName })
            .ToList();
        return (items, total);
    }

    /// <summary>
    /// Cola clínica de intervenciones abiertas (SPEC §22, D): listado paginado
    /// de filas con <c>status != 'completed'</c> ordenadas por <c>created_at</c>
    /// ascendente (FIFO).
    /// </summary>
    public async Task<(IReadOnlyList<InterventionDto> Items, int Total)> ListOpenInterventionsAsync(
        int page,
        int pageSize,
        CancellationToken ct = default
    )
    {
        var query = dbContext
            .Interventions.AsNoTracking()
            .Where(i => i.Status != InterventionStatus.completed);
        if (patientScope is not null) query = await patientScope.FilterAsync(query, x => x.PatientId, "Program.View", ct);

        var total = await query.CountAsync(ct);
        var entities = await query
            .OrderBy(i => i.CreatedAt)
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 100))
            .ToListAsync(ct);

        // B3: Batch-resolve patient names
        var patientIds = entities.Select(i => i.PatientId).Distinct().ToList();
        var patientNames = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => patientIds.Contains(p.Id))
            .Select(p => new { p.Id, Name = (p.FirstName + " " + p.LastName).Trim() })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);

        var items = entities
            .Select(i =>
                ToInterventionDto(i) with
                {
                    PatientName = patientNames.TryGetValue(i.PatientId, out var name) ? name : null,
                }
            )
            .ToList();
        return (items, total);
    }

    /// <summary>
    /// Paciente acepta una intervención (SPEC §22, D — AC-47): transición
    /// <c>detected→accepted</c>, fija <c>accepted_at</c>, otorga
    /// <c>INTERV_ACCEPT</c> (+15). Si es <c>recovery_mission</c> también
    /// <c>RECOVERY_MISSION</c> (+50). Requiere que la intervención pertenezca
    /// al paciente. Estado inválido → 409.
    /// </summary>
    public async Task<InterventionDto> AcceptInterventionAsync(
        Guid interventionId,
        Guid patientId,
        CancellationToken ct = default
    )
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var intervention =
                    await dbContext.Interventions.FirstOrDefaultAsync(
                        i => i.Id == interventionId,
                        ct
                    )
                    ?? throw new NotFoundException($"Intervención {interventionId} no encontrada.");

                if (intervention.PatientId != patientId)
                {
                    throw new NotFoundException($"Intervención {interventionId} no encontrada.");
                }

                if (intervention.Status != InterventionStatus.detected)
                {
                    throw new BusinessRuleViolationException(
                        $"INTERVENTION_WRONG_STATE: la intervención está en estado "
                            + $"'{intervention.Status}' y solo puede aceptarse desde 'detected'."
                    );
                }

                var now = DateTime.UtcNow;
                intervention.Status = InterventionStatus.accepted;
                intervention.AcceptedAt = now;
                intervention.UpdatedAt = now;

                // Otorgar INTERV_ACCEPT (+15).
                var awardResult = await AwardInterventionXpAsync(
                    await GetEnrollmentIdForPatientAsync(patientId, ct),
                    intervention.Id,
                    XpRuleCodes.IntervAccept,
                    XpReason.INTERV_ACCEPT,
                    15,
                    validatedBy: null,
                    sourceRefType: "intervention",
                    ct
                );
                intervention.XpAwardedTotal += awardResult;

                // Si es recovery_mission, también otorgar RECOVERY_MISSION (+50).
                if (intervention.Type == InterventionType.recovery_mission)
                {
                    var recoveryResult = await AwardInterventionXpAsync(
                        await GetEnrollmentIdForPatientAsync(patientId, ct),
                        intervention.Id,
                        XpRuleCodes.RecoveryMission,
                        XpReason.RECOVERY_MISSION,
                        50,
                        validatedBy: null,
                        sourceRefType: "intervention",
                        ct
                    );
                    intervention.XpAwardedTotal += recoveryResult;
                }

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                var dto = await dbContext
                    .Interventions.AsNoTracking()
                    .Where(i => i.Id == intervention.Id)
                    .Select(i => ToInterventionDto(i))
                    .FirstAsync(ct);

                // B3: Resolve patient name
                var patName = await dbContext
                    .PatientProfiles.AsNoTracking()
                    .Where(p => p.Id == intervention.PatientId)
                    .Select(p => (p.FirstName + " " + p.LastName).Trim())
                    .FirstOrDefaultAsync(ct);

                return dto with
                {
                    PatientName = patName,
                };
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    /// <summary>
    /// Clínico actualiza el estado de una intervención (SPEC §22, D — AC-48):
    /// transiciones con auditoría; <c>completed</c> REQUIRES resultado y otorga
    /// <c>INTERV_COMPLETE</c> (+200, validated_by = clínico) + debilidad
    /// vinculada → <c>resolved</c>. <c>in_progress</c> es el estado por defecto
    /// tras tele-asistencia confirmada. Estado inválido → 409.
    /// </summary>
    public async Task<InterventionDto> UpdateInterventionStatusAsync(
        Guid interventionId,
        InterventionStatus status,
        Guid? actorId,
        IReadOnlyList<string> callerRoles,
        string? result = null,
        Guid? assignedTo = null,
        CancellationToken ct = default
    )
    {
        // Guardia AC-22: rol clínico obligatorio.
        if (actorId is null || !callerRoles.Any(role => ClinicianRoles.Contains(role)))
        {
            throw new ForbiddenException(
                "INTERVENTION_STATUS_REQUIRES_CLINICIAN: solo un clínico puede cambiar el "
                    + "estado de una intervención."
            );
        }

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var intervention =
                    await dbContext.Interventions.FirstOrDefaultAsync(
                        i => i.Id == interventionId,
                        ct
                    )
                    ?? throw new NotFoundException($"Intervención {interventionId} no encontrada.");

                var now = DateTime.UtcNow;

                // Validar transición.
                if (!IsValidInterventionTransition(intervention.Status, status))
                {
                    throw new BusinessRuleViolationException(
                        $"INTERVENTION_WRONG_STATE: transición de '{intervention.Status}' "
                            + $"a '{status}' no es válida."
                    );
                }

                // completed REQUIRES resultado.
                if (status == InterventionStatus.completed && string.IsNullOrWhiteSpace(result))
                {
                    throw new BusinessRuleViolationException(
                        "INTERVENTION_COMPLETED_REQUIRES_RESULT: se requiere un resultado "
                            + "al completar una intervención."
                    );
                }

                intervention.Status = status;
                intervention.UpdatedAt = now;

                if (status == InterventionStatus.recommended)
                    intervention.RecommendedAt = now;
                if (status == InterventionStatus.completed)
                    intervention.CompletedAt = now;

                if (assignedTo.HasValue)
                    intervention.AssignedTo = assignedTo;
                if (result is not null)
                    intervention.Result = result;

                // Si se completó, otorgar INTERV_COMPLETE (+200, validated_by)
                // y marcar la debilidad vinculada como resolved.
                if (status == InterventionStatus.completed)
                {
                    var enrollmentId = await GetEnrollmentIdForPatientAsync(
                        intervention.PatientId,
                        ct
                    );

                    var awardResult = await AwardInterventionXpAsync(
                        enrollmentId,
                        intervention.Id,
                        XpRuleCodes.IntervComplete,
                        XpReason.INTERV_COMPLETE,
                        200,
                        validatedBy: actorId,
                        sourceRefType: "intervention",
                        ct
                    );
                    intervention.XpAwardedTotal += awardResult;

                    // Marcar la debilidad vinculada como resolved (AC-48).
                    if (intervention.WeaknessId.HasValue)
                    {
                        var weakness = await dbContext.Weaknesses.FirstOrDefaultAsync(
                            w => w.Id == intervention.WeaknessId.Value,
                            ct
                        );
                        if (weakness is not null && weakness.Status != WeaknessStatus.resolved)
                        {
                            weakness.Status = WeaknessStatus.resolved;
                            weakness.ResolvedAt = now;
                            weakness.UpdatedAt = now;
                        }
                    }
                }

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                var dto = await dbContext
                    .Interventions.AsNoTracking()
                    .Where(i => i.Id == intervention.Id)
                    .Select(i => ToInterventionDto(i))
                    .FirstAsync(ct);

                // B3: Resolve patient name
                var patName = await dbContext
                    .PatientProfiles.AsNoTracking()
                    .Where(p => p.Id == intervention.PatientId)
                    .Select(p => (p.FirstName + " " + p.LastName).Trim())
                    .FirstOrDefaultAsync(ct);

                return dto with
                {
                    PatientName = patName,
                };
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    /// <summary>
    /// Hook de telemedicina: teleconsulta agendada (SPEC §22, D — AC-49):
    /// otorga <c>TELE_SCHEDULE</c> (+50) y fija una nota. No cambia el estado.
    /// </summary>
    public async Task<InterventionDto> MarkTeleScheduledAsync(
        Guid interventionId,
        CancellationToken ct = default
    )
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var intervention =
                    await dbContext.Interventions.FirstOrDefaultAsync(
                        i => i.Id == interventionId,
                        ct
                    )
                    ?? throw new NotFoundException($"Intervención {interventionId} no encontrada.");

                var now = DateTime.UtcNow;
                intervention.UpdatedAt = now;

                // Otorgar TELE_SCHEDULE (+50).
                var enrollmentId = await GetEnrollmentIdForPatientAsync(intervention.PatientId, ct);
                var awardResult = await AwardInterventionXpAsync(
                    enrollmentId,
                    intervention.Id,
                    XpRuleCodes.TeleSchedule,
                    XpReason.TELE_SCHEDULE,
                    50,
                    validatedBy: null,
                    sourceRefType: "intervention",
                    ct
                );
                intervention.XpAwardedTotal += awardResult;

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                var dto = await dbContext
                    .Interventions.AsNoTracking()
                    .Where(i => i.Id == intervention.Id)
                    .Select(i => ToInterventionDto(i))
                    .FirstAsync(ct);

                // B3: Resolve patient name
                var patName = await dbContext
                    .PatientProfiles.AsNoTracking()
                    .Where(p => p.Id == intervention.PatientId)
                    .Select(p => (p.FirstName + " " + p.LastName).Trim())
                    .FirstOrDefaultAsync(ct);

                return dto with
                {
                    PatientName = patName,
                };
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    /// <summary>
    /// Hook de telemedicina: asistencia confirmada por el clínico
    /// (SPEC §22, D — AC-49): otorga <c>TELE_ATTEND</c> (+100, validated_by =
    /// clínico) y mueve la intervención a <c>in_progress</c>.
    /// </summary>
    public async Task<InterventionDto> MarkTeleAttendedAsync(
        Guid interventionId,
        Guid clinicianId,
        CancellationToken ct = default
    )
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var intervention =
                    await dbContext.Interventions.FirstOrDefaultAsync(
                        i => i.Id == interventionId,
                        ct
                    )
                    ?? throw new NotFoundException($"Intervención {interventionId} no encontrada.");

                var now = DateTime.UtcNow;
                intervention.Status = InterventionStatus.in_progress;
                intervention.UpdatedAt = now;

                // Otorgar TELE_ATTEND (+100, validated_by = clinicianId).
                var enrollmentId = await GetEnrollmentIdForPatientAsync(intervention.PatientId, ct);
                var awardResult = await AwardInterventionXpAsync(
                    enrollmentId,
                    intervention.Id,
                    XpRuleCodes.TeleAttend,
                    XpReason.TELE_ATTEND,
                    100,
                    validatedBy: clinicianId,
                    sourceRefType: "intervention",
                    ct
                );
                intervention.XpAwardedTotal += awardResult;

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                var dto = await dbContext
                    .Interventions.AsNoTracking()
                    .Where(i => i.Id == intervention.Id)
                    .Select(i => ToInterventionDto(i))
                    .FirstAsync(ct);

                // B3: Resolve patient name
                var patName = await dbContext
                    .PatientProfiles.AsNoTracking()
                    .Where(p => p.Id == intervention.PatientId)
                    .Select(p => (p.FirstName + " " + p.LastName).Trim())
                    .FirstOrDefaultAsync(ct);

                return dto with
                {
                    PatientName = patName,
                };
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    /// <summary>
    /// Hook de telemedicina: cumplimiento evaluado (SPEC §22, D — AC-49):
    /// otorga <c>TELE_COMPLY</c> (+50) y puede avanzar hacia
    /// <c>completed</c>.
    /// </summary>
    public async Task<InterventionDto> MarkTeleComplyAsync(
        Guid interventionId,
        CancellationToken ct = default
    )
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
            try
            {
                var intervention =
                    await dbContext.Interventions.FirstOrDefaultAsync(
                        i => i.Id == interventionId,
                        ct
                    )
                    ?? throw new NotFoundException($"Intervención {interventionId} no encontrada.");

                var now = DateTime.UtcNow;
                intervention.UpdatedAt = now;

                // Otorgar TELE_COMPLY (+50).
                var enrollmentId = await GetEnrollmentIdForPatientAsync(intervention.PatientId, ct);
                var awardResult = await AwardInterventionXpAsync(
                    enrollmentId,
                    intervention.Id,
                    XpRuleCodes.TeleComply,
                    XpReason.TELE_COMPLY,
                    50,
                    validatedBy: null,
                    sourceRefType: "intervention",
                    ct
                );
                intervention.XpAwardedTotal += awardResult;

                await dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                var dto = await dbContext
                    .Interventions.AsNoTracking()
                    .Where(i => i.Id == intervention.Id)
                    .Select(i => ToInterventionDto(i))
                    .FirstAsync(ct);

                // B3: Resolve patient name
                var patName = await dbContext
                    .PatientProfiles.AsNoTracking()
                    .Where(p => p.Id == intervention.PatientId)
                    .Select(p => (p.FirstName + " " + p.LastName).Trim())
                    .FirstOrDefaultAsync(ct);

                return dto with
                {
                    PatientName = patName,
                };
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
        });
    }

    /// <summary>
    /// Otorga XP de intervención en el libro mayor con el camino del catálogo.
    /// Devuelve los puntos otorgados (0 si la regla no está vigente o ya se
    /// otorgó — dedupe parcial).
    /// </summary>
    private async Task<int> AwardInterventionXpAsync(
        Guid enrollmentId,
        Guid interventionId,
        string ruleCode,
        XpReason reason,
        int fallbackBaseXp,
        Guid? validatedBy,
        string sourceRefType,
        CancellationToken ct
    )
    {
        var timezone = await dbContext.ProgramEnrollments.Where(e => e.Id == enrollmentId)
            .Select(e => e.Timezone).SingleAsync(ct);
        var rule = await ResolveActiveRuleTodayAsync(ruleCode, timezone, ct);
        if (rule is null)
        {
            return 0;
        }

        // Dedupe: ya otorgado para esta intervención y razón.
        var alreadyAwarded = await dbContext
            .XpLedgerEntries.AsNoTracking()
            .AnyAsync(
                x =>
                    x.EnrollmentId == enrollmentId
                    && x.SourceRefType == sourceRefType
                    && x.SourceRefId == interventionId
                    && x.Reason == reason,
                ct
            );
        if (alreadyAwarded)
        {
            return 0;
        }

        var patientMultiplier = await ResolvePatientMultiplierAsync(enrollmentId, ct);
        var effectiveMultiplier = rule.Multiplier * patientMultiplier;
        var total = (int)Math.Floor((rule.BaseXp ?? fallbackBaseXp) * effectiveMultiplier);
        var balance = await CurrentBalanceAsync(enrollmentId, ct);
        var now = DateTime.UtcNow;

        dbContext.XpLedgerEntries.Add(
            new XpLedgerEntry
            {
                Id = Guid.NewGuid(),
                EnrollmentId = enrollmentId,
                Amount = total,
                Reason = reason,
                SourceRefType = sourceRefType,
                SourceRefId = interventionId,
                RuleCode = rule.Code,
                MultiplierUsed = effectiveMultiplier,
                BalanceAfter = balance + total,
                AwardedAt = now,
                ValidatedBy = validatedBy,
                ValidatedAt = validatedBy is null ? null : now,
            }
        );

        return total;
    }

    /// <summary>
    /// Resuelve la inscripción activa del paciente (una por paciente, misma
    /// resolución que <see cref="GetEnrollmentIdForPatientAsync"/>).
    /// </summary>
    private async Task<Guid> GetEnrollmentIdForPatientAsync(Guid patientId, CancellationToken ct)
    {
        return await dbContext
            .ProgramEnrollments.Where(e =>
                e.PatientId == patientId && e.Status == ProgramEnrollmentStatus.Active
            )
            .OrderByDescending(e => e.CreatedAt)
            .Select(e => e.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Valida la transición de estado de una intervención (SPEC §22, D).
    /// </summary>
    private static bool IsValidInterventionTransition(
        InterventionStatus from,
        InterventionStatus to
    )
    {
        return from switch
        {
            InterventionStatus.detected => to
                is InterventionStatus.evaluated
                    or InterventionStatus.recommended
                    or InterventionStatus.accepted,
            InterventionStatus.evaluated => to
                is InterventionStatus.recommended
                    or InterventionStatus.in_progress
                    or InterventionStatus.reevaluation,
            InterventionStatus.recommended => to
                is InterventionStatus.accepted
                    or InterventionStatus.in_progress,
            InterventionStatus.accepted => to
                is InterventionStatus.in_progress
                    or InterventionStatus.reevaluation,
            InterventionStatus.in_progress => to
                is InterventionStatus.completed
                    or InterventionStatus.reevaluation,
            InterventionStatus.reevaluation => to
                is InterventionStatus.evaluated
                    or InterventionStatus.recommended
                    or InterventionStatus.completed,
            InterventionStatus.completed => false, // terminal
            _ => false,
        };
    }

    /// <summary>
    /// Pares (línea base, medición más reciente del período) para el motor de
    /// XP clínica: igual que <see cref="LoadClinicalIndicatorsAsync"/> pero
    /// conservando el id y el nombre de la métrica (necesarios para las filas
    /// de <c>app.clinical_xp_reviews</c> y su wire shape).
    /// </summary>
    private async Task<IReadOnlyList<ClinicalPeriodIndicator>> LoadClinicalPeriodIndicatorsAsync(
        Guid patientId,
        string timezone,
        DateOnly from,
        DateOnly to,
        CancellationToken ct
    )
    {
        var baselines = await dbContext
            .ClinicalBaselines.AsNoTracking()
            .Where(b => b.PatientId == patientId)
            .Select(b => new
            {
                b.MetricId,
                Code = b.Metric!.Code,
                Name = b.Metric.Name,
                b.Value,
                b.FavorableDirection,
            })
            .ToListAsync(ct);
        if (baselines.Count == 0)
        {
            return [];
        }

        var latestByMetric = await LoadLatestMeasurementPerMetricAsync(
            patientId,
            timezone,
            from,
            to,
            ct
        );

        return baselines
            .Where(b => latestByMetric.ContainsKey(b.MetricId))
            .Select(b => new ClinicalPeriodIndicator(
                b.MetricId,
                b.Code,
                b.Name,
                b.Value,
                latestByMetric[b.MetricId],
                b.FavorableDirection
            ))
            .ToList();
    }

    /// <summary>
    /// Otorga una XP de período en el libro mayor (SPEC §15, C.3/D para la
    /// clínica; SPEC §18, C para la nutrición semanal): resuelve la regla
    /// vigente del catálogo (sin regla activa NO otorga — el catálogo es la
    /// fuente de verdad de la XP de período), aplica <c>base_xp × multiplier ×
    /// multiplicador del paciente</c> y escribe la entrada con el
    /// <c>source_ref_type</c> del período (<c>'clinical_period'</c> o
    /// <c>'nutrition_period'</c>) y <c>source_ref_id = health_scores.id</c>. El
    /// dedupe parcial <c>(source_ref_type, source_ref_id, reason)</c> limita a
    /// un otorgamiento por regla y período (el pre-cheque lo evita sin depender
    /// de la excepción de BD). Cuando <paramref name="validatedBy"/> viene
    /// (aprobación de una significativa), fija <c>validated_by</c>/
    /// <c>validated_at</c>: la entrada cuenta en los totales de XP.
    /// Devuelve los puntos otorgados (0 = sin otorgamiento).
    /// </summary>
    private async Task<int> AwardPeriodXpAsync(
        Guid enrollmentId,
        string timezone,
        Guid healthScoreId,
        string ruleCode,
        XpReason reason,
        int fallbackBaseXp,
        Guid? validatedBy,
        CancellationToken ct,
        string sourceRefType = "clinical_period"
    )
    {
        var rule = await ResolveActiveRuleTodayAsync(ruleCode, timezone, ct);
        if (rule is null)
        {
            // Fallback documentado (SPEC §15, C.3 y §18, C): sin regla vigente
            // en el catálogo no hay otorgamiento de período (a diferencia de
            // las TASK_*, aquí NO hay comportamiento por defecto: el
            // otorgamiento ES la regla).
            return 0;
        }

        var alreadyAwarded = await dbContext
            .XpLedgerEntries.AsNoTracking()
            .AnyAsync(
                x =>
                    x.EnrollmentId == enrollmentId
                    && x.SourceRefType == sourceRefType
                    && x.SourceRefId == healthScoreId
                    && x.Reason == reason,
                ct
            );
        if (alreadyAwarded)
        {
            return 0;
        }

        // Multiplicador del paciente (SPEC §16, C.4): la XP de período (clínica
        // y nutrición semanal) también se multiplica mientras haya un
        // multiplicador vigente (vencido/null → 1.0 con reset lazy).
        var patientMultiplier = await ResolvePatientMultiplierAsync(enrollmentId, ct);
        var effectiveMultiplier = rule.Multiplier * patientMultiplier;
        var total = (int)Math.Floor((rule.BaseXp ?? fallbackBaseXp) * effectiveMultiplier);
        var balance = await CurrentBalanceAsync(enrollmentId, ct);
        var now = DateTime.UtcNow;

        dbContext.XpLedgerEntries.Add(
            new XpLedgerEntry
            {
                Id = Guid.NewGuid(),
                EnrollmentId = enrollmentId,
                Amount = total,
                Reason = reason,
                SourceRefType = sourceRefType,
                SourceRefId = healthScoreId,
                RuleCode = rule.Code,
                MultiplierUsed = effectiveMultiplier,
                BalanceAfter = balance + total,
                AwardedAt = now,
                // ValidatedBy/ValidatedAt solo en la aprobación de una regla con
                // requires_validation = true (CLINICAL_SIGNIFICANT). Las reglas
                // sin validación (IMPROVE/STABLE/ALL_UP y las NUTRITION_*) quedan
                // null y cuentan en los totales (SPEC §15, E).
                ValidatedBy = validatedBy,
                ValidatedAt = validatedBy is null ? null : now,
            }
        );

        return total;
    }

    private sealed record ClinicalPeriodIndicator(
        Guid MetricId,
        string MetricCode,
        string MetricName,
        decimal Baseline,
        decimal Current,
        FavorableDirection FavorableDirection
    );

    // ------------------------------------------------------- helpers del motor de puntajes

    /// <summary>
    /// Reúne los datos de ventana del Índice de Salud con queries set-based
    /// (sin N+1): check-ins, congelamientos consumidos, ejercicio, registros
    /// emocionales, hábitos de alimentación, líneas base + mediciones y pesos.
    /// </summary>
    private async Task<HealthScoreInput> BuildHealthScoreInputAsync(
        EnrollmentWindow enrollment,
        DateOnly periodStart,
        DateOnly periodEnd,
        CancellationToken ct
    )
    {
        var checkins = await dbContext
            .DailyCheckIns.AsNoTracking()
            .Where(c =>
                c.EnrollmentId == enrollment.EnrollmentId
                && c.LocalDate >= periodStart
                && c.LocalDate <= periodEnd
            )
            .Select(c => new { c.LocalDate, c.IsPerfectDay })
            .ToListAsync(ct);

        var consumedFreezeDates = await dbContext
            .StreakFreezes.AsNoTracking()
            .Where(f =>
                f.EnrollmentId == enrollment.EnrollmentId
                && f.Kind == StreakFreezeKind.Consumed
                && f.UsedOnLocalDate >= periodStart
                && f.UsedOnLocalDate <= periodEnd
            )
            .Select(f => f.UsedOnLocalDate!.Value)
            .Distinct()
            .ToListAsync(ct);

        var exerciseDays = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(t =>
                t.EnrollmentId == enrollment.EnrollmentId
                && t.TaskCode == TaskCode.ejercicio
                && t.LocalDate >= periodStart
                && t.LocalDate <= periodEnd
            )
            .Select(t => t.LocalDate)
            .Distinct()
            .CountAsync(ct);

        var moodScores = await dbContext
            .EmotionalRecords.AsNoTracking()
            .Where(r =>
                r.PatientId == enrollment.PatientId
                && r.RecordedLocalDate >= periodStart
                && r.RecordedLocalDate <= periodEnd
            )
            .Select(r => r.MoodScore)
            .ToListAsync(ct);

        var nutrition = await GetNutritionLogAsync(
            enrollment.PatientId,
            periodStart,
            periodEnd,
            ct
        );

        var clinicalIndicators = await LoadClinicalIndicatorsAsync(
            enrollment.PatientId,
            enrollment.Timezone,
            periodStart,
            periodEnd,
            ct
        );

        var weights = await LoadWeightsOrDefaultAsync(ct);

        // Estado por día del período (SPEC §13.4.1): perfecto > parcial >
        // rescatado (congelamiento consumido) > perdido.
        var days = new List<AdherenceDayStatus>();
        for (var date = periodStart; date <= periodEnd; date = date.AddDays(1))
        {
            var checkin = checkins.FirstOrDefault(c => c.LocalDate == date);
            if (checkin?.IsPerfectDay == true)
            {
                days.Add(AdherenceDayStatus.Perfect);
            }
            else if (checkin is not null)
            {
                days.Add(AdherenceDayStatus.Partial);
            }
            else if (consumedFreezeDates.Contains(date))
            {
                days.Add(AdherenceDayStatus.Rescued);
            }
            else
            {
                days.Add(AdherenceDayStatus.Missed);
            }
        }

        return new HealthScoreInput(
            weights,
            days,
            clinicalIndicators,
            nutrition,
            moodScores,
            exerciseDays,
            days.Count
        );
    }

    /// <summary>
    /// Hábitos de alimentación del período (SPEC §13.4.3). <c>app.habit_checks</c>
    /// / <c>app.habit_templates</c> aún no existen en el esquema (el módulo de
    /// hábitos no está implementado): la query es forward-compatible y ante
    /// tabla inexistente (42P01) devuelve null → <c>nutrition = 0</c> (default
    /// sin logs). Contrato provisional de columnas: <c>habit_checks(patient_id,
    /// habit_template_id, local_date, is_done)</c> y
    /// <c>habit_templates(id, category)</c> con <c>category = 'alimentacion'</c>.
    /// </summary>
    private async Task<NutritionLog?> GetNutritionLogAsync(
        Guid patientId,
        DateOnly from,
        DateOnly to,
        CancellationToken ct
    )
    {
        try
        {
            var rows = await dbContext
                .Database.SqlQueryRaw<NutritionCountRow>(
                    """
                    SELECT
                        COUNT(*) FILTER (WHERE h.is_done)::int AS "Achieved",
                        COUNT(*)::int AS "Total"
                    FROM app.habit_checks h
                    INNER JOIN app.habit_templates ht ON ht.id = h.habit_template_id
                    WHERE h.patient_id = {0}
                      AND h.local_date >= {1} AND h.local_date <= {2}
                      AND ht.category = 'alimentacion'
                    """,
                    patientId,
                    from,
                    to
                )
                .ToListAsync(ct);

            var row = rows.FirstOrDefault();
            return row is null ? null : new NutritionLog(row.Achieved, row.Total);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Tabla de hábitos aún no creada: sin logs → nutrition = 0 (§13.4.3).
            return null;
        }
    }

    /// <summary>
    /// Pares (línea base, medición más reciente del período) para el Índice de
    /// Salud: una sola query set para la última medición por métrica (sin N+1).
    /// </summary>
    private async Task<IReadOnlyList<ClinicalIndicator>> LoadClinicalIndicatorsAsync(
        Guid patientId,
        string timezone,
        DateOnly from,
        DateOnly to,
        CancellationToken ct
    )
    {
        var baselines = await dbContext
            .ClinicalBaselines.AsNoTracking()
            .Where(b => b.PatientId == patientId)
            .Select(b => new
            {
                b.MetricId,
                Code = b.Metric!.Code,
                b.Value,
                b.FavorableDirection,
            })
            .ToListAsync(ct);
        if (baselines.Count == 0)
        {
            return [];
        }

        var latestByMetric = await LoadLatestMeasurementPerMetricAsync(
            patientId,
            timezone,
            from,
            to,
            ct
        );
        if (latestByMetric.Count == 0)
        {
            return [];
        }

        return baselines
            .Where(b => latestByMetric.ContainsKey(b.MetricId))
            .Select(b => new ClinicalIndicator(
                b.Code,
                b.Value,
                latestByMetric[b.MetricId],
                b.FavorableDirection
            ))
            .ToList();
    }

    /// <summary>
    /// Indicadores de la semana para el Índice de Transformación (SPEC §13.5):
    /// líneas base con código de métrica y símbolo de unidad + última medición
    /// de la semana por métrica (una query set).
    /// </summary>
    private async Task<IReadOnlyList<TransformationIndicator>> LoadTransformationIndicatorsAsync(
        Guid patientId,
        string timezone,
        DateOnly from,
        DateOnly to,
        CancellationToken ct
    )
    {
        var baselines = await dbContext
            .ClinicalBaselines.AsNoTracking()
            .Where(b => b.PatientId == patientId)
            .Select(b => new
            {
                b.MetricId,
                Code = b.Metric!.Code,
                b.Value,
                Unit = b.Unit!.Symbol,
                b.FavorableDirection,
            })
            .ToListAsync(ct);
        if (baselines.Count == 0)
        {
            return [];
        }

        var latestByMetric = await LoadLatestMeasurementPerMetricAsync(
            patientId,
            timezone,
            from,
            to,
            ct
        );

        return baselines
            .Where(b => latestByMetric.ContainsKey(b.MetricId))
            .Select(b => new TransformationIndicator(
                b.Code,
                b.Value,
                latestByMetric[b.MetricId],
                b.Unit,
                b.FavorableDirection
            ))
            .ToList();
    }

    /// <summary>
    /// Última medición por métrica en la ventana (fechas locales → instantes
    /// UTC por la zona del paciente). Una sola query agrupada (sin N+1).
    /// </summary>
    private async Task<Dictionary<Guid, decimal>> LoadLatestMeasurementPerMetricAsync(
        Guid patientId,
        string timezone,
        DateOnly from,
        DateOnly to,
        CancellationToken ct
    )
    {
        var tz = ResolveTimeZone(timezone);
        var fromUtc = LocalDateToUtcStart(from, tz);
        var toExclusiveUtc = LocalDateToUtcStart(to.AddDays(1), tz);

        var latest = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Where(m =>
                m.PatientId == patientId && m.ObservedAt >= fromUtc && m.ObservedAt < toExclusiveUtc
            )
            .GroupBy(m => m.MetricId)
            .Select(g =>
                g.OrderByDescending(m => m.ObservedAt)
                    .Select(m => new { m.MetricId, m.Value })
                    .FirstOrDefault()
            )
            .ToListAsync(ct);

        return latest.Where(x => x is not null).ToDictionary(x => x!.MetricId, x => x!.Value);
    }

    /// <summary>
    /// Última medición por código de métrica en la ventana de 90 días (fechas
    /// locales del paciente → instantes UTC por su zona IANA). Una sola query
    /// set (sin N+1). Devuelve el código de métrica mapeado a (valor, máx
    /// ObservedAt). Para RecentVitals (SPEC vital-signs-tracking) que consume el
    /// móvil: glucosa = glucose_fasting, enteros redondeados para fc/pa/spo2.
    /// </summary>
    private async Task<
        Dictionary<string, (decimal Value, DateTime ObservedAt)>
    > LoadLatestVitalsAsync(
        Guid patientId,
        string timezone,
        DateOnly todayLocalDate,
        CancellationToken ct
    )
    {
        var tz = ResolveTimeZone(timezone);
        var fromUtc = LocalDateToUtcStart(todayLocalDate.AddDays(-89), tz);
        var toExclusiveUtc = LocalDateToUtcStart(todayLocalDate.AddDays(1), tz);

        var latest = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Where(m =>
                m.PatientId == patientId && m.ObservedAt >= fromUtc && m.ObservedAt < toExclusiveUtc
            )
            .GroupBy(m => m.MetricId)
            .Select(g =>
                g.OrderByDescending(m => m.ObservedAt)
                    .Select(m => new
                    {
                        m.MetricId,
                        Code = m.Metric!.Code,
                        m.Value,
                        m.ObservedAt,
                    })
                    .FirstOrDefault()
            )
            .ToListAsync(ct);

        return latest
            .Where(x => x is not null)
            .ToDictionary(x => x!.Code, x => (x!.Value, x!.ObservedAt));
    }

    /// <summary>
    /// Pesos del Índice de Salud; si la tabla está vacía (seed no corrido), se
    /// usan los defaults de la SPEC §13.1.1 (0.30/0.30/0.20/0.10/0.10) para que
    /// el ponderado nunca quede en cero por configuración.
    /// </summary>
    private async Task<IReadOnlyList<ScoreWeight>> LoadWeightsOrDefaultAsync(CancellationToken ct)
    {
        var weights = await dbContext
            .HealthScoreWeights.AsNoTracking()
            .Select(w => new ScoreWeight(w.Dimension, w.Weight))
            .ToListAsync(ct);
        return weights.Count == 0 ? DefaultWeights : weights;
    }

    private static readonly IReadOnlyList<ScoreWeight> DefaultWeights =
    [
        new(ScoreDimension.adherence, 0.30m),
        new(ScoreDimension.clinical, 0.30m),
        new(ScoreDimension.nutrition, 0.20m),
        new(ScoreDimension.psychology, 0.10m),
        new(ScoreDimension.exercise, 0.10m),
    ];

    private static readonly HashSet<string> ClinicianRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Physician",
        "Nutritionist",
        "Psychologist",
        "ClinicalDirector",
        "Admin",
    };

    /// <summary>
    /// Semana vigente de la inscripción (SPEC §13.2): la semana
    /// <c>program_enrollments.current_week_number</c>, o la más reciente
    /// <c>Completed</c> cuando la actual ya pasó (el avance crea la semana
    /// siguiente al completar la anterior). NUNCA la semana de mayor número:
    /// las semanas futuras nacen <c>Locked</c> y su ventana aún no tiene datos.
    /// </summary>
    private async Task<ProgramWeek?> ResolveLatestWeekAsync(Guid enrollmentId, CancellationToken ct)
    {
        var currentWeekNumber = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Id == enrollmentId)
            .Select(e => (int?)e.CurrentWeekNumber)
            .FirstOrDefaultAsync(ct);
        if (currentWeekNumber is null)
        {
            return null;
        }

        return await dbContext
            .ProgramWeeks.AsNoTracking()
            .Where(w => w.EnrollmentId == enrollmentId && w.WeekNumber <= currentWeekNumber)
            .OrderByDescending(w => w.WeekNumber)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Fila del período anterior persistido de un paciente (la que alimenta
    /// <c>score_previous</c> y <c>dimensions_previous</c>): la de mayor
    /// <c>period_end</c> estrictamente anterior al inicio del período actual,
    /// proyectada completa (total + 5 dimensiones). Una sola query indexada
    /// <c>(patient_id, period_end DESC)</c>; null en el primer cómputo.
    /// </summary>
    private Task<HealthScore?> LoadPreviousScoreRowAsync(
        Guid patientId,
        DateOnly periodStart,
        CancellationToken ct
    ) =>
        dbContext
            .HealthScores.AsNoTracking()
            .Where(h => h.PatientId == patientId && h.PeriodEnd < periodStart)
            .OrderByDescending(h => h.PeriodEnd)
            .FirstOrDefaultAsync(ct);

    private static HealthScoreDto ToHealthScoreDto(HealthScore h, HealthScore? previousRow = null)
    {
        // Integridad del par (previous, dimensions_previous): el escalar
        // previous sale del ScorePrevious ALMACENADO de la fila actual (fijo
        // en su cómputo), mientras la fila previa se relee VIVA (max
        // period_end). Tras un backfill, borrado o recálculo de un período
        // anterior pueden describir filas DISTINTAS → las dimensiones solo se
        // exponen cuando la fila releída coincide en Score con el valor
        // almacenado; si no, null (par incoherente).
        var previousDimensions =
            previousRow is not null && previousRow.Score == h.ScorePrevious
                ? new HealthScoreDimensionsDto(
                    previousRow.ScoreAdherence,
                    previousRow.ScoreClinical,
                    previousRow.ScoreNutrition,
                    previousRow.ScorePsychology,
                    previousRow.ScoreExercise
                )
                : null;

        return new HealthScoreDto(
            h.Score,
            h.ScorePrevious,
            h.Trend.ToString(),
            new HealthScoreDimensionsDto(
                h.ScoreAdherence,
                h.ScoreClinical,
                h.ScoreNutrition,
                h.ScorePsychology,
                h.ScoreExercise
            ),
            previousDimensions
        );
    }

    private static TransformationScoreDto ToTransformationScoreDto(TransformationScore t)
    {
        var detail =
            t.Detail.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<Dictionary<string, IndicatorDetailDto>>(
                    t.Detail.GetRawText()
                ) ?? new Dictionary<string, IndicatorDetailDto>()
                : new Dictionary<string, IndicatorDetailDto>();

        return new TransformationScoreDto(
            t.Score,
            t.ScorePrevious,
            t.OverallTrend.ToString(),
            t.WeekNumber,
            detail
        );
    }

    private static IndicatorDetailDto ToIndicatorDetailDto(TransformationIndicatorScore s) =>
        new(s.Baseline, s.Current, s.Unit, s.Delta, s.DeltaPct, s.Favorable, s.Score);

    private static ScoreTrend DeriveTrend(int current, int? previous) =>
        previous is null || current == previous ? ScoreTrend.stable
        : current > previous ? ScoreTrend.up
        : ScoreTrend.down;

    private static TimeZoneInfo ResolveTimeZone(string timezone)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timezone);
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.Utc;
        }
        catch (InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    /// <summary>
    /// Convierte una fecha local del paciente al instante UTC de su inicio
    /// (medianoche local), respetando DST de la zona IANA.
    /// </summary>
    private static DateTime LocalDateToUtcStart(DateOnly date, TimeZoneInfo tz) =>
        XpRuleTimeline.StartOfDayUtc(date, tz);

    private sealed record EnrollmentWindow(Guid EnrollmentId, Guid PatientId, string Timezone);

    private sealed record NutritionCountRow(int Achieved, int Total);

    private async Task EnsureEnrollmentExistsAsync(Guid enrollmentId, CancellationToken ct)
    {
        var exists = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .AnyAsync(e => e.Id == enrollmentId, ct);
        if (!exists)
        {
            throw new NotFoundException($"Inscripción {enrollmentId} no encontrada.");
        }
    }

    /// <inheritdoc/>
    public async Task<EnrollmentWeekDetailDto?> GetEnrollmentWeekDetailAsync(
        Guid enrollmentId,
        int weekNumber,
        Guid clinicianUserId,
        CancellationToken ct
    )
    {
        // 1. Cargar inscripción (404 si no existe).
        var enrollment = await GetEnrollmentAsync(enrollmentId, ct);
        if (enrollment is null)
        {
            return null;
        }

        // 2. Scoping clínico (T-81): se aplica en la capa API vía
        //    IProgramActorContext.ActorScopedToEnrollmentAsync (guardia del
        //    endpoint GET /enrollments/{id}/week/{n}); aquí solo se calcula el
        //    detalle de la inscripción ya autorizada.

        // 3. Cargar la semana del programa (404 si no existe).
        var week = await dbContext
            .ProgramWeeks.AsNoTracking()
            .FirstOrDefaultAsync(
                w => w.EnrollmentId == enrollmentId && w.WeekNumber == weekNumber,
                ct
            );

        if (week is null)
        {
            return null;
        }

        // 4. Parsear tasks_snapshot jsonb → agrupar por weekday.
        //    Fallback: si el snapshot está vacío (inscripciones viejas creadas
        //    antes de que la plantilla tuviera DayTemplates), cargar las tareas
        //    actuales de la plantilla directamente.
        var snapshotTasks = ParseSnapshot(week.TasksSnapshot);
        if (snapshotTasks.Count == 0)
        {
            snapshotTasks = ParseSnapshot(await BuildSnapshotFromTemplateAsync(enrollment.TemplateId, weekNumber, ct));
        }

        // 5. Query task_completions para la ventana [weekStart, weekEnd].
        var completions = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc =>
                tc.EnrollmentId == enrollmentId
                && tc.LocalDate >= week.WeekStartDateLocal
                && tc.LocalDate <= week.WeekEndDateLocal
            )
            .Select(tc => new
            {
                tc.LocalDate,
                tc.TaskCode,
                tc.PointsAwarded,
                tc.CompletedAt,
                tc.DetailSnapshot,
            })
            .ToListAsync(ct);

        var completionsLookup = completions.ToDictionary(
            c => (c.LocalDate, TaskCode: c.TaskCode.ToString()),
            c => new { c.PointsAwarded, c.CompletedAt, c.DetailSnapshot }
        );

        // 6. Query daily_checkins para la ventana.
        var checkins = await dbContext
            .DailyCheckIns.AsNoTracking()
            .Where(ci =>
                ci.EnrollmentId == enrollmentId
                && ci.LocalDate >= week.WeekStartDateLocal
                && ci.LocalDate <= week.WeekEndDateLocal
            )
            .Select(ci => new
            {
                ci.LocalDate,
                ci.TotalPoints,
                ci.BonusAwarded,
                ci.IsPerfectDay,
            })
            .ToListAsync(ct);

        var checkinsLookup = checkins.ToDictionary(ci => ci.LocalDate, ci => ci);

        var effectiveDays = new Dictionary<DateOnly, ProgramContentResolution>();
        if (effectiveStore is not null && effectiveResolver is not null)
        {
            var data = await effectiveStore.LoadAsync([enrollment.Id], week.WeekStartDateLocal, week.WeekEndDateLocal, ct);
            effectiveDays = effectiveResolver.ResolveRange(data, data.Enrollments.Single(e => e.Id == enrollment.Id),
                week.WeekStartDateLocal, week.WeekEndDateLocal, ct).ToDictionary(d => d.Date, ProgramContentResolver.ToProgramResolution);
        }
        else if (_programContentResolver is not null)
            effectiveDays = (await _programContentResolver.ResolveRangeAsync(enrollment.PatientId,
                week.WeekStartDateLocal, week.WeekEndDateLocal, ct)).ToDictionary(d => d.Key, d => d.Value);
        var effectiveRoutineIds = effectiveDays.Values.Where(d => d.ExerciseRoutineId.HasValue).Select(d => d.ExerciseRoutineId!.Value).Distinct().ToArray();
        var effectivePlanIds = effectiveDays.Values.Where(d => d.NutritionPlanId.HasValue).Select(d => d.NutritionPlanId!.Value).Distinct().ToArray();
        var effectivePodcastIds = effectiveDays.Values.Where(d => d.PodcastMediaId.HasValue).Select(d => d.PodcastMediaId!.Value).Distinct().ToArray();
        var routineNames = await dbContext.ExerciseRoutines.AsNoTracking().Where(r => effectiveRoutineIds.Contains(r.Id))
            .Select(r => new { r.Id, r.Name }).ToDictionaryAsync(r => r.Id, r => r.Name, ct);
        var planNames = await dbContext.NutritionPlans.AsNoTracking().Where(p => effectivePlanIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name }).ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        var podcastNames = await dbContext.MediaItems.AsNoTracking().Where(m => effectivePodcastIds.Contains(m.Id))
            .Select(m => new { m.Id, m.Title }).ToDictionaryAsync(m => m.Id, m => m.Title, ct);

        // 7. Resolver contenido activo (plan/rutina) al inicio de la semana.
        EnrollmentWeekContentRef? planRef = null;
        EnrollmentWeekContentRef? routineRef = null;
        string? routineDetailText = null;
        string? planDetailText = null;

        if (effectiveDays.Count == 0 && _programContentResolver is not null)
        {
            var contentResolution = await _programContentResolver.ResolveAsync(
                enrollment.PatientId,
                week.WeekStartDateLocal,
                ct
            );

            if (contentResolution?.NutritionPlanId is { } planId)
            {
                var plan = await dbContext
                    .NutritionPlans.AsNoTracking()
                    .Where(p => p.Id == planId)
                    .Select(p => new { p.Name, p.Description })
                    .FirstOrDefaultAsync(ct);
                if (plan is not null)
                {
                    planRef = new EnrollmentWeekContentRef(planId, plan.Name);
                    planDetailText = plan.Description;
                }
            }

            if (contentResolution?.ExerciseRoutineId is { } routineId)
            {
                var routine = await dbContext
                    .ExerciseRoutines.AsNoTracking()
                    .Where(r => r.Id == routineId)
                    .Select(r => new
                    {
                        r.Name,
                        r.TargetMuscles,
                        r.Category,
                    })
                    .FirstOrDefaultAsync(ct);
                if (routine is not null)
                {
                    routineRef = new EnrollmentWeekContentRef(routineId, routine.Name);
                    routineDetailText = !string.IsNullOrWhiteSpace(routine.TargetMuscles)
                        ? routine.TargetMuscles
                        : routine.Category.ToString();
                }
            }
        }

        // 8. Construir días: iterar las 7 fechas de la semana.
        var days = new List<EnrollmentWeekDayDto>(7);
        for (
            var date = week.WeekStartDateLocal;
            date <= week.WeekEndDateLocal;
            date = date.AddDays(1)
        )
        {
            if (effectiveDays.Count > 0 && !effectiveDays.ContainsKey(date)) continue;
            var weekday = ToIsoWeekday(date);
            var dayLabel = EnrollmentWeekTaskLabels.DayLabel(weekday);

            var isRest = effectiveDays.GetValueOrDefault(date)?.Rest == true
                || snapshotTasks.Any(t => t.Weekday == weekday && t.TaskCode == "ejercicio" && t.Rest == true);
            var scheduled = ProgramDayMissionPolicy.ForDay(snapshotTasks, weekday, isRest);

            var maxPoints = scheduled.Sum(t => t.Points);

            var dayTasks = new List<EnrollmentWeekTaskDto>(scheduled.Count);
            foreach (var task in scheduled)
            {
                var taskCode = task.TaskCode;
                var taskLabel = EnrollmentWeekTaskLabels.TaskLabel(taskCode);

                var completed = completionsLookup.TryGetValue((date, taskCode), out var completion);

                Guid? contentRefId = null;
                string? contentName = null;
                string? detailText = null;
                bool? rest = null;
                string? source = null;
                Guid? sourcePrescriptionId = null;

                if (effectiveDays.TryGetValue(date, out var effective))
                {
                    switch (taskCode)
                    {
                        case "podcast":
                            contentRefId = effective.PodcastMediaId; source = effective.PodcastSource;
                            contentName = contentRefId.HasValue ? podcastNames.GetValueOrDefault(contentRefId.Value) : null;
                            break;
                        case "ejercicio":
                            contentRefId = effective.ExerciseRoutineId; rest = effective.Rest; source = effective.RoutineSource;
                            contentName = contentRefId.HasValue ? routineNames.GetValueOrDefault(contentRefId.Value) : null;
                            break;
                        case "nut":
                            contentRefId = effective.NutritionPlanId; sourcePrescriptionId = effective.SourcePrescriptionId; source = effective.NutritionSource;
                            contentName = sourcePrescriptionId.HasValue ? "Plan nutricional" : contentRefId.HasValue ? planNames.GetValueOrDefault(contentRefId.Value) : null;
                            break;
                    }
                }
                else if (string.Equals(taskCode, "ejercicio", StringComparison.OrdinalIgnoreCase))
                {
                    var activeRoutineId = task.RoutineId ?? routineRef?.Id;
                    if (activeRoutineId is { } rId)
                    {
                        contentRefId = rId;
                        if (task.RoutineId is not null)
                        {
                            var r = await dbContext
                                .ExerciseRoutines.AsNoTracking()
                                .Where(x => x.Id == rId)
                                .Select(x => new
                                {
                                    x.Name,
                                    x.TargetMuscles,
                                    x.Category,
                                })
                                .FirstOrDefaultAsync(ct);
                            if (r is not null)
                            {
                                contentName = r.Name;
                                detailText = !string.IsNullOrWhiteSpace(r.TargetMuscles)
                                    ? r.TargetMuscles
                                    : r.Category.ToString();
                            }
                        }
                        else if (routineRef is not null)
                        {
                            contentName = routineRef.Name;
                            detailText = routineDetailText;
                        }
                    }
                }
                else if (string.Equals(taskCode, "nut", StringComparison.OrdinalIgnoreCase))
                {
                    var activePlanId = task.NutritionPlanId ?? planRef?.Id;
                    if (activePlanId is { } pId)
                    {
                        contentRefId = pId;
                        if (task.NutritionPlanId is not null)
                        {
                            var p = await dbContext
                                .NutritionPlans.AsNoTracking()
                                .Where(x => x.Id == pId)
                                .Select(x => new { x.Name, x.Description })
                                .FirstOrDefaultAsync(ct);
                            if (p is not null)
                            {
                                contentName = p.Name;
                                detailText = p.Description;
                            }
                        }
                        else if (planRef is not null)
                        {
                            contentName = planRef.Name;
                            detailText = planDetailText;
                        }
                    }
                }
                else if (string.Equals(taskCode, "podcast", StringComparison.OrdinalIgnoreCase))
                {
                    if (task.MediaId is { } mId)
                    {
                        contentRefId = mId;
                        var m = await dbContext
                            .MediaItems.AsNoTracking()
                            .Where(x => x.Id == mId)
                            .Select(x => new { x.Title, x.Author })
                            .FirstOrDefaultAsync(ct);
                        if (m is not null)
                        {
                            contentName = m.Title;
                            detailText = m.Author;
                        }
                    }
                }

                var historical = taskCode == "ejercicio" ? CompletedExerciseDetail.Read(completion?.DetailSnapshot) : null;
                if (historical is not null)
                { contentRefId = historical.RoutineId; contentName = historical.Name; detailText = null; source = "completion"; rest = false; }
                dayTasks.Add(
                    new EnrollmentWeekTaskDto(
                        TaskCode: taskCode,
                        TaskLabel: taskLabel,
                        Points: completed && completion is not null ? completion.PointsAwarded : 0,
                        ScheduledPoints: task.Points,
                        Status: completed ? "completed" : "pending",
                        CompletedAt: completed && completion is not null
                            ? completion.CompletedAt
                            : null,
                        ContentRefId: contentRefId,
                        ContentName: contentName,
                        DetailText: detailText, Rest: rest, Source: source, SourcePrescriptionId: sourcePrescriptionId,
                        DetailSnapshot: taskCode == "ejercicio" ? completion?.DetailSnapshot : null
                    )
                );
            }

            var hasCheckin = checkinsLookup.TryGetValue(date, out var checkin);
            var totalPoints = hasCheckin && checkin is not null ? checkin.TotalPoints : 0;
            var bonusAwarded = hasCheckin && checkin is not null ? checkin.BonusAwarded : 0;
            var isPerfectDay = hasCheckin && checkin is not null && checkin.IsPerfectDay;

            days.Add(
                new EnrollmentWeekDayDto(
                    LocalDate: date,
                    Weekday: weekday,
                    DayLabel: dayLabel,
                    IsPerfectDay: isPerfectDay,
                    TotalPoints: totalPoints,
                    MaxPoints: maxPoints,
                    BonusAwarded: bonusAwarded,
                    Tasks: dayTasks,
                    Rest: isRest ? true : null
                )
            );
        }

        return new EnrollmentWeekDetailDto(
            WeekNumber: week.WeekNumber,
            WeekStartDateLocal: week.WeekStartDateLocal,
            WeekEndDateLocal: week.WeekEndDateLocal,
            NutritionPlan: planRef,
            ExerciseRoutine: routineRef,
            Days: days
        );
    }

    // ---------------------------------------------------------------- Catálogo clínico (línea base)

    /// <inheritdoc />
    public async Task<IReadOnlyList<MeasurementMetric>> ListClinicalMetricsAsync(
        CancellationToken ct = default
    )
    {
        return await dbContext
            .MeasurementMetrics.AsNoTracking()
            .Include(m => m.DefaultUnit)
            .Where(m => m.IsActive)
            .OrderBy(m => m.Name)
            .ToListAsync(ct);
    }

    // ---------------------------------------------------------------- Libro mayor de XP (TASK-04)

    public async Task<(IReadOnlyList<XpLedgerEntry> Entries, int Total)> GetXpLedgerPageAsync(
        Guid enrollmentId,
        int page,
        int pageSize,
        CancellationToken ct = default
    )
    {
        var query = dbContext
            .XpLedgerEntries.AsNoTracking()
            .Where(e => e.EnrollmentId == enrollmentId);

        var total = await query.CountAsync(ct);

        var entries = await query
            .OrderByDescending(e => e.AwardedAt)
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 100))
            .ToListAsync(ct);

        return (entries, total);
    }

    /// <summary>Lunes = 1 … Domingo = 7 (mismo índice que NutritionPlanDay).</summary>
    private static short ToIsoWeekday(DateOnly date) => (short)(((int)date.DayOfWeek + 6) % 7 + 1);

    /// <summary>
    /// Fecha local de hoy del paciente desde su zona IANA. Fallback a UTC si la
    /// zona no está disponible en el SO (Windows mapea las IANA comunes).
    /// </summary>
    private static DateOnly PatientLocalToday(string timezone, DateTime? utcNow = null)
    {
        var instant = utcNow ?? DateTime.UtcNow;
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(timezone);
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(instant, tz));
        }
        catch (TimeZoneNotFoundException)
        {
            return DateOnly.FromDateTime(instant.Date);
        }
    }

    /// <summary>
    /// Racha efectiva a la fecha de lectura: el escalar almacenado solo es válido
    /// si el último día calificado (LastActiveDate) es HOY o AYER local — la misma
    /// regla que ComputeStreakRuns. Días perdidos posteriores rompen la racha (0).
    /// </summary>
    internal static int EffectiveCurrentStreak(
        int storedCurrent,
        DateOnly? lastActiveDate,
        DateOnly todayLocal
    ) => lastActiveDate is { } last && last >= todayLocal.AddDays(-1) ? storedCurrent : 0;

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    // ===================== ERP Gamificación (SPEC §23) =====================

    /// <summary>Inicio ISO de la semana que contiene <paramref name="date"/>.</summary>
    private static DateOnly ErpWeekStart(DateOnly date)
    {
        var dayOfWeek = ((int)date.DayOfWeek + 6) % 7; // Mon=0..Sun=6
        return date.AddDays(-dayOfWeek);
    }

    /// <summary>Fecha local hace 30 días (para evolución).</summary>
    private static DateOnly Erp30DaysAgo(DateOnly today) => today.AddDays(-30);

    /// <summary>
    /// Bucket labels para distribución de rachas.
    /// </summary>
    private static readonly ErpStreakBucket[] ErpStreakBuckets =
    [
        new("0-3", 0),
        new("4-7", 0),
        new("8-14", 0),
        new("15-21", 0),
        new("22+", 0),
    ];

    private static int ErpStreakBucketIndex(int streak) =>
        streak switch
        {
            <= 3 => 0,
            <= 7 => 1,
            <= 14 => 2,
            <= 21 => 3,
            _ => 4,
        };

    /// <summary>Dashboard ERP del monitoreo comunitario (SPEC §23, AC-50).</summary>
    public async Task<ProgramErpDashboardDto> GetErpDashboardAsync(CancellationToken ct = default)
    {
        var today = PatientLocalToday(configuration["Program:DefaultTimezone"] ?? "America/Bogota");
        var weekStart = ErpWeekStart(today);
        var today30 = Erp30DaysAgo(today);

        // Active enrollments + patients for name resolution
        var activeEnrollments = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Status == ProgramEnrollmentStatus.Active)
            .Select(e => new
            {
                e.Id,
                e.PatientId,
                e.CurrentWeekNumber,
                e.StartLocalDate,
            })
            .ToListAsync(ct);

        var patientIds = activeEnrollments.Select(e => e.PatientId).Distinct().ToList();
        var patientNames = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => patientIds.Contains(p.Id))
            .Select(p => new { p.Id, Name = (p.FirstName + " " + p.LastName).Trim() })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);

        string Name(Guid id) => patientNames.TryGetValue(id, out var n) ? n : "Persona";

        var enrollmentIds = activeEnrollments.Select(e => e.Id).ToList();

        // Adherencia global hoy: tareas completadas hoy / tareas programadas hoy
        var todayTaskCount = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc => enrollmentIds.Contains(tc.EnrollmentId) && tc.LocalDate == today)
            .CountAsync(ct);
        var todayWeekday = ToIsoWeekday(today);
        var activeWeekSnapshots = await dbContext
            .ProgramWeeks.AsNoTracking()
            .Where(w =>
                enrollmentIds.Contains(w.EnrollmentId) && w.Status == ProgramWeekStatus.Active
            )
            .Select(w => w.TasksSnapshot)
            .ToListAsync(ct);
        var todayScheduledCount = activeWeekSnapshots
            .Where(s => s.ValueKind == System.Text.Json.JsonValueKind.Array)
            .Sum(s => ParseSnapshot(s).Count(t => t.Weekday == todayWeekday));
        var adherenceGlobalHoy =
            todayScheduledCount > 0
                ? Math.Round((decimal)todayTaskCount / todayScheduledCount * 100, 1)
                : 0m;

        // XP semana (Fast-path CQRS desde app.program_daily_metrics acotado por fecha con fallback OLTP)
        var xpSemanaRollup = await dbContext
            .ProgramDailyMetrics.AsNoTracking()
            .Where(m =>
                (m.MetricKey == "xp_total_daily" || m.MetricKey == "xp_awarded_by_reason")
                && m.MetricDate >= weekStart
                && m.MetricDate <= today
            )
            .SumAsync(m => (long?)m.TotalValue, ct);

        int xpSemana;
        if (xpSemanaRollup is not null && xpSemanaRollup > 0)
        {
            xpSemana = (int)xpSemanaRollup.Value;
        }
        else
        {
            var weekStartUtc = DateTime.SpecifyKind(
                weekStart.ToDateTime(TimeOnly.MinValue),
                DateTimeKind.Utc
            );
            xpSemana = await dbContext
                .XpLedgerEntries.AsNoTracking()
                .Where(x => enrollmentIds.Contains(x.EnrollmentId) && x.AwardedAt >= weekStartUtc)
                .SumAsync(x => x.Amount, ct);
        }

        // Pacientes racha > 7 y en riesgo (racha = 0) con la racha EFECTIVA:
        // el escalar solo vale si el último día calificado es hoy/ayer local
        // (misma regla que ComputeStreakRuns). Una sola lectura de rachas para
        // ambos KPIs; solo cuentan inscripciones con fila de StreakState
        // (semántica idéntica a los counts anteriores).
        var streakRows = await dbContext
            .StreakStates.AsNoTracking()
            .Where(s => enrollmentIds.Contains(s.EnrollmentId))
            .Select(s => new { s.CurrentStreak, s.LastActiveDate })
            .ToListAsync(ct);
        var pacientesRachaGt7 = streakRows.Count(s =>
            EffectiveCurrentStreak(s.CurrentStreak, s.LastActiveDate, today) > 7
        );

        var enRiesgo = streakRows.Count(s =>
            EffectiveCurrentStreak(s.CurrentStreak, s.LastActiveDate, today) == 0
        );

        // Adherencia por misión hoy
        var todayCheckins = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc => enrollmentIds.Contains(tc.EnrollmentId) && tc.LocalDate == today)
            .GroupBy(tc => tc.TaskCode)
            .Select(g => new { Code = g.Key.ToString(), Count = g.Count() })
            .ToListAsync(ct);
        var scheduledPerMission = activeWeekSnapshots
            .Where(s => s.ValueKind == System.Text.Json.JsonValueKind.Array)
            .SelectMany(s => ParseSnapshot(s))
            .Where(t => t.Weekday == todayWeekday)
            .GroupBy(t => t.TaskCode)
            .Select(g => new { Code = g.Key, Count = g.Count() })
            .ToList();

        var missionLookup = scheduledPerMission.ToDictionary(m => m.Code, m => m.Count);
        var completedLookup = todayCheckins.ToDictionary(m => m.Code, m => m.Count);
        var allMissionCodes = missionLookup.Keys.Union(completedLookup.Keys).Distinct().ToList();
        var adherenciaPorMision = allMissionCodes
            .Select(code =>
            {
                var total = missionLookup.GetValueOrDefault(code, 0);
                var completed = completedLookup.GetValueOrDefault(code, 0);
                return new ErpMissionAdherence(
                    code,
                    completed,
                    total,
                    total > 0 ? Math.Round((decimal)completed / total * 100, 1) : 0m
                );
            })
            .ToList();

        // Distribución de rachas
        var streakValues = await dbContext
            .StreakStates.AsNoTracking()
            .Where(s => enrollmentIds.Contains(s.EnrollmentId))
            .Select(s => s.CurrentStreak)
            .ToListAsync(ct);
        var buckets = ErpStreakBuckets.Select(b => new ErpStreakBucket(b.Label, 0)).ToArray();
        foreach (var s in streakValues)
        {
            buckets[ErpStreakBucketIndex(s)] = buckets[ErpStreakBucketIndex(s)] with
            {
                Count = buckets[ErpStreakBucketIndex(s)].Count + 1,
            };
        }

        // XP por categoría (Fast-path CQRS desde app.program_daily_metrics con fallback OLTP)
        var rollupXpCategoryData = await dbContext
            .ProgramDailyMetrics.AsNoTracking()
            .Where(m => m.MetricKey == "xp_awarded_by_reason")
            .GroupBy(m => m.DimensionKey)
            .Select(g => new
            {
                Reason = g.Key ?? string.Empty,
                Total = (int)g.Sum(m => m.TotalValue),
            })
            .ToListAsync(ct);

        List<ErpXpByCategory> xpByCategory;
        if (rollupXpCategoryData.Count > 0)
        {
            xpByCategory = rollupXpCategoryData
                .Select(x => new ErpXpByCategory(x.Reason, x.Total))
                .OrderByDescending(x => x.Total)
                .ToList();
        }
        else
        {
            var xpByCategoryRaw = await dbContext
                .XpLedgerEntries.AsNoTracking()
                .Where(x => enrollmentIds.Contains(x.EnrollmentId))
                .GroupBy(x => x.Reason)
                .Select(g => new { Reason = g.Key, Total = g.Sum(x => x.Amount) })
                .ToListAsync(ct);
            xpByCategory = xpByCategoryRaw
                .Select(x => new ErpXpByCategory(x.Reason.ToString(), x.Total))
                .OrderByDescending(x => x.Total)
                .ToList();
        }

        // Evolución 30 días optimizada (O(1) con tabla pre-agregada + fallback en 1 sola query agrupada)
        var completionsByDate = await dbContext
            .ProgramDailyMetrics.AsNoTracking()
            .Where(m =>
                m.MetricKey == "tasks_completed_today"
                && m.MetricDate >= today30
                && m.MetricDate <= today
            )
            .ToDictionaryAsync(m => m.MetricDate, m => (int)m.TotalCount, ct);

        if (completionsByDate.Count == 0 && enrollmentIds.Count > 0)
        {
            completionsByDate = await dbContext
                .TaskCompletions.AsNoTracking()
                .Where(tc =>
                    enrollmentIds.Contains(tc.EnrollmentId)
                    && tc.LocalDate >= today30
                    && tc.LocalDate <= today
                )
                .GroupBy(tc => tc.LocalDate)
                .Select(g => new { Date = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Date, x => x.Count, ct);
        }

        var evolucion30 = new List<ErpDailyAdherence>();
        for (var d = today30; d <= today; d = d.AddDays(1))
        {
            var dayCompleted = completionsByDate.GetValueOrDefault(d, 0);
            var dayWeekday = ToIsoWeekday(d);
            var dayScheduled = activeWeekSnapshots
                .Where(s => s.ValueKind == System.Text.Json.JsonValueKind.Array)
                .Sum(s => ParseSnapshot(s).Count(t => t.Weekday == dayWeekday));
            var pct =
                dayScheduled > 0 ? Math.Round((decimal)dayCompleted / dayScheduled * 100, 1) : 0m;
            evolucion30.Add(new ErpDailyAdherence(d, pct));
        }

        // Top 5 leaderboard
        var leaderboardData = await dbContext
            .XpLedgerEntries.AsNoTracking()
            .Where(x => enrollmentIds.Contains(x.EnrollmentId))
            .GroupBy(x => x.EnrollmentId)
            .Select(g => new { EnrollmentId = g.Key, Xp = g.Sum(x => x.Amount) })
            .OrderByDescending(x => x.Xp)
            .Take(5)
            .ToListAsync(ct);
        var top5EnrollmentIds = leaderboardData.Select(x => x.EnrollmentId).ToList();
        var top5Streaks = await dbContext
            .StreakStates.AsNoTracking()
            .Where(s => top5EnrollmentIds.Contains(s.EnrollmentId))
            .Select(s => new { s.EnrollmentId, s.CurrentStreak })
            .ToDictionaryAsync(s => s.EnrollmentId, s => s.CurrentStreak, ct);
        var top5Totals = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc => top5EnrollmentIds.Contains(tc.EnrollmentId))
            .GroupBy(tc => tc.EnrollmentId)
            .Select(g => new { EnrollmentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.EnrollmentId, x => x.Count, ct);
        var top5 = new List<ErpLeaderboardEntry>();
        var rank = 1;
        foreach (var entry in leaderboardData)
        {
            var enroll = activeEnrollments.FirstOrDefault(e => e.Id == entry.EnrollmentId);
            var daysElapsed = Math.Max(
                1,
                today.DayNumber - (enroll?.StartLocalDate ?? today).DayNumber + 1
            );
            var adherence = Math.Round(
                (decimal)top5Totals.GetValueOrDefault(entry.EnrollmentId, 0)
                    / (daysElapsed * 6)
                    * 100,
                1
            );
            top5.Add(
                new ErpLeaderboardEntry(
                    rank++,
                    enroll?.PatientId ?? Guid.Empty,
                    Name(enroll?.PatientId ?? Guid.Empty),
                    entry.EnrollmentId,
                    entry.Xp,
                    adherence,
                    top5Streaks.GetValueOrDefault(entry.EnrollmentId, 0)
                )
            );
        }

        // Trends (improved/worsened) - compare current week vs previous
        var allEnrollTrends = new List<ErpPatientTrend>();
        var allScores = await dbContext
            .HealthScores.AsNoTracking()
            .Where(h => patientIds.Contains(h.PatientId))
            .OrderByDescending(h => h.PeriodEnd)
            .ToListAsync(ct);
        var trends = allScores.GroupBy(h => h.PatientId).Select(g => g.Take(2).ToList()).ToList();
        foreach (var pair in trends)
        {
            if (pair.Count < 2)
                continue;
            var current = pair[0];
            var previous = pair[1];
            var delta =
                previous.Score > 0
                    ? Math.Round(
                        (decimal)(current.Score - previous.Score) / previous.Score * 100,
                        1
                    )
                    : 0m;
            allEnrollTrends.Add(
                new ErpPatientTrend(
                    current.PatientId,
                    Name(current.PatientId),
                    activeEnrollments.FirstOrDefault(e => e.PatientId == current.PatientId)?.Id
                        ?? Guid.Empty,
                    delta,
                    current.Score,
                    previous.Score
                )
            );
        }

        // Clinical aggregates: latest measurement per patient per metric for BMI/HbA1c/body_fat
        var clinicalMetricCodes = new[] { "bmi", Hba1cMetricCode, BodyFatMetricCode };
        var latestClinicalByPatient = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Join(
                dbContext.MeasurementMetrics.AsNoTracking(),
                m => m.MetricId,
                metric => metric.Id,
                (m, metric) =>
                    new
                    {
                        m.PatientId,
                        metric.Code,
                        m.Value,
                        m.ObservedAt,
                    }
            )
            .Where(x => patientIds.Contains(x.PatientId) && clinicalMetricCodes.Contains(x.Code))
            .GroupBy(x => new { x.PatientId, x.Code })
            .Select(g => g.OrderByDescending(x => x.ObservedAt).First())
            .ToListAsync(ct);

        decimal? bmiPromedio = null;
        decimal? hba1cPromedio = null;
        decimal? bodyFatPromedio = null;
        var pacientesBmiGe30 = 0;
        var pacientesHba1cGe7 = 0;
        var pacientesBodyFatAlto = 0;

        var bmiValues = latestClinicalByPatient.Where(x => x.Code == "bmi").ToList();
        if (bmiValues.Count > 0)
        {
            bmiPromedio = Math.Round(bmiValues.Average(x => x.Value), 1);
            pacientesBmiGe30 = bmiValues.Count(x => x.Value >= 30m);
        }

        var hba1cValues = latestClinicalByPatient.Where(x => x.Code == Hba1cMetricCode).ToList();
        if (hba1cValues.Count > 0)
        {
            hba1cPromedio = Math.Round(hba1cValues.Average(x => x.Value), 1);
            pacientesHba1cGe7 = hba1cValues.Count(x => x.Value >= 7.0m);
        }

        var bodyFatValues = latestClinicalByPatient
            .Where(x => x.Code == BodyFatMetricCode)
            .ToList();
        if (bodyFatValues.Count > 0)
        {
            bodyFatPromedio = Math.Round(bodyFatValues.Average(x => x.Value), 1);
            pacientesBodyFatAlto = bodyFatValues.Count(x => x.Value >= 25m);
        }

        // --- B1.1: Distribución de semanas por fase ---
        var distribucionSemanas = new[]
        {
            new ErpPhaseBucket("Orientación (S1-4)", 0),
            new ErpPhaseBucket("Adaptación (S5-12)", 0),
            new ErpPhaseBucket("Activa (S13-30)", 0),
            new ErpPhaseBucket("Transformación (S31-50)", 0),
            new ErpPhaseBucket("Mantenimiento (S51-83)", 0),
        };
        foreach (var e in activeEnrollments)
        {
            var idx = e.CurrentWeekNumber switch
            {
                <= 4 => 0,
                <= 12 => 1,
                <= 30 => 2,
                <= 50 => 3,
                _ => 4,
            };
            distribucionSemanas[idx] = distribucionSemanas[idx] with
            {
                Count = distribucionSemanas[idx].Count + 1,
            };
        }

        // --- B1.2: Evolución XP 30 días (XP validado) ---
        var xp30DayStartUtc = DateTime.SpecifyKind(
            today30.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Utc
        );
        var xp30ValidatedRaw = await dbContext
            .XpLedgerEntries.AsNoTracking()
            .Where(x =>
                enrollmentIds.Contains(x.EnrollmentId)
                && x.AwardedAt >= xp30DayStartUtc
                && (x.Rule == null || !x.Rule.RequiresValidation || x.ValidatedBy != null)
            )
            .GroupBy(x => x.AwardedAt.Date)
            .Select(g => new { Day = g.Key, Total = g.Sum(x => x.Amount) })
            .ToListAsync(ct);
        var xp30ByDay = xp30ValidatedRaw.ToDictionary(
            x => DateOnly.FromDateTime(x.Day),
            x => x.Total
        );
        var evolucionXp30d = new List<ErpDailyValue>();
        for (var d = today30; d <= today; d = d.AddDays(1))
        {
            evolucionXp30d.Add(new ErpDailyValue(d, xp30ByDay.GetValueOrDefault(d, 0)));
        }

        // --- B1.3: Evolución clínica 30 días (promedio diario BMI/HbA1c/body_fat) ---
        var clinicalMetricCodes30 = new[] { "bmi", Hba1cMetricCode, BodyFatMetricCode };
        var clinical30Raw = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Join(
                dbContext.MeasurementMetrics.AsNoTracking(),
                m => m.MetricId,
                metric => metric.Id,
                (m, metric) =>
                    new
                    {
                        m.PatientId,
                        metric.Code,
                        m.Value,
                        m.ObservedAt,
                    }
            )
            .Where(x => patientIds.Contains(x.PatientId) && clinicalMetricCodes30.Contains(x.Code))
            .ToListAsync(ct);
        // Group by (patient, metric, local-day) → take latest per patient per metric per day
        var clinical30WithDay = clinical30Raw
            .Select(x => new
            {
                x.PatientId,
                x.Code,
                x.Value,
                x.ObservedAt,
                LocalDay = DateOnly.FromDateTime(x.ObservedAt.Date),
            })
            .ToList();
        var clinical30LatestPerPatient = clinical30WithDay
            .GroupBy(x => new
            {
                x.PatientId,
                x.Code,
                x.LocalDay,
            })
            .Select(g => g.OrderByDescending(x => x.ObservedAt).First())
            .ToList();
        // Group by day → average across patients
        var clinical30ByDay = clinical30LatestPerPatient
            .GroupBy(x => x.LocalDay)
            .ToDictionary(
                g => g.Key,
                g =>
                    (
                        BmiAvg: g.Where(x => x.Code == "bmi")
                            .Select(x => x.Value as decimal?)
                            .DefaultIfEmpty(null)
                            .Average(),
                        Hba1cAvg: g.Where(x => x.Code == Hba1cMetricCode)
                            .Select(x => x.Value as decimal?)
                            .DefaultIfEmpty(null)
                            .Average(),
                        BodyFatAvg: g.Where(x => x.Code == BodyFatMetricCode)
                            .Select(x => x.Value as decimal?)
                            .DefaultIfEmpty(null)
                            .Average()
                    )
            );
        var evolucionClinica30d = new List<ErpClinicalDailyAvg>();
        for (var d = today30; d <= today; d = d.AddDays(1))
        {
            if (clinical30ByDay.TryGetValue(d, out var dayAvg))
            {
                evolucionClinica30d.Add(
                    new ErpClinicalDailyAvg(
                        d,
                        dayAvg.BmiAvg.HasValue ? Math.Round(dayAvg.BmiAvg.Value, 1) : null,
                        dayAvg.Hba1cAvg.HasValue ? Math.Round(dayAvg.Hba1cAvg.Value, 1) : null,
                        dayAvg.BodyFatAvg.HasValue ? Math.Round(dayAvg.BodyFatAvg.Value, 1) : null
                    )
                );
            }
            else
            {
                evolucionClinica30d.Add(new ErpClinicalDailyAvg(d, null, null, null));
            }
        }

        return new ProgramErpDashboardDto(
            new ErpDashboardKpis(
                adherenceGlobalHoy,
                xpSemana,
                pacientesRachaGt7,
                enRiesgo,
                activeEnrollments.Count,
                bmiPromedio,
                hba1cPromedio,
                bodyFatPromedio,
                pacientesBmiGe30,
                pacientesHba1cGe7,
                pacientesBodyFatAlto
            ),
            adherenciaPorMision,
            buckets,
            xpByCategory,
            evolucion30,
            allEnrollTrends.Where(t => t.DeltaPct > 0).OrderByDescending(t => t.DeltaPct).ToList(),
            allEnrollTrends.Where(t => t.DeltaPct < 0).OrderBy(t => t.DeltaPct).ToList(),
            top5,
            distribucionSemanas,
            evolucionXp30d,
            evolucionClinica30d
        );
    }

    /// <summary>Vista de hoy para el ERP (SPEC §23, AC-51) optimizada con CQRS pre-agregación.</summary>
    public async Task<ProgramErpTodayDto> GetErpTodayAsync(CancellationToken ct = default)
    {
        var today = PatientLocalToday(configuration["Program:DefaultTimezone"] ?? "America/Bogota");
        var weekStart = ErpWeekStart(today);
        var todayWeekday = ToIsoWeekday(today);

        var activeEnrollments = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Status == ProgramEnrollmentStatus.Active)
            .Select(e => new
            {
                e.Id,
                e.PatientId,
                e.CurrentWeekNumber,
            })
            .ToListAsync(ct);

        var enrollmentIds = activeEnrollments.Select(e => e.Id).ToList();
        if (enrollmentIds.Count == 0)
        {
            return new ProgramErpTodayDto([], [], [], []);
        }

        // 1. Tareas programadas esperadas desde snapshots de las semanas activas
        var activeWeekSnapshots = await dbContext
            .ProgramWeeks.AsNoTracking()
            .Where(w =>
                enrollmentIds.Contains(w.EnrollmentId) && w.Status == ProgramWeekStatus.Active
            )
            .Select(w => w.TasksSnapshot)
            .ToListAsync(ct);

        var parsedSnapshots = activeWeekSnapshots
            .Where(s => s.ValueKind == System.Text.Json.JsonValueKind.Array)
            .SelectMany(s => ParseSnapshot(s))
            .ToList();

        var scheduledPerMission = parsedSnapshots
            .Where(t => t.Weekday == todayWeekday)
            .GroupBy(t => t.TaskCode)
            .Select(g => new { Code = g.Key, Count = g.Count() })
            .ToDictionary(m => m.Code, m => m.Count);

        var scheduledPerWeekday = parsedSnapshots
            .GroupBy(t => (Weekday: t.Weekday, Code: t.TaskCode))
            .ToDictionary(g => g.Key, g => g.Count());

        // 2. FAST PATH CQRS: Completaciones de hoy desde app.program_daily_metrics
        var todayCompletedRollup = await dbContext
            .ProgramDailyMetrics.AsNoTracking()
            .Where(m => m.MetricDate == today && m.MetricKey == "tasks_completed_by_code")
            .ToDictionaryAsync(m => m.DimensionKey, m => (int)m.TotalCount, ct);

        Dictionary<string, int> completedLookup;
        if (todayCompletedRollup.Count > 0)
        {
            completedLookup = todayCompletedRollup;
        }
        else
        {
            // Fallback OLTP si el rollup aún no tiene registros para hoy
            var todayCompletedOltp = await dbContext
                .TaskCompletions.AsNoTracking()
                .Where(tc => enrollmentIds.Contains(tc.EnrollmentId) && tc.LocalDate == today)
                .GroupBy(tc => tc.TaskCode)
                .Select(g => new { Code = g.Key.ToString(), Count = g.Count() })
                .ToListAsync(ct);
            completedLookup = todayCompletedOltp.ToDictionary(m => m.Code, m => m.Count);
        }

        var allCodes = scheduledPerMission.Keys.Union(completedLookup.Keys).Distinct().ToList();
        var missionKpis = allCodes
            .Select(code =>
            {
                var total = scheduledPerMission.GetValueOrDefault(code, 0);
                var completed = completedLookup.GetValueOrDefault(code, 0);
                return new ErpTodayMissionKpi(
                    code,
                    completed,
                    total,
                    total > 0 ? Math.Round((decimal)completed / total * 100, 1) : 0m
                );
            })
            .ToList();

        // 3. Feed: recientes completaciones de hoy (Top 20 indexado con Join set-based)
        var feedEntries = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc => tc.LocalDate == today && enrollmentIds.Contains(tc.EnrollmentId))
            .OrderByDescending(tc => tc.CompletedAt)
            .Take(20)
            .Join(
                dbContext.ProgramEnrollments.AsNoTracking(),
                tc => tc.EnrollmentId,
                e => e.Id,
                (tc, e) => new { tc, e.PatientId }
            )
            .Join(
                dbContext.PatientProfiles.AsNoTracking(),
                x => x.PatientId,
                p => p.Id,
                (x, p) =>
                    new ErpTodayFeedEntry(
                        x.tc.Id,
                        p.Id,
                        (p.FirstName + " " + p.LastName).Trim(),
                        x.tc.TaskCode.ToString(),
                        x.tc.PointsAwarded,
                        x.tc.CompletedAt
                    )
            )
            .ToListAsync(ct);

        // 4. Pendientes críticos: pacientes activos con 0 completaciones hoy (Set-based SQL directo)
        var pendientes = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e =>
                e.Status == ProgramEnrollmentStatus.Active
                && !dbContext.TaskCompletions.Any(tc =>
                    tc.EnrollmentId == e.Id && tc.LocalDate == today
                )
            )
            .Join(
                dbContext.PatientProfiles.AsNoTracking(),
                e => e.PatientId,
                p => p.Id,
                (e, p) =>
                    new ErpCriticalPending(
                        p.Id,
                        (p.FirstName + " " + p.LastName).Trim(),
                        e.Id,
                        e.CurrentWeekNumber,
                        6
                    )
            )
            .ToListAsync(ct);

        // 5. FAST PATH CQRS: Heatmap semanal (7 días) desde app.program_daily_metrics
        var weekRollup = await dbContext
            .ProgramDailyMetrics.AsNoTracking()
            .Where(m =>
                m.MetricDate >= weekStart
                && m.MetricDate < weekStart.AddDays(7)
                && m.MetricKey == "tasks_completed_by_code"
            )
            .Select(m => new
            {
                Day = m.MetricDate,
                Code = m.DimensionKey,
                Count = (int)m.TotalCount,
            })
            .ToListAsync(ct);

        Dictionary<(DateOnly Day, string Code), int> completedByDay;
        if (weekRollup.Count > 0)
        {
            completedByDay = weekRollup.ToDictionary(x => (x.Day, x.Code), x => x.Count);
        }
        else
        {
            // Fallback OLTP para la semana si el rollup no tiene filas
            var weekCompletions = await dbContext
                .TaskCompletions.AsNoTracking()
                .Where(tc =>
                    enrollmentIds.Contains(tc.EnrollmentId)
                    && tc.LocalDate >= weekStart
                    && tc.LocalDate < weekStart.AddDays(7)
                )
                .GroupBy(tc => new { tc.LocalDate, tc.TaskCode })
                .Select(g => new
                {
                    g.Key.LocalDate,
                    g.Key.TaskCode,
                    Count = g.Count(),
                })
                .ToListAsync(ct);
            completedByDay = weekCompletions.ToDictionary(
                x => (x.LocalDate, x.TaskCode.ToString()),
                x => x.Count
            );
        }

        var heatmap = new List<ErpHeatmapCell>();
        foreach (var code in allCodes)
        {
            for (var i = 0; i < 7; i++)
            {
                var day = weekStart.AddDays(i);
                var dayCompleted = completedByDay.GetValueOrDefault((day, code), 0);
                var dayTotal = scheduledPerWeekday.GetValueOrDefault((ToIsoWeekday(day), code), 0);
                heatmap.Add(
                    new ErpHeatmapCell(
                        code,
                        i,
                        dayTotal > 0 ? Math.Round((decimal)dayCompleted / dayTotal * 100, 1) : 0m
                    )
                );
            }
        }

        return new ProgramErpTodayDto(missionKpis, feedEntries, pendientes, heatmap);
    }

    /// <summary>Vista de adherencia ERP con tabla paginada (SPEC §23, AC-52).</summary>
    public async Task<ProgramErpAdherenciaDto> GetErpAdherenciaAsync(
        int page,
        int pageSize,
        string? search,
        string? sortBy,
        string? sortDir,
        CancellationToken ct = default
    )
    {
        var today = PatientLocalToday(configuration["Program:DefaultTimezone"] ?? "America/Bogota");
        var weekStart = ErpWeekStart(today);

        var activeEnrollments = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Status == ProgramEnrollmentStatus.Active)
            .Select(e => new
            {
                e.Id,
                e.PatientId,
                e.CurrentWeekNumber,
                e.StartLocalDate,
            })
            .ToListAsync(ct);

        var enrollmentIds = activeEnrollments.Select(e => e.Id).ToList();
        var patientIds = activeEnrollments.Select(e => e.PatientId).Distinct().ToList();

        var patientNames = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => patientIds.Contains(p.Id))
            .Select(p => new { p.Id, Name = (p.FirstName + " " + p.LastName).Trim() })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);

        string Name(Guid id) => patientNames.TryGetValue(id, out var n) ? n : "Persona";

        // Tendencia 8 semanas: adherencia por semana × misión.
        // Denominador = pacientes activos × días de la semana (semana en curso
        // prorrateada por días transcurridos); se emiten las 6 misiones siempre
        // para que las líneas del chart sean continuas.
        var missionCodes = new[]
        {
            "podcast",
            "vitals",
            "nut",
            "ejercicio",
            "nutraceutico",
            "emocional",
        };
        var minDate = weekStart.AddDays(-49);
        var maxDate = weekStart.AddDays(6);

        // Fast-path: app.program_daily_metrics
        var rollupData = await dbContext
            .ProgramDailyMetrics.AsNoTracking()
            .Where(m =>
                m.MetricKey == "tasks_completed_by_code"
                && m.MetricDate >= minDate
                && m.MetricDate <= maxDate
            )
            .Select(m => new
            {
                m.MetricDate,
                TaskCode = m.DimensionKey ?? string.Empty,
                m.TotalCount,
            })
            .ToListAsync(ct);

        Dictionary<(DateOnly Day, string Code), int> completionsByDay;
        if (rollupData.Count > 0)
        {
            completionsByDay = rollupData
                .GroupBy(m => (m.MetricDate, m.TaskCode))
                .ToDictionary(g => g.Key, g => (int)g.Sum(m => m.TotalCount));
        }
        else
        {
            var weekCompletions8 = await dbContext
                .TaskCompletions.AsNoTracking()
                .Where(tc =>
                    enrollmentIds.Contains(tc.EnrollmentId)
                    && tc.LocalDate >= minDate
                    && tc.LocalDate <= maxDate
                )
                .GroupBy(tc => new { tc.LocalDate, tc.TaskCode })
                .Select(g => new
                {
                    g.Key.LocalDate,
                    TaskCode = g.Key.TaskCode.ToString(),
                    Count = g.Count(),
                })
                .ToListAsync(ct);
            completionsByDay = weekCompletions8.ToDictionary(
                x => (x.LocalDate, x.TaskCode),
                x => x.Count
            );
        }

        var activeCount = Math.Max(1, activeEnrollments.Count);
        var tendencia8 = new List<ErpWeeklyMissionPct>();
        for (var w = 7; w >= 0; w--)
        {
            var ws = weekStart.AddDays(-7 * w);
            var elapsed = w == 0 ? Math.Max(1, today.DayNumber - ws.DayNumber + 1) : 7;
            var denominator = activeCount * elapsed;
            foreach (var code in missionCodes)
            {
                var count = 0;
                for (var d = 0; d < elapsed; d++)
                    count += completionsByDay.GetValueOrDefault((ws.AddDays(d), code), 0);
                tendencia8.Add(
                    new ErpWeeklyMissionPct(
                        ws,
                        code,
                        Math.Round((decimal)count / denominator * 100, 1)
                    )
                );
            }
        }

        // Ranking rachas
        var streakData = await dbContext
            .StreakStates.AsNoTracking()
            .Where(s => enrollmentIds.Contains(s.EnrollmentId))
            .ToListAsync(ct);
        var rankingRachas = streakData
            .OrderByDescending(s => s.CurrentStreak)
            .ThenByDescending(s => s.LongestStreak)
            .Select(
                (s, i) =>
                {
                    var enroll = activeEnrollments.FirstOrDefault(e => e.Id == s.EnrollmentId);
                    return new ErpStreakRankingEntry(
                        i + 1,
                        enroll?.PatientId ?? Guid.Empty,
                        Name(enroll?.PatientId ?? Guid.Empty),
                        s.EnrollmentId,
                        s.CurrentStreak,
                        s.LongestStreak
                    );
                }
            )
            .ToList();

        // Tabla paginada (set-based: conteos por tarea, XP, y tendencia semanal en 4 queries)
        var countsPerTask = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc => enrollmentIds.Contains(tc.EnrollmentId))
            .GroupBy(tc => new { tc.EnrollmentId, tc.TaskCode })
            .Select(g => new
            {
                g.Key.EnrollmentId,
                g.Key.TaskCode,
                Count = g.Count(),
            })
            .ToListAsync(ct);
        var countsByEnrollmentTask = countsPerTask
            .Select(x => (x.EnrollmentId, Code: x.TaskCode.ToString(), x.Count))
            .ToDictionary(x => (x.EnrollmentId, x.Code), x => x.Count);
        var totalsByEnrollment = countsPerTask
            .GroupBy(x => x.EnrollmentId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
        var xpMap = await dbContext
            .XpLedgerEntries.AsNoTracking()
            .Where(x => enrollmentIds.Contains(x.EnrollmentId))
            .GroupBy(x => x.EnrollmentId)
            .Select(g => new { EnrollmentId = g.Key, Xp = g.Sum(x => x.Amount) })
            .ToDictionaryAsync(x => x.EnrollmentId, x => x.Xp, ct);
        var thisWeekMap = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc => enrollmentIds.Contains(tc.EnrollmentId) && tc.LocalDate >= weekStart)
            .GroupBy(tc => tc.EnrollmentId)
            .Select(g => new { EnrollmentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.EnrollmentId, x => x.Count, ct);
        var prevWeekMap = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc =>
                enrollmentIds.Contains(tc.EnrollmentId)
                && tc.LocalDate >= weekStart.AddDays(-7)
                && tc.LocalDate < weekStart
            )
            .GroupBy(tc => tc.EnrollmentId)
            .Select(g => new { EnrollmentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.EnrollmentId, x => x.Count, ct);

        var tablaRows = new List<ErpAdherenciaRow>();
        foreach (var enroll in activeEnrollments)
        {
            // Denominador real: días transcurridos desde el inicio de la inscripción
            // (las 6 misiones se programan a diario en todas las semanas activas).
            var daysElapsed = Math.Max(1, today.DayNumber - enroll.StartLocalDate.DayNumber + 1);
            decimal TaskPct(string code) =>
                Math.Round(
                    (decimal)countsByEnrollmentTask.GetValueOrDefault((enroll.Id, code), 0)
                        / daysElapsed
                        * 100,
                    1
                );
            var streak = streakData.FirstOrDefault(s => s.EnrollmentId == enroll.Id);
            var weekDelta =
                thisWeekMap.GetValueOrDefault(enroll.Id, 0)
                - prevWeekMap.GetValueOrDefault(enroll.Id, 0);
            var trend =
                weekDelta >= 2 ? "up"
                : weekDelta <= -2 ? "down"
                : "stable";
            tablaRows.Add(
                new ErpAdherenciaRow(
                    enroll.PatientId,
                    Name(enroll.PatientId),
                    enroll.Id,
                    enroll.CurrentWeekNumber,
                    streak?.CurrentStreak ?? 0,
                    streak?.LongestStreak ?? 0,
                    Math.Round(
                        (decimal)totalsByEnrollment.GetValueOrDefault(enroll.Id, 0)
                            / (daysElapsed * 6)
                            * 100,
                        1
                    ),
                    TaskPct("podcast"),
                    TaskPct("vitals"),
                    TaskPct("nut"),
                    TaskPct("ejercicio"),
                    TaskPct("nutraceutico"),
                    TaskPct("emocional"),
                    xpMap.GetValueOrDefault(enroll.Id, 0),
                    trend
                )
            );
        }

        // Search filter
        if (!string.IsNullOrWhiteSpace(search))
        {
            tablaRows = tablaRows
                .Where(r => r.PatientName.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // Sort
        tablaRows = sortBy?.ToLowerInvariant() switch
        {
            "xp" => sortDir == "desc"
                ? tablaRows.OrderByDescending(r => r.Xp).ToList()
                : tablaRows.OrderBy(r => r.Xp).ToList(),
            "streak" => sortDir == "desc"
                ? tablaRows.OrderByDescending(r => r.CurrentStreak).ToList()
                : tablaRows.OrderBy(r => r.CurrentStreak).ToList(),
            "adherence" => sortDir == "desc"
                ? tablaRows.OrderByDescending(r => r.GlobalPct).ToList()
                : tablaRows.OrderBy(r => r.GlobalPct).ToList(),
            _ => tablaRows,
        };

        var total = tablaRows.Count;
        var paged = tablaRows.Skip((Math.Max(1, page) - 1) * pageSize).Take(pageSize).ToList();

        return new ProgramErpAdherenciaDto(
            tendencia8,
            rankingRachas,
            new PaginatedErpAdherenciaTabla(
                paged,
                total,
                page,
                pageSize,
                (int)Math.Ceiling((double)total / pageSize)
            )
        );
    }

    /// <summary>Vista de cofres/rachas ERP (SPEC §23, AC-53).</summary>
    public async Task<ProgramErpCofresDto> GetErpCofresAsync(
        int page = 1,
        int pageSize = 10,
        string? search = null,
        string? sortBy = null,
        string? sortDir = null,
        CancellationToken ct = default
    )
    {
        var activeEnrollments = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Status == ProgramEnrollmentStatus.Active)
            .Select(e => new
            {
                e.Id,
                e.PatientId,
                e.CurrentWeekNumber,
                e.StartLocalDate,
            })
            .ToListAsync(ct);

        var enrollmentIds = activeEnrollments.Select(e => e.Id).ToList();
        var patientIds = activeEnrollments.Select(e => e.PatientId).Distinct().ToList();

        var totalActivePatients = activeEnrollments.Count;

        // 1. FAST PATH CQRS: Totales globales de cohorte
        var totalPendingClinical = await dbContext
            .ClinicalXpReviews.AsNoTracking()
            .CountAsync(r => r.Status == ClinicalXpReviewStatus.pending, ct);

        var rollupTotalXp = await dbContext
            .ProgramDailyMetrics.AsNoTracking()
            .Where(m => m.MetricKey == "xp_total_daily" || m.MetricKey == "xp_awarded_by_reason")
            .SumAsync(m => (long?)m.TotalValue, ct);
        long totalXpAwarded;
        if (rollupTotalXp is not null && rollupTotalXp > 0)
        {
            totalXpAwarded = rollupTotalXp.Value;
        }
        else
        {
            totalXpAwarded = await dbContext
                .XpLedgerEntries.AsNoTracking()
                .Where(x => enrollmentIds.Contains(x.EnrollmentId))
                .SumAsync(x => (long)x.Amount, ct);
        }

        var patientNames = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => patientIds.Contains(p.Id))
            .Select(p => new { p.Id, Name = (p.FirstName + " " + p.LastName).Trim() })
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);

        string Name(Guid id) => patientNames.TryGetValue(id, out var n) ? n : "Persona";

        var streakData = await dbContext
            .StreakStates.AsNoTracking()
            .Where(s => enrollmentIds.Contains(s.EnrollmentId))
            .ToListAsync(ct);

        // FAST PATH CQRS: XP por categoría desde app.program_daily_metrics
        var rollupXpData = await dbContext
            .ProgramDailyMetrics.AsNoTracking()
            .Where(m => m.MetricKey == "xp_awarded_by_reason")
            .Select(m => new { Reason = m.DimensionKey ?? string.Empty, Total = (int)m.TotalValue })
            .ToListAsync(ct);

        List<ErpXpByCategory> xpByCategory;
        if (rollupXpData.Count > 0)
        {
            xpByCategory = rollupXpData
                .GroupBy(x => x.Reason)
                .Select(g => new ErpXpByCategory(g.Key, g.Sum(x => x.Total)))
                .OrderByDescending(x => x.Total)
                .ToList();
        }
        else
        {
            var xpByCategoryRaw = await dbContext
                .XpLedgerEntries.AsNoTracking()
                .Where(x => enrollmentIds.Contains(x.EnrollmentId))
                .GroupBy(x => x.Reason)
                .Select(g => new { Reason = g.Key, Total = g.Sum(x => x.Amount) })
                .ToListAsync(ct);
            xpByCategory = xpByCategoryRaw
                .Select(x => new ErpXpByCategory(x.Reason.ToString(), x.Total))
                .OrderByDescending(x => x.Total)
                .ToList();
        }

        // Milestones
        var milestoneCounts = new ErpMilestoneCounts(
            streakData.Count(s => s.LongestStreak >= 7),
            streakData.Count(s => s.LongestStreak >= 11),
            streakData.Count(s => s.LongestStreak >= 22),
            streakData.Count(s => s.LongestStreak >= 50),
            streakData.Count(s => s.NbLongestStreak >= 7),
            streakData.Count(s => s.NbLongestStreak >= 11),
            streakData.Count(s => s.NbLongestStreak >= 22),
            streakData.Count(s => s.NbLongestStreak >= 50)
        );

        // 2. Set-based batch queries: XP balances y revisiones clínicas pendientes
        var xpBalancesMap = await dbContext
            .XpLedgerEntries.AsNoTracking()
            .Where(x => enrollmentIds.Contains(x.EnrollmentId))
            .GroupBy(x => x.EnrollmentId)
            .Select(g => new { EnrollmentId = g.Key, TotalXp = g.Sum(x => x.Amount) })
            .ToDictionaryAsync(g => g.EnrollmentId, g => g.TotalXp, ct);

        var pendingClinicalMap = await dbContext
            .ClinicalXpReviews.AsNoTracking()
            .Where(r =>
                patientIds.Contains(r.PatientId) && r.Status == ClinicalXpReviewStatus.pending
            )
            .GroupBy(r => r.PatientId)
            .Select(g => new { PatientId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.PatientId, g => g.Count, ct);

        // Table per patient
        var streakMilestones = new[] { 7, 11, 22, 50 };
        var tablaRows = new List<ErpCofresPatientRow>();
        foreach (var enroll in activeEnrollments)
        {
            var streak = streakData.FirstOrDefault(s => s.EnrollmentId == enroll.Id);
            var balance = xpBalancesMap.GetValueOrDefault(enroll.Id, 0);
            var (level, _) = XpLevels.ForBalance(balance);
            var pendingClinical = pendingClinicalMap.GetValueOrDefault(enroll.PatientId, 0);

            var nextMilestone = 0;
            if (streak is not null)
            {
                foreach (var m in streakMilestones)
                {
                    if (streak.CurrentStreak < m)
                    {
                        nextMilestone = m - streak.CurrentStreak;
                        break;
                    }
                }
            }

            tablaRows.Add(
                new ErpCofresPatientRow(
                    enroll.PatientId,
                    Name(enroll.PatientId),
                    streak?.CurrentStreak ?? 0,
                    balance,
                    level,
                    nextMilestone,
                    new ErpCofresHitos(
                        streak?.LongestStreak >= 7,
                        streak?.LongestStreak >= 11,
                        streak?.LongestStreak >= 22,
                        streak?.LongestStreak >= 50
                    ),
                    pendingClinical,
                    streak?.NbCurrentStreak ?? 0
                )
            );
        }

        // Search filter
        if (!string.IsNullOrWhiteSpace(search))
        {
            tablaRows = tablaRows
                .Where(r => r.PatientName.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // Sort
        tablaRows = sortBy?.ToLowerInvariant() switch
        {
            "xp" => sortDir == "desc"
                ? tablaRows.OrderByDescending(r => r.TotalXp).ToList()
                : tablaRows.OrderBy(r => r.TotalXp).ToList(),
            "streak" => sortDir == "desc"
                ? tablaRows.OrderByDescending(r => r.CurrentStreak).ToList()
                : tablaRows.OrderBy(r => r.CurrentStreak).ToList(),
            "name" => sortDir == "desc"
                ? tablaRows.OrderByDescending(r => r.PatientName).ToList()
                : tablaRows.OrderBy(r => r.PatientName).ToList(),
            _ => tablaRows,
        };

        var total = tablaRows.Count;
        var paged = tablaRows.Skip((Math.Max(1, page) - 1) * pageSize).Take(pageSize).ToList();
        var totalPages = (int)Math.Ceiling((double)total / Math.Max(1, pageSize));

        // Próximos a desbloquear
        var proximosADesbloquear = streakData
            .Where(s => s.CurrentStreak < 50)
            .Count(s => streakMilestones.Any(m => m - s.CurrentStreak is >= 1 and <= 3));

        return new ProgramErpCofresDto(
            totalActivePatients,
            totalXpAwarded,
            totalPendingClinical,
            xpByCategory,
            milestoneCounts,
            new PaginatedErpCofresTabla(paged, total, page, pageSize, totalPages),
            proximosADesbloquear
        );
    }

    /// <summary>
    /// Inscripción activa más reciente del paciente: misma resolución que usa
    /// el overview ERP (status Active, orden CreatedAt desc). null si el
    /// paciente no tiene inscripción activa.
    /// </summary>
    public Task<ProgramEnrollment?> GetActiveEnrollmentForPatientAsync(
        Guid patientId,
        CancellationToken ct = default
    ) =>
        dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.PatientId == patientId && e.Status == ProgramEnrollmentStatus.Active)
            .OrderByDescending(e => e.CreatedAt)
            .FirstOrDefaultAsync(ct);

    /// <summary>Perfil 360 de un paciente (SPEC §23, AC-54). Devuelve null si no tiene inscripción.</summary>
    public async Task<PatientOverviewDto?> GetPatientOverviewAsync(
        Guid patientId,
        CancellationToken ct = default
    )
    {
        var enrollment = await GetActiveEnrollmentForPatientAsync(patientId, ct);

        if (enrollment is null)
        {
            return null;
        }

        var patientName =
            await dbContext
                .PatientProfiles.AsNoTracking()
                .Where(p => p.Id == enrollment.PatientId)
                .Select(p => (p.FirstName + " " + p.LastName).Trim())
                .FirstOrDefaultAsync(ct)
            ?? "Persona";

        var template = await dbContext
            .ProgramTemplates.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == enrollment.TemplateId, ct);

        var streak = await dbContext
            .StreakStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.EnrollmentId == enrollment.Id, ct);

        var balance =
            await dbContext
                .XpLedgerEntries.AsNoTracking()
                .Where(x => x.EnrollmentId == enrollment.Id)
                .OrderByDescending(x => x.BalanceAfter)
                .Select(x => (int?)x.BalanceAfter)
                .FirstOrDefaultAsync(ct)
            ?? 0;
        var (level, nextLevelAt) = XpLevels.ForBalance(balance);

        var today = PatientLocalToday(enrollment.Timezone);

        // Tasks today from snapshot
        IReadOnlyList<WeekSnapshotTaskRow> snapshotTasks = [];
        var week = await dbContext
            .ProgramWeeks.AsNoTracking()
            .Where(w =>
                w.EnrollmentId == enrollment.Id && w.WeekNumber == enrollment.CurrentWeekNumber
            )
            .FirstOrDefaultAsync(ct);
        if (week?.TasksSnapshot.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            snapshotTasks = ParseSnapshot(week.TasksSnapshot);
        }
        var todayWeekday = ToIsoWeekday(today);
        var tareasHoy = snapshotTasks
            .Where(t => t.Weekday == todayWeekday)
            .Select(t => t.TaskCode)
            .Distinct()
            .ToList();
        var completedToday = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc => tc.EnrollmentId == enrollment.Id && tc.LocalDate == today)
            .Select(tc => tc.TaskCode.ToString())
            .ToListAsync(ct);
        var tareasHoyDto = tareasHoy
            .Select(code => new PatientOverviewTaskHoy(
                code,
                completedToday.Contains(code),
                snapshotTasks.First(t => t.TaskCode == code).Points
            ))
            .ToList();

        // Mission adherence this week
        var weekStart = ErpWeekStart(today);
        var weekTasks = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc =>
                tc.EnrollmentId == enrollment.Id
                && tc.LocalDate >= weekStart
                && tc.LocalDate <= today
            )
            .GroupBy(tc => tc.TaskCode)
            .Select(g => new { Code = g.Key.ToString(), Count = g.Count() })
            .ToListAsync(ct);
        var adherenciaSemana = weekTasks
            .Select(w => new PatientOverviewMissionAdherence(
                w.Code,
                Math.Round((decimal)w.Count / Math.Max(1, 7) * 100, 1)
            ))
            .ToList();

        // Weekly evolution (12 weeks)
        var evolucion = new List<PatientOverviewWeeklyEvo>();
        for (var w = 11; w >= 0; w--)
        {
            var ws = weekStart.AddDays(-7 * w);
            var we = ws.AddDays(6);
            var wsUtc = DateTime.SpecifyKind(ws.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
            var weUtc = DateTime.SpecifyKind(we.ToDateTime(TimeOnly.MaxValue), DateTimeKind.Utc);
            var weekXp = await dbContext
                .XpLedgerEntries.AsNoTracking()
                .Where(x =>
                    x.EnrollmentId == enrollment.Id && x.AwardedAt >= wsUtc && x.AwardedAt <= weUtc
                )
                .SumAsync(x => x.Amount, ct);
            evolucion.Add(new PatientOverviewWeeklyEvo(ws, 0m, weekXp));
        }

        // Scores
        var healthScore = await dbContext
            .HealthScores.AsNoTracking()
            .Where(h => h.PatientId == patientId)
            .OrderByDescending(h => h.PeriodEnd)
            .FirstOrDefaultAsync(ct);
        var transformationScore = await dbContext
            .TransformationScores.AsNoTracking()
            .Where(t => t.PatientId == patientId)
            .OrderByDescending(t => t.WeekNumber)
            .FirstOrDefaultAsync(ct);

        PatientOverviewScores? scores = null;
        if (healthScore is not null || transformationScore is not null)
        {
            PatientOverviewHealthScore? hs = null;
            if (healthScore is not null)
            {
                hs = new PatientOverviewHealthScore(
                    healthScore.Score,
                    healthScore.ScoreAdherence,
                    healthScore.ScoreClinical,
                    healthScore.ScoreNutrition,
                    healthScore.ScorePsychology,
                    healthScore.ScoreExercise,
                    healthScore.Trend.ToString()
                );
            }
            PatientOverviewTransformationScore? ts = null;
            if (transformationScore is not null)
            {
                Dictionary<string, PatientOverviewTransformationDetail>? detailDict = null;
                if (transformationScore.Detail.ValueKind == JsonValueKind.Object)
                {
                    try
                    {
                        detailDict = JsonSerializer.Deserialize<
                            Dictionary<string, PatientOverviewTransformationDetail>
                        >(transformationScore.Detail.GetRawText());
                    }
                    catch
                    {
                        detailDict = new Dictionary<string, PatientOverviewTransformationDetail>();
                    }
                }
                detailDict ??= new Dictionary<string, PatientOverviewTransformationDetail>();

                ts = new PatientOverviewTransformationScore(
                    transformationScore.Score,
                    transformationScore.WeekNumber,
                    transformationScore.OverallTrend.ToString(),
                    transformationScore.ScorePrevious,
                    detailDict
                );
            }
            scores = new PatientOverviewScores(hs, ts);
        }

        // Weaknesses
        var weaknesses = await dbContext
            .Weaknesses.AsNoTracking()
            .Where(w => w.PatientId == patientId)
            .OrderByDescending(w => w.DetectedAt)
            .Take(10)
            .Select(w => new ErpWeaknessSummary(
                w.Id,
                w.Code,
                w.Title,
                w.Severity.ToString(),
                w.Status.ToString(),
                w.DetectedAt
            ))
            .ToListAsync(ct);

        // Interventions
        var interventions = await dbContext
            .Interventions.AsNoTracking()
            .Where(i => i.PatientId == patientId)
            .OrderByDescending(i => i.CreatedAt)
            .Take(10)
            .Select(i => new ErpInterventionSummary(
                i.Id,
                i.Type.ToString(),
                i.Title,
                i.Status.ToString(),
                i.Severity,
                i.CreatedAt
            ))
            .ToListAsync(ct);

        // Pending adaptations
        var pendingAdaptations = await dbContext
            .AdaptationRecommendations.AsNoTracking()
            .Where(a => a.EnrollmentId == enrollment.Id && a.Status == AdaptationStatus.Pending)
            .CountAsync(ct);

        // Clinical reviews pending
        var clinicalReviews = await dbContext
            .ClinicalXpReviews.AsNoTracking()
            .Where(r => r.PatientId == patientId && r.Status == ClinicalXpReviewStatus.pending)
            .OrderBy(r => r.CreatedAt)
            .Take(10)
            .Select(r => new ErpClinicalReviewSummary(
                r.Id,
                r.RuleCode,
                r.MetricId.ToString(),
                r.DeltaPct,
                r.CreatedAt
            ))
            .ToListAsync(ct);

        // Daily checkins last 7
        var checkins = await dbContext
            .DailyCheckIns.AsNoTracking()
            .Where(c => c.EnrollmentId == enrollment.Id)
            .OrderByDescending(c => c.LocalDate)
            .Take(7)
            .Select(c => new ErpDailyCheckinSummary(
                c.LocalDate,
                c.TotalPoints,
                c.BonusAwarded,
                c.IsPerfectDay,
                c.MoodScore
            ))
            .ToListAsync(ct);

        // Clinical measurements block (mediciones_clinicas)
        var clinicalMetricCodes = new[]
        {
            "bmi",
            Hba1cMetricCode,
            BodyFatMetricCode,
            GlucoseMetricCode,
        };
        var tz = ResolveTimeZone(enrollment.Timezone);

        // Latest measurement per metric (client-side grouping to avoid EF translation failure on GroupBy+First)
        var allFilteredLatest = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Where(m => m.PatientId == patientId)
            .Join(
                dbContext.MeasurementMetrics.AsNoTracking(),
                m => m.MetricId,
                metric => metric.Id,
                (m, metric) => new { m, metric.Code }
            )
            .Where(x => clinicalMetricCodes.Contains(x.Code))
            .Select(x => new { x.m, x.Code })
            .ToListAsync(ct);
        var latestMeasurements = allFilteredLatest
            .GroupBy(x => x.Code)
            .Select(g => g.OrderByDescending(x => x.m.ObservedAt).First())
            .ToList();

        // Baselines
        var baselines = await dbContext
            .ClinicalBaselines.AsNoTracking()
            .Where(b => b.PatientId == patientId)
            .Join(
                dbContext.MeasurementMetrics.AsNoTracking(),
                b => b.MetricId,
                metric => metric.Id,
                (b, metric) => new { b, metric.Code }
            )
            .Where(x => clinicalMetricCodes.Contains(x.Code))
            .ToListAsync(ct);

        // 12-week series
        var twelveWeeksAgoUtc = LocalDateToUtcStart(today.AddDays(-84), tz);
        var seriesData = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Where(m => m.PatientId == patientId && m.ObservedAt >= twelveWeeksAgoUtc)
            .Join(
                dbContext.MeasurementMetrics.AsNoTracking(),
                m => m.MetricId,
                metric => metric.Id,
                (m, metric) => new { m, metric.Code }
            )
            .Where(x => clinicalMetricCodes.Contains(x.Code))
            .Select(x => new
            {
                x.Code,
                x.m.ObservedAt,
                x.m.Value,
            })
            .OrderBy(x => x.ObservedAt)
            .ToListAsync(ct);

        var seriesByMetric = seriesData
            .GroupBy(x => x.Code)
            .ToDictionary(
                g => g.Key,
                g =>
                    g.Select(x => new PatientOverviewMetricPoint(x.ObservedAt, x.Value)).ToList()
                    as IReadOnlyList<PatientOverviewMetricPoint>
            );

        // Unit code lookup for display (client-side dedup to avoid GroupBy+Join translation)
        var distinctUnits = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Where(m => m.PatientId == patientId)
            .Join(
                dbContext.MeasurementMetrics.AsNoTracking(),
                m => m.MetricId,
                metric => metric.Id,
                (m, metric) => new { metric.Code, metric.DefaultUnitId }
            )
            .Where(x => clinicalMetricCodes.Contains(x.Code))
            .ToListAsync(ct);
        var distinctByCode = distinctUnits.GroupBy(x => x.Code).Select(g => g.First()).ToList();
        var unitCodes = new Dictionary<string, string>();
        if (distinctByCode.Count > 0)
        {
            var unitMap = await dbContext
                .UnitOfMeasures.AsNoTracking()
                .Where(u => distinctByCode.Select(d => d.DefaultUnitId).Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Code, ct);
            foreach (var d in distinctByCode)
            {
                if (unitMap.TryGetValue(d.DefaultUnitId, out var uc))
                    unitCodes[d.Code] = uc;
            }
        }

        var unitSymbolLookup = await dbContext
            .UnitOfMeasures.AsNoTracking()
            .Where(u => u.IsActive)
            .ToDictionaryAsync(u => u.Code, u => u.Symbol, ct);

        string? ResolveUnit(string? metricCode)
        {
            if (metricCode is null)
                return null;
            return
                unitCodes.TryGetValue(metricCode, out var code)
                && unitSymbolLookup.TryGetValue(code, out var sym)
                ? sym
                : null;
        }

        PatientOverviewMetricSnapshot? BuildSnapshot(string metricCode)
        {
            var latest = latestMeasurements.FirstOrDefault(x => x.Code == metricCode);
            var baseline = baselines.FirstOrDefault(x => x.Code == metricCode);
            var series = seriesByMetric.TryGetValue(metricCode, out var s) ? s : [];

            decimal? deltaPct = null;
            if (latest is not null && baseline is not null && baseline.b.Value != 0m)
            {
                deltaPct = Math.Round(
                    (latest.m.Value - baseline.b.Value) / baseline.b.Value * 100m,
                    1
                );
            }

            return new PatientOverviewMetricSnapshot(
                latest?.m.Value,
                ResolveUnit(metricCode),
                latest?.m.ObservedAt,
                baseline?.b.Value,
                deltaPct,
                series
            );
        }

        var medicionesClinicas = new PatientOverviewClinicalMetricsDto(
            BuildSnapshot("bmi"),
            BuildSnapshot(Hba1cMetricCode),
            BuildSnapshot(BodyFatMetricCode),
            BuildSnapshot(GlucoseMetricCode)
        );

        return new PatientOverviewDto(
            patientName,
            new PatientOverviewEnrollment(
                enrollment.Id,
                enrollment.TemplateId,
                template?.Name,
                enrollment.Status.ToString(),
                enrollment.Timezone,
                enrollment.CreatedAt,
                enrollment.CurrentWeekNumber,
                template?.TotalWeeks ?? 83
            ),
            streak is not null
                ? new PatientOverviewStreak(
                    streak.CurrentStreak,
                    streak.LongestStreak,
                    streak.FreezesRemaining,
                    streak.NbCurrentStreak,
                    streak.NbLongestStreak
                )
                : null,
            new PatientOverviewXp(balance, level, nextLevelAt),
            tareasHoyDto,
            adherenciaSemana,
            evolucion,
            scores,
            weaknesses,
            interventions,
            pendingAdaptations,
            clinicalReviews,
            checkins,
            medicionesClinicas
        );
    }

    // ===================== Biometría (SPEC §06) =====================

    private const string WaistMetricCode = "waist";
    private const string HipMetricCode = "hip";
    private const string WristMetricCode = "wrist";

    private static string ClassifyImc(decimal imc) =>
        imc switch
        {
            < 18.5m => "Bajo peso",
            < 25m => "Normal",
            < 30m => "Sobrepeso",
            < 35m => "Obesidad I",
            _ => "Obesidad II-III",
        };

    private static string ClassifyGlucosa(decimal glucose) =>
        glucose switch
        {
            < 100m => "Normal",
            < 126m => "Prediabetes",
            _ => "Elevada",
        };

    private static string ClassifyGrasa(decimal grasa, string? gender) =>
        gender?.ToLowerInvariant() switch
        {
            "masculino" or "m" => grasa switch
            {
                <= 18m => "Óptimo",
                <= 24m => "Normal",
                <= 29m => "Alto",
                _ => "Obesidad",
            },
            "femenino" or "f" => grasa switch
            {
                <= 23m => "Óptimo",
                <= 31m => "Normal",
                <= 37m => "Alto",
                _ => "Obesidad",
            },
            _ => grasa switch
            {
                <= 20m => "Óptimo",
                <= 27m => "Normal",
                <= 33m => "Alto",
                _ => "Obesidad",
            },
        };

    /// <summary>Información básica del paciente (PatientId, Gender, CityId) para métricas biométricas.</summary>
    public async Task<PatientBiometriaInfoDto?> GetPatientBiometriaInfoAsync(
        Guid enrollmentId,
        CancellationToken ct = default
    )
    {
        return await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Id == enrollmentId)
            .Join(
                dbContext.PatientProfiles.AsNoTracking(),
                e => e.PatientId,
                p => p.Id,
                (e, p) => new PatientBiometriaInfoDto(p.Id, p.Gender, p.CityId)
            )
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Resumen comunitario de Biometría (SPEC §06, dashboard comunitario).</summary>
    public async Task<BiometriaCommunityDto> GetBiometriaCommunityAsync(
        CancellationToken ct = default
    )
    {
        // --- FAST PATH: Pre-agregación CQRS si existen métricas en app.biometria_daily_metrics ---
        var hasRollupData = await dbContext.BiometriaDailyMetrics.AsNoTracking().AnyAsync(ct);
        if (hasRollupData)
        {
            var rollup = await dbContext.BiometriaDailyMetrics.AsNoTracking().ToListAsync(ct);

            // Averages
            var imcAvgRow = rollup
                .Where(r => r.MetricKey == "community_avg" && r.DimensionKey == "imc")
                .ToList();
            var grasaAvgRow = rollup
                .Where(r => r.MetricKey == "community_avg" && r.DimensionKey == "grasa")
                .ToList();
            var glucosaAvgRow = rollup
                .Where(r => r.MetricKey == "community_avg" && r.DimensionKey == "glucosa")
                .ToList();

            decimal? rAvgImc =
                imcAvgRow.Sum(r => r.TotalCount) > 0
                    ? Math.Round(
                        imcAvgRow.Sum(r => r.TotalValue) / imcAvgRow.Sum(r => r.TotalCount),
                        1
                    )
                    : null;
            decimal? rAvgGrasa =
                grasaAvgRow.Sum(r => r.TotalCount) > 0
                    ? Math.Round(
                        grasaAvgRow.Sum(r => r.TotalValue) / grasaAvgRow.Sum(r => r.TotalCount),
                        1
                    )
                    : null;
            decimal? rAvgGlucosa =
                glucosaAvgRow.Sum(r => r.TotalCount) > 0
                    ? Math.Round(
                        glucosaAvgRow.Sum(r => r.TotalValue) / glucosaAvgRow.Sum(r => r.TotalCount),
                        1
                    )
                    : null;

            // IMC distribution (OMS 5 categories)
            var imcCatNames = new[]
            {
                "Bajo peso",
                "Normal",
                "Sobrepeso",
                "Obesidad I",
                "Obesidad II-III",
            };
            var rImcBuckets = imcCatNames
                .Select(cat => new ImcBucket(
                    cat,
                    (int)
                        rollup
                            .Where(r => r.MetricKey == "imc_distribution" && r.DimensionKey == cat)
                            .Sum(r => r.TotalCount)
                ))
                .ToArray();

            // Grasa distribution by sex
            var grasaMaleNames = new[] { "Óptimo", "Normal", "Alto", "Obesidad" };
            var grasaFemaleNames = new[] { "Óptimo", "Normal", "Alto", "Obesidad" };

            var rGrasaMaleBuckets = grasaMaleNames
                .Select(cat => new GrBodyFatBucket(
                    cat,
                    (int)
                        rollup
                            .Where(r =>
                                r.MetricKey == "grasa_distribution"
                                && (r.DimensionKey == $"male_{cat}" || r.DimensionKey == cat)
                            )
                            .Sum(r => r.TotalCount)
                ))
                .ToArray();

            var rGrasaFemaleBuckets = grasaFemaleNames
                .Select(cat => new GrBodyFatBucket(
                    cat,
                    (int)
                        rollup
                            .Where(r =>
                                r.MetricKey == "grasa_distribution"
                                && r.DimensionKey == $"female_{cat}"
                            )
                            .Sum(r => r.TotalCount)
                ))
                .ToArray();

            // Glucosa distribution
            var glucCatNames = new[] { "Normal", "Prediabetes", "Elevada", "Sin dato" };
            var rGlucBuckets = glucCatNames
                .Select(cat => new GlucosaBucket(
                    cat,
                    (int)
                        rollup
                            .Where(r =>
                                r.MetricKey == "glucosa_distribution" && r.DimensionKey == cat
                            )
                            .Sum(r => r.TotalCount)
                ))
                .ToArray();

            // La distribución y los promedios son acumulables en el rollup,
            // pero "mejorando" depende de las dos últimas mediciones de cada
            // paciente activo. No debe devolverse un cero fijo cuando el
            // rollup existe: se calcula sobre esa ventana acotada y actual.
            var activePatientIds = dbContext
                .ProgramEnrollments.AsNoTracking()
                .Where(e => e.Status == ProgramEnrollmentStatus.Active)
                .Select(e => e.PatientId)
                .Distinct();
            var latestBmiReadings = await activePatientIds
                .SelectMany(patientId => dbContext.ClinicalMeasurements.AsNoTracking()
                    .Where(measurement => measurement.PatientId == patientId
                        && measurement.Metric != null && measurement.Metric.Code == "bmi" && measurement.Value > 0)
                    .OrderByDescending(measurement => measurement.ObservedAt)
                    .ThenByDescending(measurement => measurement.Id)
                    .Take(2)
                    .Select(measurement => new
                    {
                        measurement.PatientId,
                        measurement.Value,
                        measurement.ObservedAt,
                    }))
                .ToListAsync(ct);
            var rImprovingCount = latestBmiReadings
                .GroupBy(reading => reading.PatientId)
                .Count(group =>
                {
                    var readings = group
                        .OrderByDescending(reading => reading.ObservedAt)
                        .Take(2)
                        .ToArray();
                    return readings.Length == 2 && readings[0].Value < readings[1].Value - 0.3m;
                });

            // Si hay datos agregados en rollup, devolvemos DTO fast-path
            return new BiometriaCommunityDto(
                rAvgImc,
                rAvgGrasa,
                rAvgGlucosa,
                rImprovingCount,
                rImcBuckets,
                new GrasaDistribution(rGrasaMaleBuckets, rGrasaFemaleBuckets),
                rGlucBuckets,
                [],
                [],
                []
            );
        }

        // --- FALLBACK OLTP (Scan completo si el rollup está vacío) ---
        var activeEnrollments = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Status == ProgramEnrollmentStatus.Active)
            .Select(e => new
            {
                e.PatientId,
                e.CurrentWeekNumber,
                e.StartLocalDate,
            })
            .ToListAsync(ct);

        var patientIds = activeEnrollments.Select(e => e.PatientId).Distinct().ToList();
        if (patientIds.Count == 0)
        {
            return new BiometriaCommunityDto(
                null,
                null,
                null,
                0,
                [],
                new GrasaDistribution([], []),
                [],
                [],
                [],
                []
            );
        }

        var patientNames = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => patientIds.Contains(p.Id))
            .Select(p => new
            {
                p.Id,
                Name = (p.FirstName + " " + p.LastName).Trim(),
                p.Gender,
            })
            .ToDictionaryAsync(p => p.Id, ct);

        // Latest measurement per patient per metric (client-side grouping to avoid EF translation limits with GroupBy+First/Take)
        var biometriaMetrics = new[] { "bmi", BodyFatMetricCode, GlucoseMetricCode };
        var allBiometriaRaw = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Join(
                dbContext.MeasurementMetrics.AsNoTracking(),
                m => m.MetricId,
                metric => metric.Id,
                (m, metric) =>
                    new
                    {
                        m.PatientId,
                        metric.Code,
                        m.Value,
                        m.ObservedAt,
                    }
            )
            .Where(x => patientIds.Contains(x.PatientId) && biometriaMetrics.Contains(x.Code))
            .ToListAsync(ct);
        var latestByPatient = allBiometriaRaw
            .GroupBy(x => new { x.PatientId, x.Code })
            .Select(g => g.OrderByDescending(x => x.ObservedAt).First())
            .ToList();

        var bmiByPatient = latestByPatient
            .Where(x => x.Code == "bmi")
            .ToDictionary(x => x.PatientId, x => x.Value);
        var grasaByPatient = latestByPatient
            .Where(x => x.Code == BodyFatMetricCode)
            .ToDictionary(x => x.PatientId, x => x.Value);
        var glucosaByPatient = latestByPatient
            .Where(x => x.Code == GlucoseMetricCode)
            .ToDictionary(x => x.PatientId, x => x.Value);

        // Averages
        decimal? avgImc =
            bmiByPatient.Count > 0 ? Math.Round(bmiByPatient.Values.Average(), 1) : null;
        decimal? avgGrasa =
            grasaByPatient.Count > 0 ? Math.Round(grasaByPatient.Values.Average(), 1) : null;
        decimal? avgGlucosa =
            glucosaByPatient.Count > 0 ? Math.Round(glucosaByPatient.Values.Average(), 1) : null;

        // Improving count: same threshold as the patient trend classification.
        var allBmiRaw = allBiometriaRaw
            .Where(x => x.Code == "bmi")
            .GroupBy(x => x.PatientId)
            .SelectMany(g => g.OrderByDescending(x => x.ObservedAt).Take(2))
            .ToList();
        var improvingCount = allBmiRaw
            .GroupBy(x => x.PatientId)
            .Count(g =>
            {
                var ordered = g.OrderByDescending(x => x.ObservedAt).ToList();
                return ordered.Count >= 2 && ordered[0].Value < ordered[1].Value - 0.3m;
            });

        // IMC distribution (OMS 5 categories)
        var imcBuckets = new[]
        {
            new ImcBucket("Bajo peso", 0),
            new ImcBucket("Normal", 0),
            new ImcBucket("Sobrepeso", 0),
            new ImcBucket("Obesidad I", 0),
            new ImcBucket("Obesidad II-III", 0),
        };
        foreach (var (_, val) in bmiByPatient)
        {
            var idx = val switch
            {
                < 18.5m => 0,
                < 25m => 1,
                < 30m => 2,
                < 35m => 3,
                _ => 4,
            };
            imcBuckets[idx] = imcBuckets[idx] with { Count = imcBuckets[idx].Count + 1 };
        }

        // Grasa distribution by sex
        var grasaMaleBuckets = new[]
        {
            new GrBodyFatBucket("Óptimo", 0),
            new GrBodyFatBucket("Normal", 0),
            new GrBodyFatBucket("Alto", 0),
            new GrBodyFatBucket("Obesidad", 0),
        };
        var grasaFemaleBuckets = new[]
        {
            new GrBodyFatBucket("Óptimo", 0),
            new GrBodyFatBucket("Normal", 0),
            new GrBodyFatBucket("Alto", 0),
            new GrBodyFatBucket("Obesidad", 0),
        };
        foreach (var (pid, val) in grasaByPatient)
        {
            var gender = patientNames.TryGetValue(pid, out var pn) ? pn.Gender : null;
            var idx = ClassifyGrasaIdx(val, gender);
            if (gender?.ToLowerInvariant() is "masculino" or "m")
                grasaMaleBuckets[idx] = grasaMaleBuckets[idx] with
                {
                    Count = grasaMaleBuckets[idx].Count + 1,
                };
            else
                grasaFemaleBuckets[idx] = grasaFemaleBuckets[idx] with
                {
                    Count = grasaFemaleBuckets[idx].Count + 1,
                };
        }

        // Glucosa distribution
        var glucBuckets = new[]
        {
            new GlucosaBucket("Normal", 0),
            new GlucosaBucket("Prediabetes", 0),
            new GlucosaBucket("Elevada", 0),
            new GlucosaBucket("Sin dato", 0),
        };
        foreach (var pid in patientIds)
        {
            if (glucosaByPatient.TryGetValue(pid, out var gv))
            {
                var idx =
                    gv < 100m ? 0
                    : gv < 126m ? 1
                    : 2;
                glucBuckets[idx] = glucBuckets[idx] with { Count = glucBuckets[idx].Count + 1 };
            }
            else
            {
                glucBuckets[3] = glucBuckets[3] with { Count = glucBuckets[3].Count + 1 };
            }
        }

        // Evolution weekly (last 12 weeks)
        var today = PatientLocalToday(configuration["Program:DefaultTimezone"] ?? "America/Bogota");
        var evolutionWeekly = new List<BiometriaWeeklyPoint>();
        for (var w = 11; w >= 0; w--)
        {
            var weekStart = ErpWeekStart(today.AddDays(-w * 7));
            var weekEnd = weekStart.AddDays(7);
            var weekStartUtc = DateTime.SpecifyKind(
                weekStart.ToDateTime(TimeOnly.MinValue),
                DateTimeKind.Utc
            );
            var weekEndUtc = DateTime.SpecifyKind(
                weekEnd.ToDateTime(TimeOnly.MinValue),
                DateTimeKind.Utc
            );

            var weekMeasurements = allBiometriaRaw
                .Where(x => x.ObservedAt >= weekStartUtc && x.ObservedAt < weekEndUtc)
                .GroupBy(x => new { x.PatientId, x.Code })
                .Select(g => g.OrderByDescending(x => x.ObservedAt).First())
                .ToList();

            var weekBmiVals = weekMeasurements
                .Where(x => x.Code == "bmi")
                .Select(x => x.Value)
                .ToList();
            var weekGrasaVals = weekMeasurements
                .Where(x => x.Code == BodyFatMetricCode)
                .Select(x => x.Value)
                .ToList();
            var weekGlucVals = weekMeasurements
                .Where(x => x.Code == GlucoseMetricCode)
                .Select(x => x.Value)
                .ToList();

            evolutionWeekly.Add(
                new BiometriaWeeklyPoint(
                    weekStart,
                    weekBmiVals.Count > 0 ? Math.Round(weekBmiVals.Average(), 1) : null,
                    weekGrasaVals.Count > 0 ? Math.Round(weekGrasaVals.Average(), 1) : null,
                    weekGlucVals.Count > 0 ? Math.Round(weekGlucVals.Average(), 1) : null
                )
            );
        }

        // Cities
        var citiesRaw = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Status == ProgramEnrollmentStatus.Active)
            .Join(
                dbContext.PatientProfiles.AsNoTracking(),
                e => e.PatientId,
                p => p.Id,
                (e, p) => new { p.Id, p.CityId }
            )
            .Where(x => x.CityId != null)
            .GroupBy(x => x.CityId!.Value)
            .Select(g => new { CityId = g.Key, Count = g.Count() })
            .ToListAsync(ct);

        var cityIds = citiesRaw.Select(c => c.CityId).ToList();
        var cityDetails = await dbContext
            .Cities.AsNoTracking()
            .Where(c => cityIds.Contains(c.Id))
            .Join(
                dbContext.States.AsNoTracking(),
                c => c.StateId,
                s => s.Id,
                (c, s) =>
                    new
                    {
                        c.Id,
                        c.Name,
                        s.Code,
                    }
            )
            .ToListAsync(ct);

        var cityDetailMap = cityDetails.ToDictionary(c => c.Id);
        var patientCityMap = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => patientIds.Contains(p.Id) && p.CityId != null)
            .Select(p => new { p.Id, CityId = p.CityId!.Value })
            .ToDictionaryAsync(p => p.Id, p => p.CityId, ct);
        var cities = new List<BiometriaCityPoint>();
        foreach (var c in citiesRaw)
        {
            var detail = cityDetailMap.TryGetValue(c.CityId, out var cd) ? cd : null;
            var cityPatientIds = patientCityMap
                .Where(kv => kv.Value == c.CityId)
                .Select(kv => kv.Key)
                .ToList();
            var cityBmiVals = cityPatientIds
                .Where(pid => bmiByPatient.ContainsKey(pid))
                .Select(pid => bmiByPatient[pid])
                .ToList();
            cities.Add(
                new BiometriaCityPoint(
                    c.CityId,
                    detail?.Name ?? "Desconocido",
                    detail?.Code,
                    c.Count,
                    cityBmiVals.Count > 0 ? Math.Round(cityBmiVals.Average(), 1) : null,
                    null,
                    null
                )
            );
        }

        // Alerts: top 4 where IMC >= 35 or glucosa >= 126 or ICC alto
        var alerts = new List<BiometriaAlert>();
        var iccValues = await GetIccByPatientAsync(patientIds, ct);
        foreach (var pid in patientIds)
        {
            var imc = bmiByPatient.GetValueOrDefault(pid);
            var glucosa = glucosaByPatient.GetValueOrDefault(pid);
            var icc = iccValues.GetValueOrDefault(pid);
            var gender = patientNames.TryGetValue(pid, out var pn) ? pn.Gender : null;
            var iccAlto =
                iccValues.TryGetValue(pid, out var iccVal)
                && (
                    (gender?.ToLowerInvariant() is "masculino" or "m" && iccVal > 0.90m)
                    || iccVal > 0.85m
                );

            var reasons = new List<string>();
            if (imc >= 35m)
                reasons.Add("IMC ≥ 35");
            if (glucosa >= 126m)
                reasons.Add("Glucosa ≥ 126");
            if (iccAlto)
                reasons.Add("ICC alto");

            if (reasons.Count > 0 && alerts.Count < 4)
            {
                var name = patientNames.TryGetValue(pid, out var pn2) ? pn2.Name : "Persona";
                alerts.Add(
                    new BiometriaAlert(pid, name, string.Join(", ", reasons), imc, glucosa, icc)
                );
            }
        }

        return new BiometriaCommunityDto(
            avgImc,
            avgGrasa,
            avgGlucosa,
            improvingCount,
            imcBuckets,
            new GrasaDistribution(grasaMaleBuckets, grasaFemaleBuckets),
            glucBuckets,
            evolutionWeekly,
            cities,
            alerts
        );
    }

    private static int ClassifyGrasaIdx(decimal grasa, string? gender) =>
        gender?.ToLowerInvariant() switch
        {
            "masculino" or "m" => grasa switch
            {
                <= 18m => 0,
                <= 24m => 1,
                <= 29m => 2,
                _ => 3,
            },
            "femenino" or "f" => grasa switch
            {
                <= 23m => 0,
                <= 31m => 1,
                <= 37m => 2,
                _ => 3,
            },
            _ => grasa switch
            {
                <= 20m => 0,
                <= 27m => 1,
                <= 33m => 2,
                _ => 3,
            },
        };

    private async Task<Dictionary<Guid, decimal>> GetIccByPatientAsync(
        List<Guid> patientIds,
        CancellationToken ct
    )
    {
        var result = new Dictionary<Guid, decimal>();
        var waistCode = WaistMetricCode;
        var hipCode = HipMetricCode;

        var allIccRaw = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Join(
                dbContext.MeasurementMetrics.AsNoTracking(),
                m => m.MetricId,
                metric => metric.Id,
                (m, metric) =>
                    new
                    {
                        m.PatientId,
                        metric.Code,
                        m.Value,
                        m.ObservedAt,
                    }
            )
            .Where(x =>
                patientIds.Contains(x.PatientId) && (x.Code == waistCode || x.Code == hipCode)
            )
            .ToListAsync(ct);
        var measurements = allIccRaw
            .GroupBy(x => new { x.PatientId, x.Code })
            .Select(g => g.OrderByDescending(x => x.ObservedAt).First())
            .ToList();

        var waistByPatient = measurements
            .Where(x => x.Code == waistCode)
            .ToDictionary(x => x.PatientId, x => x.Value);
        var hipByPatient = measurements
            .Where(x => x.Code == hipCode)
            .ToDictionary(x => x.PatientId, x => x.Value);

        foreach (var pid in patientIds)
        {
            if (
                waistByPatient.TryGetValue(pid, out var waist)
                && hipByPatient.TryGetValue(pid, out var hip)
                && hip > 0
            )
            {
                result[pid] = Math.Round(waist / hip, 2);
            }
        }

        return result;
    }

    /// <summary>Listado paginado de pacientes con indicadores de biometría.</summary>
    public async Task<(
        IReadOnlyList<BiometriaPatientListItemDto> Items,
        int Total
    )> ListBiometriaPatientsAsync(
        string? search,
        string? gender,
        string? imcCategory,
        string? glucosaCategory,
        string? grasaCategory,
        string? trend,
        Guid? cityId,
        string? stateAbbr,
        int page,
        int pageSize,
        CancellationToken ct = default
    )
    {
        var activeEnrollments = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .Where(e => e.Status == ProgramEnrollmentStatus.Active)
            .Select(e => new
            {
                e.Id,
                e.PatientId,
                e.CurrentWeekNumber,
                e.StartLocalDate,
            })
            .ToListAsync(ct);

        var patientIds = activeEnrollments.Select(e => e.PatientId).Distinct().ToList();
        var patientData = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => patientIds.Contains(p.Id))
            .Select(p => new
            {
                p.Id,
                p.FirstName,
                p.LastName,
                p.Gender,
                p.DateOfBirth,
                p.CityId,
                City = p.City != null ? p.City.Name : null,
            })
            .ToListAsync(ct);

        var patientMap = patientData.ToDictionary(p => p.Id);

        // Streaks
        var enrollmentIds = activeEnrollments.Select(e => e.Id).ToList();
        var streaks = await dbContext
            .StreakStates.AsNoTracking()
            .Where(s => enrollmentIds.Contains(s.EnrollmentId))
            .ToListAsync(ct);

        var enrollmentStreaks = streaks.ToDictionary(s => s.EnrollmentId);

        // Latest measurements per patient (client-side grouping)
        var biometriaMetrics = new[]
        {
            "bmi",
            BodyFatMetricCode,
            GlucoseMetricCode,
            "weight",
            "height",
            WaistMetricCode,
            HipMetricCode,
        };
        var allLatestRaw = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Join(
                dbContext.MeasurementMetrics.AsNoTracking(),
                m => m.MetricId,
                metric => metric.Id,
                (m, metric) =>
                    new
                    {
                        m.PatientId,
                        metric.Code,
                        m.Value,
                        m.ObservedAt,
                    }
            )
            .Where(x => patientIds.Contains(x.PatientId) && biometriaMetrics.Contains(x.Code))
            .ToListAsync(ct);
        var latestByPatient = allLatestRaw
            .GroupBy(x => new { x.PatientId, x.Code })
            .Select(g => g.OrderByDescending(x => x.ObservedAt).First())
            .ToList();

        var metricByPatient = latestByPatient
            .GroupBy(x => x.PatientId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(x => x.Code, x => x.Value));

        var iccValues = await GetIccByPatientAsync(patientIds, ct);

        // Trend: compare two most recent BMI values per patient
        var trendByPatient = allLatestRaw
            .Where(x => x.Code == "bmi")
            .GroupBy(x => x.PatientId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var ordered = g.OrderByDescending(x => x.ObservedAt).ToList();
                    if (ordered.Count < 2)
                        return "estable";
                    var delta = ordered[0].Value - ordered[1].Value;
                    return delta < -0.3m ? "mejorando"
                        : delta > 0.3m ? "empeorando"
                        : "estable";
                }
            );

        // Build list
        var allItems = new List<BiometriaPatientListItemDto>();
        foreach (var enroll in activeEnrollments)
        {
            if (!patientMap.TryGetValue(enroll.PatientId, out var pd))
                continue;

            var metrics = metricByPatient.GetValueOrDefault(
                enroll.PatientId,
                new Dictionary<string, decimal>()
            );
            var imc = metrics.GetValueOrDefault("bmi");
            var grasa = metrics.GetValueOrDefault(BodyFatMetricCode);
            var glucosa = metrics.GetValueOrDefault(GlucoseMetricCode);
            var weight = metrics.GetValueOrDefault("weight");
            var height = metrics.GetValueOrDefault("height");
            var waist = metrics.GetValueOrDefault(WaistMetricCode);
            var hip = metrics.GetValueOrDefault(HipMetricCode);
            var icc = iccValues.GetValueOrDefault(enroll.PatientId);
            var streak = enrollmentStreaks.GetValueOrDefault(enroll.Id);

            var age = pd.DateOfBirth.HasValue
                ? (int?)((DateTime.UtcNow - pd.DateOfBirth.Value).TotalDays / 365.25)
                : null;

            allItems.Add(
                new BiometriaPatientListItemDto(
                    enroll.PatientId,
                    $"{pd.FirstName} {pd.LastName}".Trim(),
                    pd.Gender,
                    age,
                    pd.City,
                    weight > 0 ? weight : null,
                    height > 0 ? height : null,
                    imc > 0 ? imc : null,
                    imc > 0 ? ClassifyImc(imc) : null,
                    waist > 0 ? waist : null,
                    hip > 0 ? hip : null,
                    icc > 0 ? icc : null,
                    grasa > 0 ? grasa : null,
                    grasa > 0 ? ClassifyGrasa(grasa, pd.Gender) : null,
                    glucosa > 0 ? glucosa : null,
                    glucosa > 0 ? ClassifyGlucosa(glucosa) : null,
                    enroll.CurrentWeekNumber,
                    streak?.CurrentStreak ?? 0,
                    trendByPatient.GetValueOrDefault(enroll.PatientId)
                )
            );
        }

        // Apply filters
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            allItems = allItems
                .Where(i => i.Name.Contains(s, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        if (!string.IsNullOrWhiteSpace(gender))
        {
            var gNorm = gender.Trim().ToLowerInvariant() switch
            {
                "male" or "masculino" or "m" or "hombre" => "male",
                "female" or "femenino" or "f" or "mujer" => "female",
                _ => gender.Trim().ToLowerInvariant(),
            };
            string Canon(string s) =>
                s.Trim().ToLowerInvariant() switch
                {
                    "male" or "masculino" or "m" or "hombre" => "male",
                    "female" or "femenino" or "f" or "mujer" => "female",
                    _ => s.Trim().ToLowerInvariant(),
                };
            allItems = allItems.Where(i => i.Gender != null && Canon(i.Gender) == gNorm).ToList();
        }
        if (!string.IsNullOrWhiteSpace(imcCategory))
        {
            allItems = allItems
                .Where(i =>
                    i.ImcCategory != null
                    && i.ImcCategory.StartsWith(imcCategory, StringComparison.OrdinalIgnoreCase)
                )
                .ToList();
        }
        if (!string.IsNullOrWhiteSpace(glucosaCategory))
        {
            allItems = allItems
                .Where(i =>
                    i.GlucosaCategory != null
                    && i.GlucosaCategory.Equals(glucosaCategory, StringComparison.OrdinalIgnoreCase)
                )
                .ToList();
        }
        if (cityId.HasValue)
        {
            allItems = allItems
                .Where(i =>
                {
                    if (!patientMap.TryGetValue(i.PatientId, out var pd2))
                        return false;
                    return pd2.CityId.HasValue && pd2.CityId.Value == cityId.Value;
                })
                .ToList();
        }
        if (!string.IsNullOrWhiteSpace(stateAbbr))
        {
            var targetState = stateAbbr.Trim().ToUpperInvariant();
            // City -> State.Code mapping for current page's patients (small set ≤ active enrollments)
            var cityIds = patientData
                .Where(p => p.CityId.HasValue)
                .Select(p => p.CityId!.Value)
                .Distinct()
                .ToList();
            var cityStateMapLocal = await dbContext
                .Cities.AsNoTracking()
                .Where(c => cityIds.Contains(c.Id))
                .Select(c => new { c.Id, StateCode = c.State != null ? c.State.Code : null })
                .ToDictionaryAsync(c => c.Id, c => c.StateCode, ct);
            allItems = allItems
                .Where(i =>
                {
                    if (!patientMap.TryGetValue(i.PatientId, out var pd2) || !pd2.CityId.HasValue)
                        return false;
                    if (
                        !cityStateMapLocal.TryGetValue(pd2.CityId.Value, out var code)
                        || string.IsNullOrWhiteSpace(code)
                    )
                        return false;
                    return code.Equals(targetState, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
        }
        if (!string.IsNullOrWhiteSpace(grasaCategory))
        {
            var gNorm = grasaCategory.Trim().ToLowerInvariant();
            allItems = allItems
                .Where(i =>
                    i.PctGrasaCategory != null
                    && string.Equals(
                        i.PctGrasaCategory.Trim().ToLowerInvariant(),
                        gNorm,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                .ToList();
        }
        if (!string.IsNullOrWhiteSpace(trend))
        {
            var tNorm = trend.Trim().ToLowerInvariant();
            allItems = allItems
                .Where(i =>
                    i.Trend != null
                    && string.Equals(
                        i.Trend.Trim().ToLowerInvariant(),
                        tNorm,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                .ToList();
        }

        var total = allItems.Count;
        var items = allItems
            .OrderBy(i => i.Name)
            .ThenBy(i => i.PatientId)
            .Skip((Math.Max(1, page) - 1) * pageSize)
            .Take(Math.Clamp(pageSize, 1, 100))
            .ToList();

        return (items, total);
    }

    /// <summary>Detalle de biometría de un paciente.</summary>
    public async Task<BiometriaPatientDetailDto?> GetBiometriaPatientAsync(
        Guid patientId,
        CancellationToken ct = default
    )
    {
        var enrollment = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .FirstOrDefaultAsync(
                e => e.PatientId == patientId && e.Status == ProgramEnrollmentStatus.Active,
                ct
            );

        if (enrollment is null)
            return null;

        var patient = await dbContext
            .PatientProfiles.AsNoTracking()
            .Where(p => p.Id == patientId)
            .Select(p => new
            {
                p.FirstName,
                p.LastName,
                p.Gender,
                p.DateOfBirth,
            })
            .FirstOrDefaultAsync(ct);

        if (patient is null)
            return null;

        var age = patient.DateOfBirth.HasValue
            ? (int?)((DateTime.UtcNow - patient.DateOfBirth.Value).TotalDays / 365.25)
            : null;

        // Weekly history (all weeks with measurements, up to 12)
        var biometriaMetrics = new[]
        {
            "bmi",
            BodyFatMetricCode,
            GlucoseMetricCode,
            "weight",
            "height",
            WaistMetricCode,
            HipMetricCode,
            WristMetricCode,
        };
        var patientMeasurements = await dbContext
            .ClinicalMeasurements.AsNoTracking()
            .Join(
                dbContext.MeasurementMetrics.AsNoTracking(),
                m => m.MetricId,
                metric => metric.Id,
                (m, metric) =>
                    new
                    {
                        m.PatientId,
                        metric.Code,
                        m.Value,
                        m.ObservedAt,
                    }
            )
            .Where(x => x.PatientId == patientId && biometriaMetrics.Contains(x.Code))
            .OrderByDescending(x => x.ObservedAt)
            .Take(250) // enough for 12 weeks × 8 metrics
            .ToListAsync(ct);

        // Group by week
        var weeklyGroups = patientMeasurements
            .GroupBy(x => ErpWeekStart(DateOnly.FromDateTime(x.ObservedAt.Date)))
            .OrderByDescending(g => g.Key)
            .Take(12)
            .ToList();

        var historialSemanal = new List<WeeklyBiometria>();
        decimal? prevImc = null,
            prevGrasa = null,
            prevGlucosa = null;

        foreach (var wg in weeklyGroups.AsEnumerable().Reverse())
        {
            var weekLatest = wg.GroupBy(x => x.Code)
                .Select(g => g.First())
                .ToDictionary(x => x.Code, x => x.Value);

            var imc = weekLatest.GetValueOrDefault("bmi");
            var grasa = weekLatest.GetValueOrDefault(BodyFatMetricCode);
            var glucosa = weekLatest.GetValueOrDefault(GlucoseMetricCode);
            var weight = weekLatest.GetValueOrDefault("weight");
            var height = weekLatest.GetValueOrDefault("height");
            var waist = weekLatest.GetValueOrDefault(WaistMetricCode);
            var hip = weekLatest.GetValueOrDefault(HipMetricCode);
            var icc = waist > 0 && hip > 0 ? Math.Round(waist / hip, 2) : (decimal?)null;

            historialSemanal.Add(
                new WeeklyBiometria(
                    wg.Key,
                    imc > 0 ? imc : null,
                    grasa > 0 ? grasa : null,
                    glucosa > 0 ? glucosa : null,
                    weight > 0 ? weight : null,
                    height > 0 ? height : null,
                    waist > 0 ? waist : null,
                    hip > 0 ? hip : null,
                    icc,
                    prevImc.HasValue && imc > 0 ? Math.Round(imc - prevImc.Value, 1) : null,
                    prevGrasa.HasValue && grasa > 0 ? Math.Round(grasa - prevGrasa.Value, 1) : null,
                    prevGlucosa.HasValue && glucosa > 0
                        ? Math.Round(glucosa - prevGlucosa.Value, 1)
                        : null
                )
            );

            if (imc > 0)
                prevImc = imc;
            if (grasa > 0)
                prevGrasa = grasa;
            if (glucosa > 0)
                prevGlucosa = glucosa;
        }

        historialSemanal.Reverse();

        // Trend
        string? trend = null;
        if (historialSemanal.Count >= 2)
        {
            var first = historialSemanal.First();
            var last = historialSemanal.Last();
            if (last.Imc.HasValue && first.Imc.HasValue)
            {
                trend =
                    last.Imc < first.Imc ? "mejorando"
                    : last.Imc > first.Imc ? "empeorando"
                    : "estable";
            }
        }

        // Adherence heatmap: last 28 days of task completions (7×4)
        var today = PatientLocalToday(configuration["Program:DefaultTimezone"] ?? "America/Bogota");
        var heatmapStart = today.AddDays(-27);
        var completions = await dbContext
            .TaskCompletions.AsNoTracking()
            .Where(tc =>
                tc.EnrollmentId == enrollment.Id
                && tc.LocalDate >= heatmapStart
                && tc.LocalDate <= today
            )
            .Select(tc => tc.LocalDate)
            .Distinct()
            .ToListAsync(ct);
        var completionSet = completions.ToHashSet();

        var heatmap = new List<HeatmapDay>();
        for (var d = 0; d < 28; d++)
        {
            var date = heatmapStart.AddDays(d);
            heatmap.Add(new HeatmapDay(d, completionSet.Contains(date), date));
        }

        // Biometría exacta (latest per metric)
        var latestMetrics = patientMeasurements
            .GroupBy(x => x.Code)
            .ToDictionary(g => g.Key, g => g.First().Value);

        var exactaWeight = latestMetrics.GetValueOrDefault("weight");
        var exactaHeight = latestMetrics.GetValueOrDefault("height");
        var exactaWaist = latestMetrics.GetValueOrDefault(WaistMetricCode);
        var exactaHip = latestMetrics.GetValueOrDefault(HipMetricCode);
        var exactaWrist = latestMetrics.GetValueOrDefault(WristMetricCode);
        var exactaGrasa = latestMetrics.GetValueOrDefault(BodyFatMetricCode);

        var exactaIcc =
            exactaWaist > 0 && exactaHip > 0
                ? Math.Round(exactaWaist / exactaHip, 2)
                : (decimal?)null;
        var exactaPctMagra = exactaGrasa > 0 ? Math.Round(100m - exactaGrasa, 1) : (decimal?)null;

        var latestImc = latestMetrics.GetValueOrDefault("bmi");
        var latestGlucosa = latestMetrics.GetValueOrDefault(GlucoseMetricCode);

        return new BiometriaPatientDetailDto(
            patientId,
            $"{patient.FirstName} {patient.LastName}".Trim(),
            patient.Gender,
            age,
            latestImc > 0 ? latestImc : null,
            latestImc > 0 ? ClassifyImc(latestImc) : null,
            trend,
            historialSemanal,
            heatmap,
            new BiometriaExacta(
                exactaWeight > 0 ? exactaWeight : null,
                exactaHeight > 0 ? exactaHeight : null,
                exactaWaist > 0 ? exactaWaist : null,
                exactaHip > 0 ? exactaHip : null,
                exactaWrist > 0 ? exactaWrist : null,
                exactaIcc,
                exactaGrasa > 0 ? exactaGrasa : null,
                exactaPctMagra
            )
        );
    }

    /// <summary>Stream de biometría para exporte CSV.</summary>
    public async IAsyncEnumerable<BiometriaPatientListItemDto> StreamBiometriaPatientsForExportAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default
    )
    {
        var (items, _) = await ListBiometriaPatientsAsync(
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            1,
            int.MaxValue,
            ct
        );
        foreach (var item in items)
        {
            yield return item;
        }
    }

    private static TaskCode ParseTaskCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return TaskCode.nutraceutico;
        if (string.Equals(value, "nutribiotico", StringComparison.OrdinalIgnoreCase))
            return TaskCode.nutraceutico;
        if (Enum.TryParse<TaskCode>(value, ignoreCase: true, out var result))
            return result;
        return TaskCode.nutraceutico;
    }

    // --- Asignación masiva de contenido (change erp-program-content-admin) ---

    /// <summary>
    /// Actualiza las reglas podcast de los días indicados en la plantilla con
    /// el medio dado. Escritura tracked (no ExecuteUpdate) para que el
    /// interceptor de auditoría propague el actor vía GUC y el trigger
    /// registre cada UPDATE con old/new data.
    ///
    /// Guardia (review AGY H-01): una plantilla Archived NO admite asignación
    /// de contenido → <see cref="UnprocessableEntityException"/> (422). Al
    /// actualizar filas hijas se sella la auditoría del agregado
    /// (<c>UpdatedAt</c>/<c>UpdatedBy</c>) para trazabilidad del actor.
    /// Devuelve la cantidad de filas actualizadas, o null si la plantilla no existe.
    /// </summary>
    public async Task<int?> AssignMediaToTemplateAsync(
        Guid templateId,
        short[] weekdays,
        Guid mediaId,
        Guid? actorId = null,
        CancellationToken ct = default
    )
    {
        var template = await dbContext.ProgramTemplates.FirstOrDefaultAsync(
            t => t.Id == templateId,
            ct
        );
        if (template is null)
        {
            return null;
        }

        // Review AGY H-01: el orden editorial es un recurso cerrado si la
        // plantilla fue archivada; modificar sus reglas generaría contenido
        // muerto que ninguna cohorte activa consume.
        if (template.Status == TemplateStatus.Archived)
        {
            throw new UnprocessableEntityException(
                "No se pueden modificar reglas de una plantilla archivada."
            );
        }

        var rows = await dbContext
            .WeeklyDayTemplates.Where(d =>
                d.TemplateId == templateId
                && weekdays.Contains(d.Weekday)
                && d.TaskCode == TaskCode.podcast
            )
            .ToListAsync(ct);

        foreach (var row in rows)
        {
            row.MediaId = mediaId;
        }

        if (rows.Count > 0)
        {
            // Sella la auditoría del agregado plantilla (quién y cuándo).
            template.UpdatedAt = DateTime.UtcNow;
            template.UpdatedBy = actorId;
            await dbContext.SaveChangesAsync(ct);
        }

        return rows.Count;
    }

    /// <summary>
    /// Semanas de la inscripción en <c>[fromWeek..toWeek]</c> con su snapshot
    /// parseado (shape canónico §3.4, misma gramática que ParseSnapshot).
    /// Devuelve null si la inscripción no existe.
    /// </summary>
    public async Task<EnrollmentMediaAssignmentContext?> GetEnrollmentForMediaAssignmentAsync(
        Guid enrollmentId,
        int fromWeek,
        int toWeek,
        CancellationToken ct = default
    )
    {
        var exists = await dbContext
            .ProgramEnrollments.AsNoTracking()
            .AnyAsync(e => e.Id == enrollmentId, ct);
        if (!exists)
        {
            return null;
        }

        var weeks = await dbContext
            .ProgramWeeks.AsNoTracking()
            .Where(w =>
                w.EnrollmentId == enrollmentId && w.WeekNumber >= fromWeek && w.WeekNumber <= toWeek
            )
            .OrderBy(w => w.WeekNumber)
            .Select(w => new
            {
                w.WeekNumber,
                w.Status,
                w.WeekEndDateLocal,
                w.TasksSnapshot,
            })
            .ToListAsync(ct);

        return new EnrollmentMediaAssignmentContext(
            weeks
                .Select(w => new EnrollmentMediaWeek(
                    w.WeekNumber,
                    w.Status,
                    w.WeekEndDateLocal,
                    WeekSnapshotJson.Parse(w.TasksSnapshot)
                ))
                .ToList()
        );
    }

    /// <summary>
    /// Persiste los snapshots actualizados en una única escritura atómica
    /// (un SaveChangesAsync = transacción implícita atómica; skill
    /// transactions: una sola escritura no necesita transacción explícita).
    /// Las semanas inexistentes se ignoran: el móvil las genera al activar.
    /// </summary>
    public async Task SaveEnrollmentWeekSnapshotsAsync(
        Guid enrollmentId,
        IReadOnlyList<WeekSnapshotUpdate> updates,
        Guid? actorId = null,
        CancellationToken ct = default
    )
    {
        _ = actorId; // El actor viaja por los GUC del interceptor.

        if (updates.Count == 0)
        {
            return;
        }

        var weekNumbers = updates.Select(u => u.WeekNumber).ToList();
        var weeks = await dbContext
            .ProgramWeeks.Where(w =>
                w.EnrollmentId == enrollmentId && weekNumbers.Contains(w.WeekNumber)
            )
            .ToListAsync(ct);

        var byWeek = updates.ToDictionary(u => u.WeekNumber);
        foreach (var week in weeks)
        {
            if (!byWeek.TryGetValue(week.WeekNumber, out var update))
            {
                continue;
            }

            week.TasksSnapshot = update.Snapshot;
            week.UpdatedAt = DateTime.UtcNow;
        }

        await dbContext.SaveChangesAsync(ct);
    }
}
