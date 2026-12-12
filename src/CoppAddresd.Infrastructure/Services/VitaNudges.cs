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

    public async Task<VitaNudge?> ReadAsync(Guid user, string screen, CancellationToken ct)
    {
        var settings = options.CurrentValue;
        if (!Supported(screen) || !settings.Enabled) return null;
        // Only back off repeated evaluations. Never cache patient data or decisions.
        var key = ("vita-bubble", user);
        if (cache.TryGetValue(key, out _)) return null;
        cache.Set(key, true, new MemoryCacheEntryOptions().SetSize(1)
            .SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
        var preference = await repository.GetPreferenceAsync(user, ct);
        if (!VitaProactiveBudget.HasConsent(preference) || preference?.ConsentVersion != settings.ConsentVersion)
            return null;
        var patient = await access.RequireAsync(user, "chat", ct);
        var candidate = await repository.GetCandidateAsync(user, ct);
        if (candidate?.PatientId != patient.Id) return null;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(patient.Timezone);
        var now = clock.GetUtcNow().UtcDateTime;
        var local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        var date = DateOnly.FromDateTime(local);
        var start = TimeZoneInfo.ConvertTimeToUtc(local.Date, zone);
        var end = TimeZoneInfo.ConvertTimeToUtc(local.Date.AddDays(1), zone);
        var history = await repository.ListSentSinceAsync(user, now.AddDays(-30), ct);
        if (history.Any(e => e.LocalDate == date && e.TemplateVersion == "bubble-v1")) return null;
        var global = await notifications.CountOnDayAsync(patient.Id, start, end, ct);
        var today = (await rewards.ReadAsync(patient.Id, ct)).Today;
        if (today.LocalDate != date) return null;
        var topic = today.Closed ? C.CheckinWrap : C.PlanIdle;
        var budget = new VitaProactiveBudgetInput(settings, preference, topic, now,
            TimeOnly.FromDateTime(local), date, history, global, true);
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
        var finish = clock.GetUtcNow().UtcDateTime;
        if (current?.ConsentVersion != settings.ConsentVersion || finish >= end
            || sent.Any(e => e.LocalDate == date && e.TemplateVersion == "bubble-v1")
            || !VitaProactiveBudget.Evaluate(budget with { Preference = current, RecentSent = sent,
                NowUtc = finish, LocalTime = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(finish, zone)),
                Settings = options.CurrentValue }).Allowed) return null;
        var evt = new VitaProactiveEvent { Id = Guid.NewGuid(), PatientId = patient.Id, UserId = user,
            Trigger = topic, Topic = topic, LocalDate = date, CreatedAt = finish,
            Channel = C.ChannelChat, Decision = C.Decisions.Sent, TemplateVersion = "bubble-v1" };
        return await repository.TryClaimNewAsync(evt, ct) ? new(evt.Id, draft.Message, draft.Action) : null;
    }
}
