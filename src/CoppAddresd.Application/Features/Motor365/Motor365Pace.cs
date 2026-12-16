using CoppAddresd.Domain.Wellness365;

namespace CoppAddresd.Application.Features.Motor365;

/// <summary>Un ritmo posible desde mañana: calorías del día y fecha estimada de la meta.</summary>
public sealed record MotorPaceOption(string Pace, int Kcal, int? GoalDay, DateOnly? GoalDate, decimal? EndWeightKg);

/// <summary>Revisión previa a un cambio de ritmo. Los bloqueos son códigos estables que la app traduce.</summary>
public sealed record MotorPaceReview(
    string Goal, int Ver, int Today, int FromDay, DateOnly FromDate, int FloorKcal,
    MotorPaceOption Current,
    MotorPaceOption? Faster, IReadOnlyList<string> FasterBlockers, int? FasterAvailableDay, DateOnly? FasterAvailableDate,
    MotorPaceOption? Slower, IReadOnlyList<string> SlowerBlockers,
    int AccelerationsUsed, int AccelerationsLimit, int AccelerationsWindowDays);

/// <summary>Cambio pedido por la persona. Debe nombrar el ritmo y la versión que revisó.</summary>
public sealed record MotorPaceChangeInput(string To, int Ver, bool Acknowledged);

public sealed partial class MotorPeople
{
    public Task<MotorPaceReview> ReviewPaceAsync(Guid id, CancellationToken ct) =>
        CalculateAsync(id, (view, calculation) => BuildPaceReview(view.Person, view.PaceChanges, calculation, ct), ct,
            operation: "pace");

    public async Task<MotorPaceReview> ChangePaceAsync(Guid id, MotorPaceChangeInput input, CancellationToken ct)
    {
        if (!input.Acknowledged) throw new MotorException("acknowledgement_required");
        var target = ParsePace(input.To) ?? throw new MotorException("invalid_request",
            issues: [new("invalid_field", "to")]);
        int? adjustments = null;
        var review = await store.InTransactionAsync(true, async token =>
        {
            var (subject, person, data) = await ReadInputsAsync(id, write: true, token);
            var now = clock.GetUtcNow();
            SyncCalendar(subject, person, now);
            var dto = ToPerson(subject, person, data, LocalDate(subject, now));
            RequirePlan(dto.Status);
            if (input.Ver != person.PlanVersion) throw new MotorException("version_conflict");
            var parameters = await ServingParamsAsync(person.Goal, now, token);
            var catalogs = await ServingCatalogsAsync(person.Goal, now, token);
            var calculation = Calculate(person, data, dto.Day, parameters, token, catalogs: catalogs);
            var before = BuildPaceReview(dto, data.PaceChanges, calculation, token);
            var (option, blockers) = before.Faster?.Pace == input.To ? (before.Faster, before.FasterBlockers)
                : before.Slower?.Pace == input.To ? (before.Slower, before.SlowerBlockers)
                : (null, (IReadOnlyList<string>)["unavailable_pace"]);
            if (option is null || blockers.Count > 0)
                throw new MotorException("pace_blocked", issues: [.. blockers.Select(code => new MotorErrorIssue(code, "pace"))]);

            var priorProfile = publication is not null ? RecordedProfile(person, data, dto.Day) : null;
            var change = new Motor365PaceChange
            {
                Id = Guid.NewGuid(), PersonId = person.PatientId, FromDay = before.FromDay, Goal = person.Goal,
                FromPace = calculation.Profile.PaceOn(before.FromDay), ToPace = target,
                PreviousKcal = before.Current.Kcal, NextKcal = option.Kcal,
                PreviousGoalDay = before.Current.GoalDay, NextGoalDay = option.GoalDay,
                PlanVersion = person.PlanVersion + 1, ActorUserId = actor.UserId, ChangedAt = now,
            };
            store.AddPaceChange(change);
            person.Pace = target;
            person.PlanVersion++;
            data = data with { PaceChanges = [.. data.PaceChanges, change] };
            adjustments = await PublishRevisionAsync(person, data, dto.Day, dto.Day, now, actor.UserId, token, priorProfile);
            Audit(person.PatientId, target > change.FromPace ? "person.pace.faster" : "person.pace.slower", now);
            var after = Calculate(person, data, dto.Day, parameters, token, catalogs: catalogs);
            return BuildPaceReview(dto with { Ver = person.PlanVersion }, data.PaceChanges, after, token);
        }, ct);
        EnqueueAfterWrite(id, adjustments);
        return review;
    }

