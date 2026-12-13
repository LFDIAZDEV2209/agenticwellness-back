using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Chat;
using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Application.Features.Wellness365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities.VitaProactive;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;
using CoppAddresd.Application.Features.Medications;
using CoppAddresd.Application.Features.Notifications;
using CoppAddresd.Domain.Entities.ProgramProgress;
using MediatR;
using Microsoft.Extensions.Configuration;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.Infrastructure.Services;

public sealed class VitaNudges(AppDbContext db, VitaPatientAccess access, IVitaMotorReader motor,
    IVitaProactiveRepository repository, IOptionsMonitor<VitaProactiveSettings> options,
    INotificationLogRepository notifications, IProtocolRewards rewards, IAiServiceClient ai,
    TimeProvider clock, IMemoryCache cache, MedicationControlService medication) : IVitaNudges
{
    public static bool Supported(string screen) => screen is "home" or "protocol" or "wellness-plan"
        or "wellness-diet" or "wellness-exercise" or "wellness-vitals" or "wellness-checkin"
        or "profile" or "program" or "nutrition" or "exercise" or "progress" or "medications";

    public Task<VitaNudge?> ReadAsync(Guid user, string screen, CancellationToken ct)
        => EvaluateAsync(user, screen, null, null, ct);

    public Task<VitaNudge?> PushAsync(Guid user, IConfiguration config, ISender sender, CancellationToken ct)
        => EvaluateAsync(user, "home", config, sender, ct);

    private async Task<VitaNudge?> EvaluateAsync(Guid user, string screen, IConfiguration? config, ISender? sender, CancellationToken ct)
    {
        var push = sender is not null;
        if (push && (!DemoPushAllowed(config, user)
            || !await db.DeviceTokens.AnyAsync(t => t.UserId == user && (t.Platform == "ios" || t.Platform == "android"), ct))) return null;
        var settings = options.CurrentValue;
        if (!Supported(screen) || !settings.Enabled) return null;
        // Only back off repeated evaluations. Never cache patient data or decisions.
        var key = ("vita-nudge", user, push);
        if (cache.TryGetValue(key, out _)) return null;
        cache.Set(key, true, new MemoryCacheEntryOptions().SetSize(1)
            .SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
        var preference = await repository.GetPreferenceAsync(user, ct);
        if (!VitaProactiveBudget.HasConsent(preference, push) || preference?.ConsentVersion != settings.ConsentVersion)
            return null;
        var patient = await access.RequireAsync(user, "chat", ct);
        if (push && !MedicationReminderTestScope.AppEnabledForUser(config, user, patient.Id)) return null;
        var candidate = await repository.GetCandidateAsync(user, ct);
        if (candidate?.PatientId != patient.Id) return null;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(patient.Timezone);
        var now = clock.GetUtcNow().UtcDateTime;
        var local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        var date = DateOnly.FromDateTime(local);
        var start = TimeZoneInfo.ConvertTimeToUtc(local.Date, zone);
        var end = TimeZoneInfo.ConvertTimeToUtc(local.Date.AddDays(1), zone);
        // Never repeat an invitation on an uncertain delivery or a failed FCM call.
        if (push && await db.VitaProactiveEvents.AnyAsync(e => e.UserId == user
            && e.LocalDate == date && e.TemplateVersion == "nudge-push-v1", ct)) return null;
        var history = await repository.ListSentSinceAsync(user, now.AddDays(-30), ct);
        if (history.Any(e => e.LocalDate == date && e.TemplateVersion == "bubble-v1")) return null;
        var global = await notifications.CountOnDayAsync(patient.Id, start, end, ct);
        var today = (await rewards.ReadAsync(patient.Id, ct)).Today;
        if (today.LocalDate != date) return null;
        var topic = today.Closed ? C.CheckinWrap : C.PlanIdle;
        var budget = new VitaProactiveBudgetInput(settings, preference, topic, now,
            TimeOnly.FromDateTime(local), date, history, global, true, PushOnly: push);
        if (!VitaProactiveBudget.Evaluate(budget).Allowed) return null;

        var plan = await motor.ReadAsync(patient.Id, user, "day", ct);
        if (plan is null || plan.TodayLocalDate != date) return null;
        var intake = await db.NutritionIntakeLogs.AsNoTracking()
            .Where(i => i.PatientId == patient.Id && i.LocalDate == date)
            .Select(i => new { i.MealCode, i.WaterMl }).ToListAsync(ct);
        var doses = 0;
        var symptoms = false;
        if (medication.Enabled)
        {
            try
            {
                var schedule = await medication.ReadCurrentDayAsync(patient.Id, date, zone,
                    new DateTimeOffset(now), ct);
                doses = schedule.Doses.Count(d => d.OccurredAt is not null);
                symptoms = await db.MedicationEffectReports.AnyAsync(r => r.PatientId == patient.Id
                    && r.OccurredAt >= start && r.OccurredAt < end, ct);
            }
            catch (CoppAddresd.Domain.Exceptions.ForbiddenException)
            {
                // A patient without module access has no medication context.
            }
        }
        var input = new NudgeInput(user, screen, candidate.Language == "en" ? "en" : "es", local.Hour,
            plan.Day, plan.Streak, today.Closed, today.Steps.Keys.ToArray(),
            intake.Select(i => i.MealCode.ToString()).Distinct().ToArray(), intake.Sum(i => i.WaterMl ?? 0),
            plan.Nutrition?.WaterMl, plan.Meals is not null, plan.Exercise is not null, doses, symptoms);
        var draft = await ai.DraftNudgeAsync(input, ct);
        if (string.IsNullOrWhiteSpace(draft?.Message) || draft.Message.Length > 120) return null;
        if (draft.Action is { } action && action is not { Type: "open_voice", Destination: null }
            && !(action.Type is "navigate" or "register" && Supported(action.Destination ?? ""))) return null;

        // Recheck opt-in and budget after model latency. The unique live topic claim
        // serializes competing screen requests without holding a DB lock across HTTP.
        var current = await repository.GetPreferenceAsync(user, ct);
        var sent = await repository.ListSentSinceAsync(user, now.AddDays(-30), ct);
        var total = await notifications.CountOnDayAsync(patient.Id, start, end, ct);
        var finish = clock.GetUtcNow().UtcDateTime;
        var latest = options.CurrentValue;
        if (current?.ConsentVersion != latest.ConsentVersion || finish >= end || push && !DemoPushAllowed(config, user)
            || sent.Any(e => e.LocalDate == date && e.TemplateVersion == "bubble-v1")
            || !VitaProactiveBudget.Evaluate(budget with { Preference = current, RecentSent = sent,
                NowUtc = finish, LocalTime = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(finish, zone)),
                Settings = latest, GlobalSentToday = total }).Allowed) return null;
        var evt = new VitaProactiveEvent { Id = Guid.NewGuid(), PatientId = patient.Id, UserId = user,
            Trigger = topic, Topic = topic, LocalDate = date, CreatedAt = finish,
            Channel = push ? C.ChannelPush : C.ChannelChat,
            Decision = push ? C.Decisions.Evaluating : C.Decisions.Sent,
            TemplateVersion = push ? "nudge-push-v1" : "bubble-v1" };
        if (!await repository.TryClaimNewAsync(evt, ct)) return null;
        if (!push) return new(evt.Id, draft.Message, draft.Action);

        // The model decides whether to invite. Its clinical context and draft never leave the app.
        var command = NeutralPush(user, evt.Id, topic, candidate.Language);
        await notifications.AddAsync(new AppNotification
        {
            Id = evt.Id, PatientId = patient.Id, Type = VitaProactiveJob.NotificationType,
            Title = command.Title, Message = command.Body, Priority = "normal", Channel = C.ChannelPush, SentAt = finish
        }, ct);
        var result = await sender!.Send(command, ct);
        await repository.CompleteAsync(evt.Id, new(result.SentCount > 0 ? C.Decisions.Sent : C.Decisions.Failed,
            result.SentCount > 0 ? null : "push_failed"), ct);
        return result.SentCount > 0 ? new(evt.Id, command.Body, null) : null;
    }

    public static bool DemoPushAllowed(IConfiguration? config, Guid user) =>
        MedicationReminderTestScope.IsDemoOnly(config) && MedicationReminderTestScope.DemoUserIds(config).Contains(user);

    public static SendPushNotificationCommand NeutralPush(Guid user, Guid id, string topic, string language)
    {
        var text = language == "en" ? "Have a moment? Open Vita to catch up." : "¿Tienes un momento? Abre Vita para conversar.";
        return new(user, "Vita", text, SkipChat: true, MobileOnly: true, EnglishTitle: "Vita", EnglishBody: text,
            Data: new Dictionary<string, string> {
                ["type"] = VitaProactiveJob.NotificationType, ["topic"] = topic, ["event_id"] = id.ToString(),
                ["destination"] = "vita", ["thread_id"] = "vita"
            });
    }
}
