using CoppAddresd.Application.Features.ProgramProgress.Queries.GetMetricsHistory;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Wellness365;

namespace CoppAddresd.Application.Features.Motor365;

/// <summary>Un pesaje de la persona. <c>Source</c>: <c>log</c> (cierre del día) o <c>clinical</c> (medición del equipo).</summary>
public sealed record MotorWeightEntry(DateOnly Date, int Day, decimal Kg, decimal? DeltaKg, string Source);

/// <summary>Promedio de una semana del plan (semana 1 = días 1-7). El cambio compara con la semana anterior con datos.</summary>
public sealed record MotorWeightWeek(int Week, DateOnly From, decimal AvgKg, int Count, decimal? DeltaKg);

/// <summary>Punto de la curva que el plan espera para ese día (el modelo, no una promesa).</summary>
public sealed record MotorWeightPlanPoint(int Day, DateOnly Date, decimal Kg);

/// <summary>Hito de avance hacia el peso meta: <c>Pct</c> de la distancia total y el día en que se alcanzó.</summary>
public sealed record MotorWeightMilestone(int Pct, DateOnly? ReachedOn);

/// <summary>IMC con la categoría de la OMS: <c>under</c>, <c>reference</c>, <c>over</c> u <c>obesity</c>.</summary>
public sealed record MotorWeightBmi(decimal Value, string Category);

/// <summary>
/// Progreso de peso de la persona: todo lo que la vista necesita, calculado en un solo lugar para que la app no
/// una fuentes ni repita las cuentas. Solo lee; no guarda nada.
/// </summary>
public sealed record MotorWeightProgress(
    string Goal, DateOnly StartDate, int Today, DateOnly TodayDate,
    decimal StartWeightKg, decimal? TargetWeightKg, decimal? HeightCm,
    decimal? CurrentKg, DateOnly? LastWeighInDate, int? DaysSinceWeighIn,
    decimal? ChangeKg, decimal? ChangePct, decimal? WeeklyRateKg, int? GoalProgressPct, decimal? RemainingKg,
    int WeighInsLast30Days, int WeighInWeeksInARow,
    int? ProjectedGoalDay, DateOnly? ProjectedGoalDate,
    MotorWeightBmi? Bmi, MotorWeightBmi? StartBmi,
    decimal? BestWeekDeltaKg, int? BestWeek,
    IReadOnlyList<MotorWeightMilestone> Milestones,
    IReadOnlyList<MotorWeightWeek> Weeks,
    IReadOnlyList<MotorWeightEntry> Entries,
    IReadOnlyList<MotorWeightPlanPoint> Plan);

public sealed partial class MotorPeople
{
    /// <summary>Un punto de peso medido por el equipo (<c>app.clinical_measurements</c>), en kg y fecha local.</summary>
    public readonly record struct ClinicalWeight(DateOnly Date, decimal Kg);

    public Task<MotorWeightProgress> ReadWeightProgressAsync(Guid id, IReadOnlyList<ClinicalWeight> clinical,
        decimal? clinicalHeightCm, CancellationToken ct) =>
        CalculateAsync(id, (view, calculation) =>
            BuildWeightProgress(view.Person, calculation, clinical, clinicalHeightCm), ct, operation: "weight");

