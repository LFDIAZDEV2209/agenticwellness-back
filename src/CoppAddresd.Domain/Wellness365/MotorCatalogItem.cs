namespace CoppAddresd.Domain.Wellness365;

/// <summary>Ficha editorial de un catálogo del Motor 365.</summary>
public sealed class MotorCatalogItem
{
    public required string Kind { get; init; }
    public required string Code { get; init; }
    public required string ContentJson { get; set; }
    public Guid? MediaId { get; set; }
    public int Version { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; }
}
