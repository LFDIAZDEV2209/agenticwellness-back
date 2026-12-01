using System.Linq.Expressions;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Domain.Exceptions;
using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed class MotorFollowUpStore(AppDbContext db, TimeProvider clock) : IMotorFollowUpStore
{
    private const int PageSize = 20;
    private const string RequestIndex = "ux_motor_follow_up_request";
    private static readonly Expression<Func<MotorFollowUp, MotorFollowUpItem>> Project =
        x => new(x.Id, x.Kind, x.Text, x.Channel, x.Outcome, x.CreatedAt);

    public async Task<MotorFollowUpPage> ReadAsync(Guid patientId, int page, CancellationToken ct)
    {
        var items = await ForPatient(patientId).OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
            .Skip((page - 1) * PageSize).Take(PageSize + 1).Select(Project).ToArrayAsync(ct);
        return new(items.Take(PageSize).ToArray(), page, items.Length > PageSize);
    }

    public Task<MotorFollowUpItem?> GetAsync(Guid patientId, Guid id, CancellationToken ct) =>
        ForPatient(patientId).Where(n => n.Id == id).Select(Project).SingleOrDefaultAsync(ct);

    public async Task<MotorFollowUpSaved> CreateAsync(Guid patientId, Guid actorId, Guid requestId,
        MotorFollowUpInput input, CancellationToken ct)
    {
        if (await ReadPreviousAsync() is { } previous) return Replay(previous);
        if (!await db.Motor365People.AnyAsync(p => p.PatientId == patientId, ct))
            throw new NotFoundException("Recurso no encontrado.");
        var now = clock.GetUtcNow();
        var entity = new MotorFollowUp
        {
            Id = Guid.NewGuid(), PersonId = patientId, ActorUserId = actorId, RequestId = requestId,
            Kind = input.Kind!, Text = input.Text!, Channel = input.Channel, Outcome = input.Outcome, CreatedAt = now,
        };
        db.Set<MotorFollowUp>().Add(entity);
        db.Motor365AuditLog.Add(new()
        {
            PersonId = patientId, ActorUserId = actorId, Action = "timeline.follow-up.create", OccurredAt = now,
        });
        try
        {
            // El registro y la auditoría se confirman juntos. La auditoría nunca contiene texto.
            await db.SaveChangesAsync(ct);
            return new(ToItem(entity), true);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: RequestIndex })
        {
            var concurrent = await ReadPreviousAsync();
            if (concurrent is null) throw;
            return Replay(concurrent);
        }

        Task<MotorFollowUp?> ReadPreviousAsync() => ForPatient(patientId)
            .SingleOrDefaultAsync(n => n.ActorUserId == actorId && n.RequestId == requestId, ct);

        MotorFollowUpSaved Replay(MotorFollowUp n) => new(
            n.Kind == input.Kind && n.Text == input.Text && n.Channel == input.Channel && n.Outcome == input.Outcome
                ? ToItem(n) : null, false);
    }

    private IQueryable<MotorFollowUp> ForPatient(Guid id) =>
        db.Set<MotorFollowUp>().AsNoTracking().Where(n => n.PersonId == id);

    private static MotorFollowUpItem ToItem(MotorFollowUp n) => new(n.Id, n.Kind, n.Text, n.Channel, n.Outcome, n.CreatedAt);
}
