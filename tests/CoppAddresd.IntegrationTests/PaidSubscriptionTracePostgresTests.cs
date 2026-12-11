using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using CoppAddresd.Auth.Constants;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Security;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace CoppAddresd.IntegrationTests;

public sealed class PaidSubscriptionTracePostgresTests : IAsyncLifetime
{
    private readonly string name = "copp_subscription_test_" + Guid.NewGuid().ToString("N");
    private string admin = null!;
    private DbContextOptions<AuthDbContext> options = null!;
    private bool created;

    public async Task InitializeAsync()
    {
        var source = Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION")
            ?? throw new InvalidOperationException("Requiere COP_TEST_DB_CONNECTION de PostgreSQL desechable.");
        var builder = new NpgsqlConnectionStringBuilder(source) { Database = "postgres", Pooling = false };
        admin = builder.ConnectionString;
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        // El identificador lo construye el test, nunca viene de una solicitud.
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\" TEMPLATE template0", connection);
        await create.ExecuteNonQueryAsync();
        created = true;
        builder.Database = name;
        options = new DbContextOptionsBuilder<AuthDbContext>()
            .UseNpgsql(builder.ConnectionString, x => x.MigrationsHistoryTable("__ef_migrations_history", "auth"))
            .Options;
        await using var db = new AuthDbContext(options);
        await db.Database.MigrateAsync();
    }

    [PaidSubscriptionPostgresFact]
    public async Task ListAndDetail_TrackObservedAttemptsAndFilterOnEffectiveStatus()
    {
        var today = DateTime.UtcNow.Date;
        var yesterday = today.AddDays(-1);
        var linkedTime = yesterday.AddHours(22);
        var paid = new PaidActivation
        {
            PaymentId = Guid.NewGuid(), Email = "Qa_%@example.test", Plan = "monthly", Language = "es",
            AmountCents = 1996, ConfirmedAt = yesterday.AddHours(19), MembershipState = "active",
            MembershipExpiresAt = today.AddDays(30), MembershipPaid = true, MembershipRevision = 1,
            EmailRevision = 2, LastEmailRequestedAt = yesterday.AddHours(21), EmailAttempts = 1,
            RedeemedAt = linkedTime, CheckoutKeyHash = [1, 2, 3],
        };
        var expired = new PaidActivation
        {
            PaymentId = Guid.NewGuid(), Email = "qa_x@example.test", Plan = "annual", Language = "en",
            AmountCents = 11976, ConfirmedAt = yesterday.AddHours(18), MembershipState = "active",
            MembershipExpiresAt = yesterday.AddHours(20), MembershipPaid = true,
            LastEmailRequestedAt = yesterday.AddHours(18), EmailAttempts = 1,
        };
        var trial = new PaidActivation
        {
            PaymentId = Guid.NewGuid(), Email = "trial@example.test", Plan = "monthly", Language = "es",
            AmountCents = 1996, ConfirmedAt = today, TrialStartedAt = today, MembershipState = "trial",
            MembershipExpiresAt = today.AddDays(7), MembershipPaid = false,
            LastEmailRequestedAt = today,
        };

        await using var db = new AuthDbContext(options);
        db.AddRange(paid, expired, trial);
        db.AddRange(
            new PaidActivationEmailAttempt { PaymentId = paid.PaymentId, EmailRevision = 1, Attempt = 1,
                Outcome = "retrying", OccurredAt = yesterday.AddHours(20) },
            new PaidActivationEmailAttempt { PaymentId = paid.PaymentId, EmailRevision = 2, Attempt = 1,
                Outcome = "accepted", OccurredAt = yesterday.AddHours(21).AddMinutes(1) },
            new PaidMembershipDemoEvent { PaymentId = paid.PaymentId, EventId = Guid.NewGuid(), Revision = 1,
                Kind = "renew", AmountCents = 1996, OccurredAt = yesterday.AddHours(20) });
        await db.SaveChangesAsync();

        var service = new PaidSubscriptionTraceService(db);
        var byDay = await service.ListAsync(null, null, yesterday, today, 1, 1, default);
        Assert.Equal(2, byDay.Total);
        Assert.Equal(paid.PaymentId, Assert.Single(byDay.Items).PaymentId);
        var nextPage = await service.ListAsync(null, null, yesterday, today, 2, 1, default);
        Assert.Equal(expired.PaymentId, Assert.Single(nextPage.Items).PaymentId);

        var byEmail = await service.ListAsync("qa_%", "active", null, null, 1, 25, default);
        var item = Assert.Single(byEmail.Items);
        Assert.Equal(paid.PaymentId, item.PaymentId);
        Assert.Equal("simulated", item.Mode);
        Assert.Equal("accepted", item.EmailStatus);
        var byPartialReference = await service.ListAsync(paid.PaymentId.ToString()[..12], null, null, null, 1, 25, default);
        Assert.Equal(paid.PaymentId, Assert.Single(byPartialReference.Items).PaymentId);
        var onlyExpired = await service.ListAsync(null, "expired", null, null, 1, 25, default);
        Assert.Equal("unknown", Assert.Single(onlyExpired.Items).EmailStatus);

        var detail = Assert.IsType<PaidSubscriptionTraceDetail>(await service.DetailAsync(paid.PaymentId, default));
        Assert.Equal(item, detail.Subscription);
        Assert.False(detail.CanDelete);
        Assert.Equal("accepted", detail.Email.Status);
        Assert.Equal(linkedTime, detail.RedeemedAt);
        Assert.Equal(
            ["payment_confirmed", "email_requested", "renew", "email_retrying", "email_requested", "smtp_accepted", "link_redeemed"],
            detail.Events.Select(x => x.Kind));

        var trialDetail = Assert.IsType<PaidSubscriptionTraceDetail>(await service.DetailAsync(trial.PaymentId, default));
        Assert.True(trialDetail.CanDelete);
        Assert.Equal("not_requested", trialDetail.Email.Status);
        Assert.Equal("trial_started", Assert.Single(trialDetail.Events).Kind);
        Assert.Null(await service.DetailAsync(Guid.NewGuid(), default));
    }

    [PaidSubscriptionPostgresFact]
    public async Task DeleteEndpoint_OnlyRemovesUnlinkedSimulationsAndPreservesTheTrace()
    {
        var now = DateTime.UtcNow;
        PaidActivation Simulation(string name) => new()
        {
            PaymentId = Guid.NewGuid(), Email = $"{name}@example.test", Plan = "annual", Language = "es",
            AmountCents = 11976, ConfirmedAt = now, MembershipExpiresAt = now.AddYears(1),
            LastEmailRequestedAt = now, NextEmailAttemptAt = now, EmailLeaseUntil = now.AddSeconds(30),
            EmailRevision = 1, EmailAttempts = 1, CheckoutKeyHash = [1], ActivationCodeHash = [2],
            ActivationCodeExpiresAt = now.AddDays(2)
        };

        var pending = Simulation("pending");
        var owner = new ApplicationUser { Id = Guid.NewGuid(), UserName = "protected", Email = "protected@example.test" };
        var linked = Simulation("linked");
        linked.LinkedUserId = owner.Id;
        var redeemed = Simulation("redeemed");
        redeemed.RedeemedAt = now;
        var original = new PaidActivationEmailAttempt
        {
            PaymentId = pending.PaymentId, EmailRevision = 1, Attempt = 1, Outcome = "accepted", OccurredAt = now
        };

        await using var db = new AuthDbContext(options);
        db.AddRange(owner, pending, linked, redeemed, original);
        await db.SaveChangesAsync();

        const string endpoint = "/api/auth/erp/subscriptions";
        const string issuer = "erp-subscription-delete-test";
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var connection = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
        await using var host = new WebApplicationFactory<AuthDbContext>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:DefaultConnection", connection);
            builder.UseSetting("Jwt:Secret", key);
            builder.UseSetting("Jwt:Issuer", issuer);
            builder.UseSetting("Cache:Provider", "Memory");
            builder.UseSetting("SkipDatabaseInitialization", "true");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISecurityStampValidator>();
                services.AddScoped<ISecurityStampValidator, SyntheticSession>();
                foreach (var worker in services.Where(service => service.ServiceType == typeof(IHostedService)
                    && service.ImplementationType?.Assembly == typeof(AuthDbContext).Assembly).ToArray())
                    services.Remove(worker);
            });
        });
        using var client = host.CreateClient();
        var token = new JwtSecurityToken(issuer, "erp",
            [new(PermissionClaimTypes.Permission, PermissionCodes.SystemAdminSettings)],
            expires: now.AddMinutes(5),
            signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        using var linkedConflict = await client.DeleteAsync($"{endpoint}/{linked.PaymentId}");
        using var redeemedConflict = await client.DeleteAsync($"{endpoint}/{redeemed.PaymentId}");
        Assert.Equal(HttpStatusCode.Conflict, linkedConflict.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, redeemedConflict.StatusCode);
        Assert.Equal("subscription_delete_not_eligible",
            (await linkedConflict.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["code"]);

        var path = $"{endpoint}/{pending.PaymentId}";
        using var first = await client.DeleteAsync(path);
        using var repeat = await client.DeleteAsync(path);
        using var detail = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, repeat.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        var list = Assert.IsType<PaidSubscriptionTracePage>(
            await client.GetFromJsonAsync<PaidSubscriptionTracePage>(endpoint));
        Assert.Equal(2, list.Total);
        Assert.DoesNotContain(list.Items, x => x.PaymentId == pending.PaymentId);

        var deleted = await db.PaidActivations.AsNoTracking().SingleAsync(x => x.PaymentId == pending.PaymentId);
        Assert.Equal(PaidActivation.DeletedState, deleted.MembershipState);
        Assert.Null(deleted.NextEmailAttemptAt);
        Assert.Null(deleted.EmailLeaseUntil);
        Assert.Null(deleted.CheckoutKeyHash);
        Assert.Null(deleted.ActivationCodeHash);
        Assert.Equal("delete", (await db.PaidMembershipDemoEvents.SingleAsync(x => x.PaymentId == pending.PaymentId)).Kind);
        Assert.Equal("accepted", (await db.PaidActivationEmailAttempts.SingleAsync(x => x.PaymentId == pending.PaymentId)).Outcome);
        Assert.Equal(owner.Id, (await db.Users.SingleAsync()).Id);
        Assert.Equal(owner.Id, (await db.PaidActivations.AsNoTracking().SingleAsync(x => x.PaymentId == linked.PaymentId)).LinkedUserId);
    }

    private sealed class SyntheticSession : ISecurityStampValidator
    {
        public Task<bool> ValidateAsync(ClaimsPrincipal principal, CancellationToken ct) => Task.FromResult(true);
    }

    public async Task DisposeAsync()
    {
        if (!created)
            return;
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE \"{name}\" WITH (FORCE)", connection);
        await drop.ExecuteNonQueryAsync();
    }
}

public sealed class PaidSubscriptionPostgresFactAttribute : FactAttribute
{
    public PaidSubscriptionPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION")))
            Skip = "Requiere COP_TEST_DB_CONNECTION. El caso crea y elimina una base desechable propia.";
    }
}
