using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Wellness365;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace CoppAddresd.UnitTests.Wellness365;

public sealed class Motor365WeightTests
{
    private readonly Guid id = Guid.NewGuid();
    private readonly Guid user = Guid.NewGuid();
    private readonly IMotor365Store store = Substitute.For<IMotor365Store>();
    private readonly IMotor365Actor actor = Substitute.For<IMotor365Actor>();
    private readonly IPatientScopeGuard scope = Substitute.For<IPatientScopeGuard>();
    private readonly TimeProvider clock = new TestClock();

    // Hoy es el día 30 del plan: inicio 2026-10-27, hoy 2026-11-25.
    private static readonly DateOnly Start = new(2026, 10, 27);

    private async Task<MotorWeightProgress> Read(Dictionary<int, decimal>? weights = null,
        IReadOnlyList<MotorPeople.ClinicalWeight>? clinical = null, decimal? target = 74, decimal? clinicalHeightCm = null,
        decimal heightCm = 165)
    {
        SetUp();
        PlanRead();
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(Existing(30, weights ?? Weighed(), target, heightCm));
        return await new MotorPeople(store, actor, scope, clock).ReadWeightProgressAsync(id, clinical ?? [], clinicalHeightCm, default);
    }

    // Un pesaje cada tres días: 82 kg el día 3, bajando 0,3 kg por pesaje hasta el día 27.
    private static Dictionary<int, decimal> Weighed() =>
        Enumerable.Range(1, 9).ToDictionary(index => index * 3, index => 82m - index * 0.3m);

    // El host autónomo del Motor 365 (pruebas HTTP de paridad) no registra el historial clínico: el lector debe poder
    // resolverse igual y responder solo con el registro diario y la talla del plan.
    [Fact]
    public async Task The_reader_resolves_without_the_clinical_history_registered_and_still_reads_the_plan()
    {
        SetUp();
        PlanRead();
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(Existing(30, Weighed(), 74, 165));
        var services = new ServiceCollection()
            .AddSingleton(new MotorPeople(store, actor, scope, clock))
            .AddScoped<MotorWeightProgressReader>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        await using var requestScope = provider.CreateAsyncScope();

        var progress = await requestScope.ServiceProvider.GetRequiredService<MotorWeightProgressReader>().ReadAsync(id, default);

        Assert.Equal(9, progress.Entries.Count);
        Assert.Equal(165, progress.HeightCm);
    }

    [Fact]
    public async Task Weighs_are_listed_newest_first_with_the_change_from_the_one_before()
    {
        var progress = await Read();

        Assert.Equal(9, progress.Entries.Count);
        Assert.Equal(27, progress.Entries[0].Day);
        Assert.Equal(Start.AddDays(26), progress.Entries[0].Date);
        Assert.Equal(79.3m, progress.Entries[0].Kg);
        Assert.Equal(-0.3m, progress.Entries[0].DeltaKg);
        Assert.Null(progress.Entries[^1].DeltaKg);
        Assert.All(progress.Entries, entry => Assert.Equal("log", entry.Source));
    }

    [Fact]
    public async Task Summarizes_where_the_person_stands_against_the_start_and_the_target()
    {
        var progress = await Read();

        Assert.Equal((30, 82m, 74m), (progress.Today, progress.StartWeightKg, progress.TargetWeightKg));
        Assert.Equal(79.3m, progress.CurrentKg);
        Assert.Equal(-2.7m, progress.ChangeKg);
        Assert.Equal(-3.3m, progress.ChangePct);
        Assert.Equal(34, progress.GoalProgressPct);
        Assert.Equal(5.3m, progress.RemainingKg);
        Assert.Equal(Start.AddDays(26), progress.LastWeighInDate);
        Assert.Equal(3, progress.DaysSinceWeighIn);
        Assert.Equal(9, progress.WeighInsLast30Days);
        Assert.True(progress.WeeklyRateKg < 0);
    }

    [Fact]
    public async Task Averages_each_plan_week_and_finds_the_best_one()
    {
        var progress = await Read();

        var first = progress.Weeks[0];
        Assert.Equal((1, Start, 2), (first.Week, first.From, first.Count));
        Assert.Null(first.DeltaKg);
        Assert.All(progress.Weeks.Skip(1), week => Assert.True(week.DeltaKg < 0));
        Assert.NotNull(progress.BestWeek);
        Assert.True(progress.BestWeekDeltaKg < 0);
        // Pesó en las semanas 1 a 4; la semana 5 (la de hoy) aún no cuenta en su contra.
        Assert.Equal(4, progress.WeighInWeeksInARow);
    }

    [Fact]
    public async Task Milestones_mark_the_day_each_quarter_of_the_way_was_reached()
    {
        var progress = await Read();

        Assert.Equal([25, 50, 75, 100], progress.Milestones.Select(milestone => milestone.Pct));
        Assert.NotNull(progress.Milestones[0].ReachedOn);
        Assert.Null(progress.Milestones[1].ReachedOn);
        Assert.Null(progress.Milestones[3].ReachedOn);
    }

    [Fact]
    public async Task Computes_bmi_and_its_category_from_the_profile_height()
    {
        var progress = await Read();

        Assert.Equal(165m, progress.HeightCm);
        Assert.Equal((29.1m, "over"), (progress.Bmi!.Value, progress.Bmi.Category));
        Assert.Equal((30.1m, "obesity"), (progress.StartBmi!.Value, progress.StartBmi.Category));
    }

