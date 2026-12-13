using System.Text.Json.Serialization;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Exceptions;
using FluentValidation;
using FluentValidation.Results;

namespace CoppAddresd.Application.Features.Medications;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreatePrnRequest(Guid ClientRequestId, string Name, decimal Dosage, string Unit,
    int MinIntervalMinutes, int MaxPerDay, string TimeZone, DateOnly StartDate, DateOnly? EndDate = null,
    string? Reason = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RecordPrnRequest(Guid ClientRequestId, DateTimeOffset OccurredAt, string? Reason = null);

public sealed record PrnDto(Guid Id, string Name, decimal Dosage, string Unit, int MinIntervalMinutes,
    int MaxPerDay, string TimeZone, DateOnly StartDate, DateOnly? EndDate, string? Reason);
public sealed record PrnIntakeDto(Guid Id, Guid RegimenId, string Name, decimal Dosage, string Unit,
    DateTime OccurredAt, string? Reason);

public static class PrnRules
{
    private static ValidationException Invalid(string message) => new([new ValidationFailure("prn", message)]);

    public static void ValidateOperation(Guid operation, string? reason)
    {
        if (operation == Guid.Empty || reason is { Length: > 200 } || reason?.Any(char.IsControl) == true)
            throw Invalid("Revisa el identificador de la operación y el motivo.");
    }

    public static void Validate(CreatePrnRequest r)
    {
        ValidateOperation(r.ClientRequestId, r.Reason);
        if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 150 || r.Name.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(r.Unit) || r.Unit.Length > 40 || r.Unit.Any(char.IsControl)
            || r.StartDate == default || r.EndDate < r.StartDate || r.Dosage <= 0
            || r.MaxPerDay <= 0 || r.MinIntervalMinutes <= 0)
            throw Invalid("Revisa el medicamento, la dosis, el intervalo, el máximo diario y las fechas de la pauta.");
        MedicationControlService.Zone(r.TimeZone);
    }

    public static DateOnly LocalDay(MedicationPrnRegimen regimen, DateTime utc)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, MedicationControlService.Zone(regimen.TimeZone)));

    public static bool Active(MedicationPrnRegimen regimen, DateTime utc)
    {
        var date = LocalDay(regimen, utc);
        return date >= regimen.StartDate && (regimen.EndDate is null || date <= regimen.EndDate);
    }

    public static void Check(MedicationPrnRegimen regimen, DateTime taken, DateTime now,
        DateTime? previous, DateTime? next, int count)
    {
        if (taken == default || taken > now || !Active(regimen, taken) || !Active(regimen, now))
            throw Invalid("La hora de la toma debe estar dentro de la pauta vigente y no puede ser futura.");
        var minimum = TimeSpan.FromMinutes(regimen.MinIntervalMinutes);
        if (previous.HasValue && taken - previous.Value < minimum || next.HasValue && next.Value - taken < minimum)
            throw new BusinessRuleViolationException("VITA_CAPTURE_PRN_INTERVAL: No se guardó la toma. El intervalo no coincide con la pauta. Consulta con tu médico.");
        if (count >= regimen.MaxPerDay)
            throw new BusinessRuleViolationException("VITA_CAPTURE_PRN_LIMIT: No se guardó la toma. Supera el máximo diario de la pauta. Consulta con tu médico.");
    }
}
