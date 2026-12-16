using System.Globalization;
using System.Text.Json.Serialization;

namespace CoppAddresd.Domain.Wellness365;

// AWA-255: motor de ritmos v1.2 (ritmo-engine.js) con las 3 correcciones de AWA-254.
// EN ESPERA para una ronda posterior (pregunta 2 de la épica AWA-229): nada lo usa todavía; el ritmo real sigue en
// WellnessPacePolicy. Los umbrales son un BORRADOR sin validación profesional.
// Los nombres JSON son los del original para poder comparar ambos campo a campo.

public readonly record struct PaceRange([property: JsonPropertyName("min")] double Min,
    [property: JsonPropertyName("max")] double Max);

public sealed record PaceSpec(string Name, int Order, double WeeklyMin, double WeeklyTarget, double WeeklyMax,
    PaceRange Energy, PaceRange ProteinPerKg, PaceRange SessionMinutes, int StrengthDays, PaceRange Rpe, bool Intervals);

public sealed record PaceGoalSpec(int Sign, double LandingKg, double MinKgForIntense, double MaxEnergyKcal,
    IReadOnlyDictionary<string, PaceSpec> Paces);

public sealed record PaceFlags(bool Minor = false, bool PregnancyOrLactation = false, bool InsulinOrHypoglycemics = false,
    bool EatingDisorderHistory = false, bool RedFlag = false, bool MedicalClearance = false, bool FitnessTestPassed = false);

/// <param name="Goal">perder, masa o definir.</param>
/// <param name="Sex">F o M.</param>
public sealed record PacePerson(string Goal, double Weight, double HeightCm, int Age, string Sex, int? Level = null,
    double? ActivityFactor = null, double? GoalWeight = null, PaceFlags? Flags = null);

public sealed record PaceEligibility(
    [property: JsonPropertyName("objetivo")] string Goal,
    [property: JsonPropertyName("ritmoMax")] string? MaxPace,
    [property: JsonPropertyName("bloqueado")] bool Blocked,
    [property: JsonPropertyName("motivos")] IReadOnlyList<string> Reasons,
    [property: JsonPropertyName("objetivoSugerido")] string? SuggestedGoal);

public sealed record PaceNutritionOptions(double? Weight = null, int? WeekInPace = null, string? PreviousPace = null,
    bool DietBreak = false, double? PreviousWeekMinutes = null, bool Maintenance = false);

