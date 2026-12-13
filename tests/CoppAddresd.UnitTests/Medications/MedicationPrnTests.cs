using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Medications;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Exceptions;
using FluentValidation;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CoppAddresd.UnitTests.Medications;

public sealed class MedicationPrnTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 6, 0, 0, DateTimeKind.Utc);
    private static MedicationPrnRegimen Regimen() => new()
    {
        Id = Guid.NewGuid(), StartDate = new(2026, 12, 1), TimeZone = "America/Bogota",
        MinIntervalMinutes = 60, MaxPerDay = 2
    };

    [Fact]
    public void IntervalAppliesAcrossLocalMidnightAndOnBackfill()
    {
        var r = Regimen();
        var at = Now.AddMinutes(-50);
        Assert.NotEqual(PrnRules.LocalDay(r, at), PrnRules.LocalDay(r, at.AddMinutes(-20)));
        Assert.Throws<BusinessRuleViolationException>(() => PrnRules.Check(r, at, Now, at.AddMinutes(-20), null, 0));
        Assert.Throws<BusinessRuleViolationException>(() => PrnRules.Check(r, at, Now, null, at.AddMinutes(30), 1));
        PrnRules.Check(r, at, Now, at.AddMinutes(-60), null, 0);
        Assert.Throws<BusinessRuleViolationException>(() => PrnRules.Check(r, Now, Now, null, null, 2));
        Assert.Throws<ValidationException>(() => PrnRules.Check(r, Now.AddMinutes(1), Now, null, null, 0));
        r.EndDate = new(2026, 12, 12);
        Assert.Throws<ValidationException>(() => PrnRules.Check(r, Now, Now, null, null, 0));
    }

    [Theory]
    [InlineData("dosage")]
    [InlineData("scheduledAt")]
    [InlineData("slotId")]
    [InlineData("patientId")]
    public void PatientCannotOverridePrescriptionOrOwner(string field)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["clientRequestId"] = Guid.NewGuid(), ["occurredAt"] = Now, [field] = 1
        });
        Assert.Throws<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize<RecordPrnRequest>(json, System.Text.Json.JsonSerializerOptions.Web));
    }

    [Fact]
    public void PrescriptionRequiresClinicalLimitsAndValidZone()
    {
        var input = new CreatePrnRequest(Guid.NewGuid(), "Prueba", 1, "unidad", 30, 2, "UTC", new(2026, 1, 1));
        PrnRules.Validate(input);
        Assert.Throws<ValidationException>(() => PrnRules.Validate(input with { MinIntervalMinutes = 0 }));
        Assert.Throws<ValidationException>(() => PrnRules.Validate(input with { MaxPerDay = 0 }));
        Assert.Throws<ValidationException>(() => PrnRules.Validate(input with { Dosage = 0 }));
        Assert.Throws<ValidationException>(() => PrnRules.Validate(input with { TimeZone = "" }));
    }

    [Fact]
    public async Task ProposalResolvesOnlyOneOwnedPrescriptionAndNeverWrites()
    {
        var patient = Guid.NewGuid();
        var id = Guid.NewGuid();
        var opts = Substitute.For<IOptionsSnapshot<MedicationControlSettings>>();
        opts.Value.Returns(new MedicationControlSettings { Enabled = true });
        var store = Substitute.For<IMedicationControlStore>();
        store.IsActivePatientAsync(patient, default).Returns(true);
        store.GetAccessAsync(patient, default).Returns(new MedicationAccessDto(true, 0));
        var dto = new PrnDto(id, "Prueba", 1, "unidad", 30, 2, "UTC", new(2026, 1, 1), null, null);
        store.ListPrnAsync(patient, default).Returns(new[] { dto });
        var service = new MedicationControlService(store, Substitute.For<IPatientScopeGuard>(), opts, TimeProvider.System);
        var user = Guid.NewGuid();
        var patients = Substitute.For<IPatientRepository>();
        patients.GetByUserIdAsync(user, default).Returns(new PatientProfile { Id = patient, UserId = user, Status = "Activo" });
        var tokens = Substitute.For<IVitaCaptureProposalTokens>();
        tokens.Protect(Arg.Any<VitaCaptureProposal>()).Returns("opaque");
        var handler = new VitaCaptureHandlers(new(patients, Substitute.For<ILegalConsentService>(), TimeProvider.System),
            tokens, Substitute.For<IVitaCaptureStore>(), service, Substitute.For<ICacheService>(),
            TimeProvider.System, Substitute.For<IProgramRepository>());
        var command = new ProposeVitaCaptureCommand(user, new("record_prn_dose", "vita_chat", "turn",
            DateTimeOffset.UtcNow.AddSeconds(-1), PrnName: "prueba"));
        var result = await handler.Handle(command, default);
        Assert.Equal(id, result.Data.PrnRegimenId);
        await store.Received(1).ValidatePrnAsync(patient, id, Arg.Any<DateTime>(), default);
        await Assert.ThrowsAsync<ForbiddenException>(() => handler.Handle(command with { UserId = Guid.NewGuid() }, default));
        await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(
            command with { Input = command.Input with { PrnName = "Otra" } }, default));
        store.ListPrnAsync(patient, default).Returns(new[] { dto, dto with { Id = Guid.NewGuid() } });
        await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(command, default));
        Assert.DoesNotContain(store.ReceivedCalls(), c => c.GetMethodInfo().Name == "RecordPrnAsync");
    }

    [Fact]
    public void SignedDataCannotMixScheduledOrEditableDoseFields()
    {
        var data = new VitaCaptureData("record_prn_dose", null, null, null, Now, null, null, null, null,
            PrnName: "Prueba", PrnRegimenId: Guid.NewGuid());
        VitaCaptureRules.Validate(data, Now);
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(data with { Value = 2 }, Now));
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(data with { DoseId = Guid.NewGuid() }, Now));
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(data with { ScheduledAt = Now }, Now));
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(data with { PrnRegimenId = null }, Now));
    }
}
