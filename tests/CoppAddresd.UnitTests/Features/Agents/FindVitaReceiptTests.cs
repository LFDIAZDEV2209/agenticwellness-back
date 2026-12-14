using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Exceptions;
using FluentValidation;
using NSubstitute;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class FindVitaReceiptTests
{
    [Theory]
    [InlineData("vita_voice", false, -1)]
    [InlineData("vita_chat", false, 2)]
    [InlineData("vita_voice", true, 1)]
    [InlineData("vita_whatsapp", false, 1)]
    [InlineData("vita_chat", false, -6)]
    public async Task ReconcilesOnlyOwnerWithoutWriting(string channel, bool other, int minutes)
    {
        var owner = Guid.NewGuid();
        var patient = new PatientProfile { Id = Guid.NewGuid(), UserId = owner, Status = "Activo" };
        var patients = Substitute.For<IPatientRepository>();
        patients.GetByUserIdAsync(owner, Arg.Any<CancellationToken>()).Returns(patient);
        var consent = Substitute.For<ILegalConsentService>();
        var tokens = Substitute.For<IVitaCaptureProposalTokens>();
        var now = DateTimeOffset.UtcNow;
        var proposal = new VitaCaptureProposal(patient.Id, owner, channel, "turn",
            new("record_measurement", "weight", 72, "kg", now, null, null, null, null),
            now.AddMinutes(minutes), Guid.NewGuid());
        tokens.Unprotect("opaque").Returns(proposal);
        var store = Substitute.For<IVitaCaptureStore>();
        var receipt = new VitaCaptureReceiptDto(Guid.NewGuid(), "measurement", Guid.NewGuid());
        store.FindReceiptAsync(proposal, default).Returns(receipt);
        var handler = new FindVitaReceiptHandler(new(patients, consent, TimeProvider.System),
            tokens, store, TimeProvider.System);
        Task<VitaCaptureReceiptDto?> Run() => handler.Handle(new(other ? Guid.NewGuid() : owner, "opaque"), default);
        if (other || channel == "vita_whatsapp") await Assert.ThrowsAsync<ForbiddenException>(Run);
        else if (minutes < -5) await Assert.ThrowsAsync<ValidationException>(Run);
        else
        {
            Assert.Equal(receipt, await Run());
            await consent.Received().EnsureUserAsync(owner, "chat", default);
            if (channel == "vita_voice") await consent.Received().EnsureUserAsync(owner, "voice", default);
        }
        await store.DidNotReceiveWithAnyArgs().ConfirmAsync(null!, default);
    }
}
