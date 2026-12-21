using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Auth.Services;

/// <summary>Procesa los avisos guardados y recupera los que Whop no llegó a entregar.</summary>
internal sealed class WhopSyncWorker(
    IServiceScopeFactory scopes, WhopSettings settings, ILogger<WhopSyncWorker> logger) : BackgroundService
{
    private const int MaxAttempts = 12;
    private const int Batch = 16;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RecentOrders = TimeSpan.FromHours(1);
    private static readonly TimeSpan OrderWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan OrderRetention = TimeSpan.FromDays(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var interval = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var nextRecent = DateTime.MinValue;
        var nextFull = DateTime.MinValue;
        while (await interval.WaitForNextTickAsync(stoppingToken))
        {
            await RunAsync("avisos", ProcessInboxAsync, stoppingToken);
            var now = DateTime.UtcNow;
            if (now >= nextRecent)
            {
                nextRecent = now.AddSeconds(30);
                await RunAsync("compras recientes",
                    (services, ct) => ReconcileOrdersAsync(services, RecentOrders, ct), stoppingToken);
            }
            if (now >= nextFull)
            {
                nextFull = now.AddMinutes(30);
                await RunAsync("compras",
                    (services, ct) => ReconcileOrdersAsync(services, OrderWindow, ct), stoppingToken);
                await RunAsync("membresías", ReconcileMembershipsAsync, stoppingToken);
                await RunAsync("compras abandonadas", DeleteAbandonedAsync, stoppingToken);
            }
        }
    }

    private async Task RunAsync(string task, Func<IServiceProvider, CancellationToken, Task> work, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await work(scope.ServiceProvider, ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Falló la sincronización de {Task} con Whop ({ErrorType}).", task, error.GetType().Name);
        }
    }

    internal async Task ProcessInboxAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<AuthDbContext>();
        var sync = services.GetRequiredService<WhopSyncService>();
        var due = await Due(db, DateTime.UtcNow).OrderBy(x => x.NextAttemptAt).Select(x => x.WebhookId)
            .Take(Batch).ToListAsync(ct);
        foreach (var id in due)
        {
            var now = DateTime.UtcNow;
            var claimed = await Due(db, now).Where(x => x.WebhookId == id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.LeaseUntil, now + Lease)
                .SetProperty(x => x.Attempts, x => x.Attempts + 1), ct);
            if (claimed == 0) continue;

            var notice = await db.PaymentWebhookEvents.AsNoTracking().SingleAsync(x => x.WebhookId == id, ct);
            var (outcome, retry) = await ProcessAsync(sync, notice, ct);
            await db.PaymentWebhookEvents.Where(x => x.WebhookId == id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.NextAttemptAt, retry)
                .SetProperty(x => x.LeaseUntil, (DateTime?)null)
                .SetProperty(x => x.Outcome, outcome), ct);
        }
    }

    private async Task<(string Outcome, DateTime? Retry)> ProcessAsync(
        WhopSyncService sync, PaymentWebhookEvent notice, CancellationToken ct)
    {
        try
        {
            return (await sync.ProcessAsync(notice.Type, notice.ResourceId, ct), null);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            DateTime? retry = notice.Attempts < MaxAttempts
                ? DateTime.UtcNow.AddSeconds(Math.Min(3600, 5 * Math.Pow(2, notice.Attempts))) : null;
            logger.Log(retry is null ? LogLevel.Error : LogLevel.Warning,
                "Falló el aviso {Type} de Whop, intento {Attempt} ({ErrorType}).",
                notice.Type, notice.Attempts, error.GetType().Name);
            return ("failed", retry);
        }
    }

    internal async Task ReconcileOrdersAsync(IServiceProvider services, TimeSpan window, CancellationToken ct)
    {
        var db = services.GetRequiredService<AuthDbContext>();
        var since = DateTime.UtcNow - window;
        var pending = await db.PaidCheckoutOrders.AsNoTracking()
            .Where(x => x.Status == PaidCheckoutOrder.Pending && x.Provider == settings.Provider
                && x.CheckoutConfigurationId != null && x.CreatedAt >= since)
            .ToDictionaryAsync(x => x.OrderId, x => x.CreatedAt, ct);
        if (pending.Count == 0)
            return;

        var paid = await services.GetRequiredService<WhopClient>().ListPaidSinceAsync(pending.Values.Min(), ct);
        var sync = services.GetRequiredService<WhopSyncService>();
        foreach (var payment in paid.Where(x => x.OrderId is { } order && pending.ContainsKey(order)))
            await sync.SyncPaymentAsync(payment.Id, ct);
    }

    internal async Task ReconcileMembershipsAsync(IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<AuthDbContext>();
        var now = DateTime.UtcNow;
        var daily = now.AddDays(-1);
        var hourly = now.AddHours(-1);
        var due = await db.PaidActivations.AsNoTracking()
            .Where(x => x.Provider == settings.Provider && x.MembershipState == "active" && x.ProviderPaymentId != null
                && (x.ProviderSyncedAt == null || x.ProviderSyncedAt < daily
                    || x.CurrentPeriodEnd < now && x.ProviderSyncedAt < hourly))
            .OrderBy(x => x.ProviderSyncedAt).Select(x => x.ProviderPaymentId!).Take(200).ToListAsync(ct);
        var sync = services.GetRequiredService<WhopSyncService>();
        foreach (var paymentId in due)
            await sync.SyncPaymentAsync(paymentId, ct);
    }

    /// <summary>Una compra abandonada no justifica conservar el nombre y el correo.</summary>
    private static Task DeleteAbandonedAsync(IServiceProvider services, CancellationToken ct)
    {
        var stale = DateTime.UtcNow - OrderRetention;
        return services.GetRequiredService<AuthDbContext>().PaidCheckoutOrders
            .Where(x => x.Status == PaidCheckoutOrder.Pending && x.CreatedAt < stale).ExecuteDeleteAsync(ct);
    }

    private static IQueryable<PaymentWebhookEvent> Due(AuthDbContext db, DateTime now) =>
        db.PaymentWebhookEvents.Where(x => x.NextAttemptAt <= now && (x.LeaseUntil == null || x.LeaseUntil <= now));
}