    [Fact]
    public async Task The_plan_height_wins_and_the_clinical_one_fills_in_when_the_plan_has_none()
    {
        var fromPlan = await Read(clinicalHeightCm: 150m);
        Assert.Equal(165m, fromPlan.HeightCm);

        var fromClinical = await Read(heightCm: 0m, clinicalHeightCm: 170m);
        Assert.Equal(170m, fromClinical.HeightCm);
        Assert.Equal(27.4m, fromClinical.Bmi!.Value);

        var none = await Read(heightCm: 0m);
        Assert.Null(none.HeightCm);
        Assert.Null(none.Bmi);
        Assert.Null(none.StartBmi);
    }

    [Fact]
    public async Task Draws_the_plan_curve_from_day_one_to_the_end_of_the_year()
    {
        var progress = await Read();

        Assert.Equal(1, progress.Plan[0].Day);
        Assert.Contains(progress.Plan, point => point.Day == 30);
        Assert.Equal(365, progress.Plan[^1].Day);
        Assert.True(progress.Plan[^1].Kg < progress.Plan[0].Kg);
        Assert.True(progress.Plan.Count < 70);
    }

    [Fact]
    public async Task A_clinical_weight_fills_a_day_without_a_log_but_never_replaces_one()
    {
        var clinical = new MotorPeople.ClinicalWeight[]
        {
            new(Start.AddDays(4), 81.5m),   // día 5 sin cierre: entra.
            new(Start.AddDays(2), 70m),     // día 3 con cierre: gana el cierre.
            new(Start.AddDays(-5), 90m),    // antes del inicio: se ignora.
            new(Start.AddDays(40), 60m),    // futuro: se ignora.
        };

        var progress = await Read(clinical: clinical);

        Assert.Equal(10, progress.Entries.Count);
        Assert.Equal("clinical", progress.Entries.Single(entry => entry.Day == 5).Source);
        Assert.Equal("log", progress.Entries.Single(entry => entry.Day == 3).Source);
        Assert.DoesNotContain(progress.Entries, entry => entry.Kg is 90m or 60m or 70m);
    }

    [Fact]
    public async Task Without_weighs_it_reports_honest_gaps_and_keeps_the_plan()
    {
        var progress = await Read(weights: []);

        Assert.Empty(progress.Entries);
        Assert.Empty(progress.Weeks);
        Assert.Null(progress.CurrentKg);
        Assert.Null(progress.ChangeKg);
        Assert.Null(progress.WeeklyRateKg);
        Assert.Null(progress.GoalProgressPct);
        Assert.Null(progress.Bmi);
        Assert.Null(progress.DaysSinceWeighIn);
        Assert.Equal(0, progress.WeighInWeeksInARow);
        Assert.Equal(82m, progress.StartWeightKg);
        Assert.NotEmpty(progress.Plan);
    }

    [Fact]
    public async Task A_rate_needs_weighs_that_span_a_week_and_a_target_is_optional()
    {
        var progress = await Read(weights: new() { [26] = 80.4m, [28] = 80.2m }, target: null);

        Assert.Null(progress.WeeklyRateKg);
        Assert.Null(progress.TargetWeightKg);
        Assert.Null(progress.GoalProgressPct);
        Assert.Empty(progress.Milestones);
    }

    [Fact]
    public async Task The_projected_goal_date_comes_from_the_plan_when_the_pace_reaches_the_target()
    {
        var progress = await Read();

        if (progress.ProjectedGoalDay is { } day)
            Assert.Equal(Start.AddDays(day - 1), progress.ProjectedGoalDate);
        else
            Assert.Null(progress.ProjectedGoalDate);
    }

    private void SetUp()
    {
        actor.UserId.Returns(user);
        actor.IsApp.Returns(true);
        scope.EnsureSelfAsync(user, Arg.Any<CancellationToken>()).Returns(id);
        store.FindSubjectAsync(id, Arg.Any<CancellationToken>()).Returns(new MotorSubject(id, user, "Prueba", "America/Bogota"));
    }

    private void PlanRead() =>
        store.InPlanReadAsync(
                Arg.Any<Func<CancellationToken, Task<(Motor365Person, MotorData, MotorPersonDto, Motor365EngineParams?,
                    MotorServingCatalogs?, IReadOnlyList<Motor365EngineEvent>?)>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<(Motor365Person, MotorData, MotorPersonDto,
                Motor365EngineParams?, MotorServingCatalogs?, IReadOnlyList<Motor365EngineEvent>?)>>>()(call.Arg<CancellationToken>()));

    private MotorData Existing(int today, Dictionary<int, decimal> weights, decimal? target, decimal heightCm)
    {
        var logs = Enumerable.Range(1, today - 1).Select(day => new Motor365DailyLog
        {
            PersonId = id, Day = day, Adherence = .9m, SleepHours = 7, Energy = 4, Pain = 0, CompletedExercise = true,
            WeightKg = weights.TryGetValue(day, out var kg) ? kg : null,
        }).ToArray();
        return new(new Motor365Person
        {
            PatientId = id, BirthYear = 1991, ActivityLevel = 2, HeightCm = heightCm, InitialWeightKg = 82,
            InitialWaistCm = 95, TargetWeightKg = target, Goal = WellnessGoal.LoseWeight, Pace = WellnessPace.Slow,
            StartDate = Start,
        }, new()
        {
            PersonId = id, SubmissionId = Guid.NewGuid(),
            ParQ1 = 0, ParQ2 = 0, ParQ3 = 0, ParQ4 = 0, ParQ5 = 0, ParQ6 = 0, ParQ7 = 0,
            Nqs1 = 0, Nqs2 = 0, Nqs3 = 0, Nqs4 = 0, Nqs5 = 0, Nqs6 = 0,
        }, false, new(new(Guid.NewGuid(), "1.0", clock.GetUtcNow()), new(Guid.NewGuid(), "1.0", clock.GetUtcNow())), logs);
    }

    private sealed class TestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 26, 2, 0, 0, TimeSpan.Zero);
    }
}
