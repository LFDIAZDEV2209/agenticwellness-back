using CoppAddresd.Application.Common;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Features.Notifications;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.UnitTests.VitaProactive;

public sealed class VitaDemoPushTests
{
    [Fact]
    public void OnlyListedDemoUsersAreEligible()
    {
        var user = Guid.NewGuid();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Medications:DemoReminderUserIds"] = user.ToString();
        Assert.False(VitaNudges.DemoPushAllowed(config, user));
        config["Medications:DemoRemindersOnly"] = "true";
        Assert.True(VitaNudges.DemoPushAllowed(config, user));
        Assert.False(VitaNudges.DemoPushAllowed(config, Guid.NewGuid()));
        config["Medications:DemoReminderUserIds"] = "invalid";
        Assert.False(VitaNudges.DemoPushAllowed(config, user));
    }

    [Fact]
    public void PushOnlyOptInNeverEnablesChatAndHonorsQuietHoursAndDailyLimit()
    {
        var now = DateTime.UtcNow;
        var pref = VitaProactiveBudgetTests.OptedIn();
        pref.Channels.Chat = false;
        var input = new VitaProactiveBudgetInput(VitaProactiveBudgetTests.Settings(), pref, C.PlanIdle, now,
            new(12,0), DateOnly.FromDateTime(now), [], 0, true, PushOnly: true);
        Assert.True(VitaProactiveBudget.Evaluate(input).Allowed);
        Assert.False(VitaProactiveBudget.Evaluate(input with { PushOnly = false }).Allowed);
        Assert.False(VitaProactiveBudget.Evaluate(input with { LocalTime = new(23,0) }).Allowed);
        Assert.False(VitaProactiveBudget.Evaluate(input with { LocalTime = new(7,0) }).Allowed);
        Assert.False(VitaProactiveBudget.Evaluate(input with { GlobalSentToday = 6 }).Allowed);
        pref.MaxPerDay = 1;
        Assert.False(VitaProactiveBudget.Evaluate(input with {
            RecentSent = [VitaProactiveBudgetTests.Sent(C.MeasureDue, now)] }).Allowed);
        pref.Channels.Push = false;
        pref.Channels.Chat = true;
        Assert.False(VitaProactiveBudget.Evaluate(input).Allowed);
    }

    [Theory]
    [InlineData("es", "¿Tienes un momento? Abre Vita para conversar.")]
    [InlineData("en", "Have a moment? Open Vita to catch up.")]
    public void LockScreenUsesOnlyNeutralCopyAndFixedDestination(string language, string text)
    {
        var id = Guid.NewGuid();
        var push = VitaNudges.NeutralPush(Guid.NewGuid(), id, C.PlanIdle, language);
        Assert.Equal(text, push.Body);
        Assert.Equal(text, push.EnglishBody);
        Assert.True(push.SkipChat);
        Assert.Equal("vita", push.Data!["destination"]);
        Assert.Equal(id.ToString(), push.Data["event_id"]);
        Assert.Equal("vita_proactive", push.Data["type"]);
        Assert.Equal(5, push.Data.Count);
    }

    [Fact]
    public async Task DispatchNeverTargetsTheWebDashboard()
    {
        var user = Guid.NewGuid();
        var devices = Substitute.For<IDeviceTokenRepository>();
        devices.GetByUserIdAsync(user, default).Returns(new[] {
            new DeviceToken { UserId = user, Platform = "ios", Token = "mobile" },
            new DeviceToken { UserId = user, Platform = "web", Token = "erp" }
        });
        var fcm = Substitute.For<IFcmClient>();
        fcm.SendAsync("mobile", "Vita", Arg.Any<string>(), Arg.Any<Dictionary<string,string>?>(), default)
            .Returns(new FcmSendResult(FcmSendStatus.Sent));
        var handler = new SendPushNotificationCommandHandler(devices, fcm, Substitute.For<IAiServiceClient>(),
            NullLogger<SendPushNotificationCommandHandler>.Instance);
        var result = await handler.Handle(VitaNudges.NeutralPush(user, Guid.NewGuid(), C.PlanIdle, "es"), default);
        Assert.Equal(1, result.SentCount);
        Assert.Equal(1, result.TokenCount);
        Assert.Single(fcm.ReceivedCalls());
    }

    [Fact]
    public void ActivityKitTokenIsHexWithVariableLength()
    {
        Assert.True(VitaActivitiesController.Valid("session-1", new string('a', 64)));
        Assert.True(VitaActivitiesController.Valid("session-2", new string('F', 80)));
        Assert.False(VitaActivitiesController.Valid("session", new string('x', 64)));
        Assert.False(VitaActivitiesController.Valid("session", new string('0', 65)));
        Assert.False(VitaActivitiesController.Valid("session", null));
        Assert.False(VitaActivitiesController.Valid("../other", new string('0', 64)));
    }
}
