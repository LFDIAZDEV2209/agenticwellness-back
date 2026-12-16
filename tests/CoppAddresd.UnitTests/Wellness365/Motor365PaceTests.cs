using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Wellness365;
using NSubstitute;

namespace CoppAddresd.UnitTests.Wellness365;

public sealed class Motor365PaceTests
{
    private readonly Guid id = Guid.NewGuid();
    private readonly Guid user = Guid.NewGuid();
    private readonly IMotor365Store store = Substitute.For<IMotor365Store>();
    private readonly IMotor365Actor actor = Substitute.For<IMotor365Actor>();
    private readonly IPatientScopeGuard scope = Substitute.For<IPatientScopeGuard>();
    private readonly TimeProvider clock = new TestClock();

    private static WellnessProfile Reference(int currentDay = 30) =>
        new(WellnessSex.Female, 35, 165, 82, 95, 70, 2, WellnessGoal.LoseWeight, currentDay, 77)
        {
            Pace = WellnessPace.Slow,
        };

    [Fact]
    public void A_change_to_the_same_pace_leaves_the_whole_year_untouched()
    {
        var plain = WellnessEngine.Simulate(Reference());
        var same = WellnessEngine.Simulate(Reference() with { PaceChanges = [new(40, WellnessPace.Slow)] });

        Assert.Equal(plain.Days.Select(day => day.Targets), same.Days.Select(day => day.Targets));
        Assert.Equal(plain.Days.Select(day => day.EndWeightKg), same.Days.Select(day => day.EndWeightKg));
    }

    [Fact]
    public void A_faster_pace_applies_from_its_day_and_never_rewrites_earlier_days()
    {
        var plain = WellnessEngine.Simulate(Reference());
        var faster = WellnessEngine.Simulate(Reference() with { PaceChanges = [new(40, WellnessPace.Moderate)] });

        Assert.Equal(plain.Days.Take(39).Select(day => day.Targets), faster.Days.Take(39).Select(day => day.Targets));
        var firstMain = faster.Days.Skip(39).First(day => day.Mode == WellnessMode.Main);
        Assert.True(firstMain.Targets.Kcal < plain.Days[firstMain.Day - 1].Targets.Kcal);
        Assert.True(faster.Days[^1].EndWeightKg < plain.Days[^1].EndWeightKg);
        Assert.All(faster.Days, day => Assert.True(day.Targets.Kcal >= WellnessEngine.CalorieFloor(Reference())));
    }

    [Fact]
    public void Ai_bounds_follow_the_pace_of_the_day()
    {
        var profile = Reference() with { PaceChanges = [new(40, WellnessPace.Maximum)] };
        var days = WellnessEngine.Simulate(profile).Days;
        var before = days.Take(39).Last(day => day.Mode == WellnessMode.Main);
        var after = days.Skip(39).First(day => day.Mode == WellnessMode.Main);

        var slow = WellnessEngine.AiCalorieBounds(profile with { PaceChanges = [] }, after);
        var fast = WellnessEngine.AiCalorieBounds(profile, after);
        Assert.True(fast.Ceiling < slow.Ceiling);
        Assert.Equal(WellnessEngine.AiCalorieBounds(profile with { PaceChanges = [] }, before),
            WellnessEngine.AiCalorieBounds(profile, before));
    }

    [Theory]
    [InlineData(WellnessPace.Slow, WellnessPace.Moderate)]
    [InlineData(WellnessPace.Moderate, WellnessPace.Maximum)]
    [InlineData(WellnessPace.Maximum, null)]
    public void Acceleration_moves_one_level_at_a_time(WellnessPace from, WellnessPace? to) =>
        Assert.Equal(to, WellnessPacePolicy.Faster(from));

    [Fact]
    public void A_stable_plan_with_a_recent_weight_can_speed_up()
    {
        Assert.Empty(WellnessPacePolicy.AccelerationBlockers(Inputs()));
    }

    [Theory]
    [InlineData(10, "too_early")]
    [InlineData(13, "too_early")]
    public void The_first_two_weeks_are_for_adapting(int today, string code) =>
        Assert.Contains(code, WellnessPacePolicy.AccelerationBlockers(Inputs(today: today)));

