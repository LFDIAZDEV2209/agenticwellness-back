using CoppAddresd.Auth.Data;
using CoppAddresd.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Auth.Services;

/// <summary>
/// Anonimiza de forma irreversible las cuentas cuya retención de 90 días venció.
/// También elimina los eventos de analítica por sujeto y por antigüedad.
/// </summary>
public class AccountPurgeService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private const int AnalyticsRetentionDays = 90;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AccountPurgeService> _logger;

    public AccountPurgeService(
        IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<AccountPurgeService> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await PurgeExpiredAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Account purge run failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<int> PurgeExpiredAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        var now = DateTime.UtcNow;

        // Auth puede arrancar antes de que la API aplique su migración.
        var hasAnalytics = await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('analytics.pilot_events') IS NOT NULL AS "Value"
            """).SingleAsync(ct);
        if (hasAnalytics)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM analytics.pilot_events WHERE occurred_at < {now.AddDays(-AnalyticsRetentionDays)}
                """, ct);
        }

        var users = await db.Users
            .Where(u => u.PurgeAfter != null && u.PurgeAfter <= now && u.PurgedAt == null && !u.IsActive)
            .ToListAsync(ct);

        var analyticsKey = _configuration[PilotAnalyticsPseudonym.KeyPath];
        var purgeAnalyticsSubjects = hasAnalytics && PilotAnalyticsPseudonym.IsValidKey(analyticsKey);
        if (hasAnalytics && users.Count > 0 && !purgeAnalyticsSubjects &&
            await db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (SELECT 1 FROM analytics.pilot_events) AS "Value"
                """).SingleAsync(ct))
        {
            throw new InvalidOperationException("Falta la clave válida de analítica para completar la purga de cuentas.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var user in users)
        {
            if (purgeAnalyticsSubjects)
            {
                var subject = PilotAnalyticsPseudonym.Compute(analyticsKey, user.Id);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    DELETE FROM analytics.pilot_events WHERE subject = {subject}
                    """, ct);
            }

            var placeholder = $"deleted-{user.Id:N}@deleted.invalid";
            user.Email = placeholder;
            user.NormalizedEmail = placeholder.ToUpperInvariant();
            user.UserName = placeholder;
            user.NormalizedUserName = placeholder.ToUpperInvariant();
            user.FirstName = "Cuenta";
            user.LastName = "eliminada";
            user.PhoneNumber = null;
            user.PasswordHash = null;
            user.SecurityStamp = Guid.NewGuid().ToString();
            user.PurgedAt = now;
            user.UpdatedAt = now;

            // Perfil del paciente (app.patient_profiles): se borran los identificadores
            // personales; los registros clínicos quedan sin vínculo identificable.
            await db.Database.ExecuteSqlRawAsync(
                """
                UPDATE app.patient_profiles SET
                    first_name = 'Cuenta', last_name = 'eliminada', middle_name = NULL,
                    document_number = NULL, date_of_birth = NULL, phone_country_code = NULL,
                    phone_number = NULL, email = NULL, address = NULL, postal_code = NULL,
                    emergency_contact = NULL, member_id = NULL, league_nickname = NULL,
                    league_opt_in = FALSE, notes = NULL, medical_record_number = NULL,
                    updated_at = {0}
                WHERE user_id = {1}
                """,
                [now, user.Id], ct);

            // Los valores clínicos quedan según su política de retención, pero ni
            // las notas libres ni los IDs de dispositivos deben reidentificar la cuenta.
            if (await db.Database.SqlQueryRaw<bool>("""
                    SELECT to_regclass('app.wellness_vital_readings') IS NOT NULL AS "Value"
                    """).SingleAsync(ct))
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE app.wellness_vital_readings v SET device = NULL, note = NULL
                    FROM app.patient_profiles p WHERE p.user_id = {user.Id} AND v.patient_id = p.id
                      AND (v.device IS NOT NULL OR v.note IS NOT NULL)
                    """, ct);
            }

            db.RefreshTokens.RemoveRange(db.RefreshTokens.Where(rt => rt.UserId == user.Id));
            db.UserPreferences.RemoveRange(db.UserPreferences.Where(p => p.UserId == user.Id));
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        // Códigos de entrega app → web ya usados o vencidos: no tienen valor tras un día.
        await db.AccountDeletionHandoffs
            .Where(h => h.ExpiresAt < now.AddDays(-1))
            .ExecuteDeleteAsync(ct);
        await db.AccountDeletionSessions
            .Where(s => s.ExpiresAt < now.AddDays(-1))
            .ExecuteDeleteAsync(ct);

        if (users.Count > 0)
        {
            _logger.LogInformation("Purged {Count} expired accounts", users.Count);
        }
        return users.Count;
    }
}
