using CoppAddresd.Application.Features.Chat;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace CoppAddresd.UnitTests.Chat;

/// <summary>
/// Reporte de respuestas de Vita (política de contenido generado por IA de
/// Google Play): validación del comando, deduplicación, límite por hora,
/// recorte de textos y que el texto/comentario nunca llegue a los logs.
/// </summary>
public sealed class ReportChatReplyCommandHandlerTests
{
    private static readonly Guid UserId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Messages.Add(formatter(state, exception));
    }

    private static (
        ReportChatReplyCommandHandler Handler,
        IChatReportRepository Repo,
        CapturingLogger<ReportChatReplyCommandHandler> Log,
        TimeProvider Clock
    ) Build()
    {
        var repo = Substitute.For<IChatReportRepository>();
        repo.AddAsync(Arg.Any<ChatMessageReport>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<ChatMessageReport>());
        var log = new CapturingLogger<ReportChatReplyCommandHandler>();
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
        return (new ReportChatReplyCommandHandler(repo, clock, log), repo, log, clock);
    }

    private static ReportChatReplyCommand Cmd(
        string? executionId = "exec-1",
        string reason = "offensive",
        string? comment = null,
        string replyText = "Respuesta de Vita",
        string source = "text"
    ) => new(UserId, executionId, reason, comment, replyText, source);

    [Fact]
    public async Task Handle_GuardaReporteConUsuarioDelComandoYTextosRecortados()
    {
        var (handler, repo, _, clock) = Build();

        var result = await handler.Handle(
            Cmd(comment: "  muy ofensiva  ", replyText: "  texto de Vita  ", executionId: " exec-1 "),
            CancellationToken.None
        );

        Assert.False(result.RateLimited);
        Assert.NotNull(result.Id);
        await repo.Received(1).AddAsync(
            Arg.Is<ChatMessageReport>(r =>
                r.UserId == UserId
                && r.ExecutionId == "exec-1"
                && r.Reason == "offensive"
                && r.Source == "text"
                && r.Comment == "muy ofensiva"
                && r.ReplyText == "texto de Vita"
                && r.Status == "open"
                && r.CreatedAt == clock.GetUtcNow()),
            Arg.Any<CancellationToken>()
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Handle_ComentarioVacioSeGuardaComoNull(string? comment)
    {
        var (handler, repo, _, _) = Build();

        await handler.Handle(Cmd(comment: comment), CancellationToken.None);

        await repo.Received(1).AddAsync(
            Arg.Is<ChatMessageReport>(r => r.Comment == null),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task Handle_SinExecutionId_NoBuscaDuplicadoYGuarda()
    {
        var (handler, repo, _, _) = Build();

        var result = await handler.Handle(Cmd(executionId: null), CancellationToken.None);

        Assert.NotNull(result.Id);
        await repo.DidNotReceiveWithAnyArgs()
            .FindDuplicateAsync(default, default!, default!, default);
        await repo.Received(1).AddAsync(
            Arg.Is<ChatMessageReport>(r => r.ExecutionId == null),
            Arg.Any<CancellationToken>()
        );
    }

    [Fact]
    public async Task Handle_ReporteDuplicado_DevuelveElExistenteSinGuardarNiContarLimite()
    {
        var (handler, repo, _, _) = Build();
        var existingId = Guid.NewGuid();
        repo.FindDuplicateAsync(UserId, "exec-1", "offensive", Arg.Any<CancellationToken>())
            .Returns(new ChatMessageReport { Id = existingId });

        var result = await handler.Handle(Cmd(), CancellationToken.None);

        Assert.Equal(existingId, result.Id);
        Assert.False(result.RateLimited);
        await repo.DidNotReceiveWithAnyArgs()
            .AddAsync(default!, default);
        await repo.DidNotReceiveWithAnyArgs()
            .CountSinceAsync(default, default, default);
    }

    [Fact]
    public async Task Handle_AlcanzaElLimitePorHora_DevuelveRateLimitedSinGuardar()
    {
        var (handler, repo, log, clock) = Build();
        repo.CountSinceAsync(UserId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(ReportChatReplyCommandHandler.MaxReportsPerHour);

        var result = await handler.Handle(Cmd(), CancellationToken.None);

        Assert.True(result.RateLimited);
        Assert.Null(result.Id);
        await repo.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
        await repo.Received(1).CountSinceAsync(
            UserId,
            clock.GetUtcNow().AddHours(-1),
            Arg.Any<CancellationToken>()
        );
        Assert.Single(log.Messages);
    }

    [Fact]
    public async Task Handle_JustoBajoElLimite_Guarda()
    {
        var (handler, repo, _, _) = Build();
        repo.CountSinceAsync(UserId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(ReportChatReplyCommandHandler.MaxReportsPerHour - 1);

        var result = await handler.Handle(Cmd(), CancellationToken.None);

        Assert.False(result.RateLimited);
        Assert.NotNull(result.Id);
    }

    [Fact]
    public async Task Handle_NoRegistraTextoNiComentarioEnLogs()
    {
        var (handler, _, log, _) = Build();

        await handler.Handle(
            Cmd(comment: "mi diabetes y mi nombre", replyText: "dato de salud sensible"),
            CancellationToken.None
        );

        Assert.NotEmpty(log.Messages);
        Assert.All(log.Messages, m =>
        {
            Assert.DoesNotContain("diabetes", m);
            Assert.DoesNotContain("sensible", m);
        });
    }

    // ── Validación ────────────────────────────────────────────────────────

    private static readonly ReportChatReplyCommandValidator Validator = new();

    [Fact]
    public void Validator_ComandoValido_Pasa()
    {
        Assert.True(Validator.Validate(Cmd(comment: "ok")).IsValid);
    }

    [Theory]
    [InlineData("offensive")]
    [InlineData("unsafe")]
    [InlineData("inaccurate")]
    [InlineData("other")]
    public void Validator_AceptaLosCuatroMotivos(string reason)
    {
        Assert.True(Validator.Validate(Cmd(reason: reason)).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("spam")]
    [InlineData("OFFENSIVE")]
    public void Validator_MotivoInvalido_Falla(string reason)
    {
        Assert.False(Validator.Validate(Cmd(reason: reason)).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("audio")]
    public void Validator_OrigenInvalido_Falla(string source)
    {
        Assert.False(Validator.Validate(Cmd(source: source)).IsValid);
    }

    [Fact]
    public void Validator_OrigenVoz_Pasa()
    {
        Assert.True(Validator.Validate(Cmd(source: "voice")).IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Validator_TextoDeRespuestaVacio_Falla(string replyText)
    {
        Assert.False(Validator.Validate(Cmd(replyText: replyText)).IsValid);
    }

    [Fact]
    public void Validator_TextoDeRespuestaEnElLimite_PasaYUnoMasFalla()
    {
        var max = ChatMessageReport.MaxReplyTextLength;

        Assert.True(Validator.Validate(Cmd(replyText: new string('a', max))).IsValid);
        Assert.False(Validator.Validate(Cmd(replyText: new string('a', max + 1))).IsValid);
    }

    [Fact]
    public void Validator_ComentarioEnElLimite_PasaYUnoMasFalla()
    {
        var max = ChatMessageReport.MaxCommentLength;

        Assert.True(Validator.Validate(Cmd(comment: new string('a', max))).IsValid);
        Assert.False(Validator.Validate(Cmd(comment: new string('a', max + 1))).IsValid);
    }

    [Fact]
    public void Validator_ExecutionIdDemasiadoLargo_Falla()
    {
        var tooLong = new string('x', ChatMessageReport.MaxExecutionIdLength + 1);

        Assert.False(Validator.Validate(Cmd(executionId: tooLong)).IsValid);
    }

    [Fact]
    public void Validator_UsuarioVacio_Falla()
    {
        var cmd = Cmd() with { UserId = Guid.Empty };

        Assert.False(Validator.Validate(cmd).IsValid);
    }
}
