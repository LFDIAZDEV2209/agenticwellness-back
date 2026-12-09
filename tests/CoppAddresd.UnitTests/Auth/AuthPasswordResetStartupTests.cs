using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace CoppAddresd.UnitTests.Auth;

public sealed class AuthPasswordResetStartupTests
{
    private const string ResetUrl = "https://www.agenticwellness.ai/recuperar-cuenta";

    [Theory]
    [InlineData(null, null, "Smtp", "smtp.example.test", ResetUrl)]
    [InlineData(null, "relative-path", "Smtp", "smtp.example.test", ResetUrl)]
    [InlineData("Database", null, "Log", "smtp.example.test", ResetUrl)]
    [InlineData("Database", null, "Smtp", "", ResetUrl)]
    [InlineData("Database", null, "Smtp", "smtp.example.test", ResetUrl + "?extra=1")]
    public async Task ProductionCutover_FailsWithoutPersistentStoreAndUsableResetConfiguration(
        string? store, string? path, string provider, string smtpHost, string url)
    {
        await using var host = CreateHost(store, path, provider, smtpHost, url);

        var exception = Assert.Throws<InvalidOperationException>(() => host.CreateClient());

        Assert.Contains("Auth:LegacyPatientIdentityEnabled=false", exception.Message);
        Assert.Contains("DataProtection:Store=Database", exception.Message);
    }

    [Fact]
    public async Task GraphResetOverride_RequiresAllSettingsBeforeStarting()
    {
        await using var host = CreateHost("Database", null, "Smtp", "smtp.example.test", ResetUrl)
            .WithWebHostBuilder(builder => builder.UseSetting("Email:PasswordResetProvider", "MicrosoftGraph"));

        var exception = Assert.Throws<InvalidOperationException>(() => host.CreateClient());

        Assert.Contains("Email:PasswordResetGraph", exception.Message);
    }

    [Fact]
    public async Task GraphResetOverride_EnablesRecoveryWithoutReplacingTheGeneralSender()
    {
        var directory = Directory.CreateTempSubdirectory("auth-keyring-");
        try
        {
            await using var host = CreateHost(null, directory.FullName, "Log", "", ResetUrl)
                .WithWebHostBuilder(builder => builder
                    .UseSetting("Email:PasswordResetProvider", "MicrosoftGraph")
                    .UseSetting("Email:PasswordResetGraph:TenantId", Guid.NewGuid().ToString("D"))
                    .UseSetting("Email:PasswordResetGraph:ClientId", Guid.NewGuid().ToString("D"))
                    .UseSetting("Email:PasswordResetGraph:SenderObjectId", Guid.NewGuid().ToString("D"))
                    .UseSetting("Email:PasswordResetGraph:ClientSecret", "synthetic-not-a-credential"));
            using var client = host.CreateClient();
            using var request = host.Services.CreateScope();

            Assert.Equal(new Uri(ResetUrl), host.Services.GetRequiredService<PasswordResetEmailQueue>().Destination);
            Assert.IsType<LogEmailSender>(request.ServiceProvider.GetRequiredService<IEmailSender>());
            Assert.NotNull(request.ServiceProvider.GetRequiredService<EmailPasswordResetService>());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ProductionCutover_StillAcceptsAnExistingAbsoluteKeyRingPath()
    {
        var directory = Directory.CreateTempSubdirectory("auth-keyring-");
        try
        {
            await using var host = CreateHost(null, directory.FullName, "Smtp", "smtp.example.test", ResetUrl);
            using var client = host.CreateClient();

            Assert.Equal(new Uri(ResetUrl), host.Services.GetRequiredService<PasswordResetEmailQueue>().Destination);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static WebApplicationFactory<AuthDbContext> CreateHost(
        string? store, string? path, string provider, string smtpHost, string url) =>
        new WebApplicationFactory<AuthDbContext>().WithWebHostBuilder(builder => builder
            .UseEnvironment("Production")
            .UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=1;Database=unused")
            .UseSetting("Jwt:Secret", Guid.NewGuid().ToString("N"))
            .UseSetting("Auth:LegacyPatientIdentityEnabled", "false")
            .UseSetting("Cache:Provider", "Memory")
            .UseSetting("SkipDatabaseInitialization", "true")
            .UseSetting("DataProtection:Store", store ?? "")
            .UseSetting("DataProtection:KeyRingPath", path ?? "")
            .UseSetting("Email:Provider", provider)
            .UseSetting("Email:SmtpHost", smtpHost)
            .UseSetting("Email:PasswordResetUrl", url));
}
