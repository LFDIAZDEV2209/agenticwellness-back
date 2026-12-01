namespace CoppAddresd.Domain.Wellness365;

/// <summary>Una revisión del registro del equipo, independiente del cierre diario de la app.</summary>
public sealed class MotorStaffExerciseSession
{
    public Guid Id { get; init; }
    public Guid PersonId { get; init; }
    public int Day { get; init; }
    public DateOnly LocalDate { get; init; }
    public int Revision { get; init; }
    public int PlanVersion { get; init; }
    public Guid ActorUserId { get; init; }
    public Guid RequestId { get; init; }
    public string[] ExerciseIds { get; init; } = [];
    public int DurationMinutes { get; init; }
    public string[] Symptoms { get; init; } = [];
    public string? Reason { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}
