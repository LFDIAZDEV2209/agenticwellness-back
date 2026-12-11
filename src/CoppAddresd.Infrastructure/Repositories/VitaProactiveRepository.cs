using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Domain.Entities.VitaProactive;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.Infrastructure.Repositories;

/// <summary>
/// Persistencia de Vita proactiva sobre <c>app.vita_proactive_preferences</c>
/// y <c>app.vita_proactive_events</c>. La reclamación de envío se apoya en el
/// índice único parcial de eventos vivos: dos instancias del job nunca envían
/// el mismo tema el mismo día local.
/// </summary>
public sealed class VitaProactiveRepository(AppDbContext db, TimeProvider clock)
    : IVitaProactiveRepository, IVitaProactiveEventQueue
{
    private static readonly string[] LiveDecisions = [C.Decisions.Queued, C.Decisions.Evaluating, C.Decisions.Sent];

    public async Task<IReadOnlyList<VitaProactiveCandidate>> ListCandidatesAsync(
        Guid? afterUserId, int limit, CancellationToken ct)
    {
        var preferences = db.VitaProactivePreferences.AsNoTracking().Where(p => p.Enabled && p.ConsentedAt != null);
        // Keyset sobre la PK antes de proyectar: el orden se traduce a SQL (uuid comparable).
        if (afterUserId is { } after) preferences = preferences.Where(p => p.UserId.CompareTo(after) > 0);
        return await Candidates(preferences.OrderBy(p => p.UserId).Take(Math.Clamp(limit, 1, 2000)))
            .ToListAsync(ct);
    }

    public async Task<VitaProactiveCandidate?> GetCandidateAsync(Guid userId, CancellationToken ct) =>
        await Candidates(db.VitaProactivePreferences.AsNoTracking().Where(p => p.UserId == userId))
            .FirstOrDefaultAsync(ct)
        // Sin fila de preferencias el paciente sigue siendo evaluable (el presupuesto registra no_consent).
        ?? await db.PatientProfiles.AsNoTracking()
            .Where(x => x.UserId == userId && x.DeletedAt == null && x.Status == "Activo")
            .Select(x => new VitaProactiveCandidate(userId, x.Id, x.Timezone, x.FirstName,
                db.DeviceTokens.Where(t => t.UserId == userId)
                    .OrderByDescending(t => t.UpdatedAt ?? t.CreatedAt).Select(t => t.Language).FirstOrDefault() ?? "es"))
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<VitaProactiveEvent>> ListQueuedAsync(int limit, CancellationToken ct) =>
        await db.VitaProactiveEvents.AsNoTracking()
            .Where(e => e.Decision == C.Decisions.Queued)
            .OrderBy(e => e.CreatedAt).Take(Math.Clamp(limit, 1, 2000))
            .ToListAsync(ct);

    public Task<VitaProactivePreference?> GetPreferenceAsync(Guid userId, CancellationToken ct) =>
        db.VitaProactivePreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);

    public async Task SavePreferenceAsync(VitaProactivePreference preference, CancellationToken ct)
    {
        var tracked = await db.VitaProactivePreferences.FirstOrDefaultAsync(p => p.UserId == preference.UserId, ct);
        if (tracked is null) db.VitaProactivePreferences.Add(preference);
        else db.Entry(tracked).CurrentValues.SetValues(preference);
        // Las colecciones y el jsonb no se copian con SetValues: se asignan explícitamente.
        if (tracked is not null)
        {
            tracked.MutedTopics = preference.MutedTopics.ToList();
            tracked.Channels = preference.Channels;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<VitaProactiveEvent>> ListSentSinceAsync(Guid userId, DateTime sinceUtc, CancellationToken ct) =>
        await db.VitaProactiveEvents.AsNoTracking()
            .Where(e => e.UserId == userId && e.Decision == C.Decisions.Sent && e.CreatedAt >= sinceUtc)
            .OrderByDescending(e => e.CreatedAt)
            .ToListAsync(ct);

    public async Task<bool> TryClaimNewAsync(VitaProactiveEvent evt, CancellationToken ct)
    {
        db.VitaProactiveEvents.Add(evt);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Otro evento vivo ocupa (usuario, tema, día): se descarta sin enviar.
            db.Entry(evt).State = EntityState.Detached;
            return false;
        }
    }

    public async Task<bool> TryClaimQueuedAsync(Guid eventId, CancellationToken ct) =>
        await db.VitaProactiveEvents
            .Where(e => e.Id == eventId && e.Decision == C.Decisions.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Decision, C.Decisions.Evaluating), ct) == 1;

    public async Task RecordSuppressedAsync(VitaProactiveEvent evt, CancellationToken ct)
    {
        // Acotado a una fila por (usuario, tema, día, motivo): las pasadas cada 15 min no inflan el rastro.
        // Una carrera entre instancias solo puede duplicar una fila de auditoría, nunca un envío.
        var exists = await db.VitaProactiveEvents.AsNoTracking().AnyAsync(e => e.UserId == evt.UserId
            && e.Topic == evt.Topic && e.LocalDate == evt.LocalDate
            && e.Decision == C.Decisions.Suppressed && e.Reason == evt.Reason, ct);
        if (exists) return;
        db.VitaProactiveEvents.Add(evt);
        await db.SaveChangesAsync(ct);
        db.Entry(evt).State = EntityState.Detached;
    }

    public async Task CompleteAsync(Guid eventId, VitaProactiveOutcome outcome, CancellationToken ct) =>
        await db.VitaProactiveEvents.Where(e => e.Id == eventId).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Decision, outcome.Decision)
            .SetProperty(e => e.Reason, outcome.Reason)
            .SetProperty(e => e.Channel, e => outcome.Channel ?? e.Channel)
            .SetProperty(e => e.MessageId, e => outcome.MessageId ?? e.MessageId)
            .SetProperty(e => e.TemplateVersion, e => outcome.TemplateVersion ?? e.TemplateVersion)
            .SetProperty(e => e.DataRefs, e => outcome.DataRefs ?? e.DataRefs), ct);

    public Task<VitaProactiveEvent?> GetEventAsync(Guid eventId, Guid userId, CancellationToken ct) =>
        db.VitaProactiveEvents.AsNoTracking().FirstOrDefaultAsync(e => e.Id == eventId && e.UserId == userId, ct);

    public async Task ApplyFeedbackAsync(VitaProactiveEvent evt, string kind, DateTime nowUtc, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // La primera marca temporal se conserva; el último feedback describe el estado actual.
            await db.VitaProactiveEvents.Where(e => e.Id == evt.Id && e.UserId == evt.UserId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.Feedback, kind)
                    .SetProperty(e => e.OpenedAt, e => kind == C.Feedback.Opened || kind == C.Feedback.Replied
                        ? e.OpenedAt ?? nowUtc : e.OpenedAt)
                    .SetProperty(e => e.RepliedAt, e => kind == C.Feedback.Replied ? e.RepliedAt ?? nowUtc : e.RepliedAt), ct);

            if (kind == C.Feedback.MuteTopic)
            {
                // «No más de esto»: el tema queda silenciado hasta que el paciente lo reactive.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE app.vita_proactive_preferences
                    SET muted_topics = array_append(muted_topics, {evt.Topic}), updated_at = {nowUtc}
                    WHERE user_id = {evt.UserId} AND NOT ({evt.Topic} = ANY(muted_topics))
                    """, ct);
            }
            await tx.CommitAsync(ct);
        });
    }

    public async Task<bool> EnqueueAsync(Guid patientId, string trigger, CancellationToken ct)
    {
        if (!C.Triggers.Contains(trigger)) throw new ArgumentOutOfRangeException(nameof(trigger));
        var target = await db.PatientProfiles.AsNoTracking()
            .Where(p => p.Id == patientId && p.UserId != null && p.DeletedAt == null && p.Status == "Activo")
            .Select(p => new { UserId = p.UserId!.Value, p.Timezone })
            .FirstOrDefaultAsync(ct);
        if (target is null) return false;

        // Sin opt-in no se encola nada: el rastro no crece por pacientes que no lo pidieron.
        var optedIn = await db.VitaProactivePreferences.AsNoTracking()
            .AnyAsync(p => p.UserId == target.UserId && p.Enabled && p.ConsentedAt != null, ct);
        if (!optedIn) return false;

        var now = clock.GetUtcNow().UtcDateTime;
        return await TryClaimNewAsync(new VitaProactiveEvent
        {
            Id = Guid.NewGuid(),
            UserId = target.UserId,
            PatientId = patientId,
            Trigger = trigger,
            Topic = trigger,
            LocalDate = LocalDate(now, target.Timezone),
            Decision = C.Decisions.Queued,
            CreatedAt = now,
        }, ct);
    }

    private IQueryable<VitaProactiveCandidate> Candidates(IQueryable<VitaProactivePreference> preferences) =>
        from p in preferences
        join patient in db.PatientProfiles.AsNoTracking() on (Guid?)p.UserId equals patient.UserId
        where patient.DeletedAt == null && patient.Status == "Activo"
        orderby p.UserId
        select new VitaProactiveCandidate(
            p.UserId,
            patient.Id,
            patient.Timezone,
            patient.FirstName,
            db.DeviceTokens.Where(t => t.UserId == p.UserId)
                .OrderByDescending(t => t.UpdatedAt ?? t.CreatedAt).Select(t => t.Language).FirstOrDefault() ?? "es");

    private static DateOnly LocalDate(DateTime nowUtc, string timezone)
    {
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(timezone);
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone));
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return DateOnly.FromDateTime(nowUtc);
        }
    }
}
