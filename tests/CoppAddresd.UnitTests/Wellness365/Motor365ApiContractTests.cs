using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Common.Behaviors;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Domain.Wellness365;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Extensions;
using Microsoft.OpenApi.Models;
using Microsoft.OpenApi.Validations;
using NSubstitute;
using Swashbuckle.AspNetCore.Swagger;

namespace CoppAddresd.UnitTests.Wellness365;

public sealed class Motor365ApiContractTests
{
    private static readonly SymmetricSecurityKey SigningKey = new(new byte[32]);

    public static TheoryData<string, string, int[]> Operations => new()
    {
        { "/v1/people", "post", [200, 201, 400, 401, 403, 404, 409, 413, 415, 422, 500, 503] },
        { "/v1/people/{id}", "get", [200, 400, 401, 403, 404, 500, 503] },
        { "/v1/people/{id}", "put", [200, 400, 401, 403, 404, 409, 413, 415, 422, 500, 503] },
        { "/v1/people/{id}/plan", "get", [200, 400, 401, 403, 404, 409, 500, 503] },
        { "/v1/people/{id}/plan/{day}", "get", [200, 400, 401, 403, 404, 409, 422, 500, 503] },
        { "/v1/people/{id}/logs/{day}", "put", [200, 400, 401, 403, 404, 409, 413, 415, 422, 500, 503] },
        { "/v1/people/{id}/events", "get", [200, 400, 401, 403, 404, 409, 500, 503] },
        { "/v1/engine/params", "get", [200, 401, 403, 500, 503] },
        { "/v1/engine/params", "put", [200, 400, 401, 403, 409, 413, 415, 422, 500, 503] },
        { "/v1/catalog/foods", "get", [200, 401, 403, 409, 500, 503] },
        { "/v1/catalog/exercises", "get", [200, 401, 403, 409, 500, 503] },
        { "/v1/audit", "get", [200, 400, 401, 403, 500, 503] },
        { "/v1/health", "get", [200, 500, 503] },
    };

    [Fact]
    public async Task OpenApi_publica_las_13_operaciones_y_tipifica_cada_error()
    {
        await using var app = await HostAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/swagger/motor365/swagger.json");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var paths = json.RootElement.GetProperty("paths");
        Assert.Equal(13, paths.EnumerateObject().Sum(p => p.Value.EnumerateObject().Count()));
        Assert.Equal("bearer", json.RootElement.GetProperty("components").GetProperty("securitySchemes")
            .GetProperty("Bearer").GetProperty("scheme").GetString());
        foreach (var row in Operations)
        {
            var path = (string)row[0];
            var method = (string)row[1];
            var codes = (int[])row[2];
            var operation = paths.GetProperty(path).GetProperty(method);
            Assert.StartsWith("Motor365", operation.GetProperty("operationId").GetString());
            var responses = operation.GetProperty("responses");
            Assert.Equal(codes.Order(), responses.EnumerateObject().Select(r => int.Parse(r.Name)).Order());
            foreach (var code in codes)
            {
                var definition = responses.GetProperty(code.ToString());
                if (code >= 400)
                {
                    var schema = definition.GetProperty("content").GetProperty("application/json").GetProperty("schema");
                    Assert.Equal("#/components/schemas/MotorApiError", schema.GetProperty("$ref").GetString());
                }
            }
        }
        Assert.Empty(paths.GetProperty("/v1/health").GetProperty("get").GetProperty("security")[0].EnumerateObject());
    }

