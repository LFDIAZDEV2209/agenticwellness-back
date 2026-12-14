using System.Data;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Features.LegalDocuments;
using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Infrastructure.Repositories;

/// <summary>Persistencia EF del contrato Motor 365 sobre el esquema existente.</summary>
public sealed class Motor365Store(AppDbContext db, IOptionsMonitor<AccountLegalConsentSettings>? legal = null) : IMotor365Store
{
    public Task<T> InTransactionAsync<T>(bool write, Func<CancellationToken, Task<T>> operation, CancellationToken ct) =>
        ExecuteAsync(write ? IsolationLevel.Serializable : IsolationLevel.RepeatableRead, write, operation, ct);

    public Task<T> InPlanReadAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct) =>
        ExecuteWithVersionRetryAsync(IsolationLevel.RepeatableRead, operation, ct);

    public Task<T> InConditionalLogWriteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct) =>
        ExecuteWithVersionRetryAsync(IsolationLevel.Serializable, operation, ct);

    private async Task<T> ExecuteWithVersionRetryAsync<T>(IsolationLevel isolation,
        Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        const int maxRetries = 2;
        for (var retry = 0; ; retry++)
        {
            try
            {
                return await ExecuteAsync(isolation, saveChanges: true, operation, ct);
            }
            catch (MotorException ex) when (ex.Code == "version_conflict" && retry < maxRetries && !ct.IsCancellationRequested)
            {
                // Reload the winning revision after the conflicting transaction rolls back.
                db.ChangeTracker.Clear();
            }
        }
    }

    private Task<T> ExecuteAsync<T>(IsolationLevel isolation, bool saveChanges,
        Func<CancellationToken, Task<T>> operation, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(isolation, token);
                var result = await operation(token);
                if (saveChanges) await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
                return result;
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new MotorException("version_conflict");
            }
            catch (Exception ex) when (ex.GetBaseException() is PostgresException
                { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.DeadlockDetected })
            {
                throw new MotorException("version_conflict");
            }
            catch (Exception ex) when (ex is NpgsqlException { IsTransient: true }
                || ex.InnerException is NpgsqlException { IsTransient: true })
            {
                // El commit puede haber llegado a la BD. La reejecución corresponde al cliente.
                throw new MotorException("service_unavailable");
            }
        }, ct);

    public Task<MotorSubject?> FindSubjectAsync(Guid patientId, CancellationToken ct) =>
        db.PatientProfiles.AsNoTracking().Where(p => p.Id == patientId && p.DeletedAt == null && p.Status == "Activo")
            .Select(p => new MotorSubject(p.Id, p.UserId, p.FirstName + " " + p.LastName, p.Timezone, p.DateOfBirth))
            .SingleOrDefaultAsync(ct);

    public async Task<MotorData> LoadAsync(Guid id, bool tracked, CancellationToken ct)
    {
        var person = await Tracking(db.Motor365People, tracked).SingleOrDefaultAsync(p => p.PatientId == id, ct);
        if (person is null) return new(null, null, false, null, []);
        var screening = await db.Motor365Screenings.AsNoTracking().Where(x => x.PersonId == id)
            .OrderByDescending(x => x.RecordedAt).ThenByDescending(x => x.SubmissionId).FirstOrDefaultAsync(ct);
        var approved = screening is not null && await db.Motor365ProfessionalReviews.AsNoTracking()
            .Where(x => x.PersonId == id && x.SubmissionId == screening.SubmissionId)
            .OrderByDescending(x => x.ReviewedAt).ThenByDescending(x => x.Id)
            .Select(x => (Motor365ReviewDecision?)x.Decision).FirstOrDefaultAsync(ct) == Motor365ReviewDecision.Approved;
        var owner = await db.PatientProfiles.AsNoTracking().Where(x => x.Id == id).Select(x => x.UserId).SingleAsync(ct);
        var receipts = owner.HasValue ? await FindCurrentReceiptsAsync(id, owner.Value, true, null, ct) : null;
        var logs = await Tracking(db.Motor365DailyLogs, tracked).Where(x => x.PersonId == id).OrderBy(x => x.Day).ToListAsync(ct);
        var paces = await db.Motor365PaceChanges.AsNoTracking().Where(x => x.PersonId == id)
            .OrderBy(x => x.ChangedAt).ThenBy(x => x.Id).ToListAsync(ct);
        return new(person, screening, approved, receipts, logs) { PaceChanges = paces };

        static IQueryable<T> Tracking<T>(DbSet<T> rows, bool enabled) where T : class => enabled ? rows : rows.AsNoTracking();
    }

    public Task<bool> HasSubmissionAsync(Guid id, Guid submission, CancellationToken ct) =>
        db.Motor365Screenings.AnyAsync(x => x.PersonId == id && x.SubmissionId == submission, ct);

    public async Task<MotorReceipts?> FindCurrentReceiptsAsync(Guid id, Guid userId, bool linked, string? termsVersion, CancellationToken ct)
    {
        var config = legal?.CurrentValue;
        var pairs = new[] { "es", "en" }.Select(locale =>
        {
            var codes = config is { EnforcementEnabled: true } || config?.Documents.Count > 0
                ? config?.Documents.GetValueOrDefault(locale)
                : new AccountLegalDocumentCodes { Terms = "paid-demo-terms-" + locale, Privacy = "paid-demo-privacy-" + locale };
            return (Locale: locale, Codes: codes);
        }).Where(pair => pair.Codes is not null).ToDictionary(pair => pair.Locale, pair => pair.Codes!);
        var documentCodes = pairs.Values.SelectMany(pair => new[] { pair.Terms, pair.Privacy }).Distinct().ToArray();
        if (documentCodes.Length == 0) return null;

        var candidates = await (
            from acceptance in db.LegalDocumentAcceptances.AsNoTracking()
            join version in db.LegalDocumentVersions.AsNoTracking() on acceptance.LegalDocumentVersionId equals version.Id
            join document in db.LegalDocuments.AsNoTracking() on version.DocumentId equals document.Id
            where acceptance.UserId == userId && acceptance.WithdrawnAt == null && version.IsPublished &&
                document.CurrentVersionId == version.Id && documentCodes.Contains(document.Code) &&
                (!linked || db.Motor365Consents.Any(x => x.PersonId == id && x.AcceptanceId == acceptance.Id))
            orderby acceptance.AcceptedAt descending, acceptance.Id descending
            select new { acceptance.Id, acceptance.Locale, acceptance.Scope, acceptance.AcceptedAt, document.Code, version.Major, version.Minor })
            .ToListAsync(ct);

        foreach (var term in candidates)
        {
            if (!pairs.TryGetValue(term.Locale, out var pair) || term.Code != pair.Terms ||
                !IsScope(term.Scope, term.Code, term.Locale, AccountLegalScopes.Terms, "terms")) continue;
            var version = $"{term.Major}.{term.Minor}";
            if (!string.IsNullOrWhiteSpace(termsVersion) && termsVersion != version) continue;
            var privacy = candidates.FirstOrDefault(x => x.Locale == term.Locale && x.Code == pair.Privacy &&
                IsScope(x.Scope, x.Code, x.Locale, AccountLegalScopes.Privacy, "privacy"));
            if (privacy is null) continue;
            return new(new(term.Id, version, Utc(term.AcceptedAt)),
                new(privacy.Id, $"{privacy.Major}.{privacy.Minor}", Utc(privacy.AcceptedAt)));
        }
        return null;

        static bool IsScope(string scope, string code, string locale, string accountScope, string demoKind) =>
            scope == accountScope || (scope == code && code == $"paid-demo-{demoKind}-{locale}");

        static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }

    public async Task LinkReceiptsAsync(Guid id, MotorReceipts receipts, DateTimeOffset now, CancellationToken ct)
    {
        Guid[] ids = [receipts.Terms.Id, receipts.Privacy.Id];
        var existing = await db.Motor365Consents.Where(x => x.PersonId == id && ids.Contains(x.AcceptanceId))
            .Select(x => x.AcceptanceId).ToListAsync(ct);
        db.Motor365Consents.AddRange(ids.Except(existing)
            .Select(receipt => new Motor365Consent { PersonId = id, AcceptanceId = receipt, RecordedAt = now }));
    }

    public Task<Motor365EngineParams?> FindParamsAsync(int? version, CancellationToken ct) =>
        db.Motor365EngineParams.AsNoTracking().Where(x => !version.HasValue || x.Version == version)
            .OrderByDescending(x => x.Version).FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<MotorAuditEntry>> ReadAuditAsync(int page, int pageSize, CancellationToken ct)
    {
        var people = db.Motor365AuditLog.AsNoTracking()
            .Select(x => new { At = x.OccurredAt, Who = x.ActorUserId, x.Action, Ref = x.PersonId.ToString() });
        var parameters = db.Motor365EngineParams.AsNoTracking().Where(x => x.Version > 1)
            .Select(x => new { At = x.CreatedAt, Who = (Guid?)x.ChangedBy, Action = "params.update", Ref = x.Version.ToString() });
        return await people.Concat(parameters).OrderByDescending(x => x.At)
            .ThenBy(x => x.Ref).ThenBy(x => x.Action).ThenBy(x => x.Who)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new MotorAuditEntry(x.At, x.Who, x.Action, x.Ref)).ToListAsync(ct);
    }

    public Task<bool> CanConnectAsync(CancellationToken ct) => db.Database.CanConnectAsync(ct);
    public void AddPerson(Motor365Person person) => db.Motor365People.Add(person);
    public void AddScreening(Motor365Screening screening) => db.Motor365Screenings.Add(screening);
    public void AddLog(Motor365DailyLog log) => db.Motor365DailyLogs.Add(log);
    public void AddPaceChange(Motor365PaceChange change) => db.Motor365PaceChanges.Add(change);
    public void AddParams(Motor365EngineParams parameters) => db.Motor365EngineParams.Add(parameters);
    public Task<Motor365PlanSnapshot?> ReadSnapshotAsync(Guid personId, int planVersion, int paramsVersion, CancellationToken ct) =>
        db.Motor365PlanSnapshots.AsNoTracking().SingleOrDefaultAsync(
            x => x.PersonId == personId && x.PlanVersion == planVersion && x.ParamsVersion == paramsVersion, ct);

    public async Task SaveSnapshotAsync(Motor365PlanSnapshot snapshot, CancellationToken ct)
    {
        // La clave única hace idempotente el fill incluso entre instancias. Una
        // revisión que avanzó durante el cálculo no necesita materializarse.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO app.plan_snapshot AS existing
                (person_id, plan_version, params_version, submission_id, engine_ver, plan_json, generated_at)
            SELECT {snapshot.PersonId}, {snapshot.PlanVersion}, {snapshot.ParamsVersion},
                {snapshot.SubmissionId}, {snapshot.EngineVer}, CAST({snapshot.PlanJson} AS jsonb), {snapshot.GeneratedAt}
            FROM app.person p
            WHERE p.patient_id = {snapshot.PersonId} AND p.plan_version = {snapshot.PlanVersion}
                AND (SELECT max(version) FROM app.engine_params) = {snapshot.ParamsVersion}
            ON CONFLICT (person_id, plan_version, params_version) DO UPDATE
            SET submission_id = excluded.submission_id, plan_json = excluded.plan_json, generated_at = excluded.generated_at
            WHERE existing.generated_at <= excluded.generated_at
            """, ct);
    }
    public async Task<IReadOnlyList<Motor365EngineEvent>> ReadWeeklyEventsAsync(
        Guid personId, int planVersion, int paramsVersion, CancellationToken ct) =>
        await db.Motor365EngineEvents.AsNoTracking()
            .Where(e => e.PersonId == personId && e.PlanVersion == planVersion && e.ParamsVersion == paramsVersion &&
                (e.Kind == "sin" || e.Kind == "ajuste"))
            .ToListAsync(ct);

    public async Task<IReadOnlyList<Motor365EngineEvent>> ReadEffectiveWeeklyEventsAsync(
        Guid personId, int fromDay, int throughDay, CancellationToken ct)
    {
        var events = db.Motor365EngineEvents.AsNoTracking().Where(row => row.PersonId == personId &&
            row.Day >= fromDay && row.Day <= throughDay && (row.Kind == "sin" || row.Kind == "ajuste"));

        // La misma precedencia que la bitácora ERP: una corrección sube la revisión del plan.
        return await events.Where(row => row.Id == events.Where(revision => revision.Day == row.Day)
                .OrderByDescending(revision => revision.PlanVersion).ThenByDescending(revision => revision.ParamsVersion)
                .ThenByDescending(revision => revision.OccurredAt).ThenByDescending(revision => revision.Id)
                .Select(revision => revision.Id).First())
            .OrderBy(row => row.Day)
            .ToArrayAsync(ct);
    }

    public void AddEvents(IEnumerable<Motor365EngineEvent> events) => db.Motor365EngineEvents.AddRange(events);

    public async Task SavePauseDaysAsync(Guid personId, IReadOnlyList<Motor365PauseDay> days,
        Motor365EngineParams parameters, DateTimeOffset occurredAt, CancellationToken ct)
    {
        if (days.Count == 0) return;
        var firstDay = days[0].Day;
        var lastDay = days[^1].Day;
        var previous = await db.Motor365PauseDays
            .Where(x => x.PersonId == personId && x.Day >= firstDay - 1 && x.Day <= lastDay)
            .ToDictionaryAsync(x => x.Day, ct);
        var prior = previous.GetValueOrDefault(firstDay - 1);
        foreach (var day in days)
        {
            // Registrar el cambio de seguridad, no un cambio de fase ni una proyección.
            // Un hueco en el historial no demuestra una pausa ni una reanudación.
            if (prior is not null && prior.Day == day.Day - 1 && prior.Date.DayNumber + 1 == day.Date.DayNumber &&
                prior.SafetyExercise != day.SafetyExercise)
            {
                var paused = day.SafetyExercise;
                db.Motor365EngineEvents.Add(new()
                {
                    PersonId = day.PersonId, Day = day.Day, PlanVersion = day.PlanVersion,
                    ParamsVersion = parameters.Version, EngineVer = parameters.EngineVer, OccurredAt = occurredAt,
                    Kind = paused ? "pausa_ej" : "reanudar_ej",
                    MessageEs = paused ? "El motor registró una pausa de ejercicio por seguridad."
                        : "El motor registró el fin de la pausa de ejercicio por seguridad. Esto no indica que haya una sesión disponible.",
                    MessageEn = paused ? "The engine recorded a safety-related exercise pause."
                        : "The engine recorded the end of the safety-related exercise pause. This does not indicate that a session is available.",
                });
            }

            if (previous.TryGetValue(day.Day, out var existing))
            {
                existing.Scheduled = day.Scheduled;
                existing.SafetyExercise = day.SafetyExercise;
                existing.PlanVersion = day.PlanVersion;
            }
            else
                db.Motor365PauseDays.Add(day);
            prior = day;
        }
    }

    public void AddAudit(Motor365AuditLog entry) => db.Motor365AuditLog.Add(entry);
}
