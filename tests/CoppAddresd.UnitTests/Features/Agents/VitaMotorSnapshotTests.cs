using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NSubstitute;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class VitaMotorSnapshotTests
{
    [Theory]
    [InlineData(12, 83)]
    [InlineData(6, 42)]
    public async Task OnlyMotorOwnerCanReadAfterTheLastLegacyDay(int weeks, int days)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppDbContext(options);
        var patient = Guid.NewGuid();
        var start = new DateOnly(2026, 1, 1);
        db.Motor365People.Add(new Motor365Person { PatientId = patient, StartDate = start });
        await db.SaveChangesAsync();
        var repository = new ProgramRepository(db, Substitute.For<IConfiguration>());
        var today = start.AddDays(days);
        Assert.Null(await repository.MotorSnapshotRowsAsync(patient, start, weeks, today.AddDays(-1), default));
        Assert.Null(await repository.MotorSnapshotRowsAsync(patient, start, weeks, start.AddDays(-1), default));
        Assert.Null(await repository.MotorSnapshotRowsAsync(Guid.NewGuid(), start, weeks, today, default));
        var rows = await repository.MotorSnapshotRowsAsync(patient, start, weeks, today, default);
        Assert.Equal(new[] { "nut", "emocional" }, rows!.Select(r => r.TaskCode));
        Assert.All(rows!, row =>
        {
            Assert.Equal(0, row.Points);
            Assert.Equal(today.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)today.DayOfWeek, row.Weekday);
            Assert.Null(row.RoutineId);
            Assert.Null(row.NutritionPlanId);
        });
        Assert.False(db.ChangeTracker.HasChanges());
    }
}
