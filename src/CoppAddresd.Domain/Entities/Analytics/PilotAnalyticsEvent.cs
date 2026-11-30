namespace CoppAddresd.Domain.Entities.Analytics;

public sealed record PilotAnalyticsEvent(
    string Subject,
    Guid EventId,
    DateTime OccurredAt,
    string Name,
    string? Step,
    string? MeasurementType,
    string? Source,
    string? Module);
