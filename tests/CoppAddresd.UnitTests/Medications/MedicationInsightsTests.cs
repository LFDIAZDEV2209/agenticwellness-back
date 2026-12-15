using CoppAddresd.Application.Features.Medications;

namespace CoppAddresd.UnitTests.Medications;

public sealed class MedicationInsightsTests
{
    private static readonly TimeZoneInfo Bogota = TimeZoneInfo.FindSystemTimeZoneById("America/Bogota");
    // Martes 2026-12-15, 10:00 en Bogotá (15:00 UTC).
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 15);

    private static DateTime At(int daysAgo, int hour = 15) => new DateTime(2026, 12, 15, hour, 0, 0, DateTimeKind.Utc).AddDays(-daysAgo);

    private static MedicationEffectDto Effect(string symptom, string severity, int daysAgo, string status = "open", Guid? treatment = null,
        string? treatmentName = null, params MedicationEffectFollowUpDto[] followUps) =>
        new(Guid.NewGuid(), Guid.NewGuid(), treatment, treatmentName, symptom, severity, status, null, At(daysAgo), At(daysAgo), 1, followUps);

    // ---- Síntomas ----

    [Fact]
    public void Effects_without_reports_return_zeros_and_no_trend()
    {
        var insights = MedicationEffectInsights.Build([], Now, Bogota);

        Assert.Equal(Today, insights.Today);
        Assert.Equal(0, insights.Total);
        Assert.Null(insights.LastReportAt);
        Assert.Null(insights.DaysSinceLast);
        Assert.Null(insights.Trend);
        Assert.Empty(insights.TopSymptoms);
        Assert.Empty(insights.Recent);
        Assert.False(insights.Truncated);
        Assert.Equal(MedicationEffectInsights.Weeks, insights.Weeks.Count);
        Assert.All(insights.Weeks, week => { Assert.Equal(0, week.Count); Assert.Null(week.AvgLevel); Assert.Null(week.Peak); });
    }

    [Fact]
    public void Top_symptoms_group_by_name_ignoring_case_and_keep_the_peak_severity()
    {
        var insights = MedicationEffectInsights.Build([
            Effect("Fatiga", "mild", 20), Effect("Fatiga", "mild", 10), Effect("fatiga ", "severe", 5), Effect("FATIGA", "moderate", 1),
            Effect("Mareo", "mild", 2),
        ], Now, Bogota);

        var fatigue = insights.TopSymptoms[0];
        Assert.Equal("Fatiga", fatigue.Symptom);
        Assert.Equal(4, fatigue.Count);
        Assert.Equal("moderate", fatigue.LastSeverity);
        Assert.Equal("severe", fatigue.PeakSeverity);
        Assert.Equal("Mareo", insights.TopSymptoms[1].Symptom);
    }

    [Fact]
    public void Trend_compares_the_last_14_days_with_the_14_before()
    {
        var more = MedicationEffectInsights.Build([Effect("a", "mild", 1), Effect("a", "mild", 3), Effect("a", "mild", 20)], Now, Bogota);
        Assert.Equal("more", more.Trend); Assert.Equal(2, more.Last14Days); Assert.Equal(1, more.Previous14Days);

        var fewer = MedicationEffectInsights.Build([Effect("a", "mild", 1), Effect("a", "mild", 15), Effect("a", "mild", 20)], Now, Bogota);
        Assert.Equal("fewer", fewer.Trend);

        var same = MedicationEffectInsights.Build([Effect("a", "mild", 1), Effect("a", "mild", 15)], Now, Bogota);
        Assert.Equal("same", same.Trend);

        // Solo reportes viejos: no hay nada que comparar.
        Assert.Null(MedicationEffectInsights.Build([Effect("a", "mild", 60)], Now, Bogota).Trend);
    }

    [Fact]
    public void Counts_by_follow_up_state_and_last_30_days_severity()
    {
        var insights = MedicationEffectInsights.Build([
            Effect("a", "mild", 1, "open"), Effect("b", "moderate", 2, "follow_up"), Effect("c", "severe", 3, "resolved"), Effect("d", "severe", 45, "resolved"),
        ], Now, Bogota);

        Assert.Equal(4, insights.Total);
        Assert.Equal(3, insights.Last30Days);
        Assert.Equal((1, 1, 2), (insights.Open, insights.FollowUp, insights.Resolved));
        Assert.Equal(new MedicationEffectSeverityCounts(1, 1, 1), insights.SeverityLast30Days);
        Assert.Equal(1, insights.DaysSinceLast);
    }

    [Fact]
    public void Weeks_run_monday_to_sunday_oldest_first_with_the_mean_level()
    {
        // Hoy es martes: esta semana empieza el lunes 14. Hace 1 día = lunes 14 (mild); hace 2 = domingo 13 (semana anterior).
        var insights = MedicationEffectInsights.Build([Effect("a", "mild", 1), Effect("a", "severe", 2), Effect("a", "moderate", 3)], Now, Bogota);

        var current = insights.Weeks[^1];
        Assert.Equal(new DateOnly(2026, 12, 14), current.From);
        Assert.Equal(1, current.Count);
        Assert.Equal(1m, current.AvgLevel);
        var previous = insights.Weeks[^2];
        Assert.Equal(new DateOnly(2026, 12, 7), previous.From);
        Assert.Equal(2, previous.Count);
        Assert.Equal(2.5m, previous.AvgLevel);
        Assert.Equal("severe", previous.Peak);
    }

    [Fact]
    public void Recent_are_newest_first_capped_and_carry_the_latest_team_note()
    {
        var older = new MedicationEffectFollowUpDto(Guid.NewGuid(), Guid.NewGuid(), "follow_up", "Vamos a observar", At(5));
        var newer = new MedicationEffectFollowUpDto(Guid.NewGuid(), Guid.NewGuid(), "resolved", "Listo, gracias", At(2));
        var effects = Enumerable.Range(1, 7).Select(day => Effect("s" + day, "mild", day)).ToList();
        effects[2] = Effect("conNota", "moderate", 3, "resolved", null, null, older, newer);

        var insights = MedicationEffectInsights.Build(effects, Now, Bogota);

        Assert.Equal(MedicationEffectInsights.RecentCount, insights.Recent.Count);
        Assert.Equal("s1", insights.Recent[0].Symptom);
        var withNote = insights.Recent.Single(r => r.Symptom == "conNota");
        Assert.Equal(2, withNote.FollowUps);
        Assert.Equal("Listo, gracias", withNote.TeamNote);
    }

    [Fact]
    public void Treatments_tied_to_reports_are_ranked_and_a_full_window_is_flagged_as_truncated()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var effects = new List<MedicationEffectDto> { Effect("x", "mild", 1, "open", a, "Metformina"), Effect("x", "mild", 2, "open", a, "Metformina"), Effect("x", "mild", 3, "open", b, "Vitamina D") };
        effects.AddRange(Enumerable.Range(0, 97).Select(_ => Effect("y", "mild", 4)));

        var insights = MedicationEffectInsights.Build(effects, Now, Bogota);

        Assert.Equal("Metformina", insights.Treatments[0].Name);
        Assert.Equal(2, insights.Treatments[0].Count);
        Assert.True(insights.Truncated);
    }

    // ---- Suplementos ----

    private static readonly Guid Omega = Guid.NewGuid();
    private static readonly Guid Magnesio = Guid.NewGuid();

    private static MedicationTreatmentDto Treatment(Guid id, string name, string type = "supplement", string status = "active") =>
        new(id, null, name, type, status, "patient_reported", 1, At(60), 1m, "cápsula", "oral", "", ["08:00"], "America/Bogota",
            new DateOnly(2026, 11, 1), null);

    // Una toma a las 08:00 de Bogotá (13:00 UTC) de hace `daysAgo` días.
    private static MedicationTrackingDoseDto Dose(Guid treatment, int daysAgo, string status, string timing = "on_time", int hourUtc = 13)
    {
        var scheduled = At(daysAgo, hourUtc);
        var local = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(scheduled, Bogota));
        var dose = new MedicationDoseDto(Guid.NewGuid(), treatment, "x", 1m, "cápsula", scheduled, "America/Bogota", status,
            status == "taken" ? scheduled.AddMinutes(10) : null, 1);
        return new(dose, local, false, timing, null);
    }

    private static MedicationSupplyDto Supply(Guid treatment, int? daysRemaining, DateOnly? expires = null, bool tracked = true) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "p", treatment, "x", "cápsula", 10, 1, daysRemaining, expires, 1, tracked);

    private static MedicationSupplementInsightsDto Supplements(IReadOnlyList<MedicationTrackingDoseDto> doses, params MedicationSupplyDto[] supplies) =>
        MedicationSupplementInsights.Build([Treatment(Omega, "Omega 3"), Treatment(Magnesio, "Magnesio"), Treatment(Guid.NewGuid(), "Metformina", "medication")],
            doses, supplies, Today, Now.UtcDateTime);

    [Fact]
    public void Supplements_without_doses_have_no_percent_and_no_streak()
    {
        var insights = Supplements([]);

        Assert.Equal(2, insights.ActiveCount);
        Assert.Equal(MedicationSupplementInsights.WindowDays, insights.Days.Count);
        Assert.Null(insights.Last7Days.Percent);
        Assert.Null(insights.Last28Days.Percent);
        Assert.Null(insights.OnTimePercent);
        Assert.Equal((0, 0), (insights.CurrentStreak, insights.BestStreak));
        Assert.All(insights.Days, day => Assert.Equal("none", day.State));
    }

    [Fact]
    public void Adherence_counts_taken_over_recorded_and_never_treats_a_missing_log_as_omitted()
    {
        var insights = Supplements([
            Dose(Omega, 1, "taken"), Dose(Omega, 2, "taken"), Dose(Omega, 3, "omitted"),
            Dose(Omega, 4, "pending"), // sin registro: se cuenta aparte, no como omitida
        ]);

        Assert.Equal(2, insights.Last7Days.Taken);
        Assert.Equal(1, insights.Last7Days.Omitted);
        Assert.Equal(1, insights.Last7Days.Unrecorded);
        Assert.Equal(67, insights.Last7Days.Percent);
    }

    [Fact]
    public void Streak_counts_consecutive_complete_days_skipping_days_without_doses_and_a_pending_today()
    {
        // Hoy 08:00 Bogotá ya pasó (son las 10:00) y no se registró: hoy no corta la racha.
        // Ayer y anteayer completos; hace 3 días sin tomas programadas; hace 4 y 5 completos; hace 6 omitida.
        var insights = Supplements([
            Dose(Omega, 0, "pending"), Dose(Omega, 1, "taken"), Dose(Omega, 2, "taken"),
            Dose(Omega, 4, "taken"), Dose(Omega, 5, "taken"), Dose(Omega, 6, "omitted"),
        ]);

        Assert.Equal(4, insights.CurrentStreak);
        Assert.Equal(4, insights.BestStreak);
    }

    [Fact]
    public void An_omitted_dose_today_breaks_the_streak_and_a_partial_day_is_flagged()
    {
        var insights = Supplements([
            Dose(Omega, 0, "omitted"), Dose(Omega, 1, "taken"), Dose(Omega, 2, "taken"),
            Dose(Magnesio, 1, "taken"), Dose(Magnesio, 2, "omitted"), // anteayer: una sí, otra no => parcial
        ]);

        Assert.Equal(0, insights.CurrentStreak);
        Assert.Equal(1, insights.BestStreak);
        Assert.Equal("taken", insights.Days[^2].State);
        Assert.Equal("partial", insights.Days[^3].State);
        Assert.Equal("missed", insights.Days[^1].State);
    }

    [Fact]
    public void On_time_percent_only_looks_at_taken_doses_and_other_products_and_cancelled_doses_are_ignored()
    {
        var other = Dose(Guid.NewGuid(), 1, "taken");
        var insights = Supplements([
            Dose(Omega, 1, "taken", "on_time"), Dose(Omega, 2, "taken", "on_time"), Dose(Omega, 3, "taken", "late"),
            Dose(Omega, 4, "cancelled", "cancelled"), other,
        ]);

        Assert.Equal(67, insights.OnTimePercent);
        Assert.Equal(3, insights.Last28Days.Taken);
    }

    [Fact]
    public void Each_supplement_reports_its_own_adherence_last_taken_and_low_stock()
    {
        var insights = Supplements([
            Dose(Omega, 1, "taken"), Dose(Omega, 2, "omitted"), Dose(Magnesio, 1, "taken"), Dose(Magnesio, 0, "pending"),
        ], Supply(Omega, 3, new DateOnly(2027, 1, 10)), Supply(Magnesio, 40), Supply(Guid.NewGuid(), 1));

        var omega = insights.Supplements.Single(s => s.TreatmentId == Omega);
        Assert.Equal(50, omega.Percent);
        Assert.True(omega.LowStock);
        Assert.Equal(3, omega.DaysRemaining);
        Assert.Equal(new DateOnly(2027, 1, 10), omega.ExpiresOn);
        Assert.NotNull(omega.LastTakenAt);

        var magnesio = insights.Supplements.Single(s => s.TreatmentId == Magnesio);
        Assert.False(magnesio.LowStock);
        Assert.Equal(1, magnesio.TodayScheduled);
        Assert.Equal(0, magnesio.TodayTaken);
        Assert.Equal(new[] { "Magnesio", "Omega 3" }, insights.Supplements.Select(s => s.Name));
    }

    [Fact]
    public void Untracked_stock_is_not_reported_as_low()
    {
        var insights = Supplements([Dose(Omega, 1, "taken")], Supply(Omega, 1, null, tracked: false));

        var omega = insights.Supplements.Single(s => s.TreatmentId == Omega);
        Assert.False(omega.Tracked);
        Assert.False(omega.LowStock);
        Assert.Null(omega.DaysRemaining);
    }
}
