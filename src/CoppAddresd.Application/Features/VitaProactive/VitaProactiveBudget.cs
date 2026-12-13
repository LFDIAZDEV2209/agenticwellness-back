using CoppAddresd.Domain.Entities.VitaProactive;
using R = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog.Reasons;

namespace CoppAddresd.Application.Features.VitaProactive;

/// <summary>Entrada del presupuesto para un disparador vivo de un paciente.</summary>
public sealed record VitaProactiveBudgetInput(
    VitaProactiveSettings Settings,
    VitaProactivePreference? Preference,
    string Trigger,
    DateTime NowUtc,
    TimeOnly LocalTime,
    DateOnly LocalDate,
    IReadOnlyList<VitaProactiveEvent> RecentSent,
    int GlobalSentToday,
    bool DataOk,
    bool PushOnly = false);

/// <summary>Resultado del presupuesto: motivo de supresión (null = pasa) y canal resuelto.</summary>
public sealed record VitaProactiveBudgetDecision(string? Reason, string Channel)
{
    public bool Allowed => Reason is null;
}

/// <summary>
/// Presupuesto de intervención (design §3), puro y determinista. Orden:
/// kill switch → flag del disparador → canal → opt-in → modo tranquilo → tema
/// silenciado → silencio nocturno → tope diario propio → tope global → dedup
/// por tema → no insistir → enfriamiento por ignorados → dato <c>ok</c>.
/// El primer fallo es el motivo registrado.
/// </summary>
public static class VitaProactiveBudget
{
    public static VitaProactiveBudgetDecision Evaluate(VitaProactiveBudgetInput input)
    {
        var s = input.Settings;
        var p = input.Preference;
        var topic = input.Trigger;
        var channel = ResolveChannel(input);

        string? reason =
            !s.Enabled ? R.KillSwitch
            : !s.IsTriggerEnabled(input.Trigger) ? R.TriggerDisabled
            : input.PushOnly && channel != VitaProactiveCatalog.ChannelPush ? R.ChannelDisabled
            : !input.PushOnly && !s.IsChannelEnabled(VitaProactiveCatalog.ChannelChat) ? R.ChannelDisabled
            : !HasConsent(p, input.PushOnly) ? R.NoConsent
            : p!.QuietModeUntil is { } until && until > input.NowUtc ? R.QuietMode
            : p.MutedTopics.Contains(topic, StringComparer.Ordinal) ? R.TopicMuted
            : IsQuiet(input.LocalTime, p.QuietStart, p.QuietEnd) ? R.QuietHours
            : SentOn(input.RecentSent, input.LocalDate) >= Math.Min(s.MaxPerDay, (int)p.MaxPerDay) ? R.DailyCap
            : input.GlobalSentToday >= s.GlobalMaxPerDay ? R.GlobalCap
            : IsDuplicate(input, topic) ? R.Dedup
            : IsInsisting(input) ? R.NoInsist
            : IsCoolingDown(input, topic) ? R.Cooldown
            : !input.DataOk ? R.MissingData
            : null;

        return new(reason, channel);
    }

    /// <summary>Opt-in: preferencia habilitada, consentida y con canal chat (la entrega pasa siempre por el hilo).</summary>
    public static bool HasConsent(VitaProactivePreference? p, bool pushOnly = false) =>
        p is { Enabled: true, ConsentedAt: not null } && (pushOnly ? p.Channels.Push : p.Channels.Chat);

    /// <summary>
    /// Silencio nocturno local; admite rango que cruza la medianoche
    /// (21:30–08:00). Inicio == fin = sin silencio.
    /// </summary>
    public static bool IsQuiet(TimeOnly now, TimeOnly start, TimeOnly end) =>
        start == end ? false
        : start < end ? now >= start && now < end
        : now >= start || now < end;

    /// <summary>Un envío está ignorado si no se abrió ni respondió y fue descartado o pasaron las horas de «no insistir».</summary>
    public static bool IsIgnored(VitaProactiveEvent e, DateTime nowUtc, int noInsistHours) =>
        e.OpenedAt is null && e.RepliedAt is null
        && (e.Feedback == VitaProactiveCatalog.Feedback.Dismissed || e.CreatedAt <= nowUtc.AddHours(-noInsistHours));

    private static string ResolveChannel(VitaProactiveBudgetInput input)
    {
        var s = input.Settings;
        var pushAllowed = input.Preference?.Channels.Push == true
            && s.IsChannelEnabled(VitaProactiveCatalog.ChannelPush)
            && s.PushTriggers.Contains(input.Trigger, StringComparer.Ordinal);
        return pushAllowed ? VitaProactiveCatalog.ChannelPush : VitaProactiveCatalog.ChannelChat;
    }

    private static int SentOn(IReadOnlyList<VitaProactiveEvent> sent, DateOnly date) =>
        sent.Count(e => e.LocalDate == date);

    private static bool IsDuplicate(VitaProactiveBudgetInput input, string topic)
    {
        var window = VitaProactiveCatalog.HasLongDedup(topic)
            ? TimeSpan.FromDays(input.Settings.LongDedupDays)
            : TimeSpan.FromHours(input.Settings.DedupHours);
        return input.RecentSent.Any(e => e.Topic == topic
            && (e.CreatedAt > input.NowUtc - window || e.LocalDate == input.LocalDate));
    }

    private static bool IsInsisting(VitaProactiveBudgetInput input)
    {
        var last = input.RecentSent.MaxBy(e => e.CreatedAt);
        return last is not null
            && last.CreatedAt > input.NowUtc.AddHours(-input.Settings.NoInsistHours)
            && last.OpenedAt is null && last.RepliedAt is null;
    }

    private static bool IsCoolingDown(VitaProactiveBudgetInput input, string topic)
    {
        var lastTwo = input.RecentSent.Where(e => e.Topic == topic)
            .OrderByDescending(e => e.CreatedAt).Take(2).ToArray();
        return lastTwo.Length == 2
            && lastTwo.All(e => IsIgnored(e, input.NowUtc, input.Settings.NoInsistHours))
            && lastTwo[0].CreatedAt > input.NowUtc.AddDays(-input.Settings.IgnoredCooldownDays);
    }
}
