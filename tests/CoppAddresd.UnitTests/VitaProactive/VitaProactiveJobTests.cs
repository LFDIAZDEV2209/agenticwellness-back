using CoppAddresd.Application.DTOs.Ai;
using CoppAddresd.Application.Features.Notifications;
using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities.ProgramProgress;
using CoppAddresd.Domain.Entities.VitaProactive;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.UnitTests.VitaProactive;

/// <summary>Orquestación del job con reloj fijo y dobles en memoria.</summary>
public sealed class VitaProactiveJobTests
{
    // 21:30 UTC = 16:30 en Bogotá (UTC-5): ventana de plan_idle.
    private static readonly DateTimeOffset AfternoonBogota = new(2026, 12, 10, 21, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 10);

    private readonly InMemoryVitaProactiveRepository _repo = new();
    private readonly IVitaProactiveSignalReader _signals = Substitute.For<IVitaProactiveSignalReader>();
    private readonly INotificationLogRepository _notifications = Substitute.For<INotificationLogRepository>();
    private readonly IAiServiceClient _ai = Substitute.For<IAiServiceClient>();
    private readonly ISender _sender = Substitute.For<ISender>();
    private readonly VitaProactiveSettings _settings = new() { Enabled = true };
    private readonly VitaProactiveCandidate _ana = new(Guid.NewGuid(), Guid.NewGuid(), "America/Bogota", "Ana", "es");

    public VitaProactiveJobTests()
    {
        _signals.ReadAsync(default!, default, default!, default).ReturnsForAnyArgs(
            new VitaProactiveSignals("ok", true, 0, false, 6, 1, 2, "log_meal", AfternoonBogota.UtcDateTime));
        _ai.DeliverProactiveAsync(default!, default).ReturnsForAnyArgs(call =>
            new ProactiveDeliveryResult("sent", "msg-1", "Hola Ana, tu día del plan sigue abierto.", null, "v1"));
    }

    private VitaProactiveJob Job(DateTimeOffset? now = null) => new(_repo, _signals, _notifications, _ai, _sender,
        new StaticMonitor<VitaProactiveSettings>(_settings), new FixedClock(now ?? AfternoonBogota),
        NullLogger<VitaProactiveJob>.Instance);

    private void OptIn(bool push = true) => _repo.Preferences[_ana.UserId] = new VitaProactivePreference
    {
        UserId = _ana.UserId, Enabled = true, MaxPerDay = 2,
        Channels = new VitaProactiveChannels { Push = push, Chat = true },
        QuietStart = new TimeOnly(21, 30), QuietEnd = new TimeOnly(8, 0),
        ConsentVersion = "vita-proactive-v1", ConsentedAt = AfternoonBogota.UtcDateTime.AddDays(-1),
    };

    [Fact]
    public async Task Sin_opt_in_no_llama_al_ai_service_ni_envia_push()
    {
        var result = await Job().EvaluateAsync(_ana, []);

        Assert.Equal(0, result.Sent);
        await _ai.DidNotReceiveWithAnyArgs().DeliverProactiveAsync(default!, default);
        await _sender.DidNotReceiveWithAnyArgs().Send(default(SendPushNotificationCommand)!, default);
        var suppressed = Assert.Single(_repo.Events.Values);
        Assert.Equal((C.Decisions.Suppressed, C.Reasons.NoConsent), (suppressed.Decision, suppressed.Reason));
    }

