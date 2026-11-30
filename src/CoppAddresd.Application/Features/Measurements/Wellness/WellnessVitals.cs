using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Exceptions;
using FluentValidation;
using MediatR;

namespace CoppAddresd.Application.Features.Measurements.Wellness;

public sealed record VitalCapture(
    Guid Id, string Metric, decimal Value, decimal? Diastolic, string Source,
    DateTimeOffset ObservedAt, string? Device = null, string? Note = null);

public sealed record VitalObservation(
    Guid Id, decimal Value, decimal? Diastolic, string Source, string? SourceChannel,
    DateTimeOffset MeasuredAt, int TimezoneOffset, string? Device, string? Note);

public sealed record VitalDay(string Metric, string Unit, DateOnly Date, VitalObservation Current,
    IReadOnlyList<VitalObservation> Previous);

public sealed record WellnessVitalHistory(DateOnly Today, IReadOnlyList<VitalDay> Days);

public interface IWellnessVitalsStore
{
    Task<bool> PutAsync(Guid patientId, VitalCapture capture, CancellationToken ct);
    Task<IReadOnlyList<VitalRow>> ReadAsync(Guid patientId, DateTime from, DateTime to, CancellationToken ct);
}

public sealed class VitalRow
{
    public Guid Id { get; set; }
    public string Metric { get; set; } = "";
    public decimal Value { get; set; }
    public decimal? Diastolic { get; set; }
    public string Source { get; set; } = "";
    public string? SourceChannel { get; set; }
    public DateTime ObservedAt { get; set; }
    public string? Device { get; set; }
    public string? Note { get; set; }
}

public sealed record ReadWellnessVitals(Guid UserId, int Days = 90) : IRequest<WellnessVitalHistory>;
public sealed record RecordWellnessVital(Guid UserId, VitalCapture Capture) : IRequest<bool>;

public static class WellnessVitalMetrics
{
    public static string? Unit(string? metric) => metric switch
    {
        "heartRate" => "bpm", "bloodPressure" => "mmHg", "oxygen" => "%",
        "steps" => "count", "sleep" => "h", "weight" => "kg",
        "temperature" => "°C", "glucose" => "mg/dL", _ => null
    };

    public static bool Valid(VitalCapture x)
    {
        if (Unit(x.Metric) is null || x.Value is < -273.15m or > 1_000_000m)
            return false;
        if (x.Metric != "bloodPressure" && x.Diastolic is not null)
            return false;
        return x.Metric switch
        {
            "bloodPressure" => x.Diastolic is > 0 && x.Value > x.Diastolic,
            "temperature" => true,
            "steps" => x.Value >= 0 && x.Value == decimal.Truncate(x.Value),
            "sleep" => x.Value is >= 0 and <= 24,
            "oxygen" => x.Value is > 0 and <= 100,
            _ => x.Value > 0
        };
    }
}

public sealed class RecordWellnessVitalValidator : AbstractValidator<RecordWellnessVital>
{
    public RecordWellnessVitalValidator(TimeProvider time)
    {
        RuleFor(x => x.Capture.Id).NotEmpty();
        RuleFor(x => x.Capture).Must(WellnessVitalMetrics.Valid).WithMessage("Medición o unidad canónica no válida.");
        RuleFor(x => x.Capture.Source).Must(s => s is "manual" or "apple" or "watch" or "health-connect");
        RuleFor(x => x.Capture.Device).MaximumLength(120);
        RuleFor(x => x.Capture.Note).MaximumLength(600);
        RuleFor(x => x.Capture.ObservedAt)
            .Must(at => at >= DateTimeOffset.UnixEpoch && at <= time.GetUtcNow().AddMinutes(5));
    }
}

public sealed class ReadWellnessVitalsValidator : AbstractValidator<ReadWellnessVitals>
{
    public ReadWellnessVitalsValidator() => RuleFor(x => x.Days).InclusiveBetween(1, 90);
}

public sealed class WellnessVitalsHandler(IPatientRepository patients, IWellnessVitalsStore store, TimeProvider time)
    : IRequestHandler<ReadWellnessVitals, WellnessVitalHistory>, IRequestHandler<RecordWellnessVital, bool>
{
    public async Task<bool> Handle(RecordWellnessVital request, CancellationToken ct)
    {
        var patient = await patients.GetByUserIdAsync(request.UserId, ct)
            ?? throw new NotFoundException("No hay un perfil de persona vinculado.");
        return await store.PutAsync(patient.Id, request.Capture, ct);
    }

    public async Task<WellnessVitalHistory> Handle(ReadWellnessVitals request, CancellationToken ct)
    {
        var patient = await patients.GetByUserIdAsync(request.UserId, ct)
            ?? throw new NotFoundException("No hay un perfil de persona vinculado.");
        var zone = Zone(patient.Timezone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);
        var start = today.AddDays(1 - request.Days);
        // La consulta incluye el margen de un día para transiciones de zona en medianoche.
        // El filtro final aplica el calendario del perfil, nunca el de quien consulta.
        var from = start.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var to = today.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var rows = await store.ReadAsync(patient.Id, from, to, ct);
        var days = rows
            .Select(row => (Row: row, Local: TimeZoneInfo.ConvertTime(new DateTimeOffset(row.ObservedAt, TimeSpan.Zero), zone)))
            .Select(x => (x.Row, Day: DateOnly.FromDateTime(x.Local.DateTime), Offset: -(int)x.Local.Offset.TotalMinutes))
            .Where(x => x.Day >= start && x.Day <= today)
            .GroupBy(x => (x.Row.Metric, x.Day))
            .Select(group =>
            {
                var readings = group.Select(x => new VitalObservation(x.Row.Id, x.Row.Value, x.Row.Diastolic,
                    x.Row.Source, x.Row.SourceChannel, x.Row.ObservedAt, x.Offset, x.Row.Device, x.Row.Note)).ToArray();
                return new VitalDay(group.Key.Metric, WellnessVitalMetrics.Unit(group.Key.Metric)!,
                    group.Key.Day, readings[0], readings[1..]);
            }).ToArray();
        return new WellnessVitalHistory(today, days);
    }

    private static TimeZoneInfo Zone(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && TimeZoneInfo.TryFindSystemTimeZoneById(value, out var result))
            return result;
        return TimeZoneInfo.FindSystemTimeZoneById("America/Bogota");
    }
}
