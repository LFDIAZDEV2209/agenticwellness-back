using CoppAddresd.Application.Features.Wellness365;

namespace CoppAddresd.Application.Features.Motor365;

public sealed record StaffExerciseItem(string Id, int Minutes, MotorText Description);
public sealed record StaffExercisePrescription(int Minutes, IReadOnlyList<StaffExerciseItem> Items);
public sealed record StaffExerciseAppLog(bool CompletedExercise, decimal Adherence, string[] Symptoms);
public sealed record StaffExerciseDay(int Day, int Today, DateOnly LocalDate, int PlanVersion,
    StaffExercisePrescription? Exercise, StaffExerciseAppLog? AppLog);
public sealed record StaffExerciseSession(Guid Id, int Day, DateOnly LocalDate, int Revision,
    string[] ExerciseIds, int DurationMinutes, string[] Symptoms, string? Reason, DateTimeOffset CreatedAt);
public sealed record StaffExerciseDayView(int Day, int Today, DateOnly LocalDate, int PlanVersion,
    StaffExercisePrescription? Exercise, StaffExerciseAppLog? AppLog,
    StaffExerciseSession? Session, IReadOnlyList<StaffExerciseSession> History);
public sealed record StaffExerciseSessionPage(IReadOnlyList<StaffExerciseSession> Items, int Page, bool HasNext);
public sealed record StaffExerciseSaveResult(StaffExerciseSession? Session = null, string? Conflict = null, bool Created = false);
public sealed record StaffExerciseInput(string[]? ExerciseIds, int DurationMinutes, string[]? Symptoms,
    int PlanVersion, int ExpectedRevision, string? Reason)
{
    private static readonly HashSet<string> AllowedSymptoms =
        new(["mareo", "hambre", "fatiga", "insomnio", "nauseas"], StringComparer.Ordinal);

    public StaffExerciseInput? Normalize()
    {
        if (DurationMinutes is < 1 or > 1440 || PlanVersion < 1 || ExpectedRevision is < 0 or >= int.MaxValue
            || ExerciseIds is not { Length: >= 1 and <= 60 }
            || ExerciseIds.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 100)
            || ExerciseIds.Distinct(StringComparer.Ordinal).Count() != ExerciseIds.Length
            || Symptoms is null || Symptoms.Length > AllowedSymptoms.Count
            || Symptoms.Any(x => x is null || !AllowedSymptoms.Contains(x)))
            return null;
        var reason = string.IsNullOrWhiteSpace(Reason) ? null : Reason.Trim();
        if (ExpectedRevision == 0 ? reason is not null : reason is not { Length: <= 500 })
            return null;
        return this with
        {
            ExerciseIds = ExerciseIds.Order(StringComparer.Ordinal).ToArray(),
            Symptoms = Symptoms.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Reason = reason,
        };
    }
}

public interface IStaffExerciseDayReader
{
    Task<StaffExerciseDay?> ReadAsync(Guid personId, int? day, CancellationToken ct);
}

public sealed class StaffExerciseDayReader(MotorPeople people, IWellnessPlanGate gate) : IStaffExerciseDayReader
{
    public async Task<StaffExerciseDay?> ReadAsync(Guid personId, int? day, CancellationToken ct)
    {
        if (await gate.CheckAsync(personId, ct) is not null) return null;
        try { return await people.ReadStaffExerciseDayAsync(personId, day, ct); }
        catch (MotorException ex) when (ex.Code is "plan_locked" or "no_plan" or "bad_day" or "future_day")
        { return null; }
    }
}

public interface IStaffExerciseSessionStore
{
    Task<StaffExerciseSessionPage> ListAsync(Guid personId, DateOnly? from, DateOnly? to, int page, CancellationToken ct);
    Task<IReadOnlyList<StaffExerciseSession>> HistoryAsync(Guid personId, int day, CancellationToken ct);
    Task<StaffExerciseSaveResult?> ReplayAsync(Guid personId, Guid actorId, Guid requestId, int day,
        StaffExerciseInput input, CancellationToken ct);
    Task<StaffExerciseSaveResult> WriteAsync(Guid personId, Guid actorId, Guid requestId, StaffExerciseDay day,
        StaffExerciseInput input, CancellationToken ct);
}
