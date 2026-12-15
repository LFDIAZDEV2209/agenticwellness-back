using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using CoppAddresd.Api;
using CoppAddresd.Api.BackgroundJobs;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Api.Internal;
using CoppAddresd.Application.Common;
using CoppAddresd.Application.DTOs.Ai;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Chat;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Exceptions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CoppAddresd.UnitTests.Features.Agents;

/// <summary>Etapas técnicas de voz que la API envía a AI. Sin red ni datos reales.</summary>
public sealed class VitaVoiceEventsTests
{
    private const string Token = "v1.synthetic-token.signature";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private sealed class Recorder : IVitaVoiceEvents
    {
        public List<VitaVoiceEventBatch> Batches { get; } = [];
        public void Emit(VitaVoiceEventBatch batch) => Batches.Add(batch);
    }

    private sealed class Ai(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private static readonly JsonElement Stages = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root(),
        "docs", "contracts", "vita-voice-events-v1.json"))).RootElement.GetProperty("stages");

    private static string Root()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "CoppAddresd.slnx"))) root = root.Parent;
        return root.FullName;
    }

    /// <summary>AI descarta lo que no esté en el catálogo: un código mal escrito se perdería en silencio.</summary>
    private static void AssertInCatalog(VitaVoiceEvent item)
    {
        var stage = Stages.GetProperty(item.Stage);
        string[] Values(string name) => stage.TryGetProperty(name, out var list)
            ? [.. list.EnumerateArray().Select(value => value.GetString()!)] : [];
        Assert.Contains("api", Values("sources"));
        Assert.Contains(item.Code, Values("ok").Concat(Values("fail")));
        if (item.Reason is not null) Assert.Contains(item.Reason, Values("reasons"));
    }

    private static async Task<VitaVoiceEventBatch> ProxyAsync(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> ai, string token = Token,
        string turn = "7", CancellationToken ct = default)
    {
        var services = new ServiceCollection();
        services.AddHttpClient("VitaVoice", client => client.BaseAddress = new Uri("http://ai.test"))
            .ConfigurePrimaryHttpMessageHandler(() => new Ai(ai));
        await using var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext();
        http.Request.Headers["X-Vita-Session"] = token;
        http.Request.Headers["X-Vita-Conversation"] = "conv_synthetic";
        http.Request.Headers["X-Vita-Turn"] = turn;
        var events = new Recorder();
        var controller = new VitaVoiceProxyController(provider.GetRequiredService<IHttpClientFactory>(),
            new ConfigurationBuilder().Build(), NullLogger<VitaVoiceProxyController>.Instance, events)
        { ControllerContext = new ControllerContext { HttpContext = http } };
        await controller.Stream(JsonDocument.Parse("{}").RootElement, ct);
        var batch = Assert.Single(events.Batches);
        Assert.Equal("api", batch.Source);
        AssertInCatalog(Assert.Single(batch.Events));
        return batch;
    }

    [Fact]
    public async Task Proxy_CompletedTurnCarriesTheSignedContextAndTheCounter()
    {
        var batch = await ProxyAsync((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("data: [DONE]\n\n", Encoding.UTF8, "text/event-stream") }));
        Assert.Equal((Token, 7), (batch.SessionToken, batch.ProviderTurn));
        Assert.Equal(("proxy", "completed", null), (batch.Events[0].Stage, batch.Events[0].Code, batch.Events[0].Reason));
        Assert.NotNull(batch.Events[0].ElapsedMs);
    }

    [Theory]
    [InlineData("""{"detail":[{"input":"dato del paciente"}]}""", "request_validation")]
    [InlineData("""{"detail":"voice_turn_conflict"}""", "voice_turn_conflict")]
    public async Task Proxy_RejectedTurnIsRecordedWithItsReasonAndNoContent(string body, string reason)
    {
        var batch = await ProxyAsync((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent(body) }));
        Assert.Equal(("upstream_rejected", reason), (batch.Events[0].Code, batch.Events[0].Reason));
        Assert.DoesNotContain("paciente", JsonSerializer.Serialize(batch));
    }

    [Fact]
    public async Task Proxy_ClientAbortIsRecordedWithItsPhase()
    {
        using var abort = new CancellationTokenSource();
        var batch = await ProxyAsync(async (_, ct) =>
        {
            abort.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }, ct: abort.Token);
        Assert.Equal(("client_aborted", "before_response"), (batch.Events[0].Code, batch.Events[0].Reason));
    }

    [Theory]
    [InlineData("frase con espacios", "7", 7)]
    [InlineData(Token, "frase", null)]
    public async Task Proxy_InvalidContextIsCountedWithoutCopyingIt(string token, string turn, int? expected)
    {
        var batch = await ProxyAsync((_, _) => throw new InvalidOperationException("No debe invocarse"), token, turn);
        Assert.Equal("invalid_context", batch.Events[0].Code);
        Assert.Equal(expected, batch.ProviderTurn);
        Assert.DoesNotContain("frase", JsonSerializer.Serialize(batch));
    }

    [Fact]
    public async Task Pilot_RecordsEachStepFromPublicationAndStaleRevisions()
    {
        var user = Guid.NewGuid();
        var patients = Substitute.For<IPatientRepository>();
        patients.GetByUserIdAsync(user, default).Returns(new PatientProfile
            { Id = Guid.NewGuid(), UserId = user, Status = "Activo" });
        var store = Substitute.For<IPilotStore>();
        PilotFrame? state = null;
        store.ReadAsync(Arg.Any<string>(), default).Returns(_ => state);
        store.ReplaceAsync(Arg.Any<string>(), Arg.Any<PilotFrame?>(), Arg.Any<PilotFrame>(), default)
            .Returns(call => { state = call.ArgAt<PilotFrame>(2); return true; });
        var events = new Recorder();
        var pilot = new VitaPilot(new(patients, Substitute.For<ILegalConsentService>(), TimeProvider.System),
            Substitute.For<IVitaCaptureProposalTokens>(), Substitute.For<MediatR.ISender>(),
            store, TimeProvider.System, NullLogger<VitaPilot>.Instance, events);

        var start = (await pilot.ExchangeAsync(user, new("s", "start", 0, "prof"), default))!;
        var plan = (await pilot.ExchangeAsync(user, new("s", "publish", start.Revision), default,
            [new("navigate", "home"), new("navigate", "prof")]))!;
        var first = (await pilot.ExchangeAsync(user, new("s", "mounted", plan.Revision, "home"), default))!;
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            pilot.ExchangeAsync(user, new("s", "mounted", plan.Revision, "home"), default));
        await pilot.ExchangeAsync(user, new("s", "read", 0), default);
        var second = (await pilot.ExchangeAsync(user, new("s", "mounted", first.Revision, "prof"), default))!;
        await pilot.ExchangeAsync(user, new("s", "cancel", second.Revision, "home"), default);

        Assert.All(events.Batches, batch => Assert.Equal(("api", "s", user), (batch.Source, batch.SessionId, batch.UserId)));
        var sent = events.Batches.Select(batch => Assert.Single(batch.Events)).ToList();
        Assert.All(sent, AssertInCatalog);
        Assert.Equal([("publish", "published", 0), ("mounted", "mounted", 0), ("mounted", "stale", 0),
            ("mounted", "mounted", 1), ("cancel", "cancelled", 0)], sent.Select(e => (e.Stage, e.Code, e.Seq)));
        Assert.Equal("home", sent[1].Screen);
        Assert.NotNull(sent[1].ElapsedMs);
        Assert.Null(sent[0].ElapsedMs);
    }

    [Theory]
    [InlineData(true, "context", "decrypt")]
    [InlineData(true, "screen", "decrypt")]
    [InlineData(false, "context", "store")]
    public async Task Pilot_UnreadableSessionIsRecordedAndStillFails(bool unreadable, string operation, string reason)
    {
        var user = Guid.NewGuid();
        var patients = Substitute.For<IPatientRepository>();
        patients.GetByUserIdAsync(user, default).Returns(new PatientProfile
            { Id = Guid.NewGuid(), UserId = user, Status = "Activo" });
        Exception failure = unreadable
            ? new BusinessRuleViolationException(VitaPilot.SessionLost) : new TimeoutException("dato privado");
        var store = Substitute.For<IPilotStore>();
        store.ReadAsync(Arg.Any<string>(), default).Returns(Task.FromException<PilotFrame?>(failure));
        var events = new Recorder();
        var pilot = new VitaPilot(new(patients, Substitute.For<ILegalConsentService>(), TimeProvider.System),
            Substitute.For<IVitaCaptureProposalTokens>(), Substitute.For<MediatR.ISender>(),
            store, TimeProvider.System, NullLogger<VitaPilot>.Instance, events);

        // La respuesta de la ruta no cambia: sale la misma excepción.
        Assert.Same(failure, await Record.ExceptionAsync(() =>
            pilot.ExchangeAsync(user, new("s", operation, 1, "home"), default)));
        var batch = Assert.Single(events.Batches);
        Assert.Equal(("s", user), (batch.SessionId, batch.UserId));
        var sent = Assert.Single(batch.Events);
        AssertInCatalog(sent);
        Assert.Equal(("pilot_context", "unavailable", reason), (sent.Stage, sent.Code, sent.Reason));
        Assert.DoesNotContain("privado", JsonSerializer.Serialize(batch));
    }

    [Theory]
    [InlineData("vita", 1)]
    [InlineData("legacy", 0)]
    public async Task SessionOpen_IsRecordedOnlyForVita(string mode, int expected)
    {
        var user = Guid.NewGuid();
        var patients = Substitute.For<IPatientRepository>();
        patients.GetByUserIdAsync(user, Arg.Any<CancellationToken>()).Returns(new PatientProfile
            { Id = Guid.NewGuid(), UserId = user, Status = "Activo" });
        var ai = Substitute.For<IAiServiceClient>();
        ai.CreateVoiceSessionAsync(Arg.Any<VoiceSessionInternalRequest>(), Arg.Any<CancellationToken>())
            .Returns(new VoiceSessionResponseDto("wss://secret", "agent", "conv", SessionId: "session-1",
                SessionToken: Token, RuntimeMode: mode));
        var events = new Recorder();
        await new VoiceSessionCommandHandler(ai, NullLogger<VoiceSessionCommandHandler>.Instance,
            new(patients, Substitute.For<ILegalConsentService>(), TimeProvider.System), events: events)
            .Handle(new VoiceSessionCommand(user.ToString(), null, null, Language: "es", SupportsVitaVoice: true), default);

        Assert.Equal(expected, events.Batches.Count);
        if (expected == 0) return;
        Assert.Equal(("session-1", user), (events.Batches[0].SessionId, events.Batches[0].UserId));
        AssertInCatalog(events.Batches[0].Events[0]);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(events.Batches));
    }

    [Fact]
    public async Task SessionClose_IsRecordedOnlyWhenAiConfirmsTheOwner()
    {
        var user = Guid.NewGuid();
        var ai = Substitute.For<IAiServiceClient>();
        var events = new Recorder();
        var controller = new VitaVoiceSessionsController(ai, events)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new(new ClaimsIdentity(
                [new(ClaimTypes.NameIdentifier, user.ToString()), new("aud", "app")], "test")) } }
        };
        Assert.IsType<NoContentResult>(await controller.Revoke("session-1", default));
        ai.RevokeVoiceSessionAsync("ajena", user.ToString(), default).Returns(Task.FromException(new AiServiceException(404, "no")));
        Assert.IsType<NotFoundResult>(await controller.Revoke("ajena", default));
        var batch = Assert.Single(events.Batches);
        Assert.Equal(("session-1", user), (batch.SessionId, batch.UserId));
        AssertInCatalog(Assert.Single(batch.Events));
    }

    private static VitaVoiceEventSender Sender(Ai ai, string? release = "f51b3ff0", TimeSpan? timeout = null)
    {
        var clients = Substitute.For<IHttpClientFactory>();
        clients.CreateClient(VitaVoiceEventSender.ClientName).Returns(_ =>
            new HttpClient(ai, disposeHandler: false) { BaseAddress = new Uri("http://ai.test"), Timeout = timeout ?? TimeSpan.FromMilliseconds(300) });
        return new(clients, Options.Create(new AiServiceSettings { InternalApiKey = "internal" }),
            new ConfigurationBuilder().AddInMemoryCollection([new("Vita:Release", release)]).Build(),
            NullLogger<VitaVoiceEventSender>.Instance);
    }

    private static VitaVoiceEventBatch Batch(int turn) =>
        new("api", [VitaVoiceEvent.New("proxy", "completed", elapsedMs: 12.9)], SessionToken: Token, ProviderTurn: turn);

    [Theory]
    [InlineData("f51b3ff0", true)]
    [InlineData("version de prueba", false)]
    [InlineData(null, false)]
    public async Task Sender_PostsTheContractWithTheInternalKey(string? release, bool sent)
    {
        var received = new TaskCompletionSource<(string Key, string Path, string Body)>();
        using var sender = Sender(new Ai(async (request, ct) =>
        {
            received.TrySetResult((request.Headers.GetValues("X-Internal-Key").Single(), request.RequestUri!.AbsolutePath,
                await request.Content!.ReadAsStringAsync(ct)));
            return new(HttpStatusCode.Accepted);
        }), release);
        await sender.StartAsync(default);
        sender.Emit(Batch(3));
        var (key, path, text) = await received.Task.WaitAsync(Limit);
        await sender.StopAsync(default);

        Assert.Equal(("internal", "/internal/vita/observability/events"), (key, path));
        using var body = JsonDocument.Parse(text);
        // AI rechaza cualquier propiedad que no conozca.
        string[] expected = ["events", "providerTurn", "sessionToken", "source"];
        Assert.Equal(sent ? [.. expected.Append("release").Order(StringComparer.Ordinal)] : expected,
            body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["code", "elapsedMs", "id", "seq", "stage"],
            body.RootElement.GetProperty("events")[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(12, body.RootElement.GetProperty("events")[0].GetProperty("elapsedMs").GetInt32());
    }

    [Theory]
    [InlineData("1.8.0")]
    [InlineData(null)]
    public async Task Sender_KeepsThePhoneReleaseApartFromItsOwn(string? release)
    {
        var received = new TaskCompletionSource<string>();
        using var sender = Sender(new Ai(async (request, ct) =>
        {
            received.TrySetResult(await request.Content!.ReadAsStringAsync(ct));
            return new(HttpStatusCode.Accepted);
        }));
        await sender.StartAsync(default);
        sender.Emit(new("app", [VitaVoiceEvent.New("card_shown", "shown")], SessionId: "s", UserId: Guid.NewGuid(), Release: release));
        using var body = JsonDocument.Parse(await received.Task.WaitAsync(Limit));
        await sender.StopAsync(default);
        Assert.Equal(release, body.RootElement.TryGetProperty("release", out var sent) ? sent.GetString() : null);
    }

    [Fact]
    public async Task Sender_SurvivesErrorsAndTimeoutsAndNeverBlocksTheCaller()
    {
        var turns = new ConcurrentQueue<int>();
        var lost = new TaskCompletionSource<int>();
        using var sender = Sender(new Ai(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var item = body.RootElement.GetProperty("events")[0];
            if (item.GetProperty("stage").GetString() == "capture")
            {
                lost.TrySetResult(item.GetProperty("amount").GetInt32());
                return new(HttpStatusCode.Accepted);
            }
            var turn = body.RootElement.GetProperty("providerTurn").GetInt32();
            turns.Enqueue(turn);
            if (turn == 1) throw new HttpRequestException("caída");
            if (turn == 2) return new(HttpStatusCode.ServiceUnavailable);
            if (turn == 3) await Task.Delay(Timeout.Infinite, ct);
            return new(HttpStatusCode.Accepted);
        }));
        // Sin nadie leyendo, la cola se llena y descarta: Emit vuelve siempre.
        for (var turn = 1; turn <= 2000; turn++) sender.Emit(Batch(turn));
        await sender.StartAsync(default);
        // 1488 no cupieron en la cola de 512 y tres fallaron al enviarse.
        Assert.Equal(1491, await lost.Task.WaitAsync(Limit));
        await sender.StopAsync(default);
        Assert.Equal([1, 2, 3, 4], turns.Take(4));
    }

    [Fact]
    public async Task Sender_KeepsTheLossReportUntilAiAcceptsIt()
    {
        var reports = new ConcurrentQueue<(string Id, int Amount)>();
        var accepted = new TaskCompletionSource();
        using var sender = Sender(new Ai(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var item = body.RootElement.GetProperty("events")[0];
            if (item.GetProperty("stage").GetString() != "capture")
                return new(body.RootElement.GetProperty("providerTurn").GetInt32() == 1
                    ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Accepted);
            reports.Enqueue((item.GetProperty("id").GetString()!, item.GetProperty("amount").GetInt32()));
            if (reports.Count == 1) return new(HttpStatusCode.ServiceUnavailable);
            accepted.TrySetResult();
            return new(HttpStatusCode.Accepted);
        }));
        for (var turn = 1; turn <= 3; turn++) sender.Emit(Batch(turn));
        await sender.StartAsync(default);
        await accepted.Task.WaitAsync(Limit);
        await sender.StopAsync(default);
        Assert.Equal(2, reports.Count);
        Assert.Equal(1, Assert.Single(reports.Distinct()).Amount);
    }

    [Fact]
    public async Task Sender_StopsWithoutWaitingForAi()
    {
        var sending = new TaskCompletionSource();
        using var sender = Sender(new Ai(async (_, ct) =>
        {
            sending.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new(HttpStatusCode.Accepted);
        }), timeout: Timeout.InfiniteTimeSpan);
        await sender.StartAsync(default);
        sender.Emit(Batch(1));
        await sending.Task.WaitAsync(Limit);
        await sender.StopAsync(default).WaitAsync(Limit);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Switch_RegistersTheSenderOnlyWhenEnabled(bool enabled)
    {
        await using var host = new WebApplicationFactory<ApiEntryPoint>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("SkipDatabaseInitialization", "true");
            builder.UseSetting("Storage:SignatureKey", "synthetic-signature-only-for-vita-http-tests");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=1;Database=unused;Username=unused");
            builder.UseSetting("Jwt:Secret", "synthetic-jwt-secret-only-for-vita-http-tests");
            builder.UseSetting("Jwt:Issuer", "synthetic-vita");
            builder.UseSetting("Vita:ObservabilityEnabled", enabled.ToString());
            builder.ConfigureServices(services =>
            {
                foreach (var hosted in services.Where(s => s.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)).ToList())
                    services.Remove(hosted);
            });
        });
        Assert.Equal(enabled, host.Services.GetService<IVitaVoiceEvents>() is VitaVoiceEventSender);
    }
}
