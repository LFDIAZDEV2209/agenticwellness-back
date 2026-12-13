using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class VitaMotorMoodTests
{
    [Fact]
    public async Task MotorMoodCanBeReadWithoutLegacyCompletionsOnlyForItsOwnerDayAndEnrollment()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var day = new DateOnly(2026, 12, 12);
        var now = DateTimeOffset.UtcNow;
        var patient = Guid.NewGuid();
        var enrollment = Guid.NewGuid();
        var proposal = new VitaCaptureProposal(patient, Guid.NewGuid(), "vita_chat", "turn",
            new("record_checkin", null, null, null, now, null, null, null, null,
                new(enrollment, day, null, 4)), now.AddMinutes(5), Guid.NewGuid());
        await using (var db = new AppDbContext(options))
        {
            db.EmotionalRecords.Add(ProgramRepository.VitaMoodRecord(proposal));
            await db.SaveChangesAsync();
        }
        await using var read = new AppDbContext(options);
        var saved = await ProgramRepository.ReadVitaMoodAsync(read, patient, enrollment, day, default);
        Assert.Equal(4, saved!.Assessment.MoodScore);
        Assert.Null(saved.Assessment.Answers.SleepMinutes);
        Assert.Empty(read.TaskCompletions);
        Assert.Empty(read.XpLedgerEntries);
        Assert.Null(await ProgramRepository.ReadVitaMoodAsync(read, Guid.NewGuid(), enrollment, day, default));
        Assert.Null(await ProgramRepository.ReadVitaMoodAsync(read, patient, Guid.NewGuid(), day, default));
        Assert.Null(await ProgramRepository.ReadVitaMoodAsync(read, patient, enrollment, day.AddDays(1), default));
    }
}