    internal static MotorWeightProgress BuildWeightProgress(MotorPersonDto person, MotorCalculation calculation,
        IReadOnlyList<ClinicalWeight> clinical, decimal? clinicalHeightCm = null)
    {
        // La talla del plan manda; si el plan no la trae, vale la que registró la persona o su equipo de salud.
        var heightCm = person.H > 0 ? person.H : clinicalHeightCm is > 0 ? clinicalHeightCm.Value : 0m;
        var profile = calculation.Profile;
        var simulation = calculation.Result;
        var start = person.StartDate;
        var today = person.Day;
        var todayDate = start.AddDays(today - 1);
        var startKg = Math.Round(person.W0, 2);
        decimal? target = person.Target is { } t ? Math.Round(t, 2) : null;

        // Un pesaje por fecha: el cierre del día gana al dato clínico del mismo día. Nada de antes del inicio ni futuro.
        var byDate = new SortedDictionary<DateOnly, (decimal Kg, string Source)>();
        foreach (var point in clinical)
            if (point.Kg > 0 && point.Date >= start && point.Date <= todayDate)
                byDate[point.Date] = (Math.Round(point.Kg, 2), "clinical");
        foreach (var (day, log) in profile.Logs)
        {
            if (log.MeasuredWeightKg is not { } kg || kg <= 0 || day < 1 || day > today) continue;
            byDate[start.AddDays(day - 1)] = (Math.Round((decimal)kg, 2), "log");
        }

        var entries = new List<MotorWeightEntry>();
        decimal? previous = null;
        foreach (var (date, value) in byDate)
        {
            entries.Add(new(date, date.DayNumber - start.DayNumber + 1, value.Kg,
                previous is { } p ? Math.Round(value.Kg - p, 2) : null, value.Source));
            previous = value.Kg;
        }

        var latest = entries.Count > 0 ? entries[^1] : null;
        decimal? current = latest?.Kg;
        decimal? change = current is { } c ? Math.Round(c - startKg, 2) : null;
        decimal? changePct = change is { } ch && startKg > 0 ? Math.Round(ch / startKg * 100, 1) : null;

        // Avance hacia la meta: funciona igual para bajar que para subir; nunca pasa de 0-100.
        int? progress = null;
        decimal? remaining = null;
        if (target is { } goal && current is { } now && startKg != goal)
        {
            var share = (startKg - now) / (startKg - goal) * 100;
            progress = (int)Math.Clamp(Math.Round(share), 0, 100);
            remaining = Math.Round(Math.Abs(now - goal), 2);
        }

        var weeks = BuildWeightWeeks(entries, start);
        // Mejor semana: la que más se acercó a la meta del plan (bajar o subir), solo si de verdad fue en esa dirección.
        var gaining = profile.Goal == WellnessGoal.GainMuscle;
        var moved = weeks.Where(week => week.DeltaKg.HasValue).ToList();
        var best = (gaining ? moved.OrderByDescending(week => week.DeltaKg) : moved.OrderBy(week => week.DeltaKg)).FirstOrDefault();
        var hasBest = best is { DeltaKg: { } delta } && (gaining ? delta > 0 : delta < 0);

        var goalDay = ReachDay(profile, simulation, today, out _);
        return new(person.Goal, start, today, todayDate, startKg, target,
            heightCm > 0 ? Math.Round(heightCm, 1) : null,
            current, latest?.Date, latest is null ? null : Math.Max(0, todayDate.DayNumber - latest.Date.DayNumber),
            change, changePct, WeeklyRate(entries, todayDate), progress, remaining,
            entries.Count(entry => entry.Date > todayDate.AddDays(-30)), ConsecutiveWeeks(weeks, (today - 1) / 7 + 1),
            goalDay, goalDay is { } reach ? start.AddDays(reach - 1) : null,
            Bmi(current, heightCm), Bmi(startKg, heightCm),
            hasBest ? best!.DeltaKg : null, hasBest ? best!.Week : null,
            Milestones(entries, startKg, target),
            weeks.TakeLast(12).ToList(),
            entries.AsEnumerable().Reverse().ToList(),
            PlanCurve(simulation, start, today));
    }

    private static IReadOnlyList<MotorWeightWeek> BuildWeightWeeks(IReadOnlyList<MotorWeightEntry> entries, DateOnly start)
    {
        var weeks = new List<MotorWeightWeek>();
        decimal? before = null;
        foreach (var group in entries.GroupBy(entry => (entry.Day - 1) / 7 + 1).OrderBy(group => group.Key))
        {
            var average = Math.Round(group.Average(entry => entry.Kg), 2);
            weeks.Add(new(group.Key, start.AddDays((group.Key - 1) * 7), average, group.Count(),
                before is { } p ? Math.Round(average - p, 2) : null));
            before = average;
        }
        return weeks;
    }

