using MediatR;

namespace CoppAddresd.Application.Features.Analytics;

public sealed record PilotAnalyticsCounts(long RegistrationStarted, long RegistrationCompleted,
    long PlanGenerated, long ProtocolCompleted);

public sealed record PilotAnalyticsSummary(DateOnly From, DateOnly To, PilotAnalyticsCounts Counts)
{
    public decimal? ActivationRate => Rate(Counts.RegistrationCompleted, Counts.RegistrationStarted);
    public decimal? AdherenceRate => Rate(Counts.ProtocolCompleted, Counts.PlanGenerated);

    private static decimal? Rate(long numerator, long denominator) =>
        denominator == 0 ? null : decimal.Round((decimal)numerator / denominator, 4);
}

public sealed record GetPilotAnalyticsSummary(int Days) : IRequest<PilotAnalyticsSummary?>;

public sealed class GetPilotAnalyticsSummaryHandler(IPilotAnalyticsStore store, TimeProvider clock)
    : IRequestHandler<GetPilotAnalyticsSummary, PilotAnalyticsSummary?>
{
    public async Task<PilotAnalyticsSummary?> Handle(GetPilotAnalyticsSummary request, CancellationToken ct)
    {
        if (request.Days is < 1 or > 30)
            return null;

        var to = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var from = to.AddDays(1 - request.Days);
        var counts = await store.SummarizeAsync(
            from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            ct);
        return new PilotAnalyticsSummary(from, to, counts);
    }
}