    [Fact]
    public async Task Con_opt_in_entrega_por_ai_service_y_push_con_SkipChat_y_el_mismo_texto()
    {
        OptIn();
        var result = await Job().EvaluateAsync(_ana, []);

        Assert.Equal(1, result.Sent);
        await _ai.Received(1).DeliverProactiveAsync(Arg.Is<ProactiveDeliveryRequest>(r =>
            r.Trigger == C.PlanIdle && r.Language == "es" && r.UserId == _ana.UserId
            && (string)r.Variables["first_name"] == "Ana"), Arg.Any<CancellationToken>());
        await _sender.Received(1).Send(Arg.Is<SendPushNotificationCommand>(c =>
            c.SkipChat && c.UserId == _ana.UserId && c.Body == "Hola Ana, tu día del plan sigue abierto."
            && c.EnglishBody == c.Body && c.Data!["type"] == "vita_proactive"), Arg.Any<CancellationToken>());
        // Cuenta contra el tope global: queda en app.notifications.
        await _notifications.Received(1).AddAsync(Arg.Is<AppNotification>(n =>
            n.Type == VitaProactiveJob.NotificationType && n.PatientId == _ana.PatientId), Arg.Any<CancellationToken>());
        var sent = Assert.Single(_repo.Events.Values);
        Assert.Equal((C.Decisions.Sent, C.ChannelPush, "msg-1"), (sent.Decision, sent.Channel, sent.MessageId));
        Assert.Equal(Today, sent.LocalDate);
        Assert.Contains("protocol.today.steps", sent.DataRefs);
    }

    [Fact]
    public async Task Sin_opt_in_push_solo_chat_y_sin_push()
    {
        OptIn(push: false);
        await Job().EvaluateAsync(_ana, []);
        await _sender.DidNotReceiveWithAnyArgs().Send(default(SendPushNotificationCommand)!, default);
        Assert.Equal(C.ChannelChat, Assert.Single(_repo.Events.Values).Channel);
    }

    [Fact]
    public async Task Un_mensaje_por_bloque_el_resto_queda_suprimido_por_budget()
    {
        OptIn();
        var queued = _repo.Queue(_ana, C.CheckinWrap, Today, AfternoonBogota.UtcDateTime);

        var result = await Job().EvaluateAsync(_ana, [queued]);

        Assert.Equal(1, result.Sent);
        await _ai.Received(1).DeliverProactiveAsync(Arg.Is<ProactiveDeliveryRequest>(r =>
            r.Trigger == C.CheckinWrap && r.EventId == queued.Id), Arg.Any<CancellationToken>());
        var planIdle = _repo.Events.Values.Single(e => e.Trigger == C.PlanIdle);
        Assert.Equal((C.Decisions.Suppressed, C.Reasons.Budget), (planIdle.Decision, planIdle.Reason));
        // checkin_wrap es solo chat: el usuario está en la app.
        Assert.Equal(C.ChannelChat, _repo.Events[queued.Id].Channel);
    }

    [Fact]
    public async Task Kill_switch_apagado_no_evalua_nada()
    {
        OptIn();
        _settings.Enabled = false;
        _repo.Candidates.Add(_ana);

        var result = await Job().RunAsync();

        Assert.Equal(new VitaProactiveRunResult(0, 0, 0, 0, 0), result);
        await _signals.DidNotReceiveWithAnyArgs().ReadAsync(default!, default, default!, default);
        await _ai.DidNotReceiveWithAnyArgs().DeliverProactiveAsync(default!, default);
    }

