namespace CoppAddresd.Domain.Entities;

public sealed class MedicationPrnRegimen
{
    public Guid Id { get; set; }
    public Guid PatientId { get; set; }
    public string Name { get; set; } = "";
    public decimal Dosage { get; set; }
    public string Unit { get; set; } = "";
    public int MinIntervalMinutes { get; set; }
    public int MaxPerDay { get; set; }
    public string TimeZone { get; set; } = "";
    public DateOnly StartDate { get; set; }
    public DateOnly? EndDate { get; set; }
    public string? Reason { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class MedicationPrnIntake
{
    public Guid Id { get; set; }
    public Guid PatientId { get; set; }
    public Guid RegimenId { get; set; }
    public DateTime OccurredAt { get; set; }
    public DateOnly LocalDate { get; set; }
    public string? Reason { get; set; }
    public Guid ActorId { get; set; }
    public DateTime RecordedAt { get; set; }
    public string Channel { get; set; } = "";
}
