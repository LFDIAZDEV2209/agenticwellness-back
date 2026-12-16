using FluentValidation;
using FluentValidation.Results;

namespace CoppAddresd.Application.Features.Medications;

/// <summary>Validación común de los contratos de seguimiento; autorización en la política existente.</summary>
public sealed class MedicationMonitoringService(IMedicationMonitoringStore store, TimeProvider clock)
{
    public IMedicationMonitoringStore Store => store;
    public static void Page(int page, int pageSize)
    {
        if (page < 1 || page > 100000 || pageSize is < 1 or > 100) throw Invalid("page", "Paginación no válida.");
    }
    public DateOnly Date(DateOnly? value, string timeZone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), MedicationControlService.Zone(timeZone)).DateTime);
        if (value is { } date && Math.Abs(date.DayNumber - today.DayNumber) > 366) throw Invalid("date", "Fecha fuera de rango.");
        return value ?? today;
    }
    /// <summary>Resumen de los reportes de síntomas de la persona: frecuencia, intensidad por semana y estado del seguimiento.</summary>
    public async Task<MedicationEffectInsightsDto> EffectInsightsAsync(Guid patientId, string timeZone, CancellationToken ct) =>
        MedicationEffectInsights.Build(await store.EffectsAsync(patientId, ct), clock.GetUtcNow(), MedicationControlService.Zone(timeZone));

    /// <summary>Resumen de suplementos: adherencia de 7 y 28 días, racha, puntualidad y existencias por suplemento.</summary>
    public async Task<MedicationSupplementInsightsDto> SupplementInsightsAsync(Guid patientId, string timeZone, CancellationToken ct)
    {
        var today = Date(null, timeZone);
        var week = await store.TrackingAsync(patientId, today.AddDays(-(MedicationSupplementInsights.WindowDays - 1)), MedicationSupplementInsights.WindowDays, timeZone, ct);
        var supplies = await store.InventoryAsync(patientId, null, 1, 100, null, null, true, ct);
        return MedicationSupplementInsights.Build(week.Treatments, week.Doses, supplies.Items, today, clock.GetUtcNow().UtcDateTime);
    }
    public Task<MedicationSupplyDto> StockAsync(Guid patientId, Guid actorId, string origin, Guid treatmentId, MedicationStockRequest input, CancellationToken ct)
    {
        if (input.ClientRequestId == Guid.Empty || input.Kind is not ("initial" or "refill" or "adjustment")
            || input.Quantity < 0 || input.Quantity > 1000000 || decimal.Round(input.Quantity, 4) != input.Quantity
            || input.Kind == "refill" && input.Quantity == 0 || input.ExpectedRevision < 0
            || (input.Reason?.Length ?? 0) > 500 || input.Kind == "adjustment" && string.IsNullOrWhiteSpace(input.Reason)
            || input.ExpiresOn is { Year: < 1900 or > 2100 }) throw Invalid("inventory", "Revisa la cantidad, vigencia y motivo.");
        return store.StockAsync(patientId, actorId, origin, treatmentId, input with { Reason = input.Reason?.Trim() }, ct);
    }
    private const int MaxSymptoms = 10;
    public Task<MedicationEffectDto> ReportAsync(Guid patientId, Guid actorId, string origin, MedicationEffectRequest input, CancellationToken ct)
    {
        var symptoms = input.Symptoms?.Select(name => name?.Trim() ?? "")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (symptoms is not null && (symptoms.Length is < 1 or > MaxSymptoms
            || symptoms.Any(name => name.Length is < 1 or > 100 || name.Any(char.IsControl))))
            throw Invalid("symptoms", "Elige entre uno y diez síntomas de hasta 100 caracteres.");
        // `Symptom` conserva todos los nombres para quien solo lee ese campo (ERP y avisos).
        var symptom = symptoms is null ? input.Symptom?.Trim() ?? "" : string.Join(", ", symptoms);
        if (input.ClientRequestId == Guid.Empty || symptom.Length == 0 || symptom.Length > (symptoms is null ? 200 : 1000)
            || input.Severity is not ("mild" or "moderate" or "severe") || (input.Notes?.Length ?? 0) > 1000
            || input.OccurredAt > clock.GetUtcNow().AddMinutes(1) || input.OccurredAt < clock.GetUtcNow().AddDays(-366))
            throw Invalid("effect", "Revisa el síntoma, intensidad y fecha.");
        return store.ReportEffectAsync(patientId, actorId, origin,
            input with { Symptom = symptom, Symptoms = symptoms, Notes = input.Notes?.Trim() }, ct);
    }
    public Task<MedicationEffectDto> ReviewAsync(Guid patientId, Guid actorId, Guid reportId, MedicationFollowUpRequest input, CancellationToken ct)
    {
        FollowUp(input, ["follow_up", "resolved"]);
        return store.ReviewEffectAsync(patientId, actorId, reportId, input with { Note = input.Note.Trim() }, ct);
    }
    public Task<MedicationAlertDto> AlertAsync(Guid patientId, Guid actorId, Guid alertId, MedicationFollowUpRequest input, CancellationToken ct)
    {
        FollowUp(input, ["in_progress", "resolved"]);
        return store.FollowAlertAsync(patientId, actorId, alertId, input with { Note = input.Note.Trim() }, ct);
    }
    private static void FollowUp(MedicationFollowUpRequest input, string[] statuses)
    {
        if (input.ClientRequestId == Guid.Empty || !statuses.Contains(input.Status) || input.ExpectedRevision < 1
            || string.IsNullOrWhiteSpace(input.Note) || input.Note.Trim().Length > 1000)
            throw Invalid("followUp", "Selecciona un estado y escribe el motivo.");
    }
    private static ValidationException Invalid(string field, string message) => new([new ValidationFailure(field, message)]);
}