public sealed record PaceMeals(
    [property: JsonPropertyName("desayuno")] double Breakfast,
    [property: JsonPropertyName("mediaManana"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? MidMorning,
    [property: JsonPropertyName("almuerzo")] double Lunch,
    [property: JsonPropertyName("preEntreno"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? PreWorkout,
    [property: JsonPropertyName("cena")] double Dinner,
    [property: JsonPropertyName("refrigerios"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Snacks);

public sealed record PaceNutrition(
    [property: JsonPropertyName("objetivo")] string Goal,
    [property: JsonPropertyName("ritmo")] string Pace,
    [property: JsonPropertyName("gastoDiaKcal")] double ExpenditureKcal,
    [property: JsonPropertyName("kcalObjetivo")] double TargetKcal,
    [property: JsonPropertyName("tipoEnergia")] string EnergyType,
    [property: JsonPropertyName("energiaKcal")] double EnergyKcal,
    [property: JsonPropertyName("energiaPct")] double EnergyShare,
    [property: JsonPropertyName("deficitKcal")] double DeficitKcal,
    [property: JsonPropertyName("superavitKcal")] double SurplusKcal,
    [property: JsonPropertyName("pisoKcal")] double FloorKcal,
    [property: JsonPropertyName("proteinaG")] double ProteinG,
    [property: JsonPropertyName("proteinaGKg")] double ProteinPerKg,
    [property: JsonPropertyName("proteinaPorComidaG")] double ProteinPerMealG,
    [property: JsonPropertyName("grasaG")] double FatG,
    [property: JsonPropertyName("carbohidratosG")] double CarbsG,
    [property: JsonPropertyName("fibraG")] double FiberG,
    [property: JsonPropertyName("aguaMl")] double WaterMl,
    [property: JsonPropertyName("comidasDia")] int MealsPerDay,
    [property: JsonPropertyName("reparto")] PaceMeals Meals,
    [property: JsonPropertyName("carbohidratosAlrededorSesion")] bool CarbsAroundSession,
    [property: JsonPropertyName("avisos")] IReadOnlyList<string> Notices);

public sealed record PaceDay(
    [property: JsonPropertyName("dia")] int Day,
    [property: JsonPropertyName("tipo")] string Type,
    [property: JsonPropertyName("minutos")] double Minutes,
    [property: JsonPropertyName("fuerza")] bool Strength,
    [property: JsonPropertyName("ejercicios")] int Exercises);

public sealed record PaceStrength(
    [property: JsonPropertyName("series")] int Sets,
    [property: JsonPropertyName("reps")] string Reps,
    [property: JsonPropertyName("descansoSeg")] int RestSeconds,
    [property: JsonPropertyName("progresion")] string Progression);

public sealed record PaceToday(
    [property: JsonPropertyName("minutos")] double Minutes,
    [property: JsonPropertyName("sinFuerza")] bool NoStrength,
    [property: JsonPropertyName("rpeMax")] int MaxRpe);

public sealed record PaceExercise(
    [property: JsonPropertyName("objetivo")] string Goal,
    [property: JsonPropertyName("ritmo")] string Pace,
    [property: JsonPropertyName("sesionMin")] double SessionMinutes,
    [property: JsonPropertyName("sesionObjetivoMin")] double TargetSessionMinutes,
    [property: JsonPropertyName("minutosSemana")] double WeekMinutes,
    [property: JsonPropertyName("minutosSemanaObjetivo")] double TargetWeekMinutes,
    [property: JsonPropertyName("enRampa")] bool Ramping,
    [property: JsonPropertyName("ejerciciosPorDia")] int ExercisesPerDay,
    [property: JsonPropertyName("diasFuerza")] int StrengthDays,
    [property: JsonPropertyName("fuerza")] PaceStrength Strength,
    [property: JsonPropertyName("rpe")] PaceRange Rpe,
    [property: JsonPropertyName("intervalos")] bool Intervals,
    [property: JsonPropertyName("distribucion")] IReadOnlyList<PaceDay> Week,
    [property: JsonPropertyName("ajusteHoy")] PaceToday? Today,
    [property: JsonPropertyName("kcalEjercicioDia")] double KcalPerDay);

public sealed record PaceProjection(
    [property: JsonPropertyName("objetivo")] string Goal,
    [property: JsonPropertyName("ritmo")] string Pace,
    [property: JsonPropertyName("dias")] int Days,
    [property: JsonPropertyName("diasSuave")] int GentleDays,
    [property: JsonPropertyName("ahorroDias")] int DaysSaved,
    [property: JsonPropertyName("reduccionPct")] double Reduction,
    [property: JsonPropertyName("semanas")] int Weeks,
    [property: JsonPropertyName("dietBreaks")] int DietBreaks,
    [property: JsonPropertyName("metaKg")] double GoalWeight,
    [property: JsonPropertyName("kgPorAvanzar")] double KgLeft,
    [property: JsonPropertyName("ciclos365")] int Cycles,
    [property: JsonPropertyName("fechaEstimada")] string EstimatedDate,
    [property: JsonPropertyName("aplicoTopeMinimo")] bool MinimumApplied);

public sealed record PaceState(string Pace, DateOnly Today, int WeeksInPace = 0, double? Adherence4Weeks = null,
    bool ProgressInRange = false, string? TrafficLight = null, double? PreviousWeekMinutes = null);

public sealed record PaceSummary(
    [property: JsonPropertyName("objetivo")] string Goal,
    [property: JsonPropertyName("ritmo")] string Pace,
    [property: JsonPropertyName("kcal")] double Kcal,
    [property: JsonPropertyName("tipoEnergia")] string EnergyType,
    [property: JsonPropertyName("energiaKcal")] double EnergyKcal,
    [property: JsonPropertyName("proteinaG")] double ProteinG,
    [property: JsonPropertyName("sesionObjetivoMin")] double TargetSessionMinutes,
    [property: JsonPropertyName("sesionSemana1Min")] double FirstWeekSessionMinutes,
    [property: JsonPropertyName("diasFuerza")] int StrengthDays,
    [property: JsonPropertyName("dias")] int Days,
    [property: JsonPropertyName("fechaEstimada")] string EstimatedDate,
    [property: JsonPropertyName("rampaDesde")] string? RampFrom);

public sealed record PaceRequestResult(
    [property: JsonPropertyName("aprobable")] bool Approvable,
    [property: JsonPropertyName("estado")] string State,
    [property: JsonPropertyName("direccion"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Direction,
    [property: JsonPropertyName("motivos")] IReadOnlyList<string> Reasons,
    [property: JsonPropertyName("antes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PaceSummary? Before,
    [property: JsonPropertyName("despues"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PaceSummary? After);

public sealed record PaceHistory(IReadOnlyList<double> Weights, IReadOnlyList<double>? Waists = null,
    double? Adherence4Weeks = null, int HungerOrFatigueDays = 0, int BadSleepDays = 0, bool LostStrength = false,
    int RedDays = 0, int ConsecutiveIntenseWeeks = 0);

public sealed record PaceReview(
    [property: JsonPropertyName("objetivo")] string Goal,
    [property: JsonPropertyName("ritmoAnterior")] string PreviousPace,
    [property: JsonPropertyName("ritmoNuevo")] string NewPace,
    [property: JsonPropertyName("cambio")] string Change,
    [property: JsonPropertyName("dietBreak")] bool DietBreak,
    [property: JsonPropertyName("mantenimiento")] bool Maintenance,
    [property: JsonPropertyName("velocidadRealKgSemana")] double? RealKgPerWeek,
    [property: JsonPropertyName("diasRestantes")] int DaysLeft,
    [property: JsonPropertyName("fechaEstimada")] string EstimatedDate,
    [property: JsonPropertyName("motivos")] IReadOnlyList<string> Reasons,
    [property: JsonPropertyName("notificarProfesional")] bool NotifyProfessional);

public static class PaceEngineV12
{
    public const string Gentle = "suave", Moderate = "moderado", Intense = "intenso";
    public static IReadOnlyList<string> Order { get; } = [Gentle, Moderate, Intense];

    private const double KcalPerKg = 7700, MinAdherenceToRise = 0.80, MinAdherenceToKeep = 0.60,
        ExerciseProgression = 0.10, RealEfficiency = 0.95, DaysMargin = 0.05, MinDaysShare = 0.50,
        MaxWaistGainCm = 2, TargetBmi = 24, TargetBmi65 = 26, MinBmi = 18.5, MaxBmiBulk = 27,
        MaxBmiDefine = 30, MinBmiDefine = 20;
    private const int WeeksGentleToModerate = 3, WeeksModerateToIntense = 4, MaxIntenseWeeks = 16,
        DietBreakWeeks = 2, RampWeeks = 2, MinLevelIntenseBulk = 2;

    private static PaceSpec Spec(string name, int order, (double Min, double Target, double Max) weekly,
        (double, double) energy, (double, double) protein, (double, double) session, int strengthDays,
        (double, double) rpe, bool intervals) => new(name, order, weekly.Min, weekly.Target, weekly.Max,
            new(energy.Item1, energy.Item2), new(protein.Item1, protein.Item2), new(session.Item1, session.Item2),
            strengthDays, new(rpe.Item1, rpe.Item2), intervals);

    public static IReadOnlyDictionary<string, PaceGoalSpec> Goals { get; } = new Dictionary<string, PaceGoalSpec>
    {
        ["perder"] = new(-1, 3, 8, 750, new Dictionary<string, PaceSpec>
        {
            [Gentle] = Spec("Suave", 0, (0.003, 0.004, 0.005), (0.10, 0.15), (1.2, 1.4), (15, 22), 2, (4, 5), false),
            [Moderate] = Spec("Moderado", 1, (0.005, 0.0063, 0.0075), (0.15, 0.20), (1.4, 1.6), (25, 35), 3, (5, 6), false),
            [Intense] = Spec("Intenso", 2, (0.0075, 0.0088, 0.01), (0.20, 0.25), (1.6, 2.0), (35, 45), 4, (6, 7), true),
        }),
        ["masa"] = new(1, 1, 3, 500, new Dictionary<string, PaceSpec>
        {
            [Gentle] = Spec("Suave", 0, (0.001, 0.0015, 0.002), (0.05, 0.10), (1.6, 1.8), (25, 35), 3, (6, 7), false),
            [Moderate] = Spec("Moderado", 1, (0.002, 0.0025, 0.003), (0.10, 0.15), (1.8, 2.0), (35, 45), 4, (7, 8), false),
            [Intense] = Spec("Intenso", 2, (0.003, 0.004, 0.005), (0.15, 0.20), (2.0, 2.2), (45, 60), 5, (7, 9), false),
        }),
        ["definir"] = new(-1, 1.5, 4, 600, new Dictionary<string, PaceSpec>
        {
            [Gentle] = Spec("Suave", 0, (0.002, 0.0025, 0.003), (0.05, 0.10), (1.8, 2.0), (25, 35), 3, (5, 6), false),
            [Moderate] = Spec("Moderado", 1, (0.003, 0.004, 0.005), (0.10, 0.15), (2.0, 2.2), (30, 40), 4, (6, 7), false),
            [Intense] = Spec("Intenso", 2, (0.005, 0.006, 0.007), (0.15, 0.20), (2.2, 2.4), (40, 50), 4, (7, 8), true),
        }),
    };

    // Math.round de JavaScript: el medio sube hacia +infinito.
    private static double R0(double x) => Math.Floor(x + 0.5);
    private static double R1(double x) => R0(x * 10) / 10;
    private static double R2(double x) => R0(x * 100) / 100;
    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    private static string Number(double x) => x.ToString(CultureInfo.InvariantCulture);
    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string GoalOf(PacePerson p) => Goals.ContainsKey(p.Goal) ? p.Goal : "perder";
    private static PaceGoalSpec Config(PacePerson p) => Goals[GoalOf(p)];
    private static PaceSpec Of(PacePerson p, string pace) => Config(p).Paces[pace];

    public static double Bmi(double weight, double heightCm) => weight / (heightCm / 100 * (heightCm / 100));

    private static double Bmr(PacePerson p, double weight) =>
        10 * weight + 6.25 * p.HeightCm - 5 * p.Age + (p.Sex == "M" ? 5 : -161);

    private static double ReferenceWeight(PacePerson p, double weight)
    {
        if (Bmi(weight, p.HeightCm) < 30) return weight;
        var h = p.HeightCm / 100;
        var ideal = TargetBmi * h * h;
        return ideal + 0.25 * (weight - ideal);
    }

    public static double GoalWeight(PacePerson p)
    {
        if (p.GoalWeight is { } goal && goal != 0) return goal;
        var h2 = Math.Pow(p.HeightCm / 100, 2);
        return GoalOf(p) switch
        {
            "masa" => R1(Math.Max(p.Weight + 1, Math.Min(p.Weight * 1.05, 25 * h2))),
            "definir" => R1(Math.Min(p.Weight - 1, Math.Max(p.Weight * 0.95, MinBmiDefine * h2))),
            _ => R1((p.Age >= 65 ? TargetBmi65 : TargetBmi) * h2),
        };
    }

    private static double KgLeft(PacePerson p, double weight) =>
        Math.Max(0, Config(p).Sign * (GoalWeight(p) - weight));

    private static double Floor(PacePerson p, double weight) =>
        Math.Max(p.Sex == "M" ? 1500 : 1200, R0(Bmr(p, weight)));

    public static PaceEligibility Eligibility(PacePerson p, double? kgLeft = null)
    {
        var flags = p.Flags ?? new();
        var reasons = new List<string>();
        var max = 2;
        var blocked = false;
        string? suggested = null;
        var goal = GoalOf(p);
        var config = Config(p);
        var bmi = Bmi(p.Weight, p.HeightCm);
        var left = kgLeft ?? KgLeft(p, p.Weight);

        void Block(string reason) { blocked = true; reasons.Add(reason); }
        void Cap(int pace, string reason) { max = Math.Min(max, pace); reasons.Add(reason); }

        if (flags.Minor || p.Age < 18) Block("Menor de 18 años: el plan requiere un profesional.");
        if (flags.PregnancyOrLactation) Block("Embarazo o lactancia: el plan requiere un profesional.");
        if (flags.RedFlag) Block("Regla roja activa (R1–R19): se requiere autorización médica.");
        if (left <= 0) Block("Meta alcanzada: pasa a mantenimiento.");

        if (goal == "perder" && bmi < MinBmi) { suggested = "masa"; Block("IMC por debajo de 18,5: no se aplica déficit."); }
        if (goal == "definir")
        {
            if (bmi >= MaxBmiDefine) { suggested = "perder"; Block("IMC de 30 o más: el objetivo adecuado es bajar de peso."); }
            if (bmi < MinBmiDefine) { suggested = "masa"; Block("IMC menor de 20: no conviene más déficit; el objetivo adecuado es masa muscular."); }
        }
        if (goal == "masa")
        {
            if (bmi >= 30) { suggested = "perder"; Block("IMC de 30 o más: no se recomienda superávit; el objetivo adecuado es bajar de peso."); }
            else if (bmi >= MaxBmiBulk) { suggested = "definir"; Cap(0, "IMC entre 27 y 30: masa solo en suave (o mejor, definir)."); }
            if ((p.Level ?? 0) < MinLevelIntenseBulk) Cap(1, "Masa intensa requiere nivel 2 o más de entrenamiento.");
        }

        if (flags.InsulinOrHypoglycemics)
        {
            var limit = goal == "masa" ? 1 : 0;
            Cap(limit, $"Insulina o medicamento con riesgo de hipoglucemia: máximo {Order[limit]}.");
        }
        if (flags.EatingDisorderHistory) Cap(0, "Antecedente de trastorno de la conducta alimentaria: solo suave y con profesional.");
        if (p.Age >= 65) Cap(1, "65 años o más: máximo moderado.");
        if (goal == "perder" && bmi >= 40 && !flags.MedicalClearance) Cap(1, "IMC de 40 o más sin aval médico: máximo moderado.");
        if (!flags.FitnessTestPassed) Cap(1, "Sin test de aptitud aprobado: intenso no disponible.");
        if (left < config.MinKgForIntense) Cap(1, $"Faltan menos de {Number(config.MinKgForIntense)} kg: intenso no aplica.");
        if (left <= config.LandingKg) { max = 0; reasons.Add($"Últimos {Number(config.LandingKg)} kg: aterrizaje en suave."); }

        return new(goal, blocked ? null : Order[max], blocked, reasons, suggested);
    }

    public static PaceNutrition Nutrition(PacePerson p, string pace, PaceNutritionOptions? options = null)
    {
        var o = options ?? new();
        var config = Config(p);
        var spec = Of(p, pace);
        var weight = o.Weight is { } given && given != 0 ? given : p.Weight;
        var goal = GoalOf(p);
        var exercise = Exercise(p, pace, o.PreviousWeekMinutes, weight: weight);
        var factor = p.ActivityFactor is { } activity && activity != 0 ? activity : 1.3;
        var expenditure = Bmr(p, weight) * factor + exercise.KcalPerDay;
        var notices = new List<string>();

        // La energía sale de la velocidad del ritmo y se encierra en su rango.
        var needed = weight * spec.WeeklyTarget * KcalPerKg / 7;
        var target = Math.Clamp(needed / expenditure, spec.Energy.Min, spec.Energy.Max);
        if (needed / expenditure > spec.Energy.Max)
            notices.Add("El rango de energía del ritmo limita la velocidad: el avance será algo menor que el teórico.");

        // Rampa solo al subir; al bajar el cambio es inmediato.
        var share = target;
        var week = o.WeekInPace is { } w && w != 0 ? w : RampWeeks;
        if (o.PreviousPace is { } previous && Of(p, previous).Order < spec.Order && week < RampWeeks)
        {
            var before = Of(p, previous);
            var from = Math.Clamp(weight * before.WeeklyTarget * KcalPerKg / 7 / expenditure,
                before.Energy.Min, before.Energy.Max);
            share = Lerp(from, target, (double)week / RampWeeks);
        }

        var left = KgLeft(p, weight);
        if (o.Maintenance) { share = 0; notices.Add("Plan en mantenimiento: se requiere revisión de un profesional."); }
        else if (o.DietBreak && config.Sign < 0) { share = 0; notices.Add("Semana de diet break: calorías de mantenimiento."); }
        else if (left <= config.LandingKg && pace != Gentle)
        {
            share = Math.Min(share, config.Paces[Gentle].Energy.Max);
            notices.Add("Aterrizaje: energía limitada a la del ritmo suave.");
        }

        var energy = expenditure * share;
        if (energy > config.MaxEnergyKcal)
        {
            energy = config.MaxEnergyKcal;
            notices.Add($"{(config.Sign < 0 ? "Déficit" : "Superávit")} limitado a {Number(config.MaxEnergyKcal)} kcal/día.");
        }

        var kcal = expenditure + config.Sign * energy;
        var floor = Floor(p, weight);
        if (kcal < floor)
        {
            kcal = floor;
            notices.Add($"Calorías subidas al piso ({Number(floor)} kcal): este ritmo no es alcanzable completo.");
        }
        energy = Math.Abs(kcal - expenditure);

        var protein = ReferenceWeight(p, weight) * Lerp(spec.ProteinPerKg.Min, spec.ProteinPerKg.Max, 0.5);
        var fat = Math.Max(0.6 * weight, kcal * (goal == "masa" ? 0.25 : 0.27) / 9);
        var carbs = Math.Max(0, (kcal - protein * 4 - fat * 9) / 4);
        if (carbs < 100) notices.Add("Carbohidratos por debajo de 100 g: revisar con nutricionista.");
        if (goal == "masa" && carbs / weight < 3)
            notices.Add("Masa: carbohidratos debajo de 3 g/kg; puede limitar el rendimiento del entrenamiento.");
        var fiber = Math.Clamp(14 * kcal / 1000, 25, goal == "masa" ? 40 : 35);
        var water = 30 * weight + 12 * exercise.SessionMinutes;
        var meals = goal == "masa" ? 5 : 4;

        return new(goal, pace, R0(expenditure), R0(kcal), config.Sign < 0 ? "deficit" : "superavit", R0(energy),
            R2(energy / expenditure), config.Sign < 0 ? R0(energy) : 0, config.Sign > 0 ? R0(energy) : 0, floor,
            R0(protein), R2(protein / weight), R0(protein / meals), R0(fat), R0(carbs), R0(fiber), R0(water / 50) * 50,
            meals,
            goal == "masa"
                ? new(R0(kcal * 0.22), R0(kcal * 0.12), R0(kcal * 0.30), R0(kcal * 0.14), R0(kcal * 0.22), null)
                : new(R0(kcal * 0.25), null, R0(kcal * 0.35), null, R0(kcal * 0.25), R0(kcal * 0.15)),
            true, notices);
    }

    public static PaceExercise Exercise(PacePerson p, string pace, double? previousWeekMinutes = null,
        string trafficLight = "verde", double? weight = null)
    {
        var spec = Of(p, pace);
        var flags = p.Flags ?? new();
        var goal = GoalOf(p);
        var level = Math.Clamp((p.Level ?? 1) / 3.0, 0, 1);
        var sessionTarget = Lerp(spec.SessionMinutes.Min, spec.SessionMinutes.Max, level);

        int[] pattern = spec.StrengthDays switch
        {
            2 => [0, 3], 3 => [0, 2, 4], 4 => [0, 1, 3, 4], _ => [0, 1, 2, 3, 4],
        };
        string[] split = spec.StrengthDays switch
        {
            3 => ["cuerpo completo A", "cuerpo completo B", "cuerpo completo C"],
            4 => ["tren superior", "tren inferior", "tren superior", "tren inferior"],
            _ => ["empuje", "tracción", "pierna", "tren superior", "tren inferior"],
        };
        var days = new (string Type, double Minutes, bool Strength)[7];
        var next = 0;
        for (var d = 0; d < 7; d++)
        {
            var strength = Array.IndexOf(pattern, d) >= 0;
            var minutes = sessionTarget;
            string type;
            if (goal == "masa")
            {
                type = strength ? "fuerza · " + split[next++] : d == 6 ? "descanso activo (movilidad)" : "cardio ligero + movilidad";
                if (!strength) minutes = Math.Clamp(sessionTarget * 0.5, 15, 25);
            }
            else
            {
                type = strength ? "fuerza + cardio" : d == 6 ? "movilidad + caminata" : "cardio + movilidad";
                if (!strength && spec.Intervals && flags.FitnessTestPassed && d == 5) type = "intervalos";
                if (d == 6) minutes = Math.Max(15, sessionTarget * 0.8);
            }
            days[d] = (type, minutes, strength);
        }
        var weekTarget = 0.0;
        foreach (var day in days) weekTarget += day.Minutes;

        // El total semanal sube como máximo un 10 % sobre la semana anterior.
        var total = weekTarget;
        var ramping = false;
        if (previousWeekMinutes is { } previous && previous != 0 && total > previous * (1 + ExerciseProgression))
        {
            total = previous * (1 + ExerciseProgression);
            ramping = true;
        }
        var factor = total / weekTarget;
        var week = days.Select((day, i) =>
            new PaceDay(i + 1, day.Type, R0(Math.Max(15, day.Minutes * factor)), day.Strength, 4)).ToArray();
        var session = sessionTarget * factor;

        var dose = goal switch
        {
            "masa" => new PaceStrength(pace == Gentle ? 3 : 4, "8–12", 90,
                "sube carga cuando completes todas las series en el tope de repeticiones"),
            "definir" => new PaceStrength(3, "8–12", 60, "mantén la carga; el objetivo es no perder fuerza"),
            _ => new PaceStrength(2, "12–15", 60, "sube repeticiones antes que carga"),
        };
        var today = trafficLight switch
        {
            "amarillo" => new PaceToday(Math.Max(15, R0(Math.Min(session, 20))), true, 4),
            "rojo" => new PaceToday(0, true, 0),
            _ => null,
        };
        var met = Lerp(3.5, 6, (spec.Rpe.Min + spec.Rpe.Max) / 2 / 10);
        var kcal = met * 3.5 * (weight is { } w && w != 0 ? w : p.Weight) / 200 * (total / 7);

        return new(goal, pace, R0(session), R0(sessionTarget), R0(total), R0(weekTarget), ramping, 4,
            spec.StrengthDays, dose, spec.Rpe, spec.Intervals && flags.FitnessTestPassed, week, today, R0(kcal));
    }

    private sealed record Simulation(int Days, int Weeks, int DietBreaks, double GoalWeight, double KgLeft);

    private static Simulation Simulate(PacePerson p, string pace, double? realKgPerWeek)
    {
        var config = Config(p);
        var weight = p.Weight;
        int weeks = 0, intense = 0, breaks = 0, guard = 0;
        while (KgLeft(p, weight) > 0.05 && guard++ < 520)
        {
            var left = KgLeft(p, weight);
            var current = left <= config.LandingKg ? Gentle : pace;
            if (current == Intense && left < config.MinKgForIntense) current = Moderate;

            if (config.Sign < 0 && current == Intense && intense >= MaxIntenseWeeks)
            {
                weeks += DietBreakWeeks; breaks++; intense = 0;
                continue;
            }
            var change = Nutrition(p, current, new(Weight: weight)).EnergyKcal * 7 / KcalPerKg * RealEfficiency;
            if (realKgPerWeek is { } real && real != 0 && weeks < 4) change = real;
            if (change <= 0.01) break;

            weight += config.Sign * Math.Min(change, left);
            weeks++;
            intense = current == Intense ? intense + 1 : 0;
        }
        return new((int)Math.Ceiling(weeks * 7 * (1 + DaysMargin)), weeks, breaks, GoalWeight(p), R1(KgLeft(p, p.Weight)));
    }

    public static PaceProjection Projection(PacePerson p, string pace, DateOnly today, double? realKgPerWeek = null)
    {
        var gentle = Simulate(p, Gentle, realKgPerWeek);
        var result = pace == Gentle ? gentle : Simulate(p, pace, realKgPerWeek);
        var days = Math.Max(result.Days, (int)Math.Ceiling(gentle.Days * MinDaysShare));
        return new(GoalOf(p), pace, days, gentle.Days, gentle.Days - days,
            gentle.Days != 0 ? R2(1 - (double)days / gentle.Days) : 0, result.Weeks, result.DietBreaks,
            result.GoalWeight, result.KgLeft, (int)Math.Ceiling(days / 365.0), Iso(today.AddDays(days)),
            days != result.Days);
    }

    private static PaceSummary Summary(PacePerson p, string pace, PaceState state, string? previous = null)
    {
        var nutrition = Nutrition(p, pace);
        var exercise = Exercise(p, pace, state.PreviousWeekMinutes);
        var projection = Projection(p, pace, state.Today);
        return new(GoalOf(p), pace, nutrition.TargetKcal, nutrition.EnergyType, nutrition.EnergyKcal, nutrition.ProteinG,
            exercise.TargetSessionMinutes, exercise.SessionMinutes, exercise.StrengthDays, projection.Days,
            projection.EstimatedDate, previous);
    }

    /// <summary>Solo se sube un nivel y queda pendiente de un profesional; bajar es inmediato.</summary>
    public static PaceRequestResult RequestChange(PacePerson p, PaceState state, string next)
    {
        var current = state.Pace;
        var difference = Of(p, next).Order - Of(p, current).Order;
        var eligibility = Eligibility(p);

        if (difference == 0) return new(false, "sin_cambio", null, ["Ya está en ese ritmo."], null, null);
        if (difference < 0)
            return new(true, "aplicado", "bajar", ["Bajar de ritmo se aplica de inmediato."],
                Summary(p, current, state), Summary(p, next, state, current));
        if (eligibility.Blocked) return new(false, "rechazado", null, eligibility.Reasons, null, null);

        var reasons = new List<string>();
        if (difference > 1) reasons.Add("Solo se puede subir un ritmo a la vez (primero a moderado).");
        if (Of(p, next).Order > Of(p, eligibility.MaxPace!).Order) reasons.AddRange(eligibility.Reasons);
        var weeks = next == Moderate ? WeeksGentleToModerate : WeeksModerateToIntense;
        if (state.WeeksInPace < weeks)
            reasons.Add($"Necesita al menos {weeks} semanas en {Of(p, current).Name.ToLowerInvariant()} (lleva {state.WeeksInPace}).");
        if ((state.Adherence4Weeks ?? 0) < MinAdherenceToRise) reasons.Add("Adherencia de las últimas 4 semanas debajo de 80 %.");
        if (!string.IsNullOrEmpty(state.TrafficLight) && state.TrafficLight != "verde") reasons.Add("El semáforo debe estar en verde.");
        if (next == Intense && !state.ProgressInRange) reasons.Add("El avance en moderado debe estar dentro del rango.");

        if (reasons.Count > 0) return new(false, "rechazado", null, reasons, null, null);
        return new(true, "pendiente_validacion", "subir",
            ["Cumple los requisitos. Queda como sugerencia hasta que un profesional lo apruebe."],
            Summary(p, current, state), Summary(p, next, state, current));
    }

    /// <summary>Reajuste de los lunes. Nunca sube el ritmo.</summary>
    public static PaceReview Review(PacePerson p, string pace, DateOnly today, PaceHistory history)
    {
        var goal = GoalOf(p);
        var config = Config(p);
        var reasons = new List<string>();
        var weights = history.Weights;
        var n = weights.Count;
        var lower = false;
        var fast = goal switch { "definir" => 0.008, "masa" => 0.005, _ => 0.01 };

        void Lower(string reason) { lower = true; reasons.Add(reason); }

        if (n >= 3)
        {
            var last = config.Sign * (weights[n - 1] - weights[n - 2]) / weights[n - 2];
            var earlier = config.Sign * (weights[n - 2] - weights[n - 3]) / weights[n - 3];
            if (last > fast && earlier > fast)
                Lower($"{(config.Sign < 0 ? "Pérdida" : "Ganancia")} mayor a " +
                    (fast * 100).ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') +
                    " % por semana dos semanas seguidas" + (goal == "masa" ? " (se está ganando grasa)." : "."));
        }
        if (goal == "masa" && history.Waists is { Count: >= 2 } waists && waists[^1] - waists[0] > MaxWaistGainCm)
            Lower("La cintura subió más de 2 cm: el superávit está sumando grasa.");
        if (goal != "perder" && history.LostStrength)
            Lower("Pérdida de fuerza: " + (goal == "masa" ? "revisar recuperación y sueño." : "se está perdiendo músculo."));
        if (goal == "perder" && history.LostStrength) Lower("Pérdida de fuerza en los ejercicios.");
        if ((history.Adherence4Weeks ?? 1) < MinAdherenceToKeep) Lower("Adherencia debajo de 60 %.");
        if (history.HungerOrFatigueDays >= 4) Lower("Hambre o fatiga 4 o más días de la semana.");
        if (history.BadSleepDays >= 4) Lower("Mal sueño 4 o más días de la semana.");
        if (history.RedDays >= 2) Lower("2 o más días en rojo: revisión profesional.");

        var left = KgLeft(p, p.Weight);
        var next = pace;
        if (lower && Of(p, pace).Order > 0) next = Order[Of(p, pace).Order - 1];

        // AWA-254 (1): la elegibilidad también frena un ritmo que ya está activo.
        var eligibility = Eligibility(p, left);
        if (eligibility.Blocked) { next = Gentle; lower = true; reasons.AddRange(eligibility.Reasons); }
        else if (Of(p, next).Order > Of(p, eligibility.MaxPace!).Order)
        {
            next = eligibility.MaxPace!;
            lower = true;
            reasons.AddRange(eligibility.Reasons);
        }
        if (left <= config.LandingKg && next != Gentle)
        {
            next = Gentle;
            reasons.Add($"Entra en aterrizaje (últimos {Number(config.LandingKg)} kg).");
        }
        if (next == Intense && left < config.MinKgForIntense)
        {
            next = Moderate;
            reasons.Add($"Faltan menos de {Number(config.MinKgForIntense)} kg: pasa a moderado.");
        }

        var dietBreak = config.Sign < 0 && pace == Intense && history.ConsecutiveIntenseWeeks >= MaxIntenseWeeks;
        if (dietBreak) reasons.Add("16 semanas en intenso: inicia diet break de 2 semanas.");

        // Velocidad real: promedio móvil de hasta 4 semanas en la dirección del objetivo.
        double? real = null;
        if (n >= 2)
        {
            var k = Math.Min(4, n - 1);
            real = config.Sign * (weights[n - 1] - weights[n - 1 - k]) / k;
            if (real <= 0)
            {
                real = null;
                reasons.Add(goal == "masa"
                    ? "Sin ganancia de peso: Vita revisa adherencia y luego sube 100–150 kcal."
                    : "Sin pérdida en las últimas semanas: Vita revisa adherencia antes de tocar calorías.");
            }
        }
        var projection = Projection(p, next, today, real);
        return new(goal, pace, next, next != pace ? "bajar" : "mantener", dietBreak, eligibility.Blocked,
            real is { } value ? R2(value) : null, projection.Days, projection.EstimatedDate, reasons, lower);
    }

    /// <summary>AWA-254 (2): una aprobación solo vale si el plan y la salud siguen como al pedirla.</summary>
    public static bool RequestStillApplies(PacePerson p, string currentPace, string requestedFrom, string requestedTo)
    {
        var eligibility = Eligibility(p);
        return currentPace == requestedFrom && !eligibility.Blocked &&
            Of(p, requestedTo).Order <= Of(p, eligibility.MaxPace!).Order;
    }

    /// <summary>Subir rige desde el lunes siguiente; bajar, desde el día siguiente.</summary>
    public static DateOnly EffectiveDate(DateOnly today, bool rising)
    {
        if (!rising) return today.AddDays(1);
        var days = (8 - (int)today.DayOfWeek) % 7;
        return today.AddDays(days == 0 ? 7 : days);
    }

    /// <summary>AWA-254 (3): las semanas se guardan y se consultan por su lunes.</summary>
    public static DateOnly WeekKey(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
}
