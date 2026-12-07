using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace CoppAddresd.IntegrationTests;

public sealed class AuthDatabaseKeyRingPostgresTests
{
    private const string ConnectionVariable = "COP_TEST_DB_CONNECTION";
    private const string ResetUrl = "https://www.agenticwellness.ai/recuperar-cuenta";
    private const string AdminEmail = "keyring-test@example.test";

    [AuthDatabaseKeyRingFact]
    public async Task ProductionCutover_ConcurrentReplicasMigrateOnceAndValidateTokensAfterRestart()
    {
        var dbName = "copp_auth_keyring_test_" + Guid.NewGuid().ToString("N");
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable))
        {
            Database = "postgres",
            Pooling = false,
        };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{dbName}\" TEMPLATE template0", admin);
        await create.ExecuteNonQueryAsync();
        settings.Database = dbName;

        try
        {
            string token;
            using (var issuer = CreateHost(settings.ConnectionString))
            {
                await using var replica = CreateHost(settings.ConnectionString);
                await Task.WhenAll(Task.Run(() => issuer.Server), Task.Run(() => replica.Server));

                Assert.Equal(new Uri(ResetUrl), issuer.Services.GetRequiredService<PasswordResetEmailQueue>().Destination);
                Assert.Null(issuer.Services.GetRequiredService<PaidActivationDemoSettings>().WebOrigin);
                Assert.NotSame(issuer.Services.GetRequiredService<IDataProtectionProvider>(),
                    replica.Services.GetRequiredService<IDataProtectionProvider>());

                using var issuerScope = issuer.Services.CreateScope();
                var db = issuerScope.ServiceProvider.GetRequiredService<AuthDbContext>();
                Assert.Single(await db.DataProtectionKeys.Select(key => key.Id).ToListAsync());
                Assert.Empty(await db.Database.GetPendingMigrationsAsync());

                var users = issuerScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = Assert.IsType<ApplicationUser>(await users.FindByEmailAsync(AdminEmail));
                token = await users.GeneratePasswordResetTokenAsync(user);
                await AssertValidResetTokenAsync(replica.Services, token);
            }

            await using var restarted = CreateHost(settings.ConnectionString);
            await AssertValidResetTokenAsync(restarted.Services, token);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{dbName}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task AssertValidResetTokenAsync(IServiceProvider services, string token)
    {
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = Assert.IsType<ApplicationUser>(await users.FindByEmailAsync(AdminEmail));
        Assert.True(await users.VerifyUserTokenAsync(user, PasswordResetEmailTokenProvider.ProviderName,
            UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token));
    }

    private static WebApplicationFactory<AuthDbContext> CreateHost(string connectionString) =>
        new WebApplicationFactory<AuthDbContext>().WithWebHostBuilder(builder => builder
            .UseEnvironment("Production")
            .UseSetting("ConnectionStrings:DefaultConnection", connectionString)
            .UseSetting("Jwt:Secret", Guid.NewGuid().ToString("N"))
            .UseSetting("Auth:AdminEmail", AdminEmail)
            .UseSetting("Auth:AdminPassword", $"{Guid.NewGuid():N}Aa1!")
            .UseSetting("Auth:LegacyPatientIdentityEnabled", "false")
            .UseSetting("Cache:Provider", "Memory")
            .UseSetting("SkipDatabaseInitialization", "false")
            .UseSetting("DataProtection:Store", "Database")
            .UseSetting("Email:PasswordResetUrl", ResetUrl)
            .UseSetting("Email:Provider", "Smtp")
            .UseSetting("Email:SmtpHost", "smtp.example.test")
            .UseSetting("PaidActivationDemo:Enabled", "true")
            .UseSetting("PaidActivationDemo:WebBaseUrl", "https://www.agenticwellness.ai")
            .UseSetting("PaidActivationDemo:ProductionTestEnabled", "true")
            .UseSetting("PaidActivationDemo:PublicCheckoutEnabled", "true")
            .UseSetting("PaidActivationDemo:ProductionAllowAllRecipients", "true")
            .UseSetting("PaidActivationDemo:ProductionKeyXml", ""));

    public sealed class AuthDatabaseKeyRingFactAttribute : FactAttribute
    {
        public AuthDatabaseKeyRingFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
                Skip = $"Requiere PostgreSQL aislado mediante {ConnectionVariable}.";
        }
    }
}
