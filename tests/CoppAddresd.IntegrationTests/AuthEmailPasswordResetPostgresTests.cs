using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Controllers;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Extensions;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using AuthApplication = CoppAddresd.Auth.Entities.Application;

namespace CoppAddresd.IntegrationTests;

public sealed class AuthEmailPasswordResetPostgresTests : IAsyncLifetime
{
    private const string RequestRoute = "/api/auth/account/password-reset/request";
    private const string ConfirmRoute = "/api/auth/account/password-reset/confirm";
    private const string LoginRoute = "/api/auth/login";
    private const string ExistingPassword = "ExistingFixture1!";
    private const string NewPassword = "NewFixture2!";
    private static readonly Uri RecoveryPage = new("https://example.test/recuperar-cuenta");
    private readonly string database = "copp_auth_reset_test_" + Guid.NewGuid().ToString("N");
    private readonly Guid appId = Guid.NewGuid();
    private readonly CapturedEmail mail = new();
    private string admin = "";
    private bool created;
    private WebApplication? app;
    private HttpClient client = null!;

    public async Task InitializeAsync()
    {
        var source = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION"));
        if (source.Host is not ("127.0.0.1" or "localhost" or "::1"))
            throw new InvalidOperationException("Las pruebas de Auth requieren PostgreSQL local aislado.");
        source.Database = "postgres";
        source.Pooling = false;
        admin = source.ConnectionString;
        await using (var connection = new NpgsqlConnection(admin))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"""CREATE DATABASE "{database}" TEMPLATE template0""", connection);
            await command.ExecuteNonQueryAsync();
            created = true;
        }

        source.Database = database;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(AuthController).Assembly);
        builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter("auth", limiter =>
        {
            limiter.PermitLimit = 100;
            limiter.Window = TimeSpan.FromMinutes(1);
        }));
        builder.Services.AddDbContext<AuthDbContext>(o => o.UseNpgsql(source.ConnectionString));
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthIdentity();
        builder.Services.Configure<AuthSettings>(o => o.LegacyPatientIdentityEnabled = false);
        builder.Services.AddScoped<IPatientAccessGuard, PatientAccessGuard>();
        builder.Services.AddSingleton(Substitute.For<IPatientLookupService>());
        builder.Services.AddSingleton(Substitute.For<IPermissionService>());
        builder.Services.AddSingleton(Substitute.For<ITokenService>());
        builder.Services.AddSingleton(Substitute.For<IOtpService>());
        builder.Services.AddScoped<IAuthService, AuthService>();
        builder.Services.AddScoped<EmailPasswordResetService>();
        builder.Services.AddSingleton<IEmailSender>(mail);
        builder.Services.AddSingleton(new PasswordResetEmailQueue(RecoveryPage));
        builder.Services.AddHostedService<PasswordResetEmailWorker>();

        app = builder.Build();
        app.UseRouting();
        app.UseRateLimiter();
        app.MapControllers();
        app.Urls.Add("http://127.0.0.1:0");
        await InScope(async scope =>
        {
            var db = scope.GetRequiredService<AuthDbContext>();
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE SCHEMA app;
                CREATE TABLE app.patient_profiles (user_id uuid PRIMARY KEY, status text);
                """);
            db.Applications.Add(new AuthApplication { Id = appId, Code = "app", Name = "App", IsActive = true });
            await db.SaveChangesAsync();
            return true;
        });
        await app.StartAsync();
        client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(15) };
    }

    [AuthEmailResetPostgresFact]
    public async Task Request_ReturnsSame202AndOnlySendsToEligibleAccounts()
    {
        await Seed("has-password", hasPassword: true);
        await Seed("suspended", suspended: true);
        await Seed("disabled", active: false);
        await Seed("no-app-access", appAccess: false);
        await Seed("inactive-patient", patientStatus: "Inactivo");
        await Seed("legacy");
        await Seed("confirmed", hasPassword: true, confirmed: true);

        foreach (var name in new[] { "missing", "has-password", "suspended", "disabled", "no-app-access", "inactive-patient", "legacy", "confirmed" })
        {
            using var response = await Request(name);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }

        // El trabajador procesa en orden. Los dos envíos esperados cierran la observación de los casos anteriores.
        Assert.Equal(Address("legacy"), (await mail.NextAsync()).To);
        Assert.Equal(Address("confirmed"), (await mail.NextAsync()).To);
    }

    [AuthEmailResetPostgresFact]
    public async Task Confirm_FirstPasswordConfirmsEmailRevokesSessionsAndCannotBeReplayed()
    {
        var original = await Seed("legacy-confirm", withSession: true);
        using var requested = await Request("legacy-confirm");
        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        var token = await ReadToken(original.Id);

        using var weak = await Confirm(original.Id, token, "weak");
        await AssertError(weak, HttpStatusCode.BadRequest, "password_policy");
        await InScope(async scope =>
        {
            var db = scope.GetRequiredService<AuthDbContext>();
            var user = await db.Users.SingleAsync();
            Assert.False(user.EmailConfirmed);
            Assert.Null(user.PasswordHash);
            Assert.Null((await db.RefreshTokens.SingleAsync()).RevokedAt);
            return true;
        });

        var attempts = await Task.WhenAll(Confirm(original.Id, token, NewPassword), Confirm(original.Id, token, NewPassword));
        using var success = Assert.Single(attempts, response => response.StatusCode == HttpStatusCode.NoContent);
        using var rejected = Assert.Single(attempts, response => response.StatusCode == HttpStatusCode.BadRequest);
        await AssertError(rejected, HttpStatusCode.BadRequest, "invalid_reset_link");
        using var replay = await Confirm(original.Id, token, ExistingPassword);
        await AssertError(replay, HttpStatusCode.BadRequest, "invalid_reset_link");

        await InScope(async scope =>
        {
            var db = scope.GetRequiredService<AuthDbContext>();
            var users = scope.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await db.Users.SingleAsync();
            Assert.True(user.EmailConfirmed);
            Assert.NotEqual(original.SecurityStamp, user.SecurityStamp);
            Assert.True(await users.CheckPasswordAsync(user, NewPassword));
            Assert.NotNull((await db.RefreshTokens.SingleAsync()).RevokedAt);
            Assert.Equal(1, (await db.UserApplications.SingleAsync()).SessionVersion);
            return true;
        });
    }

    [AuthEmailResetPostgresFact]
    public async Task Confirm_RejectsUnusedSetupLinkAfterIdentityAddsPasswordElsewhere()
    {
        var original = await Seed("legacy-add-password");
        using var requested = await Request("legacy-add-password");
        Assert.Equal(HttpStatusCode.Accepted, requested.StatusCode);
        var token = await ReadToken(original.Id);

        await InScope(async scope =>
        {
            var users = scope.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByIdAsync(original.Id.ToString()))!;
            var rawToken = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token));
            Task<bool> Verify() => users.VerifyUserTokenAsync(user, users.Options.Tokens.PasswordResetTokenProvider,
                UserManager<ApplicationUser>.ResetPasswordTokenPurpose, rawToken);
            Assert.True(await Verify());
            Assert.True((await users.AddPasswordAsync(user, ExistingPassword)).Succeeded);
            Assert.NotEqual(original.SecurityStamp, user.SecurityStamp);
            Assert.False(await Verify());
            // Aun con correo confirmado y por lo tanto elegible, el sello anterior no se acepta.
            user.EmailConfirmed = true;
            Assert.True((await users.UpdateAsync(user)).Succeeded);
            return true;
        });

        using var rejected = await Confirm(original.Id, token, NewPassword);
        await AssertError(rejected, HttpStatusCode.BadRequest, "invalid_reset_link");
    }

    [AuthEmailResetPostgresFact]
    public async Task Login_OnlyIdentityLockoutReturnsAccountLockedWhileKeeping401()
    {
        await Seed("lockout", hasPassword: true, confirmed: true);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            using var response = await Login("lockout");
            await AssertError(response, HttpStatusCode.Unauthorized, attempt == 5 ? "account_locked" : null);
        }

        using var locked = await Login("lockout", ExistingPassword);
        await AssertError(locked, HttpStatusCode.Unauthorized, "account_locked");
        using var missing = await Login("missing");
        await AssertError(missing, HttpStatusCode.Unauthorized, null);
    }

    private Task<ApplicationUser> Seed(string name, bool hasPassword = false, bool confirmed = false,
        bool active = true, bool suspended = false, bool appAccess = true, bool withSession = false,
        string? patientStatus = null) => InScope(async scope =>
    {
        var db = scope.GetRequiredService<AuthDbContext>();
        var users = scope.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(), UserName = Address(name), Email = Address(name), EmailConfirmed = confirmed,
            FirstName = "Fixture", LastName = "Patient", IsActive = active,
        };
        var result = hasPassword ? await users.CreateAsync(user, ExistingPassword) : await users.CreateAsync(user);
        Assert.True(result.Succeeded, string.Join(",", result.Errors.Select(e => e.Code)));
        if (appAccess)
            db.UserApplications.Add(new UserApplication { UserId = user.Id, ApplicationId = appId, IsSuspended = suspended });
        if (withSession)
            db.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(), UserId = user.Id, ApplicationId = appId,
                Token = "fixture-refresh", CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddHours(1),
            });
        if (patientStatus is not null)
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO app.patient_profiles VALUES ({user.Id}, {patientStatus})");
        await db.SaveChangesAsync();
        return user;
    });

    private static string Address(string name) => $"{name}@example.test";

    private Task<HttpResponseMessage> Request(string name) =>
        client.PostAsJsonAsync(RequestRoute, new { email = Address(name), language = "es" });

    private Task<HttpResponseMessage> Confirm(Guid userId, string token, string newPassword) =>
        client.PostAsJsonAsync(ConfirmRoute, new { userId, token, newPassword });

    private Task<HttpResponseMessage> Login(string name, string password = "WrongFixture3!") =>
        client.PostAsJsonAsync(LoginRoute, new { email = Address(name), password, application = "app" });

    private async Task<string> ReadToken(Guid userId)
    {
        var message = await mail.NextAsync();
        Assert.Equal("PWD-01", message.TemplateCode);
        var url = message.PlainTextBody!.Split('\n').Select(line => line.Trim())
            .Single(line => line.StartsWith(RecoveryPage.AbsoluteUri + "#", StringComparison.Ordinal));
        var parameters = QueryHelpers.ParseQuery(new Uri(url).Fragment[1..]);
        Assert.Equal(userId.ToString(), parameters["userId"].ToString());
        Assert.Equal("es", parameters["lang"].ToString());
        return parameters["token"].ToString();
    }

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode expectedStatus, string? expectedCode)
    {
        Assert.Equal(expectedStatus, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (expectedCode is null)
            Assert.False(body.TryGetProperty("code", out _));
        else
            Assert.Equal(expectedCode, body.GetProperty("code").GetString());
        if (expectedStatus == HttpStatusCode.Unauthorized)
            Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("message").GetString()));
    }

    private async Task<T> InScope<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = app!.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public async Task DisposeAsync()
    {
        client?.Dispose();
        if (app is not null)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
        if (!created)
            return;
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""DROP DATABASE "{database}" WITH (FORCE)""", connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class CapturedEmail : IEmailSender
    {
        private readonly Channel<EmailMessage> messages = Channel.CreateUnbounded<EmailMessage>();

        public Task SendAsync(EmailMessage message, CancellationToken ct = default) =>
            messages.Writer.WriteAsync(message, ct).AsTask();

        public async Task<EmailMessage> NextAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await messages.Reader.ReadAsync(deadline.Token);
        }
    }
}

public sealed class AuthEmailResetPostgresFactAttribute : FactAttribute
{
    public AuthEmailResetPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION")))
            Skip = "Requiere COP_TEST_DB_CONNECTION de PostgreSQL local para crear una base desechable.";
    }
}
