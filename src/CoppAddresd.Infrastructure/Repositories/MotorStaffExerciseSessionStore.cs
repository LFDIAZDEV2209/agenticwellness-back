using System.Linq.Expressions;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed class MotorStaffExerciseSessionStore(AppDbContext db, TimeProvider clock) : IStaffExerciseSessionStore
{
    private const int PageSize = 20;
    private static readonly Expression<Func<MotorStaffExerciseSession, StaffExerciseSession>> Project = x =>
        new(x.Id, x.Day, x.LocalDate, x.Revision, x.ExerciseIds, x.DurationMinutes, x.Symptoms, x.Reason, x.CreatedAt);

    public async Task<StaffExerciseSessionPage> ListAsync(Guid personId, DateOnly? from, DateOnly? to, int page, CancellationToken ct)
    {
        var person = ForPerson(personId);
        var latest = person.Where(row => !person.Any(newer => newer.Day == row.Day && newer.Revision > row.Revision));
        if (from is { } first) latest = latest.Where(n => n.CreatedAt >= StartOfUtcDay(first));
        if (to is { } last && last < DateOnly.MaxValue)
        {
            var before = StartOfUtcDay(last.AddDays(1));
            latest = latest.Where(n => n.CreatedAt < before);
        }
        var items = await latest.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Skip((page - 1) * PageSize).Take(PageSize + 1).Select(Project).ToArrayAsync(ct);
        return new(items.Take(PageSize).ToArray(), page, items.Length > PageSize);
    }

    public async Task<IReadOnlyList<StaffExerciseSession>> HistoryAsync(Guid personId, int day, CancellationToken ct) =>
        await ForPerson(personId).Where(x => x.Day == day).OrderByDescending(x => x.Revision)
            .Take(50).Select(Project).ToArrayAsync(ct);

    public async Task<StaffExerciseSaveResult?> ReplayAsync(Guid personId, Guid actorId, Guid requestId, int day,
        StaffExerciseInput input, CancellationToken ct)
    {
        var prior = await ForPerson(personId).SingleOrDefaultAsync(x => x.ActorUserId == actorId && x.RequestId == requestId, ct);
        if (prior is null) return null;
        if (prior.Day != day || prior.Revision != input.ExpectedRevision + 1 || prior.PlanVersion != input.PlanVersion
            || prior.DurationMinutes != input.DurationMinutes || prior.Reason != input.Reason
            || !prior.ExerciseIds.SequenceEqual(input.ExerciseIds!) || !prior.Symptoms.SequenceEqual(input.Symptoms!))
            return new(Conflict: "session_revision_changed");
        return new(ToDto(prior));
    }

    public Task<StaffExerciseSaveResult> WriteAsync(Guid personId, Guid actorId, Guid requestId, StaffExerciseDay day,
        StaffExerciseInput input, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(token => WriteOnceAsync(personId, actorId, requestId, day, input, token), ct);

    private async Task<StaffExerciseSaveResult> WriteOnceAsync(Guid personId, Guid actorId, Guid requestId, StaffExerciseDay day,
        StaffExerciseInput input, CancellationToken ct)
    {
        // Si se reintenta tras un error transitorio, recuperar solo estados confirmados por la BD.
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Serializa captura/corrección de equipo con las escrituras al plan y cierre.
        // No bloqueamos otras personas ni actualizamos la fila del motor.
        var person = await db.Motor365People.FromSqlInterpolated(
            $"SELECT * FROM app.person WHERE patient_id = {personId} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync(ct);
        if (await ReplayAsync(personId, actorId, requestId, day.Day, input, ct) is { } previous) return previous;
        if (person?.PlanVersion != day.PlanVersion) return new(Conflict: "session_day_changed");
        var latest = await ForPerson(personId).Where(x => x.Day == day.Day).OrderByDescending(x => x.Revision)
            .FirstOrDefaultAsync(ct);
        if ((latest?.Revision ?? 0) != input.ExpectedRevision)
            return new(Conflict: input.ExpectedRevision == 0 ? "session_already_recorded" : "session_revision_changed");

        var entity = new MotorStaffExerciseSession
        {
            Id = Guid.NewGuid(), PersonId = personId, ActorUserId = actorId, RequestId = requestId,
            Day = day.Day, LocalDate = latest?.LocalDate ?? day.LocalDate, Revision = input.ExpectedRevision + 1,
            PlanVersion = input.PlanVersion, ExerciseIds = input.ExerciseIds!, DurationMinutes = input.DurationMinutes,
            Symptoms = input.Symptoms!, Reason = input.Reason, CreatedAt = clock.GetUtcNow(),
        };
        db.Set<MotorStaffExerciseSession>().Add(entity);
        db.Motor365AuditLog.Add(new()
        {
            PersonId = personId, ActorUserId = actorId, OccurredAt = entity.CreatedAt,
            Action = latest is null ? "timeline.exercise-session.create" : "timeline.exercise-session.correct",
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(ToDto(entity), Created: true);
    }

    private IQueryable<MotorStaffExerciseSession> ForPerson(Guid id) =>
        db.Set<MotorStaffExerciseSession>().AsNoTracking().Where(x => x.PersonId == id);

    private static StaffExerciseSession ToDto(MotorStaffExerciseSession x) =>
        new(x.Id, x.Day, x.LocalDate, x.Revision, x.ExerciseIds, x.DurationMinutes, x.Symptoms, x.Reason, x.CreatedAt);

    private static DateTimeOffset StartOfUtcDay(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
