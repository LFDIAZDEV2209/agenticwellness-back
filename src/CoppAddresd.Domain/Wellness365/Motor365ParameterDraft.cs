namespace CoppAddresd.Domain.Wellness365;

/// <summary>Paquete inmutable de parámetros; la aprobación y la revocación conservan su propia evidencia.</summary>
public sealed class Motor365ParameterDraft
{
    public Guid Id { get; init; }
    public int BaseVersion { get; init; }
    public required string Area { get; init; }
    public string ContentKind { get; init; } = "parameters";
    public required string EngineVersion { get; init; }
    public required string ParametersJson { get; init; }
    public required string Hash { get; init; }
    public Guid CreatedBy { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public required string Reason { get; init; }
    public Guid? ReviewerId { get; set; }
    public Guid? LicenseId { get; set; }
    public string? LicenseNumber { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset? ValidUntil { get; set; }
    public string? ApprovalNotes { get; set; }
    public int? PublishedVersion { get; set; }
    public int? ContentVersion { get; set; }
    public Guid? PublishedBy { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public Guid? RevokedBy { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevocationReason { get; set; }
}
