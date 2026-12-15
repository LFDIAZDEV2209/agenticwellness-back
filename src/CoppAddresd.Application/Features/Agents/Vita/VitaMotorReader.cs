using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Features.Wellness365;

namespace CoppAddresd.Application.Features.Agents.Vita;

public sealed record VitaMotorPlan(int Day, DateOnly TodayLocalDate, string State, string? Phase, int Streak,
    string LogStatus, object? Exercise, object? Why, MotorNutritionTargets? Nutrition, object? Meals,
    object? Week, object? CheckIns, object? Rewards);

public interface IVitaMotorReader
{
    /// <summary>Lee la meta y el ritmo efectivos con la identidad del turno.</summary>
    Task<MotorVitaSettings?> SettingsAsync(Guid id, Guid user, CancellationToken ct);

    // Null means a confirmed absence of a Motor person. Denials and outages throw.
    Task<VitaMotorPlan?> ReadAsync(Guid id, Guid user, string scope, CancellationToken ct);
}

public sealed class VitaMotorReader(MotorPeople people, IWellnessPlanGate gate, IProtocolRewards rewards,
    VitaPatientAccess access, MotorAiAdjustments? ai = null) : IVitaMotorReader
{
    /// <inheritdoc />
    public Task<MotorVitaSettings?> SettingsAsync(Guid id, Guid user, CancellationToken ct) =>
        people.VitaSettingsAsync(id, user, gate, ct);

    public async Task<VitaMotorPlan?> ReadAsync(Guid id, Guid user, string scope, CancellationToken ct)
    {
        if (scope == "summary" && (await access.RequireAsync(user, "chat", ct)).Id != id)
            throw new MotorException("forbidden");
        var yesterday = scope == "exercise_yesterday";
        if (await people.VitaDayAsync(id, user, gate, ai, ct, yesterday) is not { } plan) return null;
        if (yesterday) scope = "exercise";
        var reward = scope is "day" or "progress" or "summary" ? await rewards.ReadAsync(id, ct) : null;
        return Project(plan.Day, plan.Week, reward, scope);
    }

    public static VitaMotorPlan Project(MotorCalendarDay day, IReadOnlyList<MotorOverviewExerciseDay> week,
        ProtocolRewardsSnapshot? reward, string scope)
    {
        var training = scope is "exercise" or "day" or "summary";
        var food = scope is "nutrition" or "day" or "summary";
        var session = day.Exercise;
        object? exercise = scope == "exercise" ? session : training && session is not null
            ? new { session.Name, session.Level, session.Minutes, session.Type, Codes = session.Items.Select(i => i.Id) } : null;
        object? meals = scope == "nutrition" ? day.MealPlan?.Meals : food ? day.MealPlan?.Meals.Select(m =>
            new { m.Id, Items = m.Options.FirstOrDefault()?.Items.Select(i => new { i.Name.Es, i.Grams }) }) : null;
        return new(day.Day, day.TodayLocalDate, day.State, session?.Phase.ToString(), day.Streak, day.LogStatus,
            exercise, training ? day.Why : null, food ? day.Nutrition : null, meals,
            scope is "day" or "exercise" ? week : null,
            reward is null ? null : day.Sync?.Logs,
            reward is null ? null : new { reward.Today, reward.Balance, reward.Level, reward.NextLevelAt, reward.Streak });
    }
}
