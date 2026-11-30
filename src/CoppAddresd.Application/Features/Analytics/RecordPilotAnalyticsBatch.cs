using System.Security.Cryptography;
using System.Text.Json;
using CoppAddresd.Domain.Entities.Analytics;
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
        var subject = Pseudonymize(request.UserId);
        if (subject is null)
            return PilotAnalyticsIngestionResult.Unavailable;

        var events = PilotAnalyticsBatch.Parse(request.Body, subject, clock.GetUtcNow());
        if (events is null)
            return PilotAnalyticsIngestionResult.InvalidBatch;

        await store.AppendAsync(events, ct);
        return PilotAnalyticsIngestionResult.Accepted;
    }

    private string? Pseudonymize(Guid userId)
    {
        Span<byte> key = stackalloc byte[32];
        try
        {
            if (settings.PseudonymKey is null ||
                !Convert.TryFromBase64String(settings.PseudonymKey, key, out var written) || written != key.Length)
                return null;

            return Convert.ToHexStringLower(HMACSHA256.HashData(key, userId.ToByteArray()));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
