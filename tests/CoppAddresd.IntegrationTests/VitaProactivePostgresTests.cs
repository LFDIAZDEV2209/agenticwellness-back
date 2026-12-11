using CoppAddresd.Application.DTOs.Ai;
using CoppAddresd.Application.Features.Notifications;
using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities.VitaProactive;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Repositories;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.IntegrationTests;

/// <summary>
/// Vita proactiva contra PostgreSQL real en una base efímera de nombre único
/// (nunca la configurada): migración up/down/up, opt-in obligatorio y
/// reclamación única por (usuario, tema, día local).
/// </summary>
public sealed class VitaProactivePostgresTests : IAsyncLifetime
{
    private const string Migration = "20261211032551_AddVitaProactive";
    // 21:30 UTC = 16:30 en Bogotá: ventana de plan_idle.
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 21, 30, 0, TimeSpan.Zero);
    private readonly string server = Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION") ?? "";
    private string database = "";
    private string connection = "";

    private AppDbContext Context() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection, pg => pg.EnableRetryOnFailure()).Options);

    public async Task InitializeAsync()
    {
        if (server.Length == 0) return;
        database = $"copp_vita_proactive_test_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(server) { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\" TEMPLATE template0", admin))
            await command.ExecuteNonQueryAsync();
        connection = new NpgsqlConnectionStringBuilder(server) { Database = database }.ConnectionString;
        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA auth; CREATE TABLE auth.\"Users\" (\"Id\" uuid PRIMARY KEY, \"SecurityStamp\" text NULL);");
        await db.GetService<IMigrator>().MigrateAsync(Migration);
    }

    public async Task DisposeAsync()
    {
        if (database.Length == 0) return;
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(server) { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", admin);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<(Guid User, Guid Patient)> PatientAsync(AppDbContext db)
    {
        var user = Guid.NewGuid();
        var patient = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO auth.\"Users\" (\"Id\") VALUES ({user})");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO app.patient_profiles (id, user_id, first_name, last_name, timezone, status)
            VALUES ({patient}, {user}, 'Ana', 'Prueba', 'America/Bogota', 'Activo')
            """);
        return (user, patient);
    }

    private static VitaProactivePreference OptIn(Guid user) => new()
    {
        UserId = user, Enabled = true, MaxPerDay = 2,
        Channels = new VitaProactiveChannels { Push = true, Chat = true },
        QuietStart = new TimeOnly(21, 30), QuietEnd = new TimeOnly(8, 0),
        MutedTopics = [], ConsentVersion = "vita-proactive-v1", ConsentedAt = Now.UtcDateTime.AddDays(-1),
        UpdatedAt = Now.UtcDateTime,
    };

    private static (VitaProactiveJob Job, IAiServiceClient Ai, ISender Sender) Job(AppDbContext db)
    {
        var signals = Substitute.For<IVitaProactiveSignalReader>();
        signals.ReadAsync(default!, default, default!, default).ReturnsForAnyArgs(
            new VitaProactiveSignals("ok", true, 0, false, 3, 1, 1, null, Now.UtcDateTime));
        var ai = Substitute.For<IAiServiceClient>();
        ai.DeliverProactiveAsync(default!, default).ReturnsForAnyArgs(
            new ProactiveDeliveryResult("sent", "msg-1", "Hola Ana, tu día del plan sigue abierto.", null, "v1"));
        var sender = Substitute.For<ISender>();
        var clock = new FixedClock(Now);
        var job = new VitaProactiveJob(new VitaProactiveRepository(db, clock), signals, new NotificationLogRepository(db),
            ai, sender, new StaticMonitor(new VitaProactiveSettings { Enabled = true }), clock,
            NullLogger<VitaProactiveJob>.Instance);
        return (job, ai, sender);
    }

    [NutritionPostgresFact]
    public async Task Sin_opt_in_no_encola_no_es_candidato_y_no_envia()
    {
        await using var db = Context();
        var (user, patient) = await PatientAsync(db);
        var repo = new VitaProactiveRepository(db, new FixedClock(Now));
        var (job, ai, sender) = Job(db);

        Assert.False(await repo.EnqueueAsync(patient, C.CheckinWrap, default));
        Assert.Empty(await repo.ListCandidatesAsync(null, 100, default));
        var run = await job.RunAsync();
        Assert.Equal(0, run.Sent);

        // Evaluado directamente (p. ej. evento heredado): calla y deja rastro no_consent.
        var candidate = (await repo.GetCandidateAsync(user, default))!;
        await job.EvaluateAsync(candidate, []);
        // Preferencias guardadas pero desactivadas: igual de mudo.
        var disabled = OptIn(user);
        disabled.Enabled = false;
        await repo.SavePreferenceAsync(disabled, default);
        await job.EvaluateAsync(candidate, []);

        await ai.DidNotReceiveWithAnyArgs().DeliverProactiveAsync(default!, default);
        await sender.DidNotReceiveWithAnyArgs().Send(default(SendPushNotificationCommand)!, default);
        Assert.Equal(0, await db.AppNotifications.CountAsync(n => n.PatientId == patient));
        var events = await db.VitaProactiveEvents.AsNoTracking().Where(e => e.UserId == user).ToListAsync();
        var row = Assert.Single(events);
        Assert.Equal((C.Decisions.Suppressed, C.Reasons.NoConsent), (row.Decision, row.Reason));
    }

    [NutritionPostgresFact]
    public async Task Con_opt_in_envia_una_vez_cuenta_en_el_tope_global_y_el_feedback_silencia()
    {
        await using var db = Context();
        var (user, patient) = await PatientAsync(db);
        var repo = new VitaProactiveRepository(db, new FixedClock(Now));
        await repo.SavePreferenceAsync(OptIn(user), default);
        var (job, ai, sender) = Job(db);

        var first = await job.RunAsync();
        var second = await job.RunAsync();

        Assert.Equal((1, 0), (first.Sent, second.Sent));
        await ai.ReceivedWithAnyArgs(1).DeliverProactiveAsync(default!, default);
        await sender.Received(1).Send(Arg.Is<SendPushNotificationCommand>(c => c.SkipChat), Arg.Any<CancellationToken>());
        Assert.Equal(1, await db.AppNotifications.CountAsync(n => n.PatientId == patient && n.Type == VitaProactiveJob.NotificationType));
        var sent = await db.VitaProactiveEvents.AsNoTracking().SingleAsync(e => e.UserId == user && e.Decision == C.Decisions.Sent);
        Assert.Equal((C.PlanIdle, new DateOnly(2026, 12, 10), C.ChannelPush), (sent.Trigger, sent.LocalDate, sent.Channel));
        Assert.DoesNotContain("\"value\"", sent.DataRefs);

        await repo.ApplyFeedbackAsync(sent, C.Feedback.MuteTopic, Now.UtcDateTime, default);
        await repo.ApplyFeedbackAsync(sent, C.Feedback.MuteTopic, Now.UtcDateTime, default);
        Assert.Equal([C.PlanIdle], (await repo.GetPreferenceAsync(user, default))!.MutedTopics);
        Assert.Null(await repo.GetEventAsync(sent.Id, Guid.NewGuid(), default));
    }

    [NutritionPostgresFact]
    public async Task Reclamacion_unica_por_tema_y_dia_y_restricciones_de_la_tabla()
    {
        await using var db = Context();
        var (user, patient) = await PatientAsync(db);
        var repo = new VitaProactiveRepository(db, new FixedClock(Now));
        await repo.SavePreferenceAsync(OptIn(user), default);

        Assert.True(await repo.EnqueueAsync(patient, C.CheckinWrap, default));
        Assert.False(await repo.EnqueueAsync(patient, C.CheckinWrap, default));
        var queued = Assert.Single(await repo.ListQueuedAsync(10, default));
        Assert.True(await repo.TryClaimQueuedAsync(queued.Id, default));
        Assert.False(await repo.TryClaimQueuedAsync(queued.Id, default));
        // Fallido libera el hueco: la siguiente pasada puede reintentar.
        await repo.CompleteAsync(queued.Id, new VitaProactiveOutcome(C.Decisions.Failed, C.Reasons.DeliveryError), default);
        Assert.True(await repo.EnqueueAsync(patient, C.CheckinWrap, default));

        // Keyset de candidatos.
        var page = await repo.ListCandidatesAsync(null, 10, default);
        Assert.Equal(user, Assert.Single(page).UserId);
        Assert.Empty(await repo.ListCandidatesAsync(user, 10, default));

        // Habilitado sin consentimiento sellado viola el check.
        var invalid = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO app.vita_proactive_preferences (user_id, enabled) VALUES ({Guid.NewGuid()}, true)"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, invalid.SqlState);
        var badTrigger = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO app.vita_proactive_events (id, user_id, patient_id, trigger, topic, local_date, decision)
            VALUES ({Guid.NewGuid()}, {user}, {patient}, 'adherence', 'adherence', '2026-12-10', 'queued')
            """));
        Assert.Equal(PostgresErrorCodes.CheckViolation, badTrigger.SqlState);
    }

    [NutritionPostgresFact]
    public async Task Migracion_down_up_solo_toca_sus_dos_tablas()
    {
        await using var db = Context();
        var previous = db.Database.GetMigrations().TakeWhile(name => name != Migration).Last();
        await db.GetService<IMigrator>().MigrateAsync(previous);
        Assert.Equal(0, await Count(db, "vita_proactive_%"));
        Assert.Equal(1, await Count(db, "patient_profiles"));
        await db.GetService<IMigrator>().MigrateAsync(Migration);
        Assert.Equal(2, await Count(db, "vita_proactive_%"));
    }

    private static Task<int> Count(AppDbContext db, string like) => db.Database.SqlQuery<int>(
        $"SELECT COUNT(*)::int AS \"Value\" FROM information_schema.tables WHERE table_schema = 'app' AND table_name LIKE {like}")
        .SingleAsync();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StaticMonitor(VitaProactiveSettings value) : IOptionsMonitor<VitaProactiveSettings>
    {
        public VitaProactiveSettings CurrentValue => value;
        public VitaProactiveSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<VitaProactiveSettings, string?> listener) => null;
    }
}
