namespace CoppAddresd.Domain.Wellness365;

/// <summary>Estado del plan que decide si la persona puede cambiar de ritmo mañana.</summary>
public sealed record WellnessPaceInputs(
    WellnessGoal Goal,
    WellnessPace Pace,
    int Today,
    double? TargetWeightKg,
    bool Reached,
    WellnessMode TomorrowMode,
    bool PausedToday,
    bool ScreeningFlagged,
    IReadOnlyList<WellnessPaceStep> History,
    IReadOnlyDictionary<int, WellnessDailyLog> Logs);

/// <summary>Un cambio de ritmo ya aplicado: desde qué día y hacia qué ritmo.</summary>
public sealed record WellnessPaceStep(int FromDay, WellnessPace From, WellnessPace To)
{
    public bool Faster => To > From;
}

/// <summary>
/// Reglas para acelerar el plan. Acelerar sube un nivel el déficit diario, nunca
/// baja del piso calórico y solo se permite con el cuerpo estable y datos recientes.
/// Bajar el ritmo es la dirección segura y no tiene límite de usos.
/// </summary>
public static class WellnessPacePolicy
{
    /// <summary>Aceleraciones permitidas dentro de <see cref="AccelerationWindowDays"/>.</summary>
    public const int MaxAccelerations = 2;
    /// <summary>Ventana móvil del límite: unos seis meses. Bajar el ritmo no consume ni libera cupo.</summary>
    public const int AccelerationWindowDays = 182;
    public const int EarliestDay = 15;
    public const int CooldownDays = 14;
    public const int SymptomWindowDays = 14;
    public const int WeighInWindowDays = 7;
    private static readonly string[] WarningSymptoms = ["hambre", "mareo"];

    public static WellnessPace? Faster(WellnessPace pace) => pace switch
    {
        WellnessPace.Slow => WellnessPace.Moderate,
        WellnessPace.Moderate => WellnessPace.Maximum,
        _ => null,
    };

    public static WellnessPace? Slower(WellnessPace pace) => pace switch
    {
        WellnessPace.Maximum => WellnessPace.Moderate,
        WellnessPace.Moderate => WellnessPace.Slow,
        _ => null,
    };

    /// <summary>Aceleraciones que todavía cuentan para un cambio que regiría desde <paramref name="fromDay"/>.</summary>
    public static int AccelerationsUsed(IReadOnlyList<WellnessPaceStep> history, int fromDay) =>
        Recent(history, fromDay).Count();

    /// <summary>Primer día en que el límite deja acelerar de nuevo; <c>null</c> si hoy queda cupo.</summary>
    public static int? LimitFreeDay(IReadOnlyList<WellnessPaceStep> history, int fromDay)
    {
        var recent = Recent(history, fromDay).OrderBy(step => step.FromDay).ToArray();
        return recent.Length < MaxAccelerations
            ? null
            : recent[recent.Length - MaxAccelerations].FromDay + AccelerationWindowDays;
    }

    private static IEnumerable<WellnessPaceStep> Recent(IReadOnlyList<WellnessPaceStep> history, int fromDay) =>
        history.Where(step => step.Faster && step.FromDay > fromDay - AccelerationWindowDays);

    /// <summary>Primer día en que vuelve a estar permitido por calendario (día mínimo y espera).</summary>
    public static int EarliestAccelerationDay(IReadOnlyList<WellnessPaceStep> history)
    {
        var last = history.LastOrDefault(step => step.Faster);
        return Math.Max(EarliestDay, last is null ? 0 : last.FromDay + CooldownDays);
    }

    /// <summary>Motivos, en orden de importancia, por los que no se puede acelerar desde mañana.</summary>
    public static IReadOnlyList<string> AccelerationBlockers(WellnessPaceInputs inputs)
    {
        var blockers = new List<string>();
        var tomorrow = inputs.Today + 1;
        if (inputs.Goal == WellnessGoal.GainMuscle) blockers.Add("goal");
        if (inputs.TargetWeightKg is null) blockers.Add("no_target");
        if (tomorrow > WellnessEngine.PlanLength) blockers.Add("plan_ending");
        if (inputs.Reached || inputs.TomorrowMode == WellnessMode.Maintain) blockers.Add("maintain");
        if (Faster(inputs.Pace) is null) blockers.Add("max_pace");
        if (AccelerationsUsed(inputs.History, tomorrow) >= MaxAccelerations) blockers.Add("limit");
        if (inputs.ScreeningFlagged) blockers.Add("screening");
        if (HasWarningSymptoms(inputs.Logs, inputs.Today)) blockers.Add("symptoms");
        if (inputs.PausedToday) blockers.Add("paused");
        if (inputs.TomorrowMode == WellnessMode.Break) blockers.Add("break");
        var earliest = EarliestAccelerationDay(inputs.History);
        if (tomorrow < earliest)
            blockers.Add(inputs.History.Any(step => step.Faster) ? "cooldown" : "too_early");
        if (!HasRecentWeight(inputs.Logs, inputs.Today)) blockers.Add("weigh_in");
        return blockers;
    }

    /// <summary>Bajar el ritmo solo necesita un nivel inferior y un día siguiente dentro del plan.</summary>
    public static IReadOnlyList<string> SlowDownBlockers(WellnessPace pace, int today, bool reached)
    {
        var blockers = new List<string>();
        if (today + 1 > WellnessEngine.PlanLength) blockers.Add("plan_ending");
        if (reached) blockers.Add("maintain");
        if (Slower(pace) is null) blockers.Add("min_pace");
        return blockers;
    }

    public static bool HasWarningSymptoms(IReadOnlyDictionary<int, WellnessDailyLog> logs, int today) =>
        Window(logs, today, SymptomWindowDays).Any(log => log.Symptoms.Any(symptom => WarningSymptoms.Contains(symptom)));

    public static bool HasRecentWeight(IReadOnlyDictionary<int, WellnessDailyLog> logs, int today) =>
        Window(logs, today, WeighInWindowDays).Any(log => log.MeasuredWeightKg.HasValue);

    private static IEnumerable<WellnessDailyLog> Window(IReadOnlyDictionary<int, WellnessDailyLog> logs, int today, int days) =>
        logs.Where(entry => entry.Key <= today && entry.Key > today - days).Select(entry => entry.Value);
}
