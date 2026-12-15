using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using CoppAddresd.Api;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Entities.HealthTests;
using CoppAddresd.Domain.Exceptions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class VitaApiHttpTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid PatientId = Guid.NewGuid();
    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var token = Request.Headers.Authorization.ToString();
            if (token is not ("Bearer synthetic-app" or "Bearer synthetic-erp")) return Task.FromResult(AuthenticateResult.NoResult());
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, UserId.ToString()),
                new("aud", token.EndsWith("app", StringComparison.Ordinal) ? "app" : "erp")], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
    private static WebApplicationFactory<ApiEntryPoint> Host(IProgramRepository programs, bool active = true,
        bool internalEnabled = true, ILegalConsentService? consent = null, IHealthTestRepository? tests = null,
        IVitaMotorReader? motor = null) =>
        new WebApplicationFactory<ApiEntryPoint>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing"); builder.UseSetting("SkipDatabaseInitialization", "true");
            builder.UseSetting("Storage:SignatureKey", "synthetic-vita-http-signature-only-for-tests");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=1;Database=unused;Username=unused");
            builder.UseSetting("Jwt:Secret", "synthetic-vita-jwt-secret-only-for-http-tests");
            builder.UseSetting("Jwt:Issuer", "test"); builder.UseSetting("AiService:InternalApiKey", "synthetic-ai-internal");
            builder.UseSetting("Vita:InternalEnabled", internalEnabled.ToString());
            builder.UseSetting("Medications:Enabled", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddAuthentication("VitaHttp").AddScheme<AuthenticationSchemeOptions, TestAuth>("VitaHttp", _ => { });
                services.Configure<AuthenticationOptions>(o => { o.DefaultAuthenticateScheme = "VitaHttp"; o.DefaultChallengeScheme = "VitaHttp"; o.DefaultForbidScheme = "VitaHttp"; });
                var patients = Substitute.For<IPatientRepository>();
                patients.GetByUserIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(new PatientProfile
                    { Id = PatientId, UserId = UserId, Status = active ? "Activo" : "Inactivo" });
                services.AddSingleton(patients); services.AddSingleton(programs);
                services.AddSingleton(consent ?? Substitute.For<ILegalConsentService>());
                services.AddSingleton(Substitute.For<IMotorDayCheckinReader>());
                services.AddSingleton(motor ?? Substitute.For<IVitaMotorReader>());
                if (tests is not null) services.AddSingleton(tests);
            });
        });

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("synthetic-erp", HttpStatusCode.Forbidden)]
    [InlineData("synthetic-app", HttpStatusCode.OK)]
    public async Task Publico_ExigeJwtApp(string? token, HttpStatusCode expected)
    {
        await using var host = Host(Substitute.For<IProgramRepository>()); using var client = host.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        using var result = await client.GetAsync("/api/v1/vita/me/context?scope=day");
        Assert.Equal(expected, result.StatusCode);
    }

    [Fact]
    public async Task UserIdAjenoEnQuery_SeIgnoraYSeResuelvePropietarioJwt()
    {
        var programs = Substitute.For<IProgramRepository>();
        await using var host = Host(programs); using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-app");
        using var result = await client.GetAsync($"/api/v1/vita/me/context?scope=day&userId={Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var body = await result.Content.ReadFromJsonAsync<VitaContextDto>(); Assert.Equal("empty", body!.Status);
        await programs.Received(1).GetActiveEnrollmentForPatientAsync(PatientId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScopeNoPermitido_FallaEnPipeline()
    {
        await using var host = Host(Substitute.For<IProgramRepository>()); using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-app");
        using var result = await client.GetAsync("/api/v1/vita/me/context?scope=administration");
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("wrong", HttpStatusCode.Unauthorized)]
    [InlineData("synthetic-ai-internal", HttpStatusCode.OK)]
    public async Task Interno_ExigeSuClaveAunqueHayaJwt(string? key, HttpStatusCode expected)
    {
        await using var host = Host(Substitute.For<IProgramRepository>()); using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-app");
        if (key is not null) client.DefaultRequestHeaders.Add("X-Internal-Key", key);
        using var result = await client.GetAsync($"/api/v1/internal/vita/context?userId={UserId}&scope=day");
        Assert.Equal(expected, result.StatusCode);
    }

    [Theory]
    [InlineData("plan_goal", "goal", "masa")]
    [InlineData("plan_pace", "paceNext", "max")]
    public async Task Motor_ConsultaInternaAcotada(string scope, string field, string expected)
    {
        var motor = Substitute.For<IVitaMotorReader>();
        motor.SettingsAsync(PatientId, UserId, Arg.Any<CancellationToken>())
            .Returns(new CoppAddresd.Application.Features.Motor365.MotorVitaSettings("masa", "s", "max"));
        await using var host = Host(Substitute.For<IProgramRepository>(), motor: motor);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Key", "synthetic-ai-internal");
        var result = await client.GetFromJsonAsync<VitaContextDto>(
            $"/api/v1/internal/vita/context?userId={UserId}&scope={scope}");
        Assert.Equal("ok", result!.Status);
        Assert.Empty(result.Actions);
        Assert.Equal(expected, result.Data!.Value.GetProperty(field).GetString());
        Assert.NotNull(result.ResourceVersion);
        await motor.Received(1).SettingsAsync(PatientId, UserId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("day", "program")]
    [InlineData("exercise", "exercise")]
    [InlineData("nutrition", "nutrition")]
    public async Task Motor_AgentReadsDay_AppOnlyValidatesAction(string scope, string destination)
    {
        var motor = Substitute.For<IVitaMotorReader>();
        var date = new DateOnly(2026, 12, 12);
        motor.ReadAsync(PatientId, UserId, scope, Arg.Any<CancellationToken>())
            .Returns(new VitaMotorPlan(40, date, "active", "phase", 3, "open", null, null,
                null, null, null, null, null));
        await using var host = Host(Substitute.For<IProgramRepository>(), motor: motor);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Key", "synthetic-ai-internal");
        var agent = await client.GetFromJsonAsync<VitaContextDto>(
            $"/api/v1/internal/vita/context?userId={UserId}&scope={scope}");
        Assert.Equal("ok", agent!.Status);
        Assert.Equal(40, agent.Data!.Value.GetProperty("day").GetInt32());
        Assert.Equal(destination, Assert.Single(agent.Actions).Destination);
        client.DefaultRequestHeaders.Remove("X-Internal-Key");
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-app");
        var app = await client.GetFromJsonAsync<VitaContextDto>(
            $"/api/v1/vita/me/context?scope={scope}&resourceVersion={agent.ResourceVersion}");
        Assert.Equal("ok", app!.Status);
        Assert.Equal(agent.ResourceVersion, app.ResourceVersion);
        Assert.Null(app.Data);
        Assert.Equal(Assert.Single(agent.Actions), Assert.Single(app.Actions));
        await motor.Received(2).ReadAsync(PatientId, UserId, scope, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PacienteInactivo_EnvelopeForbiddenCon403()
    {
        await using var host = Host(Substitute.For<IProgramRepository>(), active: false); using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-app");
        using var result = await client.GetAsync("/api/v1/vita/me/context?scope=day");
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("forbidden", (await result.Content.ReadFromJsonAsync<VitaContextDto>())!.Status);
    }

    [Fact]
    public async Task SiguientePasoInterno_SeLimitaATareaAsignadaYValidaVersion()
    {
        var tests = Substitute.For<IHealthTestRepository>();
        var id = Guid.NewGuid();
        tests.ListActiveAssignmentsByPatientAsync(PatientId, Arg.Any<CancellationToken>())
            .Returns(new[] { new HealthTestAssignment { Id = id, PatientId = PatientId, AssignedAt = DateTime.UnixEpoch } });
        var consent = Substitute.For<ILegalConsentService>();
        var programs = Substitute.For<IProgramRepository>();
        await using var host = Host(programs, consent: consent, tests: tests);
        using var client = host.CreateClient();
        var url = $"/api/v1/internal/vita/context?userId={UserId}&scope=next_step";
        using var unauthenticated = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        client.DefaultRequestHeaders.Add("X-Internal-Key", "synthetic-ai-internal");
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = (await response.Content.ReadFromJsonAsync<VitaContextDto>())!;
        var step = result.Data!.Value.GetProperty("nextStep");
        Assert.Equal("complete_assessment", step.GetProperty("kind").GetString());
        Assert.Equal("pending_assignment", step.GetProperty("basis").GetString());
        Assert.Empty(result.Actions);
        var wire = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(PatientId.ToString(), wire);
        Assert.DoesNotContain(id.ToString(), wire);

        using var stale = await client.GetAsync(url + "&resourceVersion=old");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Empty((await stale.Content.ReadFromJsonAsync<VitaContextDto>())!.Actions);
        await consent.Received(2).EnsureUserAsync(UserId, "chat", Arg.Any<CancellationToken>());
        await programs.DidNotReceive().GetActiveEnrollmentForPatientAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, HttpStatusCode.NotFound)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    public async Task SiguientePasoInterno_NoLeeDatosSinFeatureOConsentimiento(bool enabled, HttpStatusCode status)
    {
        var consent = Substitute.For<ILegalConsentService>();
        consent.EnsureUserAsync(UserId, "chat", Arg.Any<CancellationToken>())
            .ThrowsAsync(new AiConsentException("AI_CONSENT_REQUIRED", "chat", 403));
        var tests = Substitute.For<IHealthTestRepository>();
        await using var host = Host(Substitute.For<IProgramRepository>(), internalEnabled: enabled, consent: consent, tests: tests);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Internal-Key", "synthetic-ai-internal");
        using var response = await client.GetAsync($"/api/v1/internal/vita/context?userId={UserId}&scope=next_step");
        Assert.Equal(status, response.StatusCode);
        Assert.Empty(tests.ReceivedCalls());
    }
}
