using CoppAddresd.Infrastructure.Services;
using CoppAddresd.Application.Features.Chat;
using CoppAddresd.Api.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using MediatR;
using System.Security.Claims;

namespace CoppAddresd.UnitTests.Chat;

public sealed class VitaNudgeTests
{
    [Theory]
    [InlineData("home", true)]
    [InlineData("wellness-exercise", true)]
    [InlineData("https://invalid", false)]
    [InlineData("wellness-emergency", false)]
    public void OnlySupportedScreens(string screen, bool allowed) =>
        Assert.Equal(allowed, VitaNudges.Supported(screen));

    [Theory]
    [InlineData("home", "home")]
    [InlineData("diet", "wellness-diet")]
    [InlineData("exercise", "exercise")]
    [InlineData("protocol", "protocol")]
    [InlineData("profile", "profile")]
    [InlineData("prof", "profile")]
    public async Task RequiresAppAudienceAndUsesCallerOnly(string source, string module)
    {
        var service = Substitute.For<IVitaNudges>();
        var user = Guid.NewGuid();
        using var provider = new ServiceCollection().AddSingleton(service).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        var controller = new VitaController(Substitute.For<ISender>(), new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        Assert.IsType<ForbidResult>(await controller.Nudge("home", default));
        context.User = new ClaimsPrincipal(new ClaimsIdentity(new Claim[] {
            new("aud", "app"), new(ClaimTypes.NameIdentifier, user.ToString()) }, "test"));
        service.ReadAsync(user, module, Arg.Any<CancellationToken>()).Returns((VitaNudge?)null);
        Assert.True(VitaNudges.Supported(module));
        Assert.IsType<NoContentResult>(await controller.Nudge(source, default));
        await service.Received(1).ReadAsync(user, module, Arg.Any<CancellationToken>());
    }
}
