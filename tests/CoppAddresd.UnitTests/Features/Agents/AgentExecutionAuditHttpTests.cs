using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using CoppAddresd.Api;
using CoppAddresd.Application.Interfaces;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class AgentExecutionAuditHttpTests
{
    private const string LegacyRoute = "/api/v1/agents/executions";
    private const string AuditRoute = LegacyRoute + "/audit";
    private const string FirstExecution = "20000000-0000-4000-8000-000000000001";
    private const string DetailRoute = AuditRoute + "/" + FirstExecution;
    private const string FirstUser = "90000000-0000-4000-8000-000000000001";
    private const string Email = "persona-audit@example.test";
    private const string Phone = "+570000000001";
    private const string Name = "Persona Ficticia Auditoria";
    private const string Document = "documento-ficticio-8743";
    private const string ClinicalText = "frase clinica privada de prueba";
    private const string PrivateThread = "private-thread-123";
    private const string Scheme = "ExecutionAuditTest";
    private static readonly string TestHmacKey = Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    [Fact]
    public async Task Lista_y_detalle_serializan_solo_metadatos_y_el_mismo_seudonimo()
    {
        var upstream = new AuditUpstream();
        await using var host = Host(upstream);
        using var client = AuthorizedClient(host, "Agents.Audit");

        using var listResponse = await client.GetAsync(AuditRoute + "?limit=2&offset=5&status=completado&userId=" + FirstUser);
        var list = await ReadSuccessAsync(listResponse);
        Assert.Equal(new[] { "items", "limit", "offset", "total" }, PropertyNames(list));
        Assert.Equal(9, list.GetProperty("total").GetInt32());
        Assert.Equal(2, list.GetProperty("limit").GetInt32());
        Assert.Equal(5, list.GetProperty("offset").GetInt32());
        var items = list.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());

        var first = items[0];
        var pseudonym = first.GetProperty("subjectPseudonym").GetString();
        Assert.Equal("v1_da8eb566895ce9296e9ea6a9cef33e04816f4faaa876b1e26206e24b3130c510", pseudonym);
        Assert.Equal("completado", first.GetProperty("status").GetString());
        Assert.NotEqual(pseudonym, items[1].GetProperty("subjectPseudonym").GetString());
        Assert.Equal("desconocido", items[1].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("agentTypeId").ValueKind);
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("versionId").ValueKind);

        using var detailResponse = await client.GetAsync(DetailRoute);
        var detail = await ReadSuccessAsync(detailResponse);
        string[] expectedFields = [
            "agentTypeId", "bestEvaluation", "createdAt", "endedAt", "feedbackRating", "id",
            "latencyMs", "status", "subjectPseudonym", "tokensIn", "tokensOut", "versionId",
        ];
        Assert.Equal(expectedFields, PropertyNames(first));
        Assert.Equal(expectedFields, PropertyNames(items[1]));
        Assert.Equal(expectedFields, PropertyNames(detail));
        Assert.Equal(FirstExecution, detail.GetProperty("id").GetString());
        Assert.Equal(pseudonym, detail.GetProperty("subjectPseudonym").GetString());
        Assert.Equal(123, detail.GetProperty("latencyMs").GetInt32());

        var requests = upstream.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Equal("/api/v1/admin/executions", requests[0].AbsolutePath);
        var query = QueryHelpers.ParseQuery(requests[0].Query);
        Assert.Equal("2", query["limit"].ToString());
        Assert.Equal("5", query["offset"].ToString());
        Assert.Equal("completado", query["status"].ToString());
        Assert.False(query.ContainsKey("user_id"));
        Assert.Equal("/api/v1/admin/executions/" + FirstExecution, requests[1].AbsolutePath);
    }

    [Theory]
    [InlineData(AuditRoute, "Agents.View", HttpStatusCode.Forbidden)]
    [InlineData(DetailRoute, "Agents.View", HttpStatusCode.Forbidden)]
    [InlineData(AuditRoute, "unrelated", HttpStatusCode.Forbidden)]
    [InlineData(DetailRoute, "unrelated", HttpStatusCode.Forbidden)]
    [InlineData(AuditRoute, null, HttpStatusCode.Unauthorized)]
    [InlineData(DetailRoute, null, HttpStatusCode.Unauthorized)]
    public async Task Auditoria_sin_permiso_rechaza_antes_de_consultar_AI(
        string route, string? permission, HttpStatusCode expected)
    {
        var upstream = new AuditUpstream();
        await using var host = Host(upstream);
        using var client = AuthorizedClient(host, permission);

        using var response = await client.GetAsync(route);
        Assert.Equal(expected, response.StatusCode);
        AssertRedacted(await response.Content.ReadAsStringAsync());
        Assert.Empty(upstream.Requests);
    }

    [Theory]
    [InlineData(AuditRoute, "")]
    [InlineData(DetailRoute, "")]
    [InlineData(AuditRoute, "invalid-base64")]
    [InlineData(DetailRoute, "YQ==")]
    public async Task Auditoria_sin_clave_valida_devuelve_503_sin_consultar_AI(string route, string key)
    {
        var upstream = new AuditUpstream();
        await using var host = Host(upstream, key);
        using var client = AuthorizedClient(host, "Agents.Audit");

        using var response = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("AGENT_EXECUTION_AUDIT_UNAVAILABLE", body);
        AssertRedacted(body);
        if (key.Length > 0)
            Assert.DoesNotContain(key, body);
        Assert.Empty(upstream.Requests);
    }

    [Theory]
    [InlineData(AuditRoute, HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable)]
    [InlineData(DetailRoute, HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable)]
    [InlineData(DetailRoute, HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    public async Task Auditoria_devuelve_error_sin_reenviar_el_cuerpo_de_AI(
        string route, HttpStatusCode upstreamStatus, HttpStatusCode expected)
    {
        var upstream = new AuditUpstream(upstreamStatus);
        await using var host = Host(upstream);
        using var client = AuthorizedClient(host, "Agents.Audit");

        using var response = await client.GetAsync(route);
        Assert.Equal(expected, response.StatusCode);
        AssertRedacted(await response.Content.ReadAsStringAsync());
        Assert.Single(upstream.Requests);
    }

    [Theory]
    [InlineData("?limit=0")]
    [InlineData("?limit=101")]
    [InlineData("?offset=-1")]
    [InlineData("?status=invalid")]
    [InlineData("/invalid-id")]
    public async Task Auditoria_rechaza_parametros_invalidos(string suffix)
    {
        var upstream = new AuditUpstream();
        await using var host = Host(upstream);
        using var client = AuthorizedClient(host, "Agents.Audit");

        using var response = await client.GetAsync(AuditRoute + suffix);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task Monitoreo_previo_conserva_sus_rutas_permiso_y_contrato()
    {
        var upstream = new AuditUpstream();
        await using var host = Host(upstream, "");
        using var client = AuthorizedClient(host, "Agents.View");

        using var list = await client.GetAsync(LegacyRoute);
        using var detail = await client.GetAsync(LegacyRoute + "/" + FirstExecution);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Contains(FirstUser, await list.Content.ReadAsStringAsync());
        var body = await detail.Content.ReadAsStringAsync();
        Assert.Contains(FirstUser, body);
        Assert.Contains(ClinicalText, body);
        Assert.DoesNotContain("subjectPseudonym", body);
    }

    private static async Task<JsonElement> ReadSuccessAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        AssertRedacted(body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }

    private static string[] PropertyNames(JsonElement element) =>
        element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();

    private static void AssertRedacted(string body)
    {
        string[] sensitiveValues = [FirstUser, Email, Phone, Name, Document, ClinicalText, PrivateThread, TestHmacKey];
        foreach (var value in sensitiveValues)
            Assert.DoesNotContain(value, body);
    }

    private static HttpClient AuthorizedClient(WebApplicationFactory<ApiEntryPoint> host, string? permission)
    {
        var client = host.CreateClient();
        if (permission is not null)
            client.DefaultRequestHeaders.Authorization = new("Bearer", permission);
        return client;
    }

    private static WebApplicationFactory<ApiEntryPoint> Host(AuditUpstream upstream, string? hmacKey = null) =>
        new WebApplicationFactory<ApiEntryPoint>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("SkipDatabaseInitialization", "true");
            builder.UseSetting("Storage:SignatureKey", "synthetic-storage-key-for-execution-audit");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=1;Database=unused;Username=unused");
            builder.UseSetting("Jwt:Secret", "synthetic-jwt-secret-for-execution-audit");
            builder.UseSetting("Jwt:Issuer", "test");
            builder.UseSetting("AiService:BaseUrl", "http://ai.test");
            builder.UseSetting("AiService:ExecutionAuditHmacKey", hmacKey ?? TestHmacKey);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = Scheme;
                    options.DefaultChallengeScheme = Scheme;
                    options.DefaultForbidScheme = Scheme;
                }).AddScheme<AuthenticationSchemeOptions, TestAuth>(Scheme, _ => { });
                services.AddHttpClient(nameof(IAgentExecutionsQueryService))
                    .ConfigurePrimaryHttpMessageHandler(() => upstream);
            });
        });

    private sealed class TestAuth(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
                return Task.FromResult(AuthenticateResult.NoResult());

            var identity = new ClaimsIdentity([new Claim("permission", header["Bearer ".Length..])], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class AuditUpstream(HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public ConcurrentQueue<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue(uri);
            var first = Fixture(FirstExecution, FirstUser, "base", "completado");
            var second = Fixture("20000000-0000-4000-8000-000000000002", Email, Name, ClinicalText);
            object payload = uri.AbsolutePath.EndsWith("/executions", StringComparison.Ordinal)
                ? new { total = 9, items = new[] { first, second } }
                : first;
            return Task.FromResult(new HttpResponseMessage(statusCode) { Content = JsonContent.Create(payload) });
        }

        private static object Fixture(string id, string userId, string agentTypeId, string status) => new
        {
            id,
            thread_id = PrivateThread,
            agent_type_id = agentTypeId,
            version_id = id == FirstExecution ? "30000000-0000-4000-8000-000000000001" : Document,
            user_id = userId,
            status,
            latency_ms = 123,
            tokens_in = 11,
            tokens_out = 22,
            model = Email,
            error = Name,
            created_at = "2026-11-30T12:00:00Z",
            ended_at = "2026-11-30T12:00:01Z",
            feedback_rating = 5,
            best_evaluation = 0.8,
            feedback_comment = Phone,
            input = new { content = new[] { ClinicalText, Name, Phone, Document } },
            output = new { payload = new { email = Email, message = ClinicalText } },
            evaluations = new[] { new { evaluator = Name, metric = Document, score = 0.8, details = ClinicalText } },
            experiences = new[] { new { trigger = Document, response = ClinicalText, outcome = Phone, recurrence = 1 } },
        };
    }
}
