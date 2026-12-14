using System.Security.Claims;
using System.Text.Json;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Features.Agents.Vita;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class VitaPatientCaptureTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly VitaCaptureData Water = new("record_water", null, null, null, Now,
        null, null, null, null, new(Guid.NewGuid(), new(2026, 12, 12), new("agua", AmountMl: 250), null));

    [Fact]
    public void WaterOnlyAcceptsTheIncrement()
    {
        VitaCaptureRules.Validate(Water, Now);
        foreach (var meal in new[] { new VitaMealCapture("agua", AmountMl: 0), new("agua", AmountMl: 5001),
            new("des", AmountMl: 250), new("agua", Calories: 32, AmountMl: 250) })
            Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(
                Water with { Program = Water.Program! with { Meal = meal } }, Now));
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(Water with { Tool = "record_meal" }, Now));
    }

    [Fact]
    public void SymptomAndSnoozeCannotBeUsedToRecordDoses()
    {
        var symptom = Water with { Tool = "record_symptom", Program = null, Symptom = "Cansancio", Severity = "mild" };
        VitaCaptureRules.Validate(symptom, Now);
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(symptom with { Severity = null }, Now));
        var snooze = Water with { Tool = "snooze_dose", Program = null, DoseId = Guid.NewGuid(),
            ScheduledAt = Now, SnoozeMinutes = 15 };
        VitaCaptureRules.Validate(snooze, Now);
        VitaCaptureRules.Validate(snooze with { SnoozeMinutes = 60 }, Now);
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(snooze with { SnoozeMinutes = 61 }, Now));
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(snooze with { Status = "taken" }, Now));
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(snooze with { SnoozeMinutes = 1 }, Now));
    }

    [Fact]
    public async Task ButtonUsesOriginalChannelAndTurnAndAuthenticatedOwnerOnly()
    {
        var sender = Substitute.For<ISender>();
        var tokens = Substitute.For<IVitaCaptureProposalTokens>();
        var id = Guid.NewGuid();
        var proposal = new VitaCaptureProposal(Guid.NewGuid(), id, "vita_voice", "first", Water, Now.AddMinutes(5), Guid.NewGuid());
        tokens.Unprotect("opaque").Returns(proposal);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            { ["Vita:CaptureEnabled"] = "true", ["Vita:InternalEnabled"] = "true" }).Build();
        using var services = new ServiceCollection().AddSingleton(tokens).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("aud", "app"),
                new Claim(ClaimTypes.NameIdentifier, id.ToString()) }, "test")) };
        var controller = new VitaController(sender, config) { ControllerContext = new() { HttpContext = context } };
        Assert.IsType<BadRequestResult>((await controller.ConfirmCapture(new("opaque", false), default)).Result);
        tokens.Unprotect("foreign").Returns(proposal with { UserId = Guid.NewGuid() });
        Assert.IsType<ForbidResult>((await controller.ConfirmCapture(new("foreign", true), default)).Result);
        Assert.Empty(sender.ReceivedCalls());
        await controller.ConfirmCapture(new("opaque", true), default);
        await sender.Received(1).Send(Arg.Is<ConfirmVitaCaptureCommand>(c => c.UserId == id &&
            c.Input.Channel == "vita_voice" && c.Input.TurnId == "first" && c.Input.Confirmed), Arg.Any<CancellationToken>());
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<VitaPatientConfirmation>(
            """{"proposalId":"opaque","confirmed":true,"userId":"spoof"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}
