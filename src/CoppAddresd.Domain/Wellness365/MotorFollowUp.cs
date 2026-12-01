namespace CoppAddresd.Domain.Wellness365;

/// <summary>Registro privado del equipo, separado de las respuestas del motor y de la app.</summary>
public sealed class MotorFollowUp
{
    public Guid Id { get; init; }
    public Guid PersonId { get; init; }
    public Guid ActorUserId { get; init; }
    public Guid RequestId { get; init; }
    public required string Kind { get; init; }
    public required string Text { get; init; }
    public string? Channel { get; init; }
    public string? Outcome { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}