    [Fact]
    public void Each_speed_up_needs_two_weeks_before_the_next_and_only_two_fit_in_six_months()
    {
        var one = new WellnessPaceStep[] { new(20, WellnessPace.Slow, WellnessPace.Moderate) };
        Assert.Contains("cooldown", WellnessPacePolicy.AccelerationBlockers(Inputs(today: 30, history: one)));
        Assert.DoesNotContain("cooldown", WellnessPacePolicy.AccelerationBlockers(Inputs(today: 33, history: one)));

        var two = new WellnessPaceStep[]
        {
            new(20, WellnessPace.Slow, WellnessPace.Moderate),
            new(25, WellnessPace.Moderate, WellnessPace.Slow),
            new(40, WellnessPace.Slow, WellnessPace.Moderate),
        };
        var blockers = WellnessPacePolicy.AccelerationBlockers(Inputs(today: 80, history: two));
        Assert.Equal(["limit"], blockers);
    }

    [Fact]
    public void A_speed_up_stops_counting_after_182_days_and_slowing_down_never_counts()
    {
        var two = new WellnessPaceStep[]
        {
            new(20, WellnessPace.Slow, WellnessPace.Moderate),
            new(25, WellnessPace.Moderate, WellnessPace.Slow),
            new(60, WellnessPace.Slow, WellnessPace.Moderate),
        };
        // Regiría desde el día 201: el cambio del día 20 todavía está dentro de la ventana.
        Assert.Contains("limit", WellnessPacePolicy.AccelerationBlockers(Inputs(today: 200, history: two)));
        Assert.Equal(2, WellnessPacePolicy.AccelerationsUsed(two, 201));
        Assert.Equal(20 + 182, WellnessPacePolicy.LimitFreeDay(two, 201));
        // Desde el día 202 sale de la ventana y queda un cupo.
        Assert.Empty(WellnessPacePolicy.AccelerationBlockers(Inputs(today: 201, history: two)));
        Assert.Equal(1, WellnessPacePolicy.AccelerationsUsed(two, 202));
        Assert.Null(WellnessPacePolicy.LimitFreeDay(two, 202));
    }

    [Fact]
    public async Task A_used_up_limit_says_when_the_next_speed_up_opens()
    {
        SetUp();
        PlanRead();
        var data = Existing(today: 100);
        data = data with { PaceChanges = [Change(31), Change(60)] };
        data.Person!.Pace = WellnessPace.Moderate;
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(data);

        var review = await new MotorPeople(store, actor, scope, clock).ReviewPaceAsync(id, default);

        Assert.Contains("limit", review.FasterBlockers);
        Assert.Equal((2, 2, 182), (review.AccelerationsUsed, review.AccelerationsLimit, review.AccelerationsWindowDays));
        Assert.True(review.FasterAvailableDay >= 31 + 182);
        Assert.Equal(data.Person.StartDate.AddDays(review.FasterAvailableDay!.Value - 1), review.FasterAvailableDate);

        Motor365PaceChange Change(int fromDay) => new()
        {
            Id = Guid.NewGuid(), PersonId = id, FromDay = fromDay, Goal = WellnessGoal.LoseWeight,
            FromPace = WellnessPace.Slow, ToPace = WellnessPace.Moderate, PreviousKcal = 1700, NextKcal = 1600,
            PlanVersion = 2, ChangedAt = clock.GetUtcNow(),
        };
    }

    [Theory]
    [InlineData("hambre")]
    [InlineData("mareo")]
    public void Hunger_or_dizziness_in_the_last_two_weeks_blocks_speeding_up(string symptom)
    {
        var logs = Logs(30, weightDay: 29);
        logs[20] = logs[20] with { Symptoms = [symptom] };
        Assert.Contains("symptoms", WellnessPacePolicy.AccelerationBlockers(Inputs(logs: logs)));
        logs.Remove(20);
        logs[10] = new WellnessDailyLog(.9, 7, 4, 0, null, true) { Symptoms = [symptom] };
        Assert.DoesNotContain("symptoms", WellnessPacePolicy.AccelerationBlockers(Inputs(logs: logs)));
    }

