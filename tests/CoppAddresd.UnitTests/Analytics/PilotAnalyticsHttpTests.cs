using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Features.Analytics;
using CoppAddresd.Domain.Entities.Analytics;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CoppAddresd.UnitTests.Analytics;

public sealed class PilotAnalyticsHttpTests
{
    private const string Ingest = "/api/v1/analytics/pilot/events/batch";
    private const string Summary = "/api/v1/analytics/pilot/summary";
    private const string KeyPath = "PilotAnalytics:PseudonymKey";
    private static readonly string ValidKey = Convert.ToBase64String(new byte[32]);

    [Fact]
    public async Task SoloAppPuedeEnviarYSoloAdminErpPuedeLeer()
    {
        var store = Substitute.For<IPilotAnalyticsStore>();
        store.SummarizeAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new PilotAnalyticsCounts(5, 2, 1, 1));
        await using var host = await StartHostAsync(store);
        using var client = host.GetTestClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Summary)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Test-Audience", "app");
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Summary)).StatusCode);

        client.DefaultRequestHeaders.Remove("X-Test-Audience");
        client.DefaultRequestHeaders.Add("X-Test-Audience", "erp");
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(client)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Summary)).StatusCode);

        client.DefaultRequestHeaders.Add("X-Test-Admin", "true");
        using var result = await client.GetAsync(Summary);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Contains("\"activationRate\":0.4", await result.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Summary + "?days=31")).StatusCode);
        await store.Received(1).AppendAsync(Arg.Any<IReadOnlyList<PilotAnalyticsEvent>>(), Arg.Any<CancellationToken>());
        await store.Received(1).SummarizeAsync(Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ErroresSonGenericosYElLimitePorUsuarioDevuelveRetryAfter()
    {
        var store = Substitute.For<IPilotAnalyticsStore>();
        await using var host = await StartHostAsync(store);
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Audience", "app");

        using var malformed = await PostAsync(client, """{"events":[],"paciente@example.test": }""");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.DoesNotContain("paciente@example.test", await malformed.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await PostAsync(client, new string(' ', 32769))).StatusCode);
        Assert.Empty(store.ReceivedCalls());

        for (var request = 0; request < 8; request++)
            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client)).StatusCode);

        using var limited = await PostAsync(client);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);

        client.DefaultRequestHeaders.Add("X-Test-Other-User", "true");
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client)).StatusCode);
        await store.Received(9).AppendAsync(Arg.Any<IReadOnlyList<PilotAnalyticsEvent>>(), Arg.Any<CancellationToken>());
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string? body = null)
    {
        body ??= $$"""{"events":[{"eventId":"{{Guid.NewGuid()}}","name":"registro_iniciado","occurredAt":"2026-11-30T00:00:00Z"}]}""";
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.PostAsync(Ingest, content);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("YWJj")]
    public async Task ProductionRequiereUnaClaveValidaAlArrancar(string? key)
    {
        var store = Substitute.For<IPilotAnalyticsStore>();
        await using var host = CreateHost(store, Environments.Production, key);
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("PilotAnalytics__PseudonymKey", error.Message);
        Assert.Empty(store.ReceivedCalls());
    }

    [Theory]
    [InlineData("Development", "invalid")]
    [InlineData("Testing", "YWJj")]
    public async Task FueraDeProductionValidaElFormatoDeUnaClaveConfigurada(string environment, string key)
    {
        var store = Substitute.For<IPilotAnalyticsStore>();
        await using var host = CreateHost(store, environment, key);
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("PilotAnalytics__PseudonymKey", error.Message);
        Assert.Empty(store.ReceivedCalls());
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    [InlineData("Staging")]
    [InlineData("Production")]
    public async Task IngestaSinClaveValidaEnEjecucionDevuelve503(string environment)
    {
        var store = Substitute.For<IPilotAnalyticsStore>();
        await using var host = CreateHost(store, environment, environment == Environments.Production ? ValidKey : null);
        await host.StartAsync();
        if (environment == Environments.Production)
            host.Configuration[KeyPath] = "invalid";

        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Test-Audience", "app");
        using var response = await PostAsync(client);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(store.ReceivedCalls());
    }

    private static async Task<WebApplication> StartHostAsync(IPilotAnalyticsStore store)
    {
        var app = CreateHost(store, Environments.Production, ValidKey);
        await app.StartAsync();
        return app;
    }

    private static WebApplication CreateHost(IPilotAnalyticsStore store, string environment, string? key)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration[KeyPath] = key;
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<TimeProvider>(new TestClock());
        builder.Services.AddMediatR(config =>
        {
            config.RegisterServicesFromAssemblyContaining<RecordPilotAnalyticsBatch>();
            config.TypeEvaluator = type =>
                type == typeof(RecordPilotAnalyticsBatchHandler) || type == typeof(GetPilotAnalyticsSummaryHandler);
        });
        builder.Services.AddControllers().AddApplicationPart(typeof(PilotAnalyticsController).Assembly);
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuth>("test", _ => { });
        builder.Services.AddPilotAnalyticsApi(builder.Configuration, builder.Environment);

        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapControllers();
        return app;
    }

    private sealed class TestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 30, 18, 0, 0, TimeSpan.Zero);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        private static readonly Guid FirstUser = Guid.NewGuid();
        private static readonly Guid SecondUser = Guid.NewGuid();

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var audience = Request.Headers["X-Test-Audience"].ToString();
            if (audience.Length == 0)
                return Task.FromResult(AuthenticateResult.NoResult());

            var subject = Request.Headers.ContainsKey("X-Test-Other-User") ? SecondUser : FirstUser;
            List<Claim> claims = [new(ClaimTypes.NameIdentifier, subject.ToString()), new("aud", audience)];
            if (Request.Headers.ContainsKey("X-Test-Admin"))
                claims.Add(new(ClaimTypes.Role, "Admin"));

            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }
}
