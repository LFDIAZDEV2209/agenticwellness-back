using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Services;
using Microsoft.EntityFrameworkCore;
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
        Assert.Equal("accepted", detail.Email.Status);
        Assert.Equal(linkedTime, detail.RedeemedAt);
        Assert.Equal(
            ["payment_confirmed", "email_requested", "renew", "email_retrying", "email_requested", "smtp_accepted", "link_redeemed"],
            detail.Events.Select(x => x.Kind));

        var trialDetail = Assert.IsType<PaidSubscriptionTraceDetail>(await service.DetailAsync(trial.PaymentId, default));
        Assert.Equal("not_requested", trialDetail.Email.Status);
        Assert.Equal("trial_started", Assert.Single(trialDetail.Events).Kind);
        Assert.Null(await service.DetailAsync(Guid.NewGuid(), default));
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