    [Fact]
    public void Safety_states_block_speeding_up()
    {
        Assert.Contains("weigh_in", WellnessPacePolicy.AccelerationBlockers(Inputs(logs: Logs(30, weightDay: 20))));
        Assert.Contains("screening", WellnessPacePolicy.AccelerationBlockers(Inputs() with { ScreeningFlagged = true }));
        Assert.Contains("paused", WellnessPacePolicy.AccelerationBlockers(Inputs() with { PausedToday = true }));
        Assert.Contains("break", WellnessPacePolicy.AccelerationBlockers(Inputs() with { TomorrowMode = WellnessMode.Break }));
        Assert.Contains("maintain", WellnessPacePolicy.AccelerationBlockers(Inputs() with { Reached = true }));
        Assert.Contains("goal", WellnessPacePolicy.AccelerationBlockers(Inputs() with { Goal = WellnessGoal.GainMuscle }));
        Assert.Contains("no_target", WellnessPacePolicy.AccelerationBlockers(Inputs() with { TargetWeightKg = null }));
        Assert.Contains("max_pace", WellnessPacePolicy.AccelerationBlockers(Inputs() with { Pace = WellnessPace.Maximum }));
    }

    [Fact]
    public void Slowing_down_is_always_available_above_the_slowest_pace()
    {
        Assert.Empty(WellnessPacePolicy.SlowDownBlockers(WellnessPace.Moderate, 3, reached: false));
        Assert.Equal(["min_pace"], WellnessPacePolicy.SlowDownBlockers(WellnessPace.Slow, 30, reached: false));
    }

    [Fact]
    public async Task Review_compares_tomorrow_and_the_goal_date_for_each_pace()
    {
        SetUp();
        PlanRead();
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(Existing(today: 30));
        var people = new MotorPeople(store, actor, scope, clock);

        var review = await people.ReviewPaceAsync(id, default);

        Assert.Equal((30, 31), (review.Today, review.FromDay));
        Assert.Equal("s", review.Current.Pace);
        Assert.Equal("m", review.Faster!.Pace);
        Assert.Empty(review.FasterBlockers);
        Assert.True(review.Faster.Kcal < review.Current.Kcal);
        Assert.True(review.Faster.Kcal > review.FloorKcal);
        Assert.NotNull(review.Faster.GoalDay);
        Assert.True(review.Current.GoalDay is null || review.Faster.GoalDay < review.Current.GoalDay);
        Assert.Null(review.Slower);
        Assert.Equal((0, 2), (review.AccelerationsUsed, review.AccelerationsLimit));
    }

    [Fact]
    public async Task Speeding_up_records_the_change_from_tomorrow_and_versions_the_plan()
    {
        SetUp();
        Transactions<MotorPaceReview>();
        var data = Existing(today: 30);
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(data);
        var people = new MotorPeople(store, actor, scope, clock);

        var review = await people.ChangePaceAsync(id, new("m", 1, Acknowledged: true), default);

        store.Received(1).AddPaceChange(Arg.Is<Motor365PaceChange>(change =>
            change.FromDay == 31 && change.FromPace == WellnessPace.Slow && change.ToPace == WellnessPace.Moderate &&
            change.NextKcal < change.PreviousKcal && change.PersonId == id && change.ActorUserId == user));
        Assert.Equal(WellnessPace.Moderate, data.Person!.Pace);
        Assert.Equal(2, data.Person.PlanVersion);
        Assert.Equal("m", review.Current.Pace);
        Assert.Equal(1, review.AccelerationsUsed);
        Assert.Contains("cooldown", review.FasterBlockers);
        Assert.Equal("s", review.Slower!.Pace);
        store.Received(1).AddAudit(Arg.Is<Motor365AuditLog>(entry => entry.Action == "person.pace.faster"));
    }

    [Fact]
    public async Task Speeding_up_needs_the_acknowledgement_the_reviewed_version_and_a_clear_plan()
    {
        SetUp();
        Transactions<MotorPaceReview>();
        var people = new MotorPeople(store, actor, scope, clock);

        var unconfirmed = await Assert.ThrowsAsync<MotorException>(() =>
            people.ChangePaceAsync(id, new("m", 1, Acknowledged: false), default));
        Assert.Equal("acknowledgement_required", unconfirmed.Code);

        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(Existing(today: 30));
        var stale = await Assert.ThrowsAsync<MotorException>(() =>
            people.ChangePaceAsync(id, new("m", 7, Acknowledged: true), default));
        Assert.Equal("version_conflict", stale.Code);

        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(Existing(today: 8));
        var early = await Assert.ThrowsAsync<MotorException>(() =>
            people.ChangePaceAsync(id, new("m", 1, Acknowledged: true), default));
        Assert.Equal("pace_blocked", early.Code);
        Assert.Contains(early.Issues, issue => issue.Code == "too_early");

        var skipping = await Assert.ThrowsAsync<MotorException>(() =>
            people.ChangePaceAsync(id, new("max", 1, Acknowledged: true), default));
        Assert.Equal("pace_blocked", skipping.Code);
        store.DidNotReceive().AddPaceChange(Arg.Any<Motor365PaceChange>());
    }

