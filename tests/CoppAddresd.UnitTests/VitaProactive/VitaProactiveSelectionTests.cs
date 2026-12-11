using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Domain.Entities.VitaProactive;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.UnitTests.VitaProactive;

/// <summary>Reglas T1–T5 y selección de un solo mensaje por bloque.</summary>
public sealed class VitaProactiveSelectionTests
{
    private static readonly VitaProactiveCandidate Ana = new(Guid.NewGuid(), Guid.NewGuid(), "America/Bogota", "Ana María", "es");
    private static readonly DateTime AsOf = new(2026, 12, 10, 21, 0, 0, DateTimeKind.Utc);

    private static VitaProactiveSignals Ok(int steps = 0, int streak = 0, bool closed = false, int? sinceActivity = null,
        int? sinceWeight = null, string? next = null) =>
        new("ok", true, steps, closed, streak, sinceActivity, sinceWeight, next, AsOf);

    private static VitaProactiveProposal P(string trigger) =>
        new(trigger, "x", new Dictionary<string, object>(), [], 1);

    [Fact]
    public void Un_mensaje_por_bloque_gana_la_mayor_prioridad_base()
    {
        var (winner, losers) = VitaProactiveTriggers.Select([P(C.MeasureDue), P(C.PlanIdle)], []);
        Assert.Equal(C.PlanIdle, winner!.Trigger);
        Assert.Equal(C.MeasureDue, Assert.Single(losers).Trigger);
    }

    [Fact]
    public void Orden_de_prioridad_base_del_design()
    {
        var (winner, losers) = VitaProactiveTriggers.Select(
            [P(C.MeasureDue), P(C.PlanIdle), P(C.StreakRisk), P(C.WelcomeBack), P(C.CheckinWrap)], []);
        Assert.Equal(C.CheckinWrap, winner!.Trigger);
        Assert.Equal(4, losers.Count);
        Assert.True(VitaProactiveTriggers.BasePriority(C.CheckinWrap) > VitaProactiveTriggers.BasePriority(C.WelcomeBack));
        Assert.True(VitaProactiveTriggers.BasePriority(C.WelcomeBack) > VitaProactiveTriggers.BasePriority(C.StreakRisk));
        Assert.True(VitaProactiveTriggers.BasePriority(C.StreakRisk) > VitaProactiveTriggers.BasePriority(C.PlanIdle));
        Assert.True(VitaProactiveTriggers.BasePriority(C.PlanIdle) > VitaProactiveTriggers.BasePriority(C.MeasureDue));
    }

    [Fact]
    public void La_tasa_de_rechazo_del_usuario_baja_la_puntuacion_del_tema()
    {
        var history = Enumerable.Range(0, 4).Select(i => new VitaProactiveEvent
        {
            Topic = C.PlanIdle, Trigger = C.PlanIdle, Decision = C.Decisions.Sent,
            Feedback = C.Feedback.Dismissed, CreatedAt = AsOf.AddDays(-i - 3),
        }).ToArray();
        var (winner, _) = VitaProactiveTriggers.Select([P(C.PlanIdle), P(C.MeasureDue)], history);
        Assert.Equal(C.MeasureDue, winner!.Trigger);
    }

    [Fact]
    public void Sin_propuestas_no_hay_ganador()
    {
        var (winner, losers) = VitaProactiveTriggers.Select([], []);
        Assert.Null(winner);
        Assert.Empty(losers);
    }

    [Fact]
    public void Plan_sin_actividad_vive_solo_sin_pasos_y_usa_nombre_de_pila()
    {
        var proposal = VitaProactiveTriggers.Propose(C.PlanIdle, Ok(steps: 0), Ana);
        Assert.Equal("Ana", proposal!.Variables["first_name"]);
        Assert.Null(VitaProactiveTriggers.Propose(C.PlanIdle, Ok(steps: 1), Ana));
    }

