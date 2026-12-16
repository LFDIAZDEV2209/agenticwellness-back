namespace CoppAddresd.Application.Features.Medications;

// Resúmenes de solo lectura para las vistas Síntomas y Suplementos de la app. Se calculan sobre los datos que el módulo
// de medicamentos ya guarda; no hay tablas nuevas. No son una valoración clínica: describen lo que la persona registró.

/// <summary>Síntoma reportado con más frecuencia y cómo ha sido su intensidad.</summary>
public sealed record MedicationEffectSymptomStat(string Symptom, int Count, string LastSeverity, string PeakSeverity, DateTime LastAt);
/// <summary>Una semana (de lunes a domingo): cuántos reportes y la intensidad media (1 leve, 2 moderado, 3 intenso).</summary>
public sealed record MedicationEffectWeek(DateOnly From, int Count, decimal? AvgLevel, string? Peak);
public sealed record MedicationEffectTreatmentStat(Guid TreatmentId, string Name, int Count);
public sealed record MedicationEffectRecent(Guid Id, string Symptom, string Severity, string Status, DateTime OccurredAt,
    string? TreatmentName, int FollowUps, string? TeamNote, DateTime? TeamNoteAt);
public sealed record MedicationEffectSeverityCounts(int Mild, int Moderate, int Severe);
/// <summary>Resumen del mes calendario en curso, en la zona de la persona. <c>PreviousReports</c> cuenta el mes
/// anterior solo hasta el mismo día del mes, para que la comparación sea entre tramos iguales.</summary>
public sealed record MedicationEffectMonth(DateOnly From, int Reports, int Days, int Severe,
    IReadOnlyList<string> TopSymptoms, int PreviousReports);
public sealed record MedicationEffectInsightsDto(
    DateOnly Today,
    int Total,
    int Last30Days,
    int Open,
    int FollowUp,
    int Resolved,
    DateTime? LastReportAt,
    int? DaysSinceLast,
    /// <summary>Últimos 14 días contra los 14 anteriores: "more", "fewer" o "same"; null si no hubo reportes en ninguno.</summary>
    string? Trend,
    int Last14Days,
    int Previous14Days,
    MedicationEffectSeverityCounts SeverityLast30Days,
    IReadOnlyList<MedicationEffectSymptomStat> TopSymptoms,
    IReadOnlyList<MedicationEffectWeek> Weeks,
    IReadOnlyList<MedicationEffectTreatmentStat> Treatments,
    IReadOnlyList<MedicationEffectRecent> Recent,
    /// <summary>La lectura trae como máximo los 100 reportes más recientes: con 100 el recuento puede quedarse corto.</summary>
    bool Truncated,
    MedicationEffectMonth Month,
    /// <summary>Todos los síntomas que la persona ha nombrado, del más reciente al más antiguo, para volver a elegirlos.</summary>
    IReadOnlyList<string> KnownSymptoms);

public static class MedicationEffectInsights
{
    public const int Weeks = 8;
    public const int RecentCount = 5;
    private const int Window = 100;

    public static int Level(string severity) => severity switch { "severe" => 3, "moderate" => 2, _ => 1 };
    private static string Name(int level) => level >= 3 ? "severe" : level == 2 ? "moderate" : "mild";

