namespace CoppAddresd.Application.Features.Medications;

public sealed record MedicationReminderOccurrence(Guid PatientId, Guid UserId, MedicationDoseDto Dose, string? Instructions = null, MedicationReminderPreferences? Preferences = null);

public interface IMedicationReminderChannel
{
    string Code { get; }
    bool Enabled => true;
    Task DispatchAsync(MedicationReminderOccurrence occurrence, Guid deliveryId, CancellationToken ct);
}

public interface IMedicationReminderScheduler
{
    Task<MedicationReminderTarget> FindAppTargetAsync(Guid patientId, string zone, CancellationToken ct);

    Task<MedicationReminderOccurrence?> GetPendingAsync(Guid patientId, Guid doseId, DateTime scheduledAt, CancellationToken ct);

    Task<bool> SnoozeAsync(Guid patientId, Guid doseId, DateTime scheduledAt, int minutes, CancellationToken ct, string? channel = null);
}

public sealed record SnoozeMedicationDoseRequest(DateTimeOffset ScheduledAt, int Minutes);


public interface IMedicationWhatsAppReplies
{
    Task<bool> ApplyAsync(Guid patientId, Guid userId, Guid deliveryId, string action, CancellationToken ct);
}

public sealed record MedicationReminderTarget(string State, DateTime AsOf, string TimeZone,
    Guid? DoseId = null, DateTime? ScheduledAt = null, DateTime? NextAt = null, DateTime? SnoozedUntil = null);

public static class MedicationSnooze
{
    public const int MaxMinutes = 60;
    public static bool Supported(int? minutes) => minutes is 15 or 30 or MaxMinutes;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(100);

    public static MedicationReminderTarget Select(IEnumerable<MedicationDoseDto> projected, DateTime now, string zone)
    {
        var rows = projected.Where(d => d.Status == "pending").OrderBy(d => d.ScheduledAt).ToArray();
        var next = rows.FirstOrDefault(d => d.ScheduledAt > now)?.ScheduledAt;
        var due = rows.LastOrDefault(d => d.ScheduledAt <= now && d.ScheduledAt >= now - Window);
        if (due is null) return new("none", now, zone, NextAt: next);
        if (rows.Count(d => d.ScheduledAt == due.ScheduledAt) > 1)
            return new("ambiguous", now, zone, NextAt: next);
        return new("pending", now, zone, due.Id, due.ScheduledAt, next);
    }
}
