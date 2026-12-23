using System.Security.Claims;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Features.Chat;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace CoppAddresd.UnitTests.Chat;

/// <summary>
/// Endpoint <c>POST /api/v1/chat/reports</c>: la identidad sale solo del JWT,
/// motivo y origen se normalizan a minúsculas, y el límite por hora responde 429.
/// </summary>
public sealed class ChatReportEndpointTests
{
    private static readonly Guid JwtUser = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static ChatController BuildController(IMediator mediator, string? jwtUserId)
    {
        return new ChatController(mediator, NullLogger<ChatController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = jwtUserId is null
                        ? new ClaimsPrincipal(new ClaimsIdentity())
                        : new ClaimsPrincipal(
                            new ClaimsIdentity(
                                [new Claim(ClaimTypes.NameIdentifier, jwtUserId)],
                                "test"
                            )
                        ),
                },
            },
        };
    }

    [Fact]
    public async Task ReportReply_DelegaAMediatRConUserIdDelJwtYValoresNormalizados()
    {
        var mediator = Substitute.For<IMediator>();
        ReportChatReplyCommand? captured = null;
        var createdId = Guid.NewGuid();
        mediator
            .Send(Arg.Any<ReportChatReplyCommand>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.Arg<ReportChatReplyCommand>();
                return new ReportChatReplyResult(createdId, false);
            });
        var controller = BuildController(mediator, JwtUser.ToString());

        var result = await controller.ReportReply(
            new ChatReportRequestDto("exec-1", " Offensive ", "no me gustó", "texto de Vita", "TEXT"),
            CancellationToken.None
        );

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(createdId, Assert.IsType<ChatReportCreatedDto>(ok.Value).Id);
        Assert.NotNull(captured);
        Assert.Equal(JwtUser, captured!.UserId);
        Assert.Equal("offensive", captured.Reason);
        Assert.Equal("text", captured.Source);
        Assert.Equal("exec-1", captured.ExecutionId);
        Assert.Equal("texto de Vita", captured.ReplyText);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("no-es-guid")]
    public async Task ReportReply_SinJwtValido_RetornaUnauthorizedSinLlamarAMediatR(string? jwtUserId)
    {
        var mediator = Substitute.For<IMediator>();
        var controller = BuildController(mediator, jwtUserId);

        var result = await controller.ReportReply(
            new ChatReportRequestDto(null, "other", null, "texto", "voice"),
            CancellationToken.None
        );

        Assert.IsType<UnauthorizedObjectResult>(result.Result);
        await mediator
            .DidNotReceiveWithAnyArgs()
            .Send(Arg.Any<ReportChatReplyCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReportReply_LimiteExcedido_Retorna429()
    {
        var mediator = Substitute.For<IMediator>();
        mediator
            .Send(Arg.Any<ReportChatReplyCommand>(), Arg.Any<CancellationToken>())
            .Returns(new ReportChatReplyResult(null, true));
        var controller = BuildController(mediator, JwtUser.ToString());

        var result = await controller.ReportReply(
            new ChatReportRequestDto("exec-1", "unsafe", null, "texto", "text"),
            CancellationToken.None
        );

        var status = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status429TooManyRequests, status.StatusCode);
        Assert.IsType<ProblemDetails>(status.Value);
    }
}
