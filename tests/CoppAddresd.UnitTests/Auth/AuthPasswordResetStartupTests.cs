using Amazon.SimpleEmailV2;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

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

    [Theory]
    [InlineData(null, ResetUrl, "us-east-2", "info@antaresbiohacking.com", "DataProtection:Store=Database")]
    [InlineData("Database", ResetUrl + "?extra=1", "us-east-2", "info@antaresbiohacking.com", "Email:PasswordResetUrl")]
    [InlineData("Database", ResetUrl, "us-east-1", "info@antaresbiohacking.com", "Email:PasswordResetSesRegion")]
    [InlineData("Database", ResetUrl, "", "info@antaresbiohacking.com", "Email:PasswordResetSesRegion")]
    [InlineData("Database", ResetUrl, "us-east-2", "other@antaresbiohacking.com", "Email:From")]
    [InlineData("Database", ResetUrl, "us-east-2", "info@coppadresd.com", "Email:From")]
    [InlineData("Database", ResetUrl, "us-east-2", "Alias <info@antaresbiohacking.com>", "Email:From")]
    public async Task SesReset_RejectsMissingOrUnapprovedConfiguration(
        string? store, string url, string region, string from, string expected)
    {
        await using var host = CreateHost(store, null, "Smtp", "", url, "Ses", region, from);
        Assert.Contains(expected, Assert.Throws<InvalidOperationException>(() => host.CreateClient()).Message);
    }

    [Fact]
    public async Task SesReset_EnablesResetWithoutSmtpAndDoesNotReplaceItsSender()
    {
        var mockSes = Substitute.For<IAmazonSimpleEmailServiceV2>();
        var sesClientResolutions = 0;
        var directory = Directory.CreateTempSubdirectory("auth-ses-keyring-");
        try
        {
            await using var host = CreateHost(null, directory.FullName, "Smtp", "", ResetUrl, "Ses", "us-east-2", "info@antaresbiohacking.com")
                .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                    services.AddSingleton<IAmazonSimpleEmailServiceV2>(_ =>
                    {
                        Interlocked.Increment(ref sesClientResolutions);
                        return mockSes;
                    })));
            using var client = host.CreateClient();
            using var scope = host.Services.CreateScope();

            Assert.Equal(new Uri(ResetUrl), host.Services.GetRequiredService<PasswordResetEmailQueue>().Destination);
            Assert.IsType<SmtpEmailSender>(scope.ServiceProvider.GetRequiredService<IEmailSender>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<SesEmailSender>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<EmailPasswordResetService>());
            Assert.Equal(0, sesClientResolutions);
            Assert.Empty(mockSes.ReceivedCalls());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SesActivation_ReplacesOnlyTheActivationSender()
    {
        var directory = Directory.CreateTempSubdirectory("auth-ses-activation-");
        try
        {
            await using var host = CreateHost(null, directory.FullName, "Smtp", "smtp.example.test", ResetUrl,
                "", "us-east-2", "info@antaresbiohacking.com", activation: "Ses");
            using var client = host.CreateClient();
            using var scope = host.Services.CreateScope();

            Assert.IsType<SmtpEmailSender>(scope.ServiceProvider.GetRequiredService<IEmailSender>());
            Assert.IsType<SesEmailSender>(scope.ServiceProvider.GetRequiredService<PaidActivationEmailSender>().Sender);
            Assert.Null(scope.ServiceProvider.GetService<SesEmailSender>());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SesGeneral_ReplacesTheDefaultSenderForEveryEmail()
    {
        var directory = Directory.CreateTempSubdirectory("auth-ses-general-");
        try
        {
            await using var host = CreateHost(null, directory.FullName, "Smtp", "smtp.example.test", ResetUrl,
                "", "us-east-2", "info@antaresbiohacking.com", general: "Ses");
            using var client = host.CreateClient();
            using var scope = host.Services.CreateScope();

            Assert.IsType<SesEmailSender>(scope.ServiceProvider.GetRequiredService<IEmailSender>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<EmailPasswordResetService>());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SesGeneral_RejectsUnapprovedSender()
    {
        await using var host = CreateHost("Database", null, "Smtp", "smtp.example.test", ResetUrl,
            "", "us-east-2", "someone@example.test", general: "Ses");
        Assert.Contains("Email:From", Assert.Throws<InvalidOperationException>(() => host.CreateClient()).Message);
    }

    [Fact]
    public async Task SesActivation_RejectsUnapprovedConfiguration()
    {
        await using var host = CreateHost("Database", null, "Smtp", "smtp.example.test", ResetUrl,
            "", "us-east-1", "info@antaresbiohacking.com", activation: "Ses");
        Assert.Contains("Email:PasswordResetSesRegion", Assert.Throws<InvalidOperationException>(() => host.CreateClient()).Message);
    }

    [Fact]
    public async Task DefaultReset_DoesNotConfigureSes()
    {
        var directory = Directory.CreateTempSubdirectory("auth-smtp-keyring-");
        try
        {
            await using var host = CreateHost(null, directory.FullName, "Smtp", "smtp.example.test", ResetUrl);
            using var client = host.CreateClient();
            using var scope = host.Services.CreateScope();
            Assert.Null(scope.ServiceProvider.GetService<SesEmailSender>());
            Assert.Null(scope.ServiceProvider.GetService<PaidActivationEmailSender>());
            Assert.IsType<SmtpEmailSender>(scope.ServiceProvider.GetRequiredService<IEmailSender>());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static WebApplicationFactory<AuthDbContext> CreateHost(
        string? store, string? path, string provider, string smtpHost, string url,
        string transport = "", string sesRegion = "", string from = "", string activation = "", string general = "") =>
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
            .UseSetting("Email:PasswordResetTransport", transport)
            .UseSetting("Email:ActivationTransport", activation)
            .UseSetting("Email:Transport", general)
            .UseSetting("Email:PasswordResetSesRegion", sesRegion)
            .UseSetting("Email:From", from)
            .UseSetting("Email:PasswordResetUrl", url));
}
