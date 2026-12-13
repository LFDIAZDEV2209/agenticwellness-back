using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Medications;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Exceptions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class VitaSymptomAccessTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task InternalProposalRequiresOwnerAndActiveAccessWithoutMobileSession(bool owner, bool active, bool enabled)
    {
        var user = Guid.NewGuid();
        var id = Guid.NewGuid();
        var patients = Substitute.For<IPatientRepository>();
        patients.GetByUserIdAsync(user, default).Returns(new PatientProfile
            { Id = id, UserId = owner ? user : Guid.NewGuid(), Status = "Activo" });
        var consent = Substitute.For<ILegalConsentService>();
        var tokens = Substitute.For<IVitaCaptureProposalTokens>();
        tokens.Protect(Arg.Is<VitaCaptureProposal>(p => p.PatientId == id && p.UserId == user)).Returns("opaque");
        var scope = Substitute.For<IPatientScopeGuard>();
        var store = Substitute.For<IMedicationControlStore>();
        store.IsActivePatientAsync(id, default).Returns(active);
        store.GetAccessAsync(id, default).Returns(new MedicationAccessDto(enabled, 0));
        var options = Substitute.For<IOptionsSnapshot<MedicationControlSettings>>();
        options.Value.Returns(new MedicationControlSettings { Enabled = true });
        var handler = new VitaCaptureHandlers(new(patients, consent, TimeProvider.System), tokens,
            Substitute.For<IVitaCaptureStore>(), new(store, scope, options, TimeProvider.System),
            Substitute.For<ICacheService>(), TimeProvider.System, Substitute.For<IProgramRepository>());
        var command = new ProposeVitaCaptureCommand(user, new("record_symptom", "vita_chat", "turn",
            DateTimeOffset.UtcNow.AddSeconds(-1), Symptom: "cansancio", Severity: "mild"));
        if (owner && active && enabled)
        {
            Assert.Equal("opaque", (await handler.Handle(command, default)).Token);
            await consent.Received().EnsureUserAsync(user, "chat", default);
        }
        else
        {
            await Assert.ThrowsAsync<ForbiddenException>(() => handler.Handle(command, default));
            tokens.DidNotReceive().Protect(Arg.Any<VitaCaptureProposal>());
        }
        Assert.Empty(scope.ReceivedCalls());
    }
}
