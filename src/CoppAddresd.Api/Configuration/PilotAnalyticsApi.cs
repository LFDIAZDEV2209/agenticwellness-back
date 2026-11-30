using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using CoppAddresd.Application.Features.Analytics;
using Microsoft.AspNetCore.RateLimiting;

namespace CoppAddresd.Api.Configuration;

public static class PilotAnalyticsApi
{
    public const string Ingest = "pilot-analytics-ingest";
    public const string Read = "pilot-analytics-read";
    public const string Rate = "pilot-analytics-rate";

    public static void AddPilotAnalyticsApi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(configuration.GetSection("PilotAnalytics").Get<PilotAnalyticsSettings>() ?? new());
        services.AddAuthorizationBuilder()
            .AddPolicy(Ingest, policy => policy.RequireAuthenticatedUser()
                .RequireAssertion(context => UserId(context.User) != Guid.Empty &&
                    context.User.HasClaim("aud", "app") && !context.User.HasClaim("aud", "erp")))
            .AddPolicy(Read, policy => policy.RequireAuthenticatedUser().RequireRole("Admin")
                .RequireAssertion(context => UserId(context.User) != Guid.Empty &&
                    context.User.HasClaim("aud", "erp") && !context.User.HasClaim("aud", "app")));
        services.AddRateLimiter(options => options.AddPolicy<string, PilotAnalyticsRateLimit>(Rate));
    }

    public static Guid UserId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : Guid.Empty;

    private sealed class PilotAnalyticsRateLimit : IRateLimiterPolicy<string>
    {
        public RateLimitPartition<string> GetPartition(HttpContext context) =>
            RateLimitPartition.GetFixedWindowLimiter(UserId(context.User).ToString("D"),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                });

        public Func<OnRejectedContext, CancellationToken, ValueTask> OnRejected => (context, _) =>
        {
            context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                context.HttpContext.Response.Headers.RetryAfter =
                    Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            return ValueTask.CompletedTask;
        };
    }
}
