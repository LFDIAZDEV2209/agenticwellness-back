namespace CoppAddresd.Application.Features.Chat;

public sealed record NudgeAction(string Type, string? Destination = null);
public sealed record NudgeDraft(string? Message = null, NudgeAction? Action = null);
public sealed record VitaNudge(Guid Id, string Message, NudgeAction? Action);

public sealed record NudgeInput(Guid UserId, string Screen, string Language, int Hour, int Day, int Streak,
    bool Closed, string[] Steps, string[] Meals, int WaterMl, int? WaterTargetMl,
    bool HasMenu, bool HasExercise, int Doses, bool Symptoms);

public interface IVitaNudges
{
    Task<VitaNudge?> ReadAsync(Guid user, string screen, CancellationToken ct);
}
