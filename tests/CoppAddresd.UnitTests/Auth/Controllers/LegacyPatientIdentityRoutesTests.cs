using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace CoppAddresd.UnitTests.Auth.Controllers;

public sealed class LegacyPatientIdentityRoutesTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RutasHeredadas_SoloSePublicanDuranteLaTransicion(bool enabled)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddControllers(o => o.Conventions.Add(new LegacyPatientIdentityConvention(enabled)))
            .AddApplicationPart(typeof(AuthController).Assembly);
        await using var app = builder.Build();
        app.MapControllers();

        var routes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var route in new[]
        {
            "id-lookup", "send-otp", "verify-otp", "recovery-code", "recover-password", "set-first-password",
        })
            Assert.Equal(enabled, routes.Contains("api/auth/" + route));

        Assert.Contains("api/auth/login", routes);
        Assert.Contains("api/auth/refresh", routes);
        Assert.Contains("api/auth/account/password-reset/request", routes);
        Assert.Contains("api/auth/account/password-reset/confirm", routes);
        Assert.Contains("api/auth/account/deletion-session/otp", routes);
        Assert.Contains("api/auth/paid-activation/demo/app/prepare-account", routes);
        Assert.Contains("api/auth/paid-activation/demo/app/complete-account", routes);
    }
}