    internal static MotorPaceReview BuildPaceReview(MotorPersonDto person, IReadOnlyList<Motor365PaceChange> saved,
        MotorCalculation calculation, CancellationToken ct)
    {
        var profile = calculation.Profile;
        var result = calculation.Result;
        var today = person.Day;
        var fromDay = Math.Min(today + 1, WellnessEngine.PlanLength);
        // Los límites miran todo lo guardado: rehacer el objetivo no devuelve aceleraciones ni acorta la espera.
        var steps = saved.Select(change => new WellnessPaceStep(change.FromDay, change.FromPace, change.ToPace)).ToArray();
        var pace = profile.PaceOn(fromDay);
        var floor = WellnessEngine.CalorieFloor(profile);
        var current = PaceOption(person, profile, result, pace, today, fromDay);
        var screeningFlagged = person.ParqA?.Contains((short?)1) == true || person.NqA?.Contains((short?)1) == true;

        MotorPaceOption? faster = null;
        var fasterBlockers = WellnessPacePolicy.AccelerationBlockers(new(profile.Goal, pace, today, profile.TargetWeightKg,
            result.TargetReached, result.Days[fromDay - 1].Mode, result.Days[today - 1].Paused, screeningFlagged, steps,
            profile.Logs)).ToList();
        if (WellnessPacePolicy.Faster(pace) is { } next && today < WellnessEngine.PlanLength)
        {
            faster = Project(next);
            if (faster.Kcal <= floor) fasterBlockers.Add("floor");
            else if (faster.Kcal >= current.Kcal) fasterBlockers.Add("no_effect");
        }

        MotorPaceOption? slower = null;
        var slowerBlockers = WellnessPacePolicy.SlowDownBlockers(pace, today, result.TargetReached);
        if (WellnessPacePolicy.Slower(pace) is { } previous && today < WellnessEngine.PlanLength)
            slower = Project(previous);

        var earliest = Math.Max(WellnessPacePolicy.EarliestAccelerationDay(steps),
            WellnessPacePolicy.LimitFreeDay(steps, today + 1) ?? 0);
        int? availableDay = fasterBlockers.Any(code => code is "too_early" or "cooldown" or "break" or "limit")
            ? AvailableDay(result, earliest, fromDay) : null;
        return new(person.Goal, person.Ver, today, fromDay, person.StartDate.AddDays(fromDay - 1), floor, current,
            faster, fasterBlockers, availableDay, availableDay is { } d ? person.StartDate.AddDays(d - 1) : null,
            slower, slowerBlockers, WellnessPacePolicy.AccelerationsUsed(steps, today + 1), WellnessPacePolicy.MaxAccelerations,
            WellnessPacePolicy.AccelerationWindowDays);

        MotorPaceOption Project(WellnessPace candidate)
        {
            var prospect = profile with { PaceChanges = [.. profile.PaceChanges, new(fromDay, candidate)] };
            var simulation = WellnessEngine.EvaluateRecordedTimeline(prospect, ct, includeProjections: true);
            return PaceOption(person, prospect, simulation, candidate, today, fromDay);
        }
    }

    // El motor solo sigue el historial si encadena ritmos y termina en el ritmo vigente del perfil.
    // Un objetivo nuevo o un ritmo editado en el formulario calcula el plan desde ese ritmo.
    private static WellnessProfile WithPaceHistory(WellnessProfile profile, Motor365Person person,
        IReadOnlyList<Motor365PaceChange> changes)
    {
        if (changes.Count == 0 || changes[^1].ToPace != person.Pace) return profile;
        for (var index = 0; index < changes.Count; index++)
        {
            var change = changes[index];
            if (change.Goal != person.Goal || (index > 0 && changes[index - 1].ToPace != change.FromPace)) return profile;
        }
        return profile with
        {
            Pace = changes[0].FromPace,
            PaceChanges = [.. changes.Select(change => new WellnessPaceChange(change.FromDay, change.ToPace))],
        };
    }

    private static MotorPaceOption PaceOption(MotorPersonDto person, WellnessProfile profile, WellnessSimulation simulation,
        WellnessPace pace, int today, int fromDay)
    {
        var goalDay = ReachDay(profile, simulation, today, out var endWeight);
        return new(Pace(pace), (int)simulation.Days[fromDay - 1].Targets.Kcal, goalDay,
            goalDay is { } day ? person.StartDate.AddDays(day - 1) : null,
            endWeight is { } kg ? Math.Round((decimal)kg, 1) : null);
    }

    // Proyección anclada al último peso medido: el modelo aporta la tendencia, no el punto de partida.
    private static int? ReachDay(WellnessProfile profile, WellnessSimulation simulation, int today, out double? endWeight)
    {
        endWeight = null;
        if (simulation.Days.Count < WellnessEngine.PlanLength) return null;
        var start = simulation.Days[today - 1];
        var anchor = profile.Logs.Where(entry => entry.Key <= today && entry.Value.MeasuredWeightKg.HasValue)
            .OrderByDescending(entry => entry.Key).Select(entry => entry.Value.MeasuredWeightKg).FirstOrDefault() ?? start.WeightKg;
        endWeight = anchor + (simulation.Days[^1].EndWeightKg - start.WeightKg);
        if (profile.TargetWeightKg is not { } target) return null;
        var gain = profile.Goal == WellnessGoal.GainMuscle;
        for (var day = today; day <= WellnessEngine.PlanLength; day++)
        {
            var projected = anchor + (simulation.Days[day - 1].EndWeightKg - start.WeightKg);
            if (gain ? projected >= target - .05 : projected <= target + .05) return day;
        }
        return null;
    }

    // Sin fecha cuando el plan termina antes de que vuelva a estar permitido.
    private static int? AvailableDay(WellnessSimulation result, int earliest, int fromDay)
    {
        var first = Math.Max(earliest, fromDay);
        if (first > WellnessEngine.PlanLength) return null;
        for (var day = first; day <= result.Days.Count; day++)
            if (result.Days[day - 1].Mode == WellnessMode.Main) return day;
        return first;
    }

    private static WellnessPace? ParsePace(string? value) => value switch
    {
        "s" => WellnessPace.Slow, "m" => WellnessPace.Moderate, "max" => WellnessPace.Maximum, _ => null,
    };
}
