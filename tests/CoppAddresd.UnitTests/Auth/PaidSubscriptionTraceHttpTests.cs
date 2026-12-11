using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CoppAddresd.Auth.Constants;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace CoppAddresd.UnitTests.Auth;

public sealed class PaidSubscriptionTraceHttpTests
{
    private const string Endpoint = "/api/auth/erp/subscriptions";
    private const string Issuer = "paid-subscription-trace-test";
    private readonly string _signingKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    [Theory]
    [InlineData(null, false, HttpStatusCode.Unauthorized)]
    [InlineData("app", true, HttpStatusCode.Forbidden)]
    [InlineData("erp", false, HttpStatusCode.Forbidden)]
    public async Task ErpSubscriptionEndpoints_RejectUnauthorizedCallers(
        string? audience, bool admin, HttpStatusCode expected)
    {
        await using var host = CreateHost("Host=127.0.0.1;Port=1;Database=unused");
        using var client = host.CreateClient();
        if (audience is not null)
            client.DefaultRequestHeaders.Authorization = new("Bearer", Token(audience, admin));

        using var listing = await client.GetAsync(Endpoint);
        var resource = $"{Endpoint}/{Guid.NewGuid()}";
        using var detail = await client.GetAsync(resource);
        using var deletion = await client.DeleteAsync(resource);
        Assert.Equal(expected, listing.StatusCode);
        Assert.Equal(expected, detail.StatusCode);
        Assert.Equal(expected, deletion.StatusCode);
    }

    [Theory]
    [InlineData("page=0")]
    [InlineData("pageSize=101")]
    [InlineData("status=collected")]
    [InlineData("from=2026-12-01&to=2026-11-30")]
    [InlineData("to=30/11/2026")]
    public async Task ErpSubscriptions_RejectInvalidFiltersBeforeReading(string query)
    {
        await using var host = CreateHost("Host=127.0.0.1;Port=1;Database=unused");
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token("erp", admin: true));

        using var response = await client.GetAsync($"{Endpoint}?{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private WebApplicationFactory<AuthDbContext> CreateHost(string connectionString) =>
        new WebApplicationFactory<AuthDbContext>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DefaultConnection", connectionString);
            builder.UseSetting("Jwt:Secret", _signingKey);
            builder.UseSetting("Jwt:Issuer", Issuer);
            builder.UseSetting("Cache:Provider", "Memory");
            builder.UseSetting("Email:Provider", "Log");
            builder.UseSetting("SkipDatabaseInitialization", "true");
            builder.ConfigureTestServices(services =>
            {
                // El ERP real comprueba el sello con Identity. Esta prueba aísla esa
                // verificación para probar las políticas de audiencia y permiso.
                services.RemoveAll<ISecurityStampValidator>();
                services.AddScoped<ISecurityStampValidator, SyntheticSession>();
                foreach (var worker in services.Where(service => service.ServiceType == typeof(IHostedService)
                    && service.ImplementationType?.Assembly == typeof(AuthDbContext).Assembly).ToArray())
                    services.Remove(worker);
            });
        });

    private string Token(string audience, bool admin)
    {
        Claim[] claims = admin ? [new(PermissionClaimTypes.Permission, PermissionCodes.SystemAdminSettings)] : [];
        var credential = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_signingKey)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            Issuer, audience, claims, expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: credential));
    }

    private sealed class SyntheticSession : ISecurityStampValidator
    {
        public Task<bool> ValidateAsync(ClaimsPrincipal principal, CancellationToken ct) =>
            Task.FromResult(true);
    }
}
