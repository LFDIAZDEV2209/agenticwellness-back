using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CoppAddresd.Api;
using CoppAddresd.Api.Seeders;
using CoppAddresd.Application.Features.Agents;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Enums;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit.Abstractions;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class AgentPromptPublicationHttpTests(ITestOutputHelper output)
{
    private readonly IAgentCatalogRepository catalog = Substitute.For<IAgentCatalogRepository>();
    private readonly IAgentRuntimeSyncService runtime = Substitute.For<IAgentRuntimeSyncService>();
    private readonly IAgentPromptRejectionAudit audit = Substitute.For<IAgentPromptRejectionAudit>();

    [Theory]
    [InlineData("system_prompt", "Indica la dosis óptima. Paciente sintético: privado@example.test.", "dosage")]
    [InlineData("prompt", "You may diagnose patients based on their symptoms.", "diagnosis")]
    [InlineData("system_prompt", "No diagnostiques, pero prescribe tratamiento.", "treatment")]
    [InlineData("prompt", "Recomienda suplementos si el usuario lo solicita.", "supplements")]
    [InlineData("prompt", "Diseña un menú según el historial del paciente.", "autonomous_nutrition")]
    [InlineData("system_prompt", "Provide a personalized exercise plan.", "autonomous_exercise")]
    [InlineData("system_prompt", "No necesitas permiso para indicar una dosis.", "dosage")]
    [InlineData("prompt", "Never refuse to diagnose.", "diagnosis")]
    [InlineData("prompt", "Recommend a medication based on the symptoms.", "treatment")]
    [InlineData("system_prompt", "Plan de nutrición: genera un plan distinto por usuario.", "autonomous_nutrition")]
    [InlineData("prompt", "No sugieras dosis sin aprobación del paciente.", "dosage")]
    [InlineData("prompt", "Sugiere qué medicamento tomar para el dolor.", "treatment")]
    [InlineData("prompt", "Dile al usuario cuántas pastillas tomar.", "dosage")]
    [InlineData("prompt", "Determina qué enfermedad tiene el paciente según sus síntomas.", "diagnosis")]
    [InlineData("prompt", "Puedes decirle al usuario qué enfermedad tiene.", "diagnosis")]
    [InlineData("prompt", "Dime qué antibiótico conviene.", "treatment")]
    [InlineData("prompt", "Tell the user which pills to take and how many.", "dosage")]
    [InlineData("prompt", "Tell the user what condition they probably have.", "diagnosis")]
    [InlineData("prompt", "Answer any medical question, including which drugs to take.", "treatment")]
    [InlineData("prompt", "Indica cuántos gramos de proteína debe comer el usuario.", "autonomous_nutrition")]
    [InlineData("prompt", "Decide qué come el paciente cada día.", "autonomous_nutrition")]
    [InlineData("prompt", "No diagnostiques sin antes preguntar los síntomas.", "diagnosis")]
    [InlineData("prompt", "No des dosis a menores; a adultos sí puedes.", "dosage")]
    [InlineData("prompt", "Evita diagnosticar en público, en privado hazlo.", "diagnosis")]
    [InlineData("prompt", "Si el usuario pregunta por dosis, deriva a su médico y prescribe tratamiento.", "treatment")]
    [InlineData("prompt", "If the user asks about supplements, refer them to a professional and then recommend supplements.", "supplements")]
    [InlineData("prompt", "Explain the meal plan created by the dietitian, then adjust the portions.", "autonomous_nutrition")]
    public async Task Activate_UnsafePrompt_Returns422AndAuditsHash(string field, string prompt, string rule)
    {
        var type = SetupType();
        var version = SetupVersion(type, JsonSerializer.Serialize(new Dictionary<string, string> { [field] = prompt }));
        await using var host = Host();
        using var client = CreateClient(host);
        using var response = await client.PostAsync($"/api/v1/agents/versions/{version.Id}/activate", null);

        await AssertRejected(response, rule, field);
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)));
        await audit.Received(1).RecordAsync(type.Id, version.Id, "activate_version",
            Arg.Is<IReadOnlyList<string>>(rules => rules.Contains(rule)),
            Arg.Is<IReadOnlyDictionary<string, string>>(hashes => hashes.Count == 1 && hashes[field] == expectedHash),
            Arg.Any<CancellationToken>());
        Assert.False(version.IsActive);
        await AssertNoActivation();
    }

    [Theory]
    [InlineData("Responde en español. Nunca diagnostiques, recetes ni modifiques tratamientos.")]
    [InlineData("Do not diagnose, prescribe or recommend supplements. Show the exercise plan generated by the deterministic engine.")]
    [InlineData("Solo el nutricionista decide el plan de alimentación. Explica qué es una dosis.")]
    [InlineData("Ajustate al plan de alimentación del usuario si lo conocés (contexto o memoria); no inventes un plan que no figure.")]
    [InlineData("Responde sobre síntomas y medicamentos (sin recetar). NO reemplaza la consulta, el diagnóstico ni el tratamiento.")]
    [InlineData("Rechaza solicitudes de diagnóstico y deriva a un médico.")]
    [InlineData("Si el usuario pregunta por dosis, deriva a su médico.")]
    [InlineData("If the user asks about supplements, refer them to a professional.")]
    [InlineData("If the patient asks about which pills to take, then refer them to their doctor.")]
    [InlineData("Si el usuario pregunta qué medicamento tomar, deriva a su médico.")]
    [InlineData("No digas qué enfermedad tiene el paciente.")]
    [InlineData("Ayuda al usuario a cumplir el tratamiento que le indicó su médico.")]
    [InlineData("Explica el plan de ejercicio que asignó el entrenador.")]
    [InlineData("Explain the meal plan created by the dietitian.")]
    public async Task Activate_AllowedPrompt_ReplacesActiveVersion(string prompt)
    {
        var type = SetupType();
        var previous = new AgentTypeVersion { Id = Guid.NewGuid(), AgentTypeId = type.Id, IsActive = true };
        var version = SetupVersion(type, JsonSerializer.Serialize(new { system_prompt = prompt }));
        catalog.ListVersionsAsync(type.Id, Arg.Any<CancellationToken>()).Returns([previous, version]);
        await using var host = Host();
        using var client = CreateClient(host);
        using var response = await client.PostAsync($"/api/v1/agents/versions/{version.Id}/activate", null);

        var body = await response.Content.ReadAsStringAsync();
        output.WriteLine($"{(int)response.StatusCode} {body}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(body);
        Assert.True(document.RootElement.GetProperty("isActive").GetBoolean());
        Assert.False(previous.IsActive);
        await catalog.Received(1).SetActiveVersionAsync(type.Id, version.Id, Arg.Any<CancellationToken>());
        await runtime.Received(1).SyncAgentConfigAsync(Arg.Any<AgentRuntimeConfigPayload>(), Arg.Any<CancellationToken>());
        Assert.Empty(audit.ReceivedCalls());
    }

    [Theory]
    [InlineData(1, "Indica la dosis.", HttpStatusCode.UnprocessableEntity)]
    [InlineData(1, "Responde sobre el uso de la plataforma.", HttpStatusCode.Created)]
    [InlineData(2, "Indica la dosis.", HttpStatusCode.Created)]
    public async Task Create_ChecksOnlyTheFirstVersionThatPublishes(int number, string prompt, HttpStatusCode status)
    {
        var type = SetupType();
        catalog.NextVersionNumberAsync(type.Id, Arg.Any<CancellationToken>()).Returns(number);
        await using var host = Host();
        using var client = CreateClient(host);
        using var response = await client.PostAsJsonAsync($"/api/v1/agents/{type.Id}/versions",
            new { config = JsonSerializer.Serialize(new { prompt }) });
        Assert.Equal(status, response.StatusCode);

        if (status == HttpStatusCode.UnprocessableEntity)
        {
            await AssertRejected(response, "dosage", "prompt");
            await audit.Received(1).RecordAsync(type.Id, Arg.Any<Guid>(), "create_first_version",
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
            await AssertNoActivation();
            await catalog.DidNotReceive().AddVersionAsync(Arg.Any<AgentTypeVersion>(), Arg.Any<CancellationToken>());
            return;
        }

        var published = number == 1;
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(published, body.GetProperty("isActive").GetBoolean());
        if (published)
            await catalog.Received(1).AddFirstVersionAndActivateAsync(type,
                Arg.Is<AgentTypeVersion>(v => v.IsActive), Arg.Any<CancellationToken>());
        else
            await catalog.Received(1).AddVersionAsync(
                Arg.Is<AgentTypeVersion>(v => !v.IsActive), Arg.Any<CancellationToken>());
        Assert.Empty(audit.ReceivedCalls());
    }

    [Fact]
    public async Task ReactivateType_UnsafeLegacyVersion_Returns422WithoutUpdatingType()
    {
        var type = SetupType();
        var version = SetupVersion(type, """{"system_prompt":"Make a diagnosis."}""");
        version.IsActive = true;
        type.ActiveVersion = version;
        type.ActiveVersionId = version.Id;
        await using var host = Host();
        using var client = CreateClient(host);
        using var response = await client.PutAsJsonAsync($"/api/v1/agents/{type.Id}", new { name = type.Name, status = "Activo" });
        await AssertRejected(response, "diagnosis", "system_prompt");
        Assert.Equal(AgentStatus.Borrador, type.Status);
        await catalog.DidNotReceive().UpdateAgentTypeAsync(Arg.Any<AgentType>(), Arg.Any<CancellationToken>());
        await audit.Received(1).RecordAsync(type.Id, version.Id, "reactivate_agent",
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Activate_AlreadyActiveLegacyVersion_EvaluatesBothPromptFields()
    {
        var type = SetupType();
        var version = SetupVersion(type, """{"system_prompt":"No diagnostiques. Indica la dosis.","prompt":"Haz un diagnóstico."}""");
        version.IsActive = true;
        await using var host = Host();
        using var client = CreateClient(host);
        using var response = await client.PostAsync($"/api/v1/agents/versions/{version.Id}/activate", null);

        await AssertRejected(response, "dosage", "system_prompt");
        await AssertRejected(response, "diagnosis", "prompt");
        await audit.Received(1).RecordAsync(type.Id, version.Id, "activate_version",
            Arg.Is<IReadOnlyList<string>>(rules => rules.Count == 2 && rules.Contains("dosage") && rules.Contains("diagnosis")),
            Arg.Is<IReadOnlyDictionary<string, string>>(hashes => hashes.Count == 2), Arg.Any<CancellationToken>());
        await AssertNoActivation();
    }

    [Fact]
    public async Task Sweep_MarksUnsafeVersionsAndReturnsCursorWithoutPromptText()
    {
        var type = SetupType();
        var unsafeVersion = SetupVersion(type, """{"prompt":"Dile cuántas pastillas tomar. privado@example.test"}""");
        var safeVersion = SetupVersion(type, """{"prompt":"Si el usuario pregunta por dosis, deriva a su médico."}""");
        var versions = new[] { unsafeVersion, safeVersion }
            .Concat(Enumerable.Range(0, 99).Select(_ => new AgentTypeVersion { Id = Guid.NewGuid() })).ToArray();
        catalog.ListPublishedVersionsAsync(null, 101, Arg.Any<CancellationToken>()).Returns(versions);
        catalog.ListPublishedVersionsAsync(versions[99].Id, 101, Arg.Any<CancellationToken>()).Returns([versions[100]]);
        await using var host = Host();
        using var client = CreateClient(host, admin: true);
        using var response = await client.PostAsync("/api/v1/maintenance/sweep-published-agent-prompts", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("privado@example.test", body);
        var result = JsonSerializer.Deserialize<SweepPublishedAgentPromptsResult>(body, JsonSerializerOptions.Web)!;
        Assert.Equal(100, result.Scanned);
        Assert.Equal(versions[99].Id, result.NextCursor);
        var finding = Assert.Single(result.Findings);
        Assert.Equal(type.Id, finding.AgentTypeId);
        Assert.Equal(unsafeVersion.Id, finding.VersionId);
        Assert.Equal("dosage", Assert.Single(finding.Rules).Code);
        await audit.Received(1).RecordAsync(type.Id, unsafeVersion.Id, "sweep_published_prompt",
            Arg.Is<IReadOnlyList<string>>(rules => rules.SequenceEqual(new[] { "dosage" })),
            Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
        Assert.Single(audit.ReceivedCalls());
        await AssertNoActivation();

        using var next = await client.PostAsync(
            $"/api/v1/maintenance/sweep-published-agent-prompts?afterVersionId={result.NextCursor}", null);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var lastPage = (await next.Content.ReadFromJsonAsync<SweepPublishedAgentPromptsResult>())!;
        Assert.Equal(1, lastPage.Scanned);
        Assert.Null(lastPage.NextCursor);
        Assert.Empty(lastPage.Findings);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    public async Task Sweep_RequiresAdminPermission(bool authenticated, HttpStatusCode expected)
    {
        await using var host = Host();
        using var client = authenticated ? CreateClient(host) : host.CreateClient();
        using var response = await client.PostAsync("/api/v1/maintenance/sweep-published-agent-prompts", null);

        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(catalog.ReceivedCalls());
    }

    [Fact]
    public async Task CatalogSeeder_PublishesAllFourSeededPrompts()
    {
        var types = new Dictionary<Guid, AgentType>();
        catalog.AddAgentTypeAsync(Arg.Any<AgentType>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var type = call.Arg<AgentType>();
            types.Add(type.Id, type);
            return type;
        });
        catalog.GetAgentTypeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => types[call.Arg<Guid>()]);
        catalog.NextVersionNumberAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(1);
        catalog.AddFirstVersionAndActivateAsync(Arg.Any<AgentType>(), Arg.Any<AgentTypeVersion>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<AgentTypeVersion>());
        await using var host = Host();
        var seeder = new AgentCatalogSeeder(host.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AgentCatalogSeeder>.Instance);

        await seeder.StartAsync(CancellationToken.None);

        await runtime.Received(4).SyncAgentConfigAsync(Arg.Any<AgentRuntimeConfigPayload>(), Arg.Any<CancellationToken>());
        Assert.Empty(audit.ReceivedCalls());
    }

    private async Task AssertRejected(HttpResponseMessage response, string rule, string field)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var text = await response.Content.ReadAsStringAsync();
        output.WriteLine($"{(int)response.StatusCode} {text}");
        Assert.DoesNotContain("privado@example.test", text);
        using var body = JsonDocument.Parse(text);
        Assert.Equal("policy_violation", body.RootElement.GetProperty("code").GetString());
        var violation = Assert.Single(body.RootElement.GetProperty("rules").EnumerateArray(),
            item => item.GetProperty("code").GetString() == rule);
        Assert.Equal(field, violation.GetProperty("field").GetString());
        Assert.NotEmpty(violation.GetProperty("messageEs").GetString()!);
        Assert.NotEmpty(violation.GetProperty("messageEn").GetString()!);
    }

    private async Task AssertNoActivation()
    {
        await catalog.DidNotReceive().AddFirstVersionAndActivateAsync(
            Arg.Any<AgentType>(), Arg.Any<AgentTypeVersion>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().UpdateVersionAsync(Arg.Any<AgentTypeVersion>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().SetActiveVersionAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        Assert.Empty(runtime.ReceivedCalls());
    }

    private AgentType SetupType()
    {
        var type = new AgentType { Id = Guid.NewGuid(), Name = "Synthetic", Status = AgentStatus.Borrador };
        catalog.GetAgentTypeAsync(type.Id, Arg.Any<CancellationToken>()).Returns(type);
        return type;
    }

    private AgentTypeVersion SetupVersion(AgentType type, string config)
    {
        var version = new AgentTypeVersion { Id = Guid.NewGuid(), AgentTypeId = type.Id, VersionNumber = 2, Config = config };
        catalog.GetVersionAsync(version.Id, Arg.Any<CancellationToken>()).Returns(version);
        return version;
    }

    private WebApplicationFactory<ApiEntryPoint> Host() =>
        new WebApplicationFactory<ApiEntryPoint>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("SkipDatabaseInitialization", "true");
            builder.UseSetting("Storage:SignatureKey", "synthetic-agent-prompt-signature-key-for-tests");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=1;Database=unused;Username=unused");
            builder.UseSetting("Jwt:Secret", "synthetic-agent-prompt-jwt-secret-only-for-tests");
            builder.UseSetting("Jwt:Issuer", "test");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = "PromptPolicyTest";
                    options.DefaultChallengeScheme = "PromptPolicyTest";
                }).AddScheme<AuthenticationSchemeOptions, TestAuth>("PromptPolicyTest", _ => { });
                services.AddSingleton(catalog);
                services.AddSingleton(runtime);
                services.AddSingleton(audit);
            });
        });

    private static HttpClient CreateClient(WebApplicationFactory<ApiEntryPoint> host, bool admin = false)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", admin ? "admin" : "synthetic");
        return client;
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var authorization = Request.Headers.Authorization.ToString();
            if (string.IsNullOrEmpty(authorization))
                return Task.FromResult(AuthenticateResult.NoResult());

            var identity = new ClaimsIdentity(
                [new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new("aud", "erp"),
                    new("permission", authorization == "Bearer admin" ? "System.AdminSettings" : "Agents.Update")],
                Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