    [Fact]
    public async Task OpenApi_publicado_es_valido_y_coincide_con_el_documento_versionado()
    {
        await using var entryPoint = new WebApplicationFactory<CoppAddresd.Api.ApiEntryPoint>();
        await using var app = entryPoint.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("SkipDatabaseInitialization", "true");
            builder.UseSetting("Storage:SignatureKey", "synthetic-signature-only-for-motor365-contract");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=1;Database=unused;Username=unused");
            builder.UseSetting("Jwt:Secret", "synthetic-jwt-secret-only-for-motor365-contract");
            builder.UseSetting("Jwt:Issuer", "synthetic-motor365");
            builder.UseSetting("PilotAnalytics:PseudonymKey", Convert.ToBase64String(new byte[32]));
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        });
        using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var published = await client.GetStringAsync("/swagger/motor365/swagger.json");
        // Ruta que el ALB de producción sí envía a la API (solo reenvía /api/v1/*).
        var publishedUnderApi = await client.GetStringAsync("/api/v1/openapi/motor365.json");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(published), JsonNode.Parse(publishedUnderApi)),
            "/api/v1/openapi/motor365.json debe servir el mismo documento que /swagger/motor365/swagger.json.");
        var document = app.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("motor365");
        Assert.Empty(document.Validate(ValidationRuleSet.GetDefaultRuleSet()));

        var exportPath = Environment.GetEnvironmentVariable("COP_MOTOR365_OPENAPI_EXPORT");
        if (!string.IsNullOrEmpty(exportPath))
        {
            await File.WriteAllTextAsync(exportPath, published + Environment.NewLine);
            return;
        }

        var snapshot = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Wellness365", "openapi.json"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(snapshot), JsonNode.Parse(published)),
            "El OpenAPI publicado cambió. Si el cambio es intencional, actualiza docs/api/motor365/v1/openapi.json.");
    }

    [Theory]
    [InlineData("foods", "es", "es")]
    [InlineData("exercises", "en-US", "en")]
    public async Task Catalogo_sin_revision_vigente_publica_el_codigo_que_devuelve(string catalog, string acceptLanguage, string language)
    {
        await using var app = await HostAsync(contentUnavailable: true);
        using var client = app.GetTestClient();
        Authenticate(client, "app", null);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(acceptLanguage);
        using var response = await client.GetAsync($"/v1/catalog/{catalog}");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = Assert.IsType<MotorApiError>(await response.Content.ReadFromJsonAsync<MotorApiError>());
        Assert.Equal("plan_locked", error.Code);
        Assert.Equal(language == "es" ? error.Messages.Es : error.Messages.En, error.Message);
        Assert.Equal(language, Assert.Single(response.Content.Headers.ContentLanguage));
        Assert.Equal("content_review_unavailable", error.Status?.Code);
        Assert.Equal("plan_locked", app.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("motor365")
            .Paths[$"/v1/catalog/{catalog}"].Operations[OperationType.Get].Responses["409"].Description);
    }

    [Fact]
    public async Task Publicacion_previa_exige_revision_para_escribir_parametros()
    {
        await using var app = await HostAsync(contentUnavailable: true);
        using var client = app.GetTestClient();
        Authenticate(client, "erp", "Admin");
        using var response = await client.PutAsJsonAsync("/v1/engine/params", new { @params = new { } });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var error = Assert.IsType<MotorApiError>(await response.Content.ReadFromJsonAsync<MotorApiError>());
        Assert.Equal("content_review_required", error.Code);
        Assert.NotEqual(error.Messages.Es, error.Messages.En);
        Assert.Contains(error.Code, app.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("motor365")
            .Paths["/v1/engine/params"].Operations[OperationType.Put].Responses["409"].Description);
    }

    [Theory]
    [InlineData(null, null, "/v1/catalog/foods", 401)]
    [InlineData("app", null, "/v1/catalog/foods", 200)]
    [InlineData("app", "Admin", "/v1/engine/params", 403)]
    [InlineData("erp", "coach", "/v1/engine/params", 200)]
    [InlineData("erp", "Auditor", "/v1/engine/params", 403)]
    [InlineData("erp", "Auditor", "/v1/audit", 200)]
    [InlineData("erp", "coach", "/v1/audit", 403)]
    [InlineData(null, null, "/v1/health", 503)]
    public async Task Jwt_por_audiencia_y_rol(string? audience, string? role, string path, int status)
    {
        await using var app = await HostAsync();
        using var client = app.GetTestClient();
        if (audience is not null) Authenticate(client, audience, role);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US");
        using var result = await client.GetAsync(path);
        Assert.Equal(status, (int)result.StatusCode);
        if (status == 401) Assert.Contains(result.Headers.WwwAuthenticate, value => value.Scheme == "Bearer");
        if (status >= 400)
        {
            var body = Assert.IsType<MotorApiError>(await result.Content.ReadFromJsonAsync<MotorApiError>());
            Assert.Equal(body.Messages.En, body.Message);
            Assert.NotEqual(body.Messages.Es, body.Messages.En);
            Assert.False(string.IsNullOrWhiteSpace(body.TraceId));
        }
    }

    [Theory]
    [InlineData("Admin", 200)]
    [InlineData("coach", 403)]
    [InlineData("Auditor", 403)]
    public async Task Solo_roles_autorizados_escriben_parametros(string role, int status)
    {
        await using var app = await HostAsync();
        using var client = app.GetTestClient();
        Authenticate(client, "erp", role);
        using var response = await client.PutAsJsonAsync("/v1/engine/params", new { @params = new { } });
        Assert.Equal(status, (int)response.StatusCode);
    }

    [Fact]
    public async Task Enlace_http_y_validacion_MediatR_producen_el_mismo_error()
    {
        await using var app = await HostAsync();
        using var client = app.GetTestClient();
        Authenticate(client, "app", null);
        foreach (var day in new[] { "invalid", "366" })
        {
            using var response = await client.GetAsync($"/v1/people/{Guid.NewGuid()}/plan/{day}");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = Assert.IsType<MotorApiError>(await response.Content.ReadFromJsonAsync<MotorApiError>());
            Assert.Equal("invalid_request", error.Code);
            Assert.Equal("day", Assert.Single(error.Issues).Field);
        }
    }

    [Theory]
    [InlineData("person_not_found", 404)]
    [InlineData("plan_locked", 409)]
    [InlineData("submission_conflict", 409)]
    [InlineData("version_conflict", 409)]
    [InlineData("future_day", 422)]
    [InlineData("eligibility_required", 422)]
    [InlineData("invalid_parameters", 422)]
    [InlineData("service_unavailable", 503)]
    public void Excepciones_del_modulo_usan_codigos_estables(string code, int status)
    {
        var result = Motor365Errors.Map(new MotorException(code));
        Assert.Equal((code, status), (result.Code, result.Status));
        Assert.Equal("internal_error", Motor365Errors.Map(new Exception("internal credentials")).Code);
    }

    private static void Authenticate(HttpClient client, string audience, string? role)
    {
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, Guid.NewGuid().ToString()) };
        if (role is not null) claims.Add(new(ClaimTypes.Role, role));
        var jwt = new JwtSecurityToken("test", audience, claims, expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
    }

    private static async Task<WebApplication> HostAsync(bool contentUnavailable = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(Motor365Controller).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new()
            {
                ValidIssuer = "test", ValidAudiences = ["app", "erp"],
                IssuerSigningKey = SigningKey, ValidateIssuerSigningKey = true,
            };
        });
        builder.Services.AddMotor365Api();
        builder.Services.AddSingleton(TimeProvider.System);
        var store = Substitute.For<IMotor365Store>();
        store.InTransactionAsync(true, Arg.Any<Func<CancellationToken, Task<MotorParamsDto>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<MotorParamsDto>>>()(call.Arg<CancellationToken>()));
        store.ReadAuditAsync(1, 20, Arg.Any<CancellationToken>()).Returns(Array.Empty<MotorAuditEntry>());
        builder.Services.AddSingleton(store);
        var content = Substitute.For<IMotor365ContentStore>();
        content.HasPublishedAsync(Arg.Any<CancellationToken>()).Returns(contentUnavailable);
        IReadOnlyList<Motor365ParameterDraft> releases = contentUnavailable
            ? [new() { Area = "nutrition", EngineVersion = "previous", ParametersJson = "{}", Hash = "", Reason = "fixture" }]
            : [];
        content.PublishedContentAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(releases);
        builder.Services.AddSingleton(content);
        builder.Services.AddMediatR(cfg =>
        {
            cfg.RegisterServicesFromAssembly(typeof(GetMotorParams).Assembly);
            cfg.AddOpenBehavior(typeof(ValidationBehavior<,>));
        });
        builder.Services.AddValidatorsFromAssembly(typeof(GetMotorDayValidator).Assembly);
        builder.Services.AddSwaggerGen(options =>
        {
            Motor365Api.ConfigureMotor365OpenApi(options);
            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer" });
        });
        var app = builder.Build();
        app.UseSwagger();
        app.UseMiddleware<Motor365Errors>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }
}
