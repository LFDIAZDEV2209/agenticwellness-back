using CoppAddresd.Application.DTOs.Ai;
using CoppAddresd.Application.Features.Notifications;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities.ProgramProgress;
using CoppAddresd.Domain.Entities.VitaProactive;
using CoppAddresd.Domain.Exceptions;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.Application.Features.VitaProactive;

/// <summary>Resumen de una pasada del job (para logs y tests).</summary>
public sealed record VitaProactiveRunResult(int Evaluated, int Sent, int Suppressed, int Blocked, int Failed);

/// <summary>
/// Motor de decisión de Vita proactiva (corte 1, sin LLM). Por paciente con
/// opt-in: lee señales, construye los disparadores vivos (T1–T5), aplica el
/// presupuesto en el orden del design, elige UN mensaje por bloque y lo
/// entrega por el ai-service (plantilla + <c>classify_output</c>); si el canal
/// push tiene opt-in, envía el mismo texto aprobado por push con
/// <c>SkipChat=true</c>. Cada envío cuenta contra el tope global de
/// notificaciones (<c>app.notifications</c>). Reloj inyectable
/// (<see cref="TimeProvider"/>) para tests deterministas.
/// </summary>
public sealed class VitaProactiveJob(
    IVitaProactiveRepository repository,
    IVitaProactiveSignalReader signals,
    INotificationLogRepository notifications,
    IAiServiceClient aiService,
    ISender sender,
    IOptionsMonitor<VitaProactiveSettings> options,
    TimeProvider clock,
    ILogger<VitaProactiveJob> logger)
{
    /// <summary>Tipo con el que los proactivos se registran en <c>app.notifications</c> (tope global).</summary>
    public const string NotificationType = "vita_proactive";

    private const int HistoryDays = 30;

    /// <summary>Pasada completa: eventos en cola + disparadores por ventana de cada candidato.</summary>
    public async Task<VitaProactiveRunResult> RunAsync(CancellationToken ct = default)
    {
        var settings = options.CurrentValue;
        if (!settings.Enabled) return new(0, 0, 0, 0, 0);

        var tally = new Tally();
        var queued = (await repository.ListQueuedAsync(settings.BatchSize, ct))
            .GroupBy(e => e.UserId).ToDictionary(g => g.Key, g => g.ToList());
        Guid? after = null;
        while (true)
        {
            var page = await repository.ListCandidatesAsync(after, settings.BatchSize, ct);
            foreach (var candidate in page)
            {
                queued.Remove(candidate.UserId, out var pending);
                await EvaluateSafelyAsync(candidate, pending ?? [], tally, ct);
            }
            if (page.Count < settings.BatchSize) break;
            after = page[^1].UserId;
        }

        // Eventos en cola de usuarios que ya no son candidatos (opt-in retirado o paciente inactivo).
        foreach (var (userId, pending) in queued)
            await ResolveOrphansAsync(userId, pending, settings, tally, ct);

        return tally.ToResult();
    }

    /// <summary>Pasada corta: solo pacientes con eventos en cola (check-in, regreso).</summary>
    public async Task<VitaProactiveRunResult> RunQueueAsync(CancellationToken ct = default)
    {
        var settings = options.CurrentValue;
        if (!settings.Enabled) return new(0, 0, 0, 0, 0);

        var tally = new Tally();
        var queued = await repository.ListQueuedAsync(settings.BatchSize, ct);
        foreach (var group in queued.GroupBy(e => e.UserId))
        {
            var candidate = await repository.GetCandidateAsync(group.Key, ct);
            if (candidate is null)
                await ResolveOrphansAsync(group.Key, group.ToList(), settings, tally, ct);
            else
                await EvaluateSafelyAsync(candidate, group.ToList(), tally, ct);
        }
        return tally.ToResult();
    }

    /// <summary>Evalúa un paciente (público para tests de integración y para el disparo por evento).</summary>
    public async Task<VitaProactiveRunResult> EvaluateAsync(
        VitaProactiveCandidate candidate, IReadOnlyList<VitaProactiveEvent> queuedEvents, CancellationToken ct = default)
    {
        var tally = new Tally();
        if (options.CurrentValue.Enabled) await EvaluateCoreAsync(candidate, queuedEvents, tally, ct);
        return tally.ToResult();
    }

    private async Task EvaluateSafelyAsync(
        VitaProactiveCandidate candidate, IReadOnlyList<VitaProactiveEvent> queuedEvents, Tally tally, CancellationToken ct)
    {
        try
        {
            await EvaluateCoreAsync(candidate, queuedEvents, tally, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Un paciente nunca tumba la pasada: se registra sin PII y se sigue.
            logger.LogError(ex, "Vita proactiva: falló la evaluación de un candidato ({ErrorType})", ex.GetType().Name);
        }
    }

    private async Task EvaluateCoreAsync(
        VitaProactiveCandidate candidate, IReadOnlyList<VitaProactiveEvent> queuedEvents, Tally tally, CancellationToken ct)
    {
        var settings = options.CurrentValue;
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var zone = FindZone(candidate.Timezone);
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
        var localDate = DateOnly.FromDateTime(localNow);
        var localTime = TimeOnly.FromDateTime(localNow);

        // Un evento en cola de otro día ya no describe «ahora»: se cierra sin enviar.
        var current = new List<VitaProactiveEvent>();
        foreach (var e in queuedEvents)
        {
            if (e.LocalDate == localDate && C.Triggers.Contains(e.Trigger)) current.Add(e);
            else await CompleteSuppressedAsync(e.Id, C.Reasons.NotApplicable, null, tally, ct);
        }

        var inPlay = VitaProactiveTriggers.InPlay(localTime, current.Select(e => e.Trigger));
        var read = await signals.ReadAsync(candidate, localDate, inPlay, ct);
        tally.Evaluated++;

        var proposals = new List<VitaProactiveProposal>();
        foreach (var trigger in C.Triggers.Where(inPlay.Contains))
        {
            var queuedId = current.FirstOrDefault(e => e.Trigger == trigger)?.Id;
            var proposal = VitaProactiveTriggers.Propose(trigger, read, candidate, queuedId);
            if (proposal is not null) proposals.Add(proposal);
            else if (queuedId is { } id) await CompleteSuppressedAsync(id, C.Reasons.NotApplicable, null, tally, ct);
        }
        if (proposals.Count == 0) return;

        var preference = await repository.GetPreferenceAsync(candidate.UserId, ct);
        var history = await repository.ListSentSinceAsync(candidate.UserId, nowUtc.AddDays(-HistoryDays), ct);
        var (dayStartUtc, dayEndUtc) = LocalDayRangeUtc(localDate, zone);
        var globalToday = await notifications.CountOnDayAsync(candidate.PatientId, dayStartUtc, dayEndUtc, ct);

        var allowed = new List<(VitaProactiveProposal Proposal, string Channel)>();
        foreach (var proposal in proposals)
        {
            var decision = VitaProactiveBudget.Evaluate(new(settings, preference, proposal.Trigger, nowUtc,
                localTime, localDate, history, globalToday, read.IsOk));
            if (decision.Allowed) allowed.Add((proposal, decision.Channel));
            else await SuppressAsync(candidate, proposal, decision.Reason!, localDate, read.AsOf, tally, ct);
        }

        var (winner, losers) = VitaProactiveTriggers.Select(allowed.Select(a => a.Proposal).ToArray(), history);
        foreach (var loser in losers)
            await SuppressAsync(candidate, loser, C.Reasons.Budget, localDate, read.AsOf, tally, ct);
        if (winner is null) return;

        var channel = allowed.First(a => a.Proposal == winner).Channel;
        await DeliverAsync(candidate, winner, channel, localDate, read.AsOf, nowUtc, tally, ct);
    }

    private async Task DeliverAsync(VitaProactiveCandidate candidate, VitaProactiveProposal proposal, string channel,
        DateOnly localDate, DateTime asOf, DateTime nowUtc, Tally tally, CancellationToken ct)
    {
        var dataRefs = VitaProactiveTriggers.DataRefs(proposal, asOf);
        Guid eventId;
        if (proposal.QueuedEventId is { } queuedId)
        {
            if (!await repository.TryClaimQueuedAsync(queuedId, ct)) return;
            eventId = queuedId;
        }
        else
        {
            var evt = NewEvent(candidate, proposal.Trigger, localDate, C.Decisions.Evaluating, null, channel, dataRefs, nowUtc);
            // Otra instancia (o una pasada previa) ya ocupa el tema hoy: no se duplica.
            if (!await repository.TryClaimNewAsync(evt, ct)) return;
            eventId = evt.Id;
        }

        ProactiveDeliveryResult result;
        try
        {
            result = await aiService.DeliverProactiveAsync(new ProactiveDeliveryRequest(eventId, candidate.UserId,
                proposal.Trigger, candidate.Language, proposal.Variables, proposal.ReasonCode), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await repository.CompleteAsync(eventId, new(C.Decisions.Failed, C.Reasons.DeliveryError, channel,
                DataRefs: dataRefs), CancellationToken.None);
            throw;
        }
        catch (AiConsentException)
        {
            // Consentimiento legal de chat ausente o retirado: callar y registrar, sin reintentar.
            await repository.CompleteAsync(eventId, new(C.Decisions.Suppressed, C.Reasons.NoConsent, channel,
                DataRefs: dataRefs), ct);
            tally.Suppressed++;
            return;
        }
        catch (Exception ex)
        {
            // Fallo transitorio: libera el tema (failed no ocupa el índice) y la próxima pasada reintenta.
            logger.LogWarning("Vita proactiva: entrega fallida event={EventId} trigger={Trigger} ({ErrorType})",
                eventId, proposal.Trigger, ex.GetType().Name);
            await repository.CompleteAsync(eventId, new(C.Decisions.Failed, C.Reasons.DeliveryError, channel,
                DataRefs: dataRefs), ct);
            tally.Failed++;
            return;
        }

        if (result.Decision == C.Decisions.Blocked || string.IsNullOrWhiteSpace(result.Text) && result.Decision == C.Decisions.Sent)
        {
            await repository.CompleteAsync(eventId, new(C.Decisions.Blocked, result.Reason ?? "empty_text", channel,
                result.MessageId, result.TemplateVersion, dataRefs), ct);
            logger.LogInformation("Vita proactiva: event={EventId} trigger={Trigger} decision=blocked", eventId, proposal.Trigger);
            tally.Blocked++;
            return;
        }

        // duplicate: el ai-service ya lo entregó en un intento previo; no se repite el push.
        var pushed = result.Decision == C.Decisions.Sent && channel == C.ChannelPush;
        if (pushed) await PushAsync(candidate, proposal, eventId, result.Text!, ct);
        await notifications.AddAsync(new AppNotification
        {
            Id = Guid.NewGuid(),
            PatientId = candidate.PatientId,
            Type = NotificationType,
            Title = "Vita",
            Message = result.Text ?? "",
            Priority = "normal",
            Channel = pushed ? C.ChannelPush : C.ChannelChat,
            SentAt = nowUtc,
        }, ct);
        await repository.CompleteAsync(eventId, new(C.Decisions.Sent, proposal.ReasonCode,
            pushed ? C.ChannelPush : C.ChannelChat, result.MessageId, result.TemplateVersion, dataRefs), ct);
        logger.LogInformation("Vita proactiva: event={EventId} trigger={Trigger} decision=sent", eventId, proposal.Trigger);
        tally.Sent++;
    }

    /// <summary>Push con el mismo texto aprobado; la inyección en el chat ya la hizo el ai-service.</summary>
    private async Task PushAsync(VitaProactiveCandidate candidate, VitaProactiveProposal proposal, Guid eventId,
        string text, CancellationToken ct)
    {
        try
        {
            await sender.Send(new SendPushNotificationCommand(candidate.UserId, "Vita", text,
                SkipChat: true,
                Data: new Dictionary<string, string>
                {
                    ["type"] = "vita_proactive",
                    ["event_id"] = eventId.ToString(),
                    ["topic"] = proposal.Trigger,
                    ["reason_code"] = proposal.ReasonCode,
                },
                // Mismo texto para cualquier idioma de dispositivo: nunca se re-traduce un texto aprobado.
                EnglishTitle: "Vita", EnglishBody: text), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // El mensaje ya está en el chat: el push es best-effort.
            logger.LogWarning("Vita proactiva: push fallido event={EventId} ({ErrorType})", eventId, ex.GetType().Name);
        }
    }

    private async Task SuppressAsync(VitaProactiveCandidate candidate, VitaProactiveProposal proposal, string reason,
        DateOnly localDate, DateTime asOf, Tally tally, CancellationToken ct)
    {
        var dataRefs = proposal.DataFields.Count > 0 ? VitaProactiveTriggers.DataRefs(proposal, asOf) : null;
        if (proposal.QueuedEventId is { } queuedId)
        {
            await CompleteSuppressedAsync(queuedId, reason, dataRefs, tally, ct);
            return;
        }
        await repository.RecordSuppressedAsync(NewEvent(candidate, proposal.Trigger, localDate, C.Decisions.Suppressed,
            reason, null, dataRefs, clock.GetUtcNow().UtcDateTime), ct);
        tally.Suppressed++;
    }

    private async Task CompleteSuppressedAsync(Guid eventId, string reason, string? dataRefs, Tally tally, CancellationToken ct)
    {
        await repository.CompleteAsync(eventId, new(C.Decisions.Suppressed, reason, DataRefs: dataRefs), ct);
        tally.Suppressed++;
    }

    private async Task ResolveOrphansAsync(Guid userId, IReadOnlyList<VitaProactiveEvent> pending,
        VitaProactiveSettings settings, Tally tally, CancellationToken ct)
    {
        var preference = await repository.GetPreferenceAsync(userId, ct);
        var reason = VitaProactiveBudget.HasConsent(preference) ? C.Reasons.NotApplicable : C.Reasons.NoConsent;
        foreach (var e in pending) await CompleteSuppressedAsync(e.Id, reason, null, tally, ct);
    }

    private static VitaProactiveEvent NewEvent(VitaProactiveCandidate candidate, string trigger, DateOnly localDate,
        string decision, string? reason, string? channel, string? dataRefs, DateTime nowUtc) => new()
    {
        Id = Guid.NewGuid(),
        UserId = candidate.UserId,
        PatientId = candidate.PatientId,
        Trigger = trigger,
        Topic = trigger,
        LocalDate = localDate,
        Channel = channel,
        Decision = decision,
        Reason = reason,
        DataRefs = dataRefs,
        CreatedAt = nowUtc,
    };

    /// <summary>Zona IANA del paciente; si el SO no la conoce, UTC (mismo criterio que las notificaciones).</summary>
    private static TimeZoneInfo FindZone(string timezone)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(timezone) ? "UTC" : timezone); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return TimeZoneInfo.Utc; }
    }

    private static (DateTime StartUtc, DateTime EndUtc) LocalDayRangeUtc(DateOnly localDate, TimeZoneInfo zone)
    {
        var start = localDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return (TimeZoneInfo.ConvertTimeToUtc(start, zone), TimeZoneInfo.ConvertTimeToUtc(start.AddDays(1), zone));
    }

    private sealed class Tally
    {
        public int Evaluated, Sent, Suppressed, Blocked, Failed;
        public VitaProactiveRunResult ToResult() => new(Evaluated, Sent, Suppressed, Blocked, Failed);
    }
}