    // Pendiente por mínimos cuadrados de las últimas cuatro semanas, en kg por semana. Pide al menos dos pesajes
    // que abarquen una semana; con menos, un número sería ruido.
    private static decimal? WeeklyRate(IReadOnlyList<MotorWeightEntry> entries, DateOnly today)
    {
        var window = entries.Where(entry => entry.Date > today.AddDays(-28)).ToList();
        if (window.Count < 2 || window[^1].Date.DayNumber - window[0].Date.DayNumber < 7) return null;
        var xs = window.Select(entry => (double)entry.Date.DayNumber).ToArray();
        var ys = window.Select(entry => (double)entry.Kg).ToArray();
        var meanX = xs.Average();
        var meanY = ys.Average();
        var variance = xs.Sum(x => (x - meanX) * (x - meanX));
        if (variance == 0) return null;
        var slope = xs.Zip(ys, (x, y) => (x - meanX) * (y - meanY)).Sum() / variance;
        return Math.Round((decimal)(slope * 7), 2);
    }

    // Semanas seguidas, hasta la actual o la anterior, con al menos un pesaje.
    private static int ConsecutiveWeeks(IReadOnlyList<MotorWeightWeek> weeks, int currentWeek)
    {
        var weighed = weeks.Select(week => week.Week).ToHashSet();
        var week = weighed.Contains(currentWeek) ? currentWeek : currentWeek - 1;
        var run = 0;
        while (week >= 1 && weighed.Contains(week)) { run++; week--; }
        return run;
    }

    private static MotorWeightBmi? Bmi(decimal? kg, decimal heightCm)
    {
        if (kg is not { } weight || weight <= 0 || heightCm <= 0) return null;
        var meters = heightCm / 100;
        var value = Math.Round(weight / (meters * meters), 1);
        return new(value, value < 18.5m ? "under" : value < 25m ? "reference" : value < 30m ? "over" : "obesity");
    }

    private static IReadOnlyList<MotorWeightMilestone> Milestones(IReadOnlyList<MotorWeightEntry> entries, decimal startKg,
        decimal? target)
    {
        if (target is not { } goal || startKg == goal) return [];
        return [.. new[] { 25, 50, 75, 100 }.Select(pct =>
        {
            var line = startKg + (goal - startKg) * pct / 100;
            var reached = entries.FirstOrDefault(entry => goal < startKg ? entry.Kg <= line : entry.Kg >= line);
            return new MotorWeightMilestone(pct, reached?.Date);
        })];
    }

    // Una muestra por semana, hoy y el último día: suficiente para dibujar la curva sin enviar 365 puntos.
    private static IReadOnlyList<MotorWeightPlanPoint> PlanCurve(WellnessSimulation simulation, DateOnly start, int today)
    {
        var days = new SortedSet<int> { 1, Math.Min(today, simulation.Days.Count), simulation.Days.Count };
        for (var day = 7; day <= simulation.Days.Count; day += 7) days.Add(day);
        return [.. days.Where(day => day >= 1 && day <= simulation.Days.Count)
            .Select(day => new MotorWeightPlanPoint(day, start.AddDays(day - 1),
                Math.Round((decimal)simulation.Days[day - 1].EndWeightKg, 2)))];
    }
}

/// <summary>
/// Une el plan con las mediciones clínicas del equipo y entrega el progreso de peso. Las mediciones clínicas son
/// las que ya guarda <c>app.clinical_measurements</c>; no se crea ninguna tabla nueva.
/// </summary>
public sealed class MotorWeightProgressReader(MotorPeople people, IMetricsHistoryRepository? metrics = null)
{
    public async Task<MotorWeightProgress> ReadAsync(Guid patientId, CancellationToken ct)
    {
        // El host autónomo del Motor 365 (pruebas HTTP de paridad) no registra el historial clínico:
        // ahí el progreso se arma solo con el registro diario y la talla del plan.
        if (metrics is null) return await people.ReadWeightProgressAsync(patientId, [], null, ct);
        var context = await metrics.GetOpenMetricsHistoryContextAsync(patientId, ct);
        // Solo la serie en kg: otra unidad no se mezcla con el peso del plan.
        var weight = GetMetricsHistoryQueryHandler.BuildCachePayload(context).Metrics
            .FirstOrDefault(metric => metric.Code.Equals("weight", StringComparison.OrdinalIgnoreCase)
                && string.Equals(metric.Unit, "kg", StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<MotorPeople.ClinicalWeight> clinical =
            [.. (weight?.Points ?? []).Select(point => new MotorPeople.ClinicalWeight(point.Date, point.Value))];
        return await people.ReadWeightProgressAsync(patientId, clinical, context.HeightCm, ct);
    }
}