    [Fact]
    public async Task Tope_global_alcanzado_por_otras_notificaciones_suprime()
    {
        OptIn();
        _notifications.CountOnDayAsync(_ana.PatientId, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(6);

        await Job().EvaluateAsync(_ana, []);

        await _ai.DidNotReceiveWithAnyArgs().DeliverProactiveAsync(default!, default);
        Assert.Equal(C.Reasons.GlobalCap, Assert.Single(_repo.Events.Values).Reason);
    }

    [Fact]
    public async Task Noche_local_suprime_el_evento_en_cola_con_quiet_hours()
    {
        OptIn();
        // 04:00 UTC = 23:00 en Bogotá del día 10.
        var night = new DateTimeOffset(2026, 12, 11, 4, 0, 0, TimeSpan.Zero);
        var queued = _repo.Queue(_ana, C.CheckinWrap, Today, night.UtcDateTime);

        await Job(night).EvaluateAsync(_ana, [queued]);

        await _ai.DidNotReceiveWithAnyArgs().DeliverProactiveAsync(default!, default);
        Assert.Equal((C.Decisions.Suppressed, C.Reasons.QuietHours), (_repo.Events[queued.Id].Decision, _repo.Events[queued.Id].Reason));
    }

    [Fact]
    public async Task Bloqueo_del_ai_service_no_envia_push_ni_cuenta_notificacion()
    {
        OptIn();
        _ai.DeliverProactiveAsync(default!, default).ReturnsForAnyArgs(
            new ProactiveDeliveryResult("blocked", null, null, "clinical_output"));

        var result = await Job().EvaluateAsync(_ana, []);

        Assert.Equal(1, result.Blocked);
        await _sender.DidNotReceiveWithAnyArgs().Send(default(SendPushNotificationCommand)!, default);
        await _notifications.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
        var evt = Assert.Single(_repo.Events.Values);
        Assert.Equal((C.Decisions.Blocked, "clinical_output"), (evt.Decision, evt.Reason));
    }

    [Fact]
    public async Task Fallo_del_ai_service_libera_el_tema_para_reintentar()
    {
        OptIn();
        _ai.DeliverProactiveAsync(default!, default).ReturnsForAnyArgs<ProactiveDeliveryResult>(
            _ => throw new HttpRequestException("caído"));

        var result = await Job().EvaluateAsync(_ana, []);

        Assert.Equal(1, result.Failed);
        Assert.Equal(C.Decisions.Failed, Assert.Single(_repo.Events.Values).Decision);
        await _sender.DidNotReceiveWithAnyArgs().Send(default(SendPushNotificationCommand)!, default);
    }

    [Fact]
    public async Task Segunda_pasada_el_mismo_dia_no_duplica_el_envio()
    {
        OptIn();
        var job = Job();
        await job.EvaluateAsync(_ana, []);
        await job.EvaluateAsync(_ana, []);
        await _ai.ReceivedWithAnyArgs(1).DeliverProactiveAsync(default!, default);
    }

    [Fact]
    public async Task Datos_no_disponibles_calla_con_missing_data()
    {
        OptIn();
        _signals.ReadAsync(default!, default, default!, default).ReturnsForAnyArgs(
            VitaProactiveSignals.Unavailable(AfternoonBogota.UtcDateTime));

        await Job().EvaluateAsync(_ana, []);

        await _ai.DidNotReceiveWithAnyArgs().DeliverProactiveAsync(default!, default);
        Assert.Equal(C.Reasons.MissingData, Assert.Single(_repo.Events.Values).Reason);
    }

    [Fact]
    public async Task Evento_en_cola_de_usuario_sin_opt_in_se_cierra_sin_enviar()
    {
        var queued = _repo.Queue(_ana, C.CheckinWrap, Today, AfternoonBogota.UtcDateTime);

        await Job().RunQueueAsync();

        await _ai.DidNotReceiveWithAnyArgs().DeliverProactiveAsync(default!, default);
        Assert.Equal((C.Decisions.Suppressed, C.Reasons.NoConsent), (_repo.Events[queued.Id].Decision, _repo.Events[queued.Id].Reason));
    }
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

internal sealed class StaticMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

/// <summary>Repositorio en memoria con la misma semántica de reclamación que el índice único parcial.</summary>
internal sealed class InMemoryVitaProactiveRepository : IVitaProactiveRepository
{
    public Dictionary<Guid, VitaProactivePreference> Preferences { get; } = [];
    public Dictionary<Guid, VitaProactiveEvent> Events { get; } = [];
    public List<VitaProactiveCandidate> Candidates { get; } = [];

    private static readonly string[] Live = [C.Decisions.Queued, C.Decisions.Evaluating, C.Decisions.Sent];

    public VitaProactiveEvent Queue(VitaProactiveCandidate c, string trigger, DateOnly day, DateTime at)
    {
        var e = new VitaProactiveEvent
        {
            Id = Guid.NewGuid(), UserId = c.UserId, PatientId = c.PatientId, Trigger = trigger, Topic = trigger,
            LocalDate = day, Decision = C.Decisions.Queued, CreatedAt = at,
        };
        Events[e.Id] = e;
        return e;
    }

    public Task<IReadOnlyList<VitaProactiveCandidate>> ListCandidatesAsync(Guid? afterUserId, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<VitaProactiveCandidate>>(Candidates
            .Where(c => afterUserId is null || c.UserId.CompareTo(afterUserId.Value) > 0)
            .OrderBy(c => c.UserId).Take(limit).ToList());

    public Task<VitaProactiveCandidate?> GetCandidateAsync(Guid userId, CancellationToken ct) =>
        Task.FromResult(Candidates.FirstOrDefault(c => c.UserId == userId));

    public Task<IReadOnlyList<VitaProactiveEvent>> ListQueuedAsync(int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<VitaProactiveEvent>>(Events.Values.Where(e => e.Decision == C.Decisions.Queued).ToList());

    public Task<VitaProactivePreference?> GetPreferenceAsync(Guid userId, CancellationToken ct) =>
        Task.FromResult(Preferences.GetValueOrDefault(userId));

    public Task SavePreferenceAsync(VitaProactivePreference preference, CancellationToken ct)
    {
        Preferences[preference.UserId] = preference;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<VitaProactiveEvent>> ListSentSinceAsync(Guid userId, DateTime sinceUtc, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<VitaProactiveEvent>>(Events.Values
            .Where(e => e.UserId == userId && e.Decision == C.Decisions.Sent && e.CreatedAt >= sinceUtc).ToList());

    public Task<bool> TryClaimNewAsync(VitaProactiveEvent evt, CancellationToken ct)
    {
        if (Events.Values.Any(e => e.UserId == evt.UserId && e.Topic == evt.Topic && e.LocalDate == evt.LocalDate
                && Live.Contains(e.Decision)))
            return Task.FromResult(false);
        Events[evt.Id] = evt;
        return Task.FromResult(true);
    }

    public Task<bool> TryClaimQueuedAsync(Guid eventId, CancellationToken ct)
    {
        if (!Events.TryGetValue(eventId, out var e) || e.Decision != C.Decisions.Queued) return Task.FromResult(false);
        e.Decision = C.Decisions.Evaluating;
        return Task.FromResult(true);
    }

    public Task RecordSuppressedAsync(VitaProactiveEvent evt, CancellationToken ct)
    {
        if (!Events.Values.Any(e => e.UserId == evt.UserId && e.Topic == evt.Topic && e.LocalDate == evt.LocalDate
                && e.Decision == C.Decisions.Suppressed && e.Reason == evt.Reason))
            Events[evt.Id] = evt;
        return Task.CompletedTask;
    }

    public Task CompleteAsync(Guid eventId, VitaProactiveOutcome outcome, CancellationToken ct)
    {
        var e = Events[eventId];
        e.Decision = outcome.Decision;
        e.Reason = outcome.Reason;
        e.Channel = outcome.Channel ?? e.Channel;
        e.MessageId = outcome.MessageId ?? e.MessageId;
        e.TemplateVersion = outcome.TemplateVersion ?? e.TemplateVersion;
        e.DataRefs = outcome.DataRefs ?? e.DataRefs;
        return Task.CompletedTask;
    }

    public Task<VitaProactiveEvent?> GetEventAsync(Guid eventId, Guid userId, CancellationToken ct) =>
        Task.FromResult(Events.TryGetValue(eventId, out var e) && e.UserId == userId ? e : null);

    public Task ApplyFeedbackAsync(VitaProactiveEvent evt, string kind, DateTime nowUtc, CancellationToken ct)
    {
        evt.Feedback = kind;
        if (kind == C.Feedback.MuteTopic && Preferences.TryGetValue(evt.UserId, out var p) && !p.MutedTopics.Contains(evt.Topic))
            p.MutedTopics.Add(evt.Topic);
        return Task.CompletedTask;
    }
}
