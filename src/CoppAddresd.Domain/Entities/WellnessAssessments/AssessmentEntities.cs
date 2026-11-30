namespace CoppAddresd.Domain.Entities.WellnessAssessments;

public sealed class AssessmentCatalog
{
    public int Version { get; init; }
}

public sealed class AssessmentBattery
{
    public int Version { get; init; }
    public string Id { get; init; } = null!;
    public int Position { get; init; }
    public string TitleEs { get; init; } = null!;
    public string TitleEn { get; init; } = null!;
}

public sealed class AssessmentQuestion
{
    public int Version { get; init; }
    public string Id { get; init; } = null!;
    public string BatteryId { get; init; } = null!;
    public int Position { get; init; }
    public string TextEs { get; init; } = null!;
    public string TextEn { get; init; } = null!;
    public string Kind { get; init; } = null!;
    public string? ScreeningKey { get; init; }
}

public sealed class AssessmentAnswer
{
    public Guid PatientId { get; init; }
    public Guid OperationId { get; init; }
    public int Version { get; init; }
    public string QuestionId { get; init; } = null!;
    public int Revision { get; init; }
    public string Value { get; init; } = null!;
    public string Channel { get; init; } = null!;
    public DateTimeOffset AnsweredAt { get; init; }
}

public sealed class AssessmentPause
{
    public Guid PatientId { get; init; }
    public int Version { get; init; }
    public bool IsPaused { get; init; }
}
