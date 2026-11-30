using CoppAddresd.Application.Features.Analytics;
using CoppAddresd.Domain.Entities.Analytics;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed class PilotAnalyticsStore(AppDbContext db) : IPilotAnalyticsStore
{
    public Task<PilotAnalyticsCounts> SummarizeAsync(DateTime from, DateTime until, CancellationToken ct) =>
        db.Database.SqlQuery<PilotAnalyticsCounts>($"""
            SELECT count(started_at) AS "RegistrationStarted",
                   count(*) FILTER (WHERE completed_at >= started_at) AS "RegistrationCompleted",
                   count(planned_at) AS "PlanGenerated",
                   count(*) FILTER (WHERE protocol_at >= planned_at) AS "ProtocolCompleted"
            FROM (
                SELECT min(occurred_at) FILTER (WHERE event_name = 'registro_iniciado') AS started_at,
                       max(occurred_at) FILTER (WHERE event_name = 'registro_completado') AS completed_at,
                       min(occurred_at) FILTER (WHERE event_name = 'plan_generado') AS planned_at,
                       max(occurred_at) FILTER (WHERE event_name = 'protocolo_completado') AS protocol_at
                FROM analytics.pilot_events
                WHERE occurred_at >= {from} AND occurred_at < {until}
                  AND event_name IN ('registro_iniciado', 'registro_completado', 'plan_generado', 'protocolo_completado')
                GROUP BY subject
            ) AS cohort
            """).SingleAsync(ct);

    public async Task AppendAsync(IReadOnlyList<PilotAnalyticsEvent> events, CancellationToken ct)
    {
        var ordered = events.OrderBy(x => x.Subject, StringComparer.Ordinal)
            .ThenBy(x => x.EventId).ThenBy(x => x.OccurredAt).ToArray();

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO analytics.pilot_events
                (subject, event_id, occurred_at, event_name, step, measurement_type, source, module)
            SELECT * FROM unnest(
                {ordered.Select(x => x.Subject).ToArray()}::text[],
                {ordered.Select(x => x.EventId).ToArray()}::uuid[],
                {ordered.Select(x => x.OccurredAt).ToArray()}::timestamptz[],
                {ordered.Select(x => x.Name).ToArray()}::text[],
                {ordered.Select(x => x.Step).ToArray()}::text[],
                {ordered.Select(x => x.MeasurementType).ToArray()}::text[],
                {ordered.Select(x => x.Source).ToArray()}::text[],
                {ordered.Select(x => x.Module).ToArray()}::text[]
            )
            ON CONFLICT (subject, event_id, occurred_at) DO NOTHING
            """, ct);
    }
}