    [Fact]
    public void Racha_en_riesgo_requiere_racha_dia_abierto_y_cero_pasos()
    {
        Assert.Equal(6, VitaProactiveTriggers.Propose(C.StreakRisk, Ok(streak: 6), Ana)!.Variables["streak_days"]);
        Assert.Null(VitaProactiveTriggers.Propose(C.StreakRisk, Ok(streak: 0), Ana));
        Assert.Null(VitaProactiveTriggers.Propose(C.StreakRisk, Ok(streak: 6, closed: true), Ana));
        Assert.Null(VitaProactiveTriggers.Propose(C.StreakRisk, Ok(streak: 6, steps: 2), Ana));
    }

    [Fact]
    public void Medida_pendiente_desde_7_dias_y_sin_valor_clinico()
    {
        var proposal = VitaProactiveTriggers.Propose(C.MeasureDue, Ok(sinceWeight: 9), Ana)!;
        Assert.Equal(9, proposal.Variables["days_since"]);
        Assert.Equal(["vitals.weight.observedAt"], proposal.DataFields);
        Assert.DoesNotContain("value", VitaProactiveTriggers.DataRefs(proposal, AsOf));
        Assert.Null(VitaProactiveTriggers.Propose(C.MeasureDue, Ok(sinceWeight: 6), Ana));
        Assert.Null(VitaProactiveTriggers.Propose(C.MeasureDue, Ok(sinceWeight: null), Ana));
    }

    [Fact]
    public void Cierre_de_check_in_solo_por_evento_y_con_siguiente_paso_autorizado()
    {
        Assert.Null(VitaProactiveTriggers.Propose(C.CheckinWrap, Ok(next: "log_meal"), Ana));
        var queued = VitaProactiveTriggers.Propose(C.CheckinWrap, Ok(next: "log_meal"), Ana, Guid.NewGuid())!;
        Assert.Equal("log_meal", queued.Variables["next_step_kind"]);
        var thanksOnly = VitaProactiveTriggers.Propose(C.CheckinWrap, Ok(next: null), Ana, Guid.NewGuid())!;
        Assert.Empty(thanksOnly.Variables);
    }

    [Fact]
    public void Regreso_tras_pausa_de_3_dias_con_un_paso_hoy()
    {
        Assert.Equal(4, VitaProactiveTriggers.Propose(C.WelcomeBack, Ok(steps: 1, sinceActivity: 4), Ana)!.Variables["days_since"]);
        Assert.Null(VitaProactiveTriggers.Propose(C.WelcomeBack, Ok(steps: 1, sinceActivity: 2), Ana));
        Assert.Null(VitaProactiveTriggers.Propose(C.WelcomeBack, Ok(steps: 0, sinceActivity: 5), Ana));
    }

    [Fact]
    public void Dato_no_disponible_propone_para_registrar_missing_data_y_vacio_calla()
    {
        var unavailable = VitaProactiveSignals.Unavailable(AsOf);
        Assert.NotNull(VitaProactiveTriggers.Propose(C.PlanIdle, unavailable, Ana));
        Assert.Null(VitaProactiveTriggers.Propose(C.WelcomeBack, unavailable, Ana));
        Assert.Null(VitaProactiveTriggers.Propose(C.PlanIdle, unavailable with { Status = "empty" }, Ana));
    }

    [Theory]
    [InlineData(16, 30, C.PlanIdle, true)]
    [InlineData(18, 0, C.PlanIdle, false)]
    [InlineData(19, 45, C.StreakRisk, true)]
    [InlineData(20, 30, C.StreakRisk, false)]
    [InlineData(11, 0, C.MeasureDue, true)]
    [InlineData(9, 59, C.MeasureDue, false)]
    public void Ventanas_locales_de_los_disparadores_por_tiempo(int hour, int minute, string trigger, bool inPlay)
    {
        Assert.Equal(inPlay, VitaProactiveTriggers.InPlay(new TimeOnly(hour, minute), []).Contains(trigger));
    }
}
