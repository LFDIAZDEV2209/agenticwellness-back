using System.Text.Json;
using CoppAddresd.Domain.Entities.VitaProactive;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.Application.Features.VitaProactive;

/// <summary>Disparador vivo listo para el presupuesto y la selección.</summary>
public sealed record VitaProactiveProposal(
    string Trigger,
    string ReasonCode,
    IReadOnlyDictionary<string, object> Variables,
    IReadOnlyList<string> DataFields,
    double Freshness,
    Guid? QueuedEventId = null);

/// <summary>
/// Reglas T1–T5 sobre señales reales (sin LLM) y selección de un solo
/// mensaje por bloque. Ventanas en hora local del paciente.
/// </summary>
public static class VitaProactiveTriggers
{
    /// <summary>Ventanas locales de los disparadores por tiempo (T1–T3).</summary>
    public static readonly IReadOnlyDictionary<string, (TimeOnly Start, TimeOnly End)> Windows =
        new Dictionary<string, (TimeOnly, TimeOnly)>(StringComparer.Ordinal)
        {
            [C.PlanIdle] = (new(16, 0), new(18, 0)),
            [C.StreakRisk] = (new(19, 0), new(20, 30)),
            [C.MeasureDue] = (new(10, 0), new(13, 0)),
        };

    /// <summary>Días mínimos sin registrar peso para <c>measure_due</c>.</summary>
    public const int MeasureDueDays = 7;

    /// <summary>Días mínimos de pausa para <c>welcome_back</c>.</summary>
    public const int WelcomeBackDays = 3;

    /// <summary>Disparadores que conviene evaluar ahora: los de ventana abierta, los encolados y el regreso (sondeo).</summary>
    public static IReadOnlySet<string> InPlay(TimeOnly localTime, IEnumerable<string> queued)
    {
        var set = new HashSet<string>(queued, StringComparer.Ordinal) { C.WelcomeBack };
        foreach (var (trigger, (start, end)) in Windows)
            if (localTime >= start && localTime < end) set.Add(trigger);
        return set;
    }

    /// <summary>
    /// Construye la propuesta si el disparador está vivo según las señales;
    /// null si no aplica. Con señales no disponibles, los disparadores en juego
    /// se proponen igual para que el presupuesto registre <c>missing_data</c>.
    /// </summary>
    public static VitaProactiveProposal? Propose(
        string trigger, VitaProactiveSignals s, VitaProactiveCandidate candidate, Guid? queuedEventId = null)
    {
        if (!s.IsOk)
        {
            // Sin datos aplicables (p. ej. sin plan) no hay nada que decir ni que registrar; un
            // fallo de lectura sí se registra como missing_data, salvo el sondeo de regreso.
            if (s.Status == "empty" || (trigger == C.WelcomeBack && queuedEventId is null)) return null;
            return new(trigger, "data_unavailable", new Dictionary<string, object>(), [], 0, queuedEventId);
        }

        return trigger switch
        {
            C.PlanIdle when s.PlanActiveToday && s.StepsToday == 0 =>
                new(trigger, "no_steps_today", Vars(("first_name", FirstName(candidate.FirstName))),
                    ["plan.status", "protocol.today.steps"], 1, queuedEventId),
            C.StreakRisk when s.StreakDays > 0 && s.StepsToday == 0 && !s.DayClosed =>
                new(trigger, "streak_open_today", Vars(("streak_days", Math.Min(s.StreakDays, 999))),
                    ["protocol.streak", "protocol.today.steps"], 1, queuedEventId),
            C.MeasureDue when s.DaysSinceLastWeight is >= MeasureDueDays and var days =>
                new(trigger, "weight_not_logged", Vars(("days_since", Math.Min(days, 365))),
                    ["vitals.weight.observedAt"], Freshness(days), queuedEventId),
            C.CheckinWrap when queuedEventId is not null =>
                new(trigger, "checkin_closed", NextStep(s.NextStepKind), ["next_step.kind"], 1, queuedEventId),
            C.WelcomeBack when s.StepsToday > 0 && s.DaysSinceLastActivity is >= WelcomeBackDays and var gap =>
                new(trigger, "returned_after_pause", Vars(("days_since", Math.Min(gap, 365))),
                    ["protocol.history.lastActiveDate", "protocol.today.steps"], 1, queuedEventId),
            _ => null,
        };
    }

    /// <summary>Prioridad base: checkin_wrap &gt; welcome_back &gt; streak_risk &gt; plan_idle &gt; measure_due.</summary>
    public static double BasePriority(string trigger) => trigger switch
    {
        C.CheckinWrap => 5,
        C.WelcomeBack => 4,
        C.StreakRisk => 3,
        C.PlanIdle => 2,
        C.MeasureDue => 1,
        _ => 0,
    };

    /// <summary>
    /// Tasa de rechazo del tema para el usuario (descartes + silenciados /
    /// enviados en el historial dado), acotada a [0, 0.9] para no anular la puntuación.
    /// </summary>
    public static double MuteRate(string topic, IReadOnlyList<VitaProactiveEvent> history)
    {
        var sent = history.Where(e => e.Topic == topic).ToArray();
        if (sent.Length == 0) return 0;
        var rejected = sent.Count(e => e.Feedback is C.Feedback.Dismissed or C.Feedback.MuteTopic);
        return Math.Clamp((double)rejected / sent.Length, 0, 0.9);
    }

    /// <summary>Puntuación: prioridad_base × frescura × (1 − tasa_mute_tema_usuario).</summary>
    public static double Score(VitaProactiveProposal p, IReadOnlyList<VitaProactiveEvent> history) =>
        BasePriority(p.Trigger) * p.Freshness * (1 - MuteRate(p.Trigger, history));

    /// <summary>
    /// Un mensaje por bloque: gana la mayor puntuación; empate → mayor
    /// prioridad base → orden del catálogo. Devuelve (ganador, perdedores).
    /// </summary>
    public static (VitaProactiveProposal? Winner, IReadOnlyList<VitaProactiveProposal> Losers) Select(
        IReadOnlyList<VitaProactiveProposal> allowed, IReadOnlyList<VitaProactiveEvent> history)
    {
        if (allowed.Count == 0) return (null, []);
        var ordered = allowed
            .OrderByDescending(p => Score(p, history))
            .ThenByDescending(p => BasePriority(p.Trigger))
            .ThenBy(p => p.Trigger, StringComparer.Ordinal)
            .ToArray();
        return (ordered[0], ordered[1..]);
    }

    /// <summary><c>data_refs</c>: nombres de campo y <c>as_of</c>, nunca valores.</summary>
    public static string DataRefs(VitaProactiveProposal p, DateTime asOf) =>
        JsonSerializer.Serialize(new { fields = p.DataFields, as_of = asOf.ToString("O") });

    private static double Freshness(int days) => days > 60 ? 0.5 : 1;

    private static string FirstName(string name)
    {
        var first = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return first.Length > 40 ? first[..40] : first;
    }

    private static IReadOnlyDictionary<string, object> NextStep(string? kind) =>
        kind is null or "complete_checkin" ? Vars() : Vars(("next_step_kind", kind));

    private static IReadOnlyDictionary<string, object> Vars(params (string Key, object Value)[] items)
    {
        var map = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, value) in items)
            if (value is not string text || text.Length > 0) map[key] = value;
        return map;
    }
}
