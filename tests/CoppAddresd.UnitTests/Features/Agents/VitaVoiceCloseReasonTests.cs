using System.Security.Claims;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace CoppAddresd.UnitTests.Features.Agents;

/// <summary>El motivo de cierre se registra en códigos y nunca condiciona la revocación.</summary>
public sealed class VitaVoiceCloseReasonTests
{
    private sealed class Lines : ILogger<VitaVoiceSessionsController>
    {
        public List<string> All { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => All.Add(formatter(state, exception));
    }

    [Theory]
    [InlineData(null, null, "reason=app code=0")]
    [InlineData("user", null, "reason=user code=0")]
    [InlineData("agent", "1000", "reason=agent code=1000")]
    [InlineData("error", "1008", "reason=error code=1008")]
    [InlineData("texto privado\r\nfalso", "1008 privado", "reason=other code=0")]
    [InlineData("error", "-1", "reason=error code=0")]
    [InlineData("error", "99999", "reason=error code=0")]
    public async Task Cierre_RegistraSoloCodigosYSiempreRevoca(string? reason, string? code, string expected)
    {
        var owner = Guid.NewGuid();
        var ai = Substitute.For<IAiServiceClient>();
        var lines = new Lines();
        var controller = new VitaVoiceSessionsController(ai, lines)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, owner.ToString()), new Claim("aud", "app")], "test"))
                }
            }
        };

        var result = await controller.Revoke("session_one", CancellationToken.None, reason, code);

        Assert.IsType<NoContentResult>(result);
        await ai.Received(1).RevokeVoiceSessionAsync("session_one", owner.ToString(), Arg.Any<CancellationToken>());
        Assert.Equal($"vita_voice_closed {expected}", Assert.Single(lines.All));
    }
}
