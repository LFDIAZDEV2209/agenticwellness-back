using CoppAddresd.Application.DTOs.ProgramProgress;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Medications;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Entities.HealthTests;
using CoppAddresd.Domain.Entities.ProgramProgress;
using CoppAddresd.Domain.Enums.HealthTests;
using CoppAddresd.Domain.Enums.ProgramProgress;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class VitaNextStepTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 2, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 10);
    private readonly PatientProfile patient = new() { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Status = "Activo" };
    private readonly Guid enrollmentId = Guid.NewGuid();
    private readonly IHealthTestRepository tests = Substitute.For<IHealthTestRepository>();
    private readonly IProgramRepository programs = Substitute.For<IProgramRepository>();
    private readonly IVitaClinicalReader clinical = Substitute.For<IVitaClinicalReader>();
    private readonly IMotorDayCheckinReader motor = Substitute.For<IMotorDayCheckinReader>();
    private readonly IMedicationControlStore meds = Substitute.For<IMedicationControlStore>();
    private readonly GetVitaNextStepQueryHandler handler;

    public VitaNextStepTests()
    {
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(Now);
        var patients = Substitute.For<IPatientRepository>();
        patients.GetByUserIdAsync(patient.UserId!.Value, Arg.Any<CancellationToken>()).Returns(patient);
        var options = Substitute.For<IOptionsSnapshot<MedicationControlSettings>>();
        options.Value.Returns(new MedicationControlSettings { Enabled = true });
        meds.GetAccessAsync(patient.Id, Arg.Any<CancellationToken>()).Returns(new MedicationAccessDto(false, 0));
        tests.ListActiveAssignmentsByPatientAsync(patient.Id, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<HealthTestAssignment>());
        var medicationService = new MedicationControlService(meds, Substitute.For<IPatientScopeGuard>(), options, clock);
        handler = new GetVitaNextStepQueryHandler(new(patients, Substitute.For<ILegalConsentService>(), clock),
            programs, tests, clinical, medicationService, motor, clock, NullLogger<GetVitaNextStepQueryHandler>.Instance);
    }

    [Fact]
    public async Task NoPlanNoDueDoseNorValidAssignmentMeansNoSuggestion()
    {
        tests.ListActiveAssignmentsByPatientAsync(patient.Id, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new HealthTestAssignment { PatientId = patient.Id, AssignedAt = Now.UtcDateTime.AddDays(-2), ExpiresAt = Now.UtcDateTime },
            new HealthTestAssignment { PatientId = patient.Id, AssignedAt = Now.UtcDateTime.AddDays(-2), Status = HealthTestAssignmentStatus.completed },
            new HealthTestAssignment { PatientId = Guid.NewGuid(), AssignedAt = Now.UtcDateTime.AddDays(-2) }
        });
        var result = await Read();
        Assert.Equal("empty", result.Status);
        Assert.Null(result.Data);
        Assert.Empty(result.Actions);
    }

    [Theory]
    [InlineData(false, "log_weight")]
    [InlineData(true, "review_vitals_task")]
    public async Task WeightSuggestionUsesActualLocalDayAndDoesNotDuplicateAnExistingWeight(bool hasWeight, string expected)
    {
        SetPlan(new(TaskCode.vitals, "Vitals", "", 10, "Pending", null, null));
        var start = new DateTime(2026, 12, 10, 5, 0, 0, DateTimeKind.Utc);
        clinical.HasWeightAsync(patient.Id, start, Now.UtcDateTime, Arg.Any<CancellationToken>()).Returns(hasWeight);
        var result = await Read();
        Assert.Equal(Today, result.LocalDate);
        Assert.Equal(expected, Kind(result));
        Assert.Empty(result.Actions);
        await clinical.Received(1).HasWeightAsync(patient.Id, start, Now.UtcDateTime, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DueSupplementOnlySuggestsLoggingNotTakingAndSkipsFutureSnoozedOrTakenDoses()
    {
        var treatment = Guid.NewGuid();
        var safeDose = new MedicationDoseDto(Guid.NewGuid(), treatment, "PRIVATE", 500, "mg",
            Now.UtcDateTime.AddHours(-2), patient.Timezone, "pending", null, 1);
        meds.GetAccessAsync(patient.Id, Arg.Any<CancellationToken>()).Returns(new MedicationAccessDto(true, 1));
        meds.ReadCurrentDayAsync(patient.Id, Today, Arg.Any<TimeZoneInfo>(), Now, Arg.Any<CancellationToken>())
            .Returns(new MedicationCurrentDayDto(
                [new(treatment, null, "PRIVATE", "supplement", "active", "self", 1, Now.UtcDateTime.AddDays(-1),
                    500, "mg", "oral", "PRIVATE", [], patient.Timezone, Today, null)],
                [safeDose with { Id = Guid.NewGuid(), ScheduledAt = Now.UtcDateTime.AddHours(-3), Status = "taken" },
                 safeDose with { Id = Guid.NewGuid(), ScheduledAt = Now.UtcDateTime.AddHours(-4), SnoozedUntil = Now.UtcDateTime.AddMinutes(10) },
                 safeDose with { Id = Guid.NewGuid(), ScheduledAt = Now.UtcDateTime.AddHours(1) }, safeDose]));
        var result = await Read();
        Assert.Equal("log_supplement", Kind(result));
        Assert.Empty(result.Actions);
        var wire = result.Data!.Value.GetRawText();
        Assert.DoesNotContain("PRIVATE", wire);
        Assert.DoesNotContain("500", wire);
        Assert.DoesNotContain(safeDose.Id.ToString(), wire);
        await tests.DidNotReceive().ListActiveAssignmentsByPatientAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnavailableDoesNotReadAsNothingToDo()
    {
        tests.ListActiveAssignmentsByPatientAsync(patient.Id, Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException());
        var result = await Read();
        Assert.Equal("unavailable", result.Status);
        Assert.Null(result.Data);
        Assert.Empty(result.Actions);
    }

    [Theory]
    [InlineData(true, "ok")]
    [InlineData(false, "empty")]
    public async Task PaidMotorDayNeverFallsBackToLegacyTasks(bool pending, string status)
    {
        SetPlan(new(TaskCode.vitals, "Vitals", "", 10, "Pending", null, null));
        motor.ReadAsync(patient.Id, patient.UserId!.Value, Now, Arg.Any<CancellationToken>())
            .Returns(new MotorDayCheckin(7, pending));
        var result = await Read();
        Assert.Equal(status, result.Status);
        if (pending)
        {
            Assert.Equal("complete_checkin", Kind(result));
            Assert.Equal("pending_motor_checkin", result.Data!.Value.GetProperty("nextStep").GetProperty("basis").GetString());
        }
        await programs.DidNotReceive().GetActiveEnrollmentForPatientAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private void SetPlan(TodayTaskDto task)
    {
        programs.GetActiveEnrollmentForPatientAsync(patient.Id, Arg.Any<CancellationToken>())
            .Returns(new ProgramEnrollment { Id = enrollmentId, PatientId = patient.Id });
        programs.GetPatientLocalTodayAsync(enrollmentId, Arg.Any<CancellationToken>()).Returns(Today);
        programs.GetSnapshotAsync(enrollmentId, Today, Arg.Any<CancellationToken>()).Returns(new ProgramSnapshotDto(
            enrollmentId, new(Guid.NewGuid(), "program", "Programa", 12, 1, ProgramWeekStatus.Active,
                Today.AddDays(-3), Today.AddDays(3), 3, []),
            Today, [task], 0, true, 100, new(0, "Inicio", 100), new(0, 0, 0, 1m, null, 0), 7, []));
    }

    private Task<VitaContextDto> Read() => handler.Handle(new(patient.UserId!.Value), default);

    private static string? Kind(VitaContextDto result) => result.Data!.Value.GetProperty("nextStep").GetProperty("kind").GetString();
}
