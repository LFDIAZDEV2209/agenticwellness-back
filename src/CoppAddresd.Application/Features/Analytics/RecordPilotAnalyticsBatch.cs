using System.Text.Json;
using CoppAddresd.Domain.Entities.Analytics;
using CoppAddresd.Shared.Security;
using MediatR;

namespace CoppAddresd.Application.Features.Analytics;

public interface IPilotAnalyticsStore
{
    Task AppendAsync(IReadOnlyList<PilotAnalyticsEvent> events, CancellationToken ct);
    Task<PilotAnalyticsCounts> SummarizeAsync(DateTime from, DateTime until, CancellationToken ct);
}

public sealed class PilotAnalyticsSettings
{
    public string? PseudonymKey { get; set; }

    public bool HasValidPseudonymKey() => PilotAnalyticsPseudonym.IsValidKey(PseudonymKey);
}

public sealed record RecordPilotAnalyticsBatch(Guid UserId, JsonElement Body)
    : IRequest<PilotAnalyticsIngestionResult>;

public enum PilotAnalyticsIngestionResult
{
    Accepted,
    InvalidBatch,
    Unavailable,
}

public sealed class RecordPilotAnalyticsBatchHandler(
    IPilotAnalyticsStore store, PilotAnalyticsSettings settings, TimeProvider clock)
    : IRequestHandler<RecordPilotAnalyticsBatch, PilotAnalyticsIngestionResult>
{
    public async Task<PilotAnalyticsIngestionResult> Handle(RecordPilotAnalyticsBatch request, CancellationToken ct)
    {
        var subject = PilotAnalyticsPseudonym.Compute(settings.PseudonymKey, request.UserId);
        if (subject is null)
            return PilotAnalyticsIngestionResult.Unavailable;

        var events = PilotAnalyticsBatch.Parse(request.Body, subject, clock.GetUtcNow());
        if (events is null)
            return PilotAnalyticsIngestionResult.InvalidBatch;

        await store.AppendAsync(events, ct);
        return PilotAnalyticsIngestionResult.Accepted;
    }
}