    [Fact]
    public async Task Editing_the_pace_in_the_form_does_not_give_speed_ups_back()
    {
        SetUp();
        PlanRead();
        var data = Existing(today: 60);
        data = data with
        {
            PaceChanges =
            [
                new() { Id = Guid.NewGuid(), PersonId = id, FromDay = 31, Goal = WellnessGoal.LoseWeight,
                    FromPace = WellnessPace.Slow, ToPace = WellnessPace.Moderate, PreviousKcal = 1700, NextKcal = 1600,
                    PlanVersion = 2, ChangedAt = clock.GetUtcNow() },
            ],
        };
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(data);
        var people = new MotorPeople(store, actor, scope, clock);

        data.Person!.Pace = WellnessPace.Moderate;
        Assert.Equal(1, (await people.ReviewPaceAsync(id, default)).AccelerationsUsed);

        // El motor calcula desde el ritmo del formulario, pero el uso ya gastado sigue contando.
        data.Person.Pace = WellnessPace.Slow;
        var edited = await people.ReviewPaceAsync(id, default);
        Assert.Equal("s", edited.Current.Pace);
        Assert.Equal(1, edited.AccelerationsUsed);
    }

    private static WellnessPaceInputs Inputs(int today = 30, IReadOnlyList<WellnessPaceStep>? history = null,
        Dictionary<int, WellnessDailyLog>? logs = null) =>
        new(WellnessGoal.LoseWeight, history is { Count: > 0 } ? history[^1].To : WellnessPace.Slow, today, 70,
            Reached: false, WellnessMode.Main, PausedToday: false, ScreeningFlagged: false, history ?? [],
            logs ?? Logs(today, weightDay: today - 1));

    private static Dictionary<int, WellnessDailyLog> Logs(int today, int weightDay) =>
        Enumerable.Range(1, today - 1).ToDictionary(day => day,
            day => new WellnessDailyLog(.9, 7, 4, 0, day == weightDay ? 81 : null, true));

    private void SetUp()
    {
        actor.UserId.Returns(user);
        actor.IsApp.Returns(true);
        scope.EnsureSelfAsync(user, Arg.Any<CancellationToken>()).Returns(id);
        store.FindSubjectAsync(id, Arg.Any<CancellationToken>()).Returns(new MotorSubject(id, user, "Prueba", "America/Bogota"));
    }

    private void Transactions<T>() =>
        store.InTransactionAsync(true, Arg.Any<Func<CancellationToken, Task<T>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<T>>>()(call.Arg<CancellationToken>()));

    private void PlanRead() =>
        store.InPlanReadAsync(
                Arg.Any<Func<CancellationToken, Task<(Motor365Person, MotorData, MotorPersonDto, Motor365EngineParams?,
                    MotorServingCatalogs?, IReadOnlyList<Motor365EngineEvent>?)>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<(Motor365Person, MotorData, MotorPersonDto,
                Motor365EngineParams?, MotorServingCatalogs?, IReadOnlyList<Motor365EngineEvent>?)>>>()(call.Arg<CancellationToken>()));

    // Día local de la prueba: 2026-11-25 en Bogotá. Peso registrado ayer, sin síntomas.
    private MotorData Existing(int today)
    {
        var logs = Enumerable.Range(1, today - 1).Select(day => new Motor365DailyLog
        {
            PersonId = id, Day = day, Adherence = .9m, SleepHours = 7, Energy = 4, Pain = 0, CompletedExercise = true,
            WeightKg = day == today - 1 ? 80.5m : null,
        }).ToArray();
        return new(new Motor365Person
        {
            PatientId = id, BirthYear = 1991, ActivityLevel = 2, HeightCm = 165, InitialWeightKg = 82,
            InitialWaistCm = 95, TargetWeightKg = 74, Goal = WellnessGoal.LoseWeight, Pace = WellnessPace.Slow,
            StartDate = new DateOnly(2026, 11, 25).AddDays(1 - today),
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
