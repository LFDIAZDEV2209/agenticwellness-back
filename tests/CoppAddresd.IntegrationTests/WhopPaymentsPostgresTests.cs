using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace CoppAddresd.IntegrationTests;

/// <summary>Cobros de Whop sobre PostgreSQL real y una API de Whop simulada por HTTP.</summary>
public sealed class WhopPaymentsPostgresTests : IAsyncLifetime
{
    private const string Email = "compra@example.test";
    private readonly string name = "copp_whop_test_" + Guid.NewGuid().ToString("N");
    private readonly FakeWhop api = new();
    private readonly IEmailSender sender = Substitute.For<IEmailSender>();
    private readonly Guid orderId = Guid.NewGuid();
    private readonly Guid key = Guid.NewGuid();
    private readonly DateTimeOffset start = new(DateTime.UtcNow.Date.AddDays(-1), TimeSpan.Zero);
    private string admin = null!;
    private bool created;
    private ServiceProvider services = null!;

    public async Task InitializeAsync()
    {
        var source = Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION");
        if (string.IsNullOrEmpty(source)) return;
        var builder = new NpgsqlConnectionStringBuilder(source) { Database = "postgres", Pooling = false };
        admin = builder.ConnectionString;
        await ExecuteAdminAsync($"CREATE DATABASE \"{name}\" TEMPLATE template0");
        created = true;
        builder.Database = name;

        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(Environments.Development);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PaidActivationDemo:Enabled"] = "true", ["PaidActivationDemo:WebBaseUrl"] = "http://127.0.0.1:5174",
            ["Email:SmtpHost"] = "127.0.0.1",
            ["Whop:Enabled"] = "true", ["Whop:Environment"] = "sandbox", ["Whop:ApiKey"] = "key",
            ["Whop:WebhookSecret"] = "ws_test", ["Whop:AccountId"] = FakeWhop.Account,
            ["Whop:MonthlyVariantId"] = "plan_m", ["Whop:AnnualVariantId"] = "plan_y",
        }).Build();
        var whop = WhopSettings.Read(configuration, environment);

        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddDataProtection().UseEphemeralDataProtectionProvider();
        collection.AddDbContext<AuthDbContext>(options => options.UseNpgsql(builder.ConnectionString,
            npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", "auth")));
        collection.AddIdentityCore<ApplicationUser>().AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<AuthDbContext>();
        collection.AddSingleton(whop);
        collection.AddSingleton(PaidActivationDemoSettings.Read(configuration, environment, "Smtp",
            realPayments: whop.IsConfigured));
        collection.AddSingleton(Substitute.For<IPatientAccessGuard>());
        collection.AddSingleton(sender);
        collection.AddSingleton<PaidActivationLinks>();
        collection.AddScoped<PaidActivationService>();
        collection.AddScoped<PaidMembershipDemoService>();
        collection.AddScoped<PaidSubscriptionTraceService>();
        collection.AddScoped<PaidOrderService>();
        collection.AddScoped<WhopWebhookInbox>();
        collection.AddScoped<WhopSyncService>();
        collection.AddTransient(_ => new WhopClient(
            new HttpClient(api, disposeHandler: false) { BaseAddress = whop.BaseAddress }, whop));
        services = collection.BuildServiceProvider();
        await InScope(scope => scope.GetRequiredService<AuthDbContext>().Database.MigrateAsync());
    }

    public async Task DisposeAsync()
    {
        if (services is not null) await services.DisposeAsync();
        if (created) await ExecuteAdminAsync($"DROP DATABASE \"{name}\" WITH (FORCE)");
    }

    [PaidSubscriptionPostgresFact]
    public async Task Paid_order_activates_once_even_with_repeated_and_simultaneous_notices()
    {
        var checkout = await CreateOrderAsync();
        Assert.Equal("ch_1", checkout?.CheckoutConfigurationId);
        // Reintentar la misma compra reutiliza el checkout.
        Assert.Equal("ch_1", (await CreateOrderAsync())?.CheckoutConfigurationId);
        Assert.Equal(1, api.CheckoutsCreated);
        Assert.Equal("pending", (await StatusAsync())?.Status);
        Assert.Null(await InScope(s => s.GetRequiredService<PaidOrderService>().StatusAsync(orderId, Guid.NewGuid(), default)));

        api.Pay("pay_1", "mem_1", orderId, "19.96", start);
        api.Member("mem_1", "active", start.AddDays(30), start);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SyncAsync("payment.succeeded", "pay_1")));
        await SyncAsync("membership.activated", "mem_1");

        var row = await RowAsync();
        Assert.Equal(WhopSettings.SandboxProvider, row.Provider);
        Assert.Equal(1996, row.AmountCents);
        Assert.Equal(1, row.EmailRevision);
        Assert.Equal(0, row.MembershipRevision);
        Assert.NotNull(row.NextEmailAttemptAt);
        Assert.Equal(start.AddDays(30).UtcDateTime, row.CurrentPeriodEnd);
        Assert.Equal(start.AddDays(37).UtcDateTime, row.MembershipExpiresAt);

        var status = await StatusAsync();
        Assert.Equal("paid", status?.Status);
        Assert.Equal(PaidActivationLinks.CheckoutActivationCode(key, orderId), status?.Receipt?.ActivationCode);
        Assert.Equal(start.AddDays(30).UtcDateTime, status?.Receipt?.ExpiresAt);
    }

    [PaidSubscriptionPostgresTheory]
    [InlineData("plan_y", "19.96", "usd", "variant")]
    [InlineData("plan_m", "1.00", "usd", "amount")]
    [InlineData("plan_m", "19.96", "eur", "amount")]
    public async Task Payment_that_does_not_match_the_order_goes_to_review(
        string variant, string amount, string currency, string reason)
    {
        await CreateOrderAsync();
        api.Pay("pay_1", "mem_1", orderId, amount, start, variant: variant, currency: currency);
        api.Member("mem_1", "active", start.AddDays(30), start);

        Assert.Equal("review", await SyncAsync("payment.succeeded", "pay_1"));
        Assert.Equal("review", (await StatusAsync())?.Status);
        await InScope(async scope =>
        {
            var db = scope.GetRequiredService<AuthDbContext>();
            Assert.Equal(reason, (await db.PaidCheckoutOrders.SingleAsync()).ReviewReason);
            Assert.False(await db.PaidActivations.AnyAsync());
        });
    }

    [PaidSubscriptionPostgresFact]
    public async Task Unpaid_foreign_or_unknown_payments_never_activate()
    {
        await CreateOrderAsync();
        api.Pay("pay_open", "mem_1", orderId, "19.96", start, status: "open");
        api.Pay("pay_foreign", "mem_1", orderId, "19.96", start, account: "biz_otra");
        api.Pay("pay_unknown", "mem_1", Guid.NewGuid(), "19.96", start);
        Assert.Equal("unpaid", await SyncAsync("payment.succeeded", "pay_open"));
        Assert.Equal("ignored", await SyncAsync("payment.succeeded", "pay_foreign"));
        Assert.Equal("ignored", await SyncAsync("payment.succeeded", "pay_unknown"));
        Assert.Equal("ignored", await SyncAsync("payment.succeeded", "pay_missing"));
        Assert.Equal("pending", (await StatusAsync())?.Status);
    }

    [PaidSubscriptionPostgresFact]
    public async Task Second_charge_for_the_same_person_is_kept_for_review_without_touching_the_first()
    {
        await ActivateAsync();
        var second = Guid.NewGuid();
        // La segunda compra se abrió en otra pestaña antes de completarse la primera.
        await InScope(async scope =>
        {
            var db = scope.GetRequiredService<AuthDbContext>();
            var first = await db.PaidCheckoutOrders.AsNoTracking().SingleAsync();
            first.OrderId = second;
            first.Status = PaidCheckoutOrder.Pending;
            db.Add(first);
            await db.SaveChangesAsync();
        });
        api.Pay("pay_2", "mem_2", second, "19.96", start);
        api.Member("mem_2", "active", start.AddDays(30), start);
        api.Pay("pay_3", "mem_3", orderId, "19.96", start);
        api.Member("mem_3", "active", start.AddDays(30), start);

        Assert.Equal("review", await SyncAsync("payment.succeeded", "pay_2"));
        Assert.Equal("review", await SyncAsync("payment.succeeded", "pay_3"));
        Assert.Equal("paid", (await StatusAsync())?.Status);
        Assert.Equal("mem_1", (await RowAsync()).ProviderMembershipId);
    }

    [PaidSubscriptionPostgresFact]
    public async Task Renewal_extends_once_and_older_reads_do_not_roll_it_back()
    {
        await ActivateAsync();
        api.Pay("pay_2", "mem_1", orderId, "19.96", start.AddDays(30), reason: "subscription_cycle");
        api.Member("mem_1", "active", start.AddDays(60), start.AddDays(30));
        await SyncAsync("payment.succeeded", "pay_2");
        await SyncAsync("payment.succeeded", "pay_2");

        api.Member("mem_1", "active", start.AddDays(30), start);
        await SyncAsync("membership.updated", "mem_1");
        // El aviso del primer cobro puede llegar tarde.
        await SyncAsync("payment.succeeded", "pay_1");

        var row = await RowAsync();
        Assert.Equal("pay_2", row.ProviderPaymentId);
        Assert.Equal(start.AddDays(60).UtcDateTime, row.CurrentPeriodEnd);
        Assert.Equal(["renew"], await EventsAsync());
    }

    [PaidSubscriptionPostgresFact]
    public async Task Failed_renewal_keeps_the_grace_period_and_tells_the_member()
    {
        await ActivateAsync();
        api.Pay("pay_2", "mem_1", orderId, "19.96", start.AddDays(30), reason: "subscription_cycle", status: "open",
            recovery: "https://whop.com/recover/1");
        api.Member("mem_1", "past_due", start.AddDays(60), start.AddDays(30));
        await SyncAsync("payment.failed", "pay_2");

        var row = await RowAsync();
        Assert.Equal("active", row.MembershipState);
        Assert.Equal(start.AddDays(37).UtcDateTime, row.MembershipExpiresAt);
        await sender.Received(1).SendAsync(Arg.Is<EmailMessage>(m => m.To == Email
            && m.HtmlBody.Contains("https://whop.com/recover/1", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
    }

    [PaidSubscriptionPostgresFact]
    public async Task Cancellation_keeps_paid_time_and_ends_when_whop_ends_it()
    {
        await ActivateAsync();
        api.Member("mem_1", "active", start.AddDays(30), start.AddDays(1), cancelAtPeriodEnd: true);
        await SyncAsync("membership.updated", "mem_1");
        var scheduled = await RowAsync();
        Assert.Equal("active", scheduled.MembershipState);
        Assert.Equal(start.AddDays(30).UtcDateTime, scheduled.MembershipExpiresAt);

        api.Member("mem_1", "canceled", start.AddDays(30), start.AddDays(2));
        await SyncAsync("membership.updated", "mem_1");
        await SyncAsync("membership.updated", "mem_1");
        var ended = await RowAsync();
        Assert.Equal("canceled", ended.MembershipState);
        Assert.True(ended.MembershipExpiresAt <= DateTime.UtcNow);
        Assert.Equal(["cancel"], await EventsAsync());
    }

    [PaidSubscriptionPostgresFact]
    public async Task Full_refund_closes_access_even_if_the_membership_still_reads_active()
    {
        await ActivateAsync();
        api.Pay("pay_1", "mem_1", orderId, "19.96", start, refunded: "5.00");
        await SyncAsync("refund.created", "pay_1");
        Assert.Equal("active", (await RowAsync()).MembershipState);

        api.Pay("pay_1", "mem_1", orderId, "19.96", start, refunded: "19.96");
        await SyncAsync("refund.created", "pay_1");
        await SyncAsync("refund.updated", "pay_1");
        await SyncAsync("membership.updated", "mem_1");
        Assert.Equal("canceled", (await RowAsync()).MembershipState);
        Assert.Equal(["refund"], await EventsAsync());

        // Un cobro posterior sí devuelve el acceso.
        api.Pay("pay_2", "mem_1", orderId, "19.96", start.AddDays(30), reason: "subscription_cycle");
        api.Member("mem_1", "active", start.AddDays(60), start.AddDays(30));
        await SyncAsync("payment.succeeded", "pay_2");
        Assert.Equal("active", (await RowAsync()).MembershipState);
    }

    [PaidSubscriptionPostgresFact]
    public async Task Buyer_cannot_renew_a_real_membership_with_the_simulated_endpoint()
    {
        await ActivateAsync();
        var result = await InScope(s => s.GetRequiredService<PaidMembershipDemoService>()
            .ApplyAsync(orderId, Guid.NewGuid(), key, 0, "renew", default));
        Assert.Null(result.Receipt);
        Assert.Equal(start.AddDays(37).UtcDateTime, (await RowAsync()).MembershipExpiresAt);
    }

    [PaidSubscriptionPostgresFact]
    public async Task Erp_shows_live_charges_as_real_and_refuses_to_delete_them()
    {
        await ActivateAsync();
        var trace = await InScope(s => s.GetRequiredService<PaidSubscriptionTraceService>().DetailAsync(orderId, default));
        Assert.Equal("simulated", trace?.Subscription.Mode);

        await InScope(s => s.GetRequiredService<AuthDbContext>().PaidActivations
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Provider, WhopSettings.LiveProvider)));
        trace = await InScope(s => s.GetRequiredService<PaidSubscriptionTraceService>().DetailAsync(orderId, default));
        Assert.Equal("live", trace?.Subscription.Mode);
        Assert.False(trace?.CanDelete);
        Assert.Equal(start.AddDays(30).UtcDateTime, trace?.Subscription.ExpiresAt);
        Assert.Equal(PaidSubscriptionDeleteOutcome.NotEligible, await InScope(s =>
            s.GetRequiredService<PaidSubscriptionTraceService>().DeleteSimulatedAsync(orderId, default)));
    }

    [PaidSubscriptionPostgresFact]
    public async Task Inbox_stores_each_notice_once_retries_failures_and_reconciliation_recovers_lost_ones()
    {
        await CreateOrderAsync();
        var worker = new WhopSyncWorker(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<WhopSettings>(), NullLogger<WhopSyncWorker>.Instance);
        await StoreAsync("msg_1", FakeWhop.Account);
        await StoreAsync("msg_1", FakeWhop.Account);
        await StoreAsync("msg_2", "biz_otra");

        api.Down = true;
        await InScope(s => worker.ProcessInboxAsync(s, default));
        var failed = await NoticeAsync();
        Assert.Equal(("failed", 1), (failed.Outcome, failed.Attempts));
        Assert.NotNull(failed.NextAttemptAt);

        api.Down = false;
        api.Pay("pay_1", "mem_1", orderId, "19.96", start);
        api.Member("mem_1", "active", start.AddDays(30), start);
        await InScope(s => s.GetRequiredService<AuthDbContext>().PaymentWebhookEvents
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.NextAttemptAt, (DateTime?)null)));
        // El aviso ya no se reintenta: la conciliación encuentra el pago por su cuenta.
        await InScope(s => worker.ReconcileOrdersAsync(s, TimeSpan.FromHours(1), default));
        Assert.Equal("paid", (await StatusAsync())?.Status);

        api.Member("mem_1", "canceled", start.AddDays(30), start.AddDays(1));
        await InScope(s => s.GetRequiredService<AuthDbContext>().PaidActivations
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ProviderSyncedAt, DateTime.UtcNow.AddDays(-2))));
        await InScope(s => worker.ReconcileMembershipsAsync(s, default));
        Assert.Equal("canceled", (await RowAsync()).MembershipState);

        Task StoreAsync(string id, string account) => InScope(s => s.GetRequiredService<WhopWebhookInbox>().StoreAsync(id,
            JsonSerializer.SerializeToElement(new { account_id = account, type = "payment.succeeded", data = new { id = "pay_1" } }),
            default));
        Task<PaymentWebhookEvent> NoticeAsync() => InScope(s =>
            s.GetRequiredService<AuthDbContext>().PaymentWebhookEvents.AsNoTracking().SingleAsync());
    }

    private Task<PaidOrderCheckout?> CreateOrderAsync() => InScope(s => s.GetRequiredService<PaidOrderService>()
        .CreateAsync(new(orderId, key, Email, "Persona de prueba", "monthly", "es"), default));

    private async Task ActivateAsync()
    {
        await CreateOrderAsync();
        api.Pay("pay_1", "mem_1", orderId, "19.96", start);
        api.Member("mem_1", "active", start.AddDays(30), start);
        Assert.Equal("applied", await SyncAsync("payment.succeeded", "pay_1"));
    }

    private Task<string> SyncAsync(string type, string id) =>
        InScope(s => s.GetRequiredService<WhopSyncService>().ProcessAsync(type, id, default));

    private Task<PaidOrderView?> StatusAsync() =>
        InScope(s => s.GetRequiredService<PaidOrderService>().StatusAsync(orderId, key, default));

    private Task<PaidActivation> RowAsync() =>
        InScope(s => s.GetRequiredService<AuthDbContext>().PaidActivations.AsNoTracking().SingleAsync());

    private Task<string[]> EventsAsync() => InScope(s => s.GetRequiredService<AuthDbContext>().PaidMembershipDemoEvents
        .OrderBy(x => x.Revision).Select(x => x.Kind).ToArrayAsync());

    private async Task<T> InScope<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    private async Task InScope(Func<IServiceProvider, Task> work)
    {
        await using var scope = services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }

    private async Task ExecuteAdminAsync(string sql)
    {
        // El identificador lo construye el test, nunca viene de una solicitud.
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FakeWhop : HttpMessageHandler
    {
        public const string Account = "biz_1";
        private readonly Dictionary<string, JsonObject> resources = [];
        public int CheckoutsCreated { get; private set; }
        public bool Down { get; set; }

        public void Pay(string id, string membership, Guid order, string amount, DateTimeOffset paidAt,
            string variant = "plan_m", string currency = "usd", string status = "paid",
            string reason = "subscription_create", string account = Account, string refunded = "0.00", string? recovery = null)
        {
            JsonObject Money(string value) => new() { ["amount"] = value, ["currency"] = currency, ["decimals"] = 2 };
            resources["payments/" + id] = new()
            {
                ["id"] = id, ["account_id"] = account, ["variant_id"] = variant, ["membership_id"] = membership,
                ["status"] = status, ["billing_reason"] = reason, ["subtotal"] = Money(amount), ["total"] = Money(amount),
                ["refunded_amount"] = Money(refunded), ["recovery_url"] = recovery,
                ["paid_at"] = status == "paid" ? paidAt.ToString("O", CultureInfo.InvariantCulture) : null,
                ["metadata"] = new JsonObject { ["order_id"] = order.ToString("D"), ["otro"] = 1 },
            };
        }

        public void Member(string id, string status, DateTimeOffset periodEnd, DateTimeOffset updatedAt,
            bool cancelAtPeriodEnd = false) => resources["memberships/" + id] = new()
            {
                ["id"] = id, ["status"] = status, ["cancel_at_period_end"] = cancelAtPeriodEnd,
                ["current_period_end"] = periodEnd.ToString("O", CultureInfo.InvariantCulture),
                ["updated_at"] = updatedAt.ToString("O", CultureInfo.InvariantCulture),
            };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            var path = request.RequestUri!.AbsolutePath["/api/v1/".Length..];
            JsonNode? body = null;
            if (path == "checkout_configurations") body = new JsonObject { ["id"] = $"ch_{++CheckoutsCreated}" };
            else if (path == "payments") body = new JsonObject
            {
                ["data"] = new JsonArray([.. resources.Where(x => x.Key.StartsWith("payments/", StringComparison.Ordinal))
                    .Select(x => x.Value.DeepClone())]),
                ["page_info"] = new JsonObject { ["has_next_page"] = false, ["end_cursor"] = null },
            };
            else if (resources.TryGetValue(path, out var found)) body = found;
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
                });
        }
    }
}

public sealed class PaidSubscriptionPostgresTheoryAttribute : TheoryAttribute
{
    public PaidSubscriptionPostgresTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION")))
            Skip = "Requiere COP_TEST_DB_CONNECTION de PostgreSQL desechable.";
    }
}