    public static MedicationEffectInsightsDto Build(IReadOnlyList<MedicationEffectDto> effects, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = LocalDate(now.UtcDateTime, zone);
        var rows = effects.Select(effect => (Effect: effect, Date: LocalDate(effect.OccurredAt, zone))).OrderByDescending(row => row.Effect.OccurredAt).ToArray();
        bool InLast(DateOnly date, int days) => date <= today && date > today.AddDays(-days);
        var last30 = rows.Where(row => InLast(row.Date, 30)).ToArray();
        var last14 = rows.Count(row => InLast(row.Date, 14));
        var previous14 = rows.Count(row => row.Date <= today.AddDays(-14) && row.Date > today.AddDays(-28));
        var trend = last14 == 0 && previous14 == 0 ? null : last14 > previous14 ? "more" : last14 < previous14 ? "fewer" : "same";

        // Un reporte con varios síntomas cuenta una vez para cada uno.
        var named = rows.SelectMany(row => row.Effect.Names.Select(name => (row.Effect, row.Date, Symptom: name.Trim()))).ToArray();
        var top = Stats(named.Where(row => InLast(row.Date, 90))).Take(5).ToArray();

        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var thisMonth = rows.Where(row => row.Date >= monthStart && row.Date <= today).ToArray();
        var month = new MedicationEffectMonth(monthStart, thisMonth.Length,
            thisMonth.Select(row => row.Date).Distinct().Count(), thisMonth.Count(row => row.Effect.Severity == "severe"),
            Stats(named.Where(row => row.Date >= monthStart && row.Date <= today)).Take(3).Select(stat => stat.Symptom).ToArray(),
            // AddMonths ajusta al último día: el 31 de marzo compara contra todo febrero.
            rows.Count(row => row.Date >= monthStart.AddMonths(-1) && row.Date <= today.AddMonths(-1)));
        var known = named.GroupBy(row => row.Symptom.ToLowerInvariant()).Select(group => group.First().Symptom).Take(30).ToArray();

        var thisMonday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var weeks = Enumerable.Range(0, Weeks).Select(index => thisMonday.AddDays(-7 * (Weeks - 1 - index))).Select(from => {
            var inWeek = rows.Where(row => row.Date >= from && row.Date < from.AddDays(7)).ToArray();
            return new MedicationEffectWeek(from, inWeek.Length,
                inWeek.Length == 0 ? null : Math.Round((decimal)inWeek.Average(row => Level(row.Effect.Severity)), 1),
                inWeek.Length == 0 ? null : Name(inWeek.Max(row => Level(row.Effect.Severity))));
        }).ToArray();

        var treatments = rows.Where(row => InLast(row.Date, 90) && row.Effect.TreatmentId is not null)
            .GroupBy(row => row.Effect.TreatmentId!.Value)
            .Select(group => new MedicationEffectTreatmentStat(group.Key, group.First().Effect.TreatmentName ?? "", group.Count()))
            .OrderByDescending(stat => stat.Count).ThenBy(stat => stat.Name).Take(3).ToArray();

        var recent = rows.Take(RecentCount).Select(row => {
            var note = row.Effect.FollowUps.OrderByDescending(f => f.CreatedAt).FirstOrDefault();
            return new MedicationEffectRecent(row.Effect.Id, row.Effect.Symptom, row.Effect.Severity, row.Effect.Status, row.Effect.OccurredAt,
                row.Effect.TreatmentName, row.Effect.FollowUps.Count, note?.Note, note?.CreatedAt);
        }).ToArray();

        var last = rows.FirstOrDefault();
        return new(today, rows.Length, last30.Length,
            rows.Count(row => row.Effect.Status == "open"), rows.Count(row => row.Effect.Status == "follow_up"), rows.Count(row => row.Effect.Status == "resolved"),
            rows.Length == 0 ? null : last.Effect.OccurredAt, rows.Length == 0 ? null : Math.Max(0, today.DayNumber - last.Date.DayNumber),
            trend, last14, previous14,
            new(last30.Count(row => row.Effect.Severity == "mild"), last30.Count(row => row.Effect.Severity == "moderate"), last30.Count(row => row.Effect.Severity == "severe")),
            top, weeks, treatments, recent, effects.Count >= Window, month, known);
    }

    private static IEnumerable<MedicationEffectSymptomStat> Stats(
        IEnumerable<(MedicationEffectDto Effect, DateOnly Date, string Symptom)> named) => named
            .GroupBy(row => row.Symptom.ToLowerInvariant())
            .Select(group => {
                var newest = group.First().Effect;
                // Se muestra la escritura más usada (en empate, la más reciente): "Fatiga" gana sobre un "FATIGA" suelto.
                var label = group.GroupBy(row => row.Symptom).OrderByDescending(spelling => spelling.Count())
                    .ThenByDescending(spelling => spelling.Max(row => row.Effect.OccurredAt)).First().Key;
                return new MedicationEffectSymptomStat(label, group.Count(), newest.Severity,
                    Name(group.Max(row => Level(row.Effect.Severity))), newest.OccurredAt);
            })
            .OrderByDescending(stat => stat.Count).ThenByDescending(stat => stat.LastAt);

    private static DateOnly LocalDate(DateTime utc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));
}

/// <summary>Un día de suplementos: cuántas tomas tocaban y cuántas se registraron. <c>State</c>: taken, partial, missed, today, none.</summary>
public sealed record MedicationSupplementDay(DateOnly Date, int Scheduled, int Due, int Taken, int Omitted, int Unrecorded, string State);
/// <summary>Ventana de adherencia. <c>Percent</c> = tomadas / (tomadas + omitidas): un día sin registro nunca cuenta como omitido.</summary>
public sealed record MedicationSupplementWindow(int Taken, int Omitted, int Unrecorded, int? Percent);
public sealed record MedicationSupplementStat(Guid TreatmentId, string Name, string Unit, decimal Dosage, int Taken, int Omitted, int? Percent,
    DateTime? LastTakenAt, int TodayScheduled, int TodayTaken, bool Tracked, int? DaysRemaining, DateOnly? ExpiresOn, bool LowStock);
public sealed record MedicationSupplementInsightsDto(
    DateOnly Today,
    int ActiveCount,
    MedicationSupplementWindow Last7Days,
    MedicationSupplementWindow Last28Days,
    int CurrentStreak,
    int BestStreak,
    /// <summary>De las tomas registradas, cuántas fueron dentro de la hora de lo programado; null sin tomas.</summary>
    int? OnTimePercent,
    int TodayScheduled,
    int TodayTaken,
    IReadOnlyList<MedicationSupplementDay> Days,
    IReadOnlyList<MedicationSupplementStat> Supplements);

