using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Domain.Entities.VitaProactive;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;
using R = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog.Reasons;

namespace CoppAddresd.UnitTests.VitaProactive;

/// <summary>Una prueba por cada razón de supresión del presupuesto, en el orden del design.</summary>
public sealed class VitaProactiveBudgetTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 21, 30, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 12, 10);
    private static readonly TimeOnly Afternoon = new(16, 30);

    internal static VitaProactiveSettings Settings() => new() { Enabled = true };

    internal static VitaProactivePreference OptedIn() => new()
    {
        UserId = Guid.NewGuid(),
        Enabled = true,
        Channels = new VitaProactiveChannels { Push = true, Chat = true },
        MaxPerDay = 2,
        QuietStart = new TimeOnly(21, 30),
        QuietEnd = new TimeOnly(8, 0),
        ConsentVersion = "vita-proactive-v1",
        ConsentedAt = Now.AddDays(-10),
    };

    internal static VitaProactiveEvent Sent(string topic, DateTime at, DateOnly? day = null, bool opened = false,
        string? feedback = null) => new()
    {
        Id = Guid.NewGuid(),
        Topic = topic,
        Trigger = topic,
        LocalDate = day ?? DateOnly.FromDateTime(at),
        Decision = C.Decisions.Sent,
        CreatedAt = at,
        OpenedAt = opened ? at.AddMinutes(5) : null,
        Feedback = feedback,
    };

    private static VitaProactiveBudgetDecision Evaluate(
        string trigger = C.PlanIdle,
        VitaProactiveSettings? settings = null,
        VitaProactivePreference? preference = null,
        bool noPreference = false,
        TimeOnly? localTime = null,
        IReadOnlyList<VitaProactiveEvent>? sent = null,
        int global = 0,
        bool dataOk = true) =>
        VitaProactiveBudget.Evaluate(new(settings ?? Settings(), noPreference ? null : preference ?? OptedIn(), trigger,
            Now, localTime ?? Afternoon, Today, sent ?? [], global, dataOk));

    [Fact]
    public void Pasa_con_opt_in_y_presupuesto_libre_por_push()
    {
        var decision = Evaluate();
        Assert.True(decision.Allowed);
        Assert.Equal(C.ChannelPush, decision.Channel);
    }

    [Fact]
    public void Kill_switch_global_suprime_todo()
    {
        var settings = Settings();
        settings.Enabled = false;
        Assert.Equal(R.KillSwitch, Evaluate(settings: settings).Reason);
    }

    [Fact]
    public void Flag_por_disparador_apagado_suprime_solo_ese_disparador()
    {
        var settings = Settings();
        settings.Triggers[C.PlanIdle] = false;
        Assert.Equal(R.TriggerDisabled, Evaluate(settings: settings).Reason);
        Assert.True(Evaluate(C.MeasureDue, settings: settings).Allowed);
    }

    [Fact]
    public void Canal_chat_apagado_por_flag_suprime()
    {
        var settings = Settings();
        settings.Channels[C.ChannelChat] = false;
        Assert.Equal(R.ChannelDisabled, Evaluate(settings: settings).Reason);
    }

    [Fact]
    public void Canal_push_apagado_por_flag_degrada_a_chat()
    {
        var settings = Settings();
        settings.Channels[C.ChannelPush] = false;
        var decision = Evaluate(settings: settings);
        Assert.True(decision.Allowed);
        Assert.Equal(C.ChannelChat, decision.Channel);
    }

    [Fact]
    public void Sin_preferencias_es_sin_consentimiento()
    {
        Assert.Equal(R.NoConsent, Evaluate(noPreference: true).Reason);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void Opt_in_incompleto_es_sin_consentimiento(bool enabled, bool consented, bool chat)
    {
        var p = OptedIn();
        p.Enabled = enabled;
        p.ConsentedAt = consented ? p.ConsentedAt : null;
        p.Channels.Chat = chat;
        Assert.Equal(R.NoConsent, Evaluate(preference: p).Reason);
    }

    [Fact]
    public void Sin_opt_in_push_envia_solo_por_chat()
    {
        var p = OptedIn();
        p.Channels.Push = false;
        var decision = Evaluate(preference: p);
        Assert.True(decision.Allowed);
        Assert.Equal(C.ChannelChat, decision.Channel);
    }

    [Fact]
    public void Racha_en_riesgo_no_va_por_push_hasta_retirar_el_recordatorio_local()
    {
        var decision = Evaluate(C.StreakRisk, localTime: new TimeOnly(19, 30));
        Assert.True(decision.Allowed);
        Assert.Equal(C.ChannelChat, decision.Channel);
    }

    [Fact]
    public void Modo_tranquilo_vigente_suprime()
    {
        var p = OptedIn();
        p.QuietModeUntil = Now.AddDays(3);
        Assert.Equal(R.QuietMode, Evaluate(preference: p).Reason);
        p.QuietModeUntil = Now.AddMinutes(-1);
        Assert.True(Evaluate(preference: p).Allowed);
    }

    [Fact]
    public void Tema_silenciado_suprime()
    {
        var p = OptedIn();
        p.MutedTopics = [C.PlanIdle];
        Assert.Equal(R.TopicMuted, Evaluate(preference: p).Reason);
    }

    [Theory]
    [InlineData(23, 0)]
    [InlineData(21, 30)]
    [InlineData(7, 59)]
    public void Silencio_nocturno_local_suprime(int hour, int minute)
    {
        Assert.Equal(R.QuietHours, Evaluate(C.CheckinWrap, localTime: new TimeOnly(hour, minute)).Reason);
    }

    [Fact]
    public void Fuera_del_silencio_nocturno_pasa()
    {
        Assert.True(Evaluate(C.CheckinWrap, localTime: new TimeOnly(8, 0)).Allowed);
        Assert.True(Evaluate(C.CheckinWrap, localTime: new TimeOnly(21, 29)).Allowed);
    }

    [Fact]
    public void Tope_diario_propio_de_dos_suprime()
    {
        var sent = new[]
        {
            Sent(C.MeasureDue, Now.AddHours(-9), Today, opened: true),
            Sent(C.CheckinWrap, Now.AddHours(-6), Today, opened: true),
        };
        Assert.Equal(R.DailyCap, Evaluate(sent: sent).Reason);
    }

    [Fact]
    public void Tope_diario_elegido_por_el_paciente_manda_si_es_menor()
    {
        var p = OptedIn();
        p.MaxPerDay = 1;
        var sent = new[] { Sent(C.MeasureDue, Now.AddHours(-9), Today, opened: true) };
        Assert.Equal(R.DailyCap, Evaluate(preference: p, sent: sent).Reason);
        p.MaxPerDay = 0;
        Assert.Equal(R.DailyCap, Evaluate(preference: p).Reason);
    }

    [Fact]
    public void Tope_global_de_notificaciones_suprime()
    {
        Assert.Equal(R.GlobalCap, Evaluate(global: 6).Reason);
        Assert.True(Evaluate(global: 5).Allowed);
    }

    [Fact]
    public void Dedup_por_tema_en_48_horas()
    {
        var sent = new[] { Sent(C.PlanIdle, Now.AddHours(-30), Today.AddDays(-1), opened: true) };
        Assert.Equal(R.Dedup, Evaluate(sent: sent).Reason);
        var older = new[] { Sent(C.PlanIdle, Now.AddHours(-49), Today.AddDays(-2), opened: true) };
        Assert.True(Evaluate(sent: older).Allowed);
    }

    [Fact]
    public void Dedup_largo_de_7_dias_para_medida_y_regreso()
    {
        var sent = new[] { Sent(C.MeasureDue, Now.AddDays(-5), Today.AddDays(-5), opened: true) };
        Assert.Equal(R.Dedup, Evaluate(C.MeasureDue, sent: sent).Reason);
        var welcome = new[] { Sent(C.WelcomeBack, Now.AddDays(-6), Today.AddDays(-6), opened: true) };
        Assert.Equal(R.Dedup, Evaluate(C.WelcomeBack, sent: welcome).Reason);
    }

    [Fact]
    public void No_insistir_si_el_ultimo_mensaje_no_tuvo_respuesta_en_4_horas()
    {
        var sent = new[] { Sent(C.MeasureDue, Now.AddHours(-2), Today) };
        Assert.Equal(R.NoInsist, Evaluate(sent: sent).Reason);
        var answered = new[] { Sent(C.MeasureDue, Now.AddHours(-2), Today, opened: true) };
        Assert.True(Evaluate(sent: answered).Allowed);
    }

    [Fact]
    public void Dos_ignorados_seguidos_del_tema_enfrian_7_dias()
    {
        var sent = new[]
        {
            Sent(C.PlanIdle, Now.AddDays(-3), Today.AddDays(-3)),
            Sent(C.PlanIdle, Now.AddDays(-5), Today.AddDays(-5), feedback: C.Feedback.Dismissed),
        };
        Assert.Equal(R.Cooldown, Evaluate(sent: sent).Reason);
        var oneOpened = new[] { sent[0], Sent(C.PlanIdle, Now.AddDays(-5), Today.AddDays(-5), opened: true) };
        Assert.True(Evaluate(sent: oneOpened).Allowed);
        var expired = new[]
        {
            Sent(C.PlanIdle, Now.AddDays(-8), Today.AddDays(-8)),
            Sent(C.PlanIdle, Now.AddDays(-10), Today.AddDays(-10)),
        };
        Assert.True(Evaluate(sent: expired).Allowed);
    }

    [Fact]
    public void Dato_no_disponible_calla_con_missing_data()
    {
        Assert.Equal(R.MissingData, Evaluate(dataOk: false).Reason);
    }

    [Fact]
    public void El_orden_registra_la_primera_razon_que_falla()
    {
        var p = OptedIn();
        p.MutedTopics = [C.PlanIdle];
        // Silenciado y noche a la vez: gana el silenciado (va antes en el orden).
        Assert.Equal(R.TopicMuted, Evaluate(preference: p, localTime: new TimeOnly(23, 0)).Reason);
        // Noche y tope global: gana la noche.
        Assert.Equal(R.QuietHours, Evaluate(localTime: new TimeOnly(23, 0), global: 9).Reason);
    }

    [Theory]
    [InlineData("21:30", "08:00", "23:00", true)]
    [InlineData("21:30", "08:00", "12:00", false)]
    [InlineData("13:00", "15:00", "14:00", true)]
    [InlineData("13:00", "15:00", "15:00", false)]
    [InlineData("09:00", "09:00", "09:00", false)]
    public void Silencio_admite_rango_que_cruza_medianoche(string start, string end, string now, bool quiet)
    {
        Assert.Equal(quiet, VitaProactiveBudget.IsQuiet(TimeOnly.Parse(now), TimeOnly.Parse(start), TimeOnly.Parse(end)));
    }
}
