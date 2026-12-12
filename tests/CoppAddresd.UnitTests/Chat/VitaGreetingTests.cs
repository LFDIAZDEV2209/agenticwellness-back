using CoppAddresd.Application.Features.Chat;
using CoppAddresd.Application.Features.Wellness365;

namespace CoppAddresd.UnitTests.Chat;

public sealed class VitaGreetingTests
{
    [Theory]
    [InlineData(5, "Buenos días")]
    [InlineData(12, "Buenas tardes")]
    [InlineData(19, "Buenas noches")]
    public void UsesLocalTimeAndOnlyTodaysRemainingSteps(int hour, string hello)
    {
        var local = new DateTimeOffset(2026, 12, 12, hour, 0, 0, TimeSpan.FromHours(-5));
        var today = new ProtocolRewardDay(new(2026, 12, 12), new Dictionary<string, int> { ["emotional"] = 1 }, 0, false);
        Assert.Equal($"{hello}, soy Vita. ¿Repasamos el menú de hoy?", VitaGreeting.Render(local, today));
        Assert.Contains("cerraste", VitaGreeting.Render(local, today with { Closed = true }));
        Assert.Null(VitaGreeting.Render(local.AddDays(1), today));
    }
}