public static class MedicationSupplementInsights
{
    public const int WindowDays = 28;
    public const int LowStockDays = 7;

    public static MedicationSupplementInsightsDto Build(IReadOnlyList<MedicationTreatmentDto> treatments, IReadOnlyList<MedicationTrackingDoseDto> doses,
        IReadOnlyList<MedicationSupplyDto> supplies, DateOnly today, DateTime nowUtc)
    {
        var active = treatments.Where(t => t.ProductType == "supplement" && t.Status == "active").ToArray();
        var ids = active.Select(t => t.Id).ToHashSet();
        var mine = doses.Where(d => ids.Contains(d.Dose.TreatmentId) && d.Dose.Status != "cancelled" && d.LocalDate <= today).ToArray();

        var days = Enumerable.Range(0, WindowDays).Select(index => today.AddDays(index - (WindowDays - 1))).Select(date => {
            var day = mine.Where(d => d.LocalDate == date).ToArray();
            var due = day.Where(d => d.Dose.ScheduledAt <= nowUtc).ToArray();
            var taken = due.Count(d => d.Dose.Status == "taken");
            var omitted = due.Count(d => d.Dose.Status == "omitted");
            var unrecorded = due.Length - taken - omitted;
            var state = day.Length == 0 ? "none"
                : due.Length == 0 ? "none"
                : taken == due.Length ? "taken"
                : taken > 0 ? "partial"
                : date == today && omitted == 0 ? "today"
                : omitted > 0 || unrecorded > 0 ? "missed" : "none";
            return new MedicationSupplementDay(date, day.Length, due.Length, taken, omitted, unrecorded, state);
        }).ToArray();

        MedicationSupplementWindow Window(int span)
        {
            var slice = days.TakeLast(span).ToArray();
            var taken = slice.Sum(d => d.Taken); var omitted = slice.Sum(d => d.Omitted);
            return new(taken, omitted, slice.Sum(d => d.Unrecorded), taken + omitted == 0 ? null : (int)Math.Round(100m * taken / (taken + omitted)));
        }

        // Racha: días seguidos con todas las tomas hechas. Un día sin tomas programadas no la corta ni la alarga; hoy no la corta
        // mientras sus tomas sigan pendientes, pero sí una omitida.
        int current = 0;
        for (var i = days.Length - 1; i >= 0; i--) {
            var d = days[i];
            if (d.Due == 0) continue;
            if (d.Taken == d.Due) { current++; continue; }
            if (d.Date == today && d.Omitted == 0) continue;
            break;
        }
        int best = 0, run = 0;
        foreach (var d in days) {
            if (d.Due == 0) continue;
            if (d.Taken == d.Due) best = Math.Max(best, ++run); else run = 0;
        }

        var takenDoses = mine.Where(d => d.Dose.Status == "taken" && d.Dose.ScheduledAt <= nowUtc).ToArray();
        int? onTime = takenDoses.Length == 0 ? null : (int)Math.Round(100m * takenDoses.Count(d => d.Timing == "on_time") / takenDoses.Length);

        var stats = active.Select(treatment => {
            var own = mine.Where(d => d.Dose.TreatmentId == treatment.Id && d.Dose.ScheduledAt <= nowUtc).ToArray();
            var taken = own.Count(d => d.Dose.Status == "taken"); var omitted = own.Count(d => d.Dose.Status == "omitted");
            var supply = supplies.FirstOrDefault(s => s.TreatmentId == treatment.Id && s.Tracked);
            var todayDoses = mine.Where(d => d.Dose.TreatmentId == treatment.Id && d.LocalDate == today).ToArray();
            return new MedicationSupplementStat(treatment.Id, treatment.Name, treatment.Unit, treatment.Dosage, taken, omitted,
                taken + omitted == 0 ? null : (int)Math.Round(100m * taken / (taken + omitted)),
                own.Where(d => d.Dose.Status == "taken").Select(d => d.Dose.OccurredAt ?? d.Dose.ScheduledAt).OrderByDescending(at => at).Cast<DateTime?>().FirstOrDefault(),
                todayDoses.Length, todayDoses.Count(d => d.Dose.Status == "taken"),
                supply is not null, supply?.DaysRemaining, supply?.ExpiresOn,
                supply is { DaysRemaining: { } left } && left <= LowStockDays);
        }).OrderBy(s => s.Name).ToArray();

        var todayRow = days[^1];
        return new(today, active.Length, Window(7), Window(WindowDays), current, best, onTime, todayRow.Scheduled, mine.Count(d => d.LocalDate == today && d.Dose.Status == "taken"),
            days, stats);
    }
}
