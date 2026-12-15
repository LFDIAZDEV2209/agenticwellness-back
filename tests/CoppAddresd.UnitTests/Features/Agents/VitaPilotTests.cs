using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class VitaPilotTests
{
    private static readonly PilotStep Home = new("navigate", "home");

    [Fact]
    public void BatchRequiresNegotiationAndUniqueOrdinaryContiguousProposals()
    {
        var water = new PilotStep("capture_proposal", ProposalId: "water", Kind: "record_water",
            Resumen: "Agua", Campos: System.Text.Json.JsonSerializer.SerializeToElement(new { amountMl = 500 }),
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(5), RequiresAdditionalConfirmation: false);
        var weight = water with { ProposalId = "weight", Kind = "record_measurement" };
        Assert.False(PilotRules.Valid([water, weight]));
        Assert.True(PilotRules.Valid([water, weight, Home], batch: true));
        Assert.False(PilotRules.Valid([water, Home, weight], batch: true));
        Assert.False(PilotRules.Valid([water, water], batch: true));
        Assert.False(PilotRules.Valid([water, weight with { ProposalId = "water" }], batch: true));
        Assert.False(PilotRules.Valid([water, weight with { RequiresAdditionalConfirmation = true }], batch: true));
    }

    [Fact]
    public void ClosedCatalogRejectsExcessAndExtraArguments()
    {
        Assert.False(PilotRules.Valid([]));
        Assert.False(PilotRules.Valid([null!]));
        Assert.True(PilotRules.Valid(Enumerable.Repeat(Home, 5).ToArray()));
        Assert.False(PilotRules.Valid(Enumerable.Repeat(Home, 6).ToArray()));
        Assert.False(PilotRules.Valid([Home, new("navigate", "book")]));
        Assert.False(PilotRules.Valid([new("tap", "save")]));
        Assert.False(PilotRules.Valid([Home with { ProposalId = "injected" }]));
        Assert.True(PilotRules.Valid([new("select_tab", Target: "nutrition.plan")]));
        Assert.False(PilotRules.Valid([new("tap", Target: "nutrition.plan")]));
        Assert.False(PilotRules.Valid([new("open", Target: "save")]));
    }

    [Fact]
    public async Task CursorRequiresMatchingRevisionAndMountAndRechecksConsent()
    {
        var user = Guid.NewGuid();
        var patients = Substitute.For<IPatientRepository>();
        patients.GetByUserIdAsync(user, default).Returns(new PatientProfile
            { Id = Guid.NewGuid(), UserId = user, Status = "Activo" });
        var consent = Substitute.For<ILegalConsentService>();
        var store = Substitute.For<IPilotStore>();
        PilotFrame? state = null;
        var key = PilotRules.Digest($"{user:N}:s");
        var unreadable = false;
        store.ReadAsync(key, default).Returns(_ =>
            unreadable ? throw new BusinessRuleViolationException(VitaPilot.SessionLost) : state);
        store.ReplaceAsync(key, Arg.Any<PilotFrame?>(), Arg.Any<PilotFrame>(), default)
            .Returns(call => { state = call.ArgAt<PilotFrame>(2); return true; });
        var pilot = new VitaPilot(new(patients, consent, TimeProvider.System),
            Substitute.For<IVitaCaptureProposalTokens>(), Substitute.For<MediatR.ISender>(),
            store, TimeProvider.System, NullLogger<VitaPilot>.Instance);
        var start = (await pilot.ExchangeAsync(user, new("s", "start", 0, "prof"), default))!;
        Assert.Null(await pilot.ExchangeAsync(user, new("s", "read", start.Revision), default));
        var publish = new PilotInput("s", "publish", start.Revision);
        var plan = (await pilot.ExchangeAsync(user, publish, default, [Home, new("navigate", "prof")]))!;
        var pushed = await pilot.ExchangeAsync(user, new("s", "events", start.Revision), default);
        Assert.Equal(plan, pushed);
        Assert.NotNull(pushed!.PublishedAtMs);
        await store.Received().WaitAsync(key, start.Revision, default);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => pilot.ExchangeAsync(user, publish, default, [Home]));
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            pilot.ExchangeAsync(user, new("s", "mounted", plan.Revision, "prof"), default));
        var mounted = (await pilot.ExchangeAsync(user, new("s", "mounted", plan.Revision, "home"), default))!;
        Assert.Equal(1, mounted.Index);
        var cancelled = await pilot.ExchangeAsync(user, new("s", "cancel", mounted.Revision, "home"), default);
        Assert.Empty(cancelled!.Steps);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            pilot.ExchangeAsync(user, new("s", "mounted", mounted.Revision, "prof"), default));
        await consent.Received(10).EnsureUserAsync(user, "voice", default);

        // Sesión ilegible: solo abrir de nuevo la reemplaza; lo demás avisa con un código propio.
        unreadable = true;
        foreach (var operation in new[] { "context", "events", "screen", "mounted" })
            Assert.Equal(VitaPilot.SessionLost, (await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
                pilot.ExchangeAsync(user, new("s", operation, cancelled.Revision, "home"), default))).Message);
        await store.DidNotReceive().DiscardUnreadableAsync(key, default);
        var reopened = await pilot.ExchangeAsync(user, new("s", "start", 0, "prof"), default);
        Assert.Equal("prof", reopened!.Screen);
        await store.Received(1).DiscardUnreadableAsync(key, default);
        // Una sesión caducada se comunica igual, en vez de dejar al piloto escuchando nada.
        (unreadable, state) = (false, null);
        Assert.Equal(VitaPilot.SessionLost, (await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            pilot.ExchangeAsync(user, new("s", "events", 5), default))).Message);
        Assert.Null(await pilot.ExchangeAsync(user, new("s", "context", 0), default));
    }
}
