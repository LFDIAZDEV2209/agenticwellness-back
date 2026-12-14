namespace CoppAddresd.Domain.Wellness365;

/// <summary>Cambio de ritmo confirmado por la persona. Rige desde <see cref="FromDay"/> y conserva los días previos.</summary>
public sealed class Motor365PaceChange
{
    public Guid Id { get; init; }
    public Guid PersonId { get; init; }
    public int FromDay { get; init; }
    public WellnessGoal Goal { get; init; }
    public WellnessPace FromPace { get; init; }
    public WellnessPace ToPace { get; init; }
    public int PreviousKcal { get; init; }
    public int NextKcal { get; init; }
    public int? PreviousGoalDay { get; init; }
    public int? NextGoalDay { get; init; }
    public int PlanVersion { get; init; }
    public Guid? ActorUserId { get; init; }
    public DateTimeOffset ChangedAt { get; init; }
}
