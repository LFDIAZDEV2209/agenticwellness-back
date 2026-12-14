using CoppAddresd.Application.Features.Medications;

namespace CoppAddresd.UnitTests.Medications;

public sealed class VitaReminderTests
{
    private static readonly DateTime Now = new(2026, 12, 14, 5, 5, 0, DateTimeKind.Utc);
    private static MedicationDoseDto Dose(int minutes, string status = "pending") =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Prueba", 1, "unidad", Now.AddMinutes(minutes),
            "America/Bogota", status, null, 0);

    [Fact]
    public void NearestDueAcrossMidnightIgnoresTakenAndFuture()
    {
        var due = Dose(-10);
        var next = Dose(1);
        var result = MedicationSnooze.Select([next, Dose(-80), due, Dose(-1, "taken")], Now, "America/Bogota");
        Assert.Equal(due.Id, result.DoseId);
        Assert.Equal(next.ScheduledAt, result.NextAt);
        Assert.Equal("pending", result.State);
    }

    [Fact]
    public void NoEligibleDoseReturnsNextWithoutChoosingIt()
    {
        var next = Dose(180);
        var result = MedicationSnooze.Select([Dose(-101), Dose(5, "cancelled"), Dose(240), next], Now, "UTC");
        Assert.Null(result.DoseId);
        Assert.Equal(next.ScheduledAt, result.NextAt);
        Assert.Equal("none", result.State);
        Assert.Null(MedicationSnooze.Select([], Now, "UTC").NextAt);
        Assert.Equal("ambiguous", MedicationSnooze.Select([Dose(-1), Dose(-1)], Now, "UTC").State);
    }
}
