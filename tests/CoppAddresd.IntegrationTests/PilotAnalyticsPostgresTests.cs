using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Features.Analytics;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Services;
using CoppAddresd.Domain.Entities.Analytics;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Repositories;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace CoppAddresd.IntegrationTests;

public sealed class PilotAnalyticsPostgresTests : IAsyncLifetime
{
    private const string Migration = "20261130161428_AddPilotAnalyticsEvents";
    private const string DeleteGrant = "20261130183000_GrantPilotAnalyticsDelete";
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 18, 0, 0, TimeSpan.Zero);
    private readonly string database = $"copp_analytics_test_{Guid.NewGuid():N}";
    private readonly string? server = Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION");
    private bool created;

    [PilotAnalyticsPostgresFact]
    public async Task PlanSueltoConfirmadoApareceEnElResumenUtcAunqueElRelojDelClienteSeAdelante()
    {
        var now = new DateTimeOffset(2026, 11, 30, 23, 58, 0, TimeSpan.Zero);
        const string issuer = "pilot-analytics-test";
        var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Host.UseDefaultServiceProvider(options => options.ValidateOnBuild = false);
        builder.Configuration["PilotAnalytics:PseudonymKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        builder.Services.AddSingleton<TimeProvider>(new Clock(now));
        builder.Services.AddScoped(_ => Context());
        builder.Services.AddScoped<IPilotAnalyticsStore, PilotAnalyticsStore>();
        builder.Services.AddMediatR(config => config.RegisterServicesFromAssemblyContaining<RecordPilotAnalyticsBatch>());
        builder.Services.AddControllers().AddApplicationPart(typeof(PilotAnalyticsController).Assembly);
        builder.Services.AddPilotAnalyticsApi(builder.Configuration, builder.Environment);
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new()
            {
                IssuerSigningKey = key,
                ValidIssuer = issuer,
                ValidAudiences = ["app", "erp"],
            };
        });

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapControllers();
        await app.StartAsync();

        using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        using var received = await PostAsync(Batch(Event("plan_generado", now.AddMinutes(1))));
        Assert.Equal(HttpStatusCode.NoContent, received.StatusCode);

        var summary = await GetSummaryAsync(days: 1);
        Assert.Equal("2026-11-30", summary.GetProperty("from").GetString());
        Assert.Equal("2026-11-30", summary.GetProperty("to").GetString());
        var counts = summary.GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("planGenerated").GetInt64());
        Assert.Equal(0, counts.GetProperty("protocolCompleted").GetInt64());
        Assert.Equal(0, counts.GetProperty("registrationStarted").GetInt64());
        Assert.Equal(0, summary.GetProperty("adherenceRate").GetDecimal());

        using var outside = await PostAsync(Batch(
            Event("plan_generado", now.AddDays(-1)), Event("plan_generado", now.AddMinutes(2))));
        Assert.Equal(HttpStatusCode.NoContent, outside.StatusCode);
        Assert.Equal(1, (await GetSummaryAsync(days: 1)).GetProperty("counts").GetProperty("planGenerated").GetInt64());
        Assert.Equal(2, (await GetSummaryAsync(days: 2)).GetProperty("counts").GetProperty("planGenerated").GetInt64());

        async Task<HttpResponseMessage> PostAsync(JsonElement body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/analytics/pilot/events/batch");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token("app"));
            request.Content = JsonContent.Create(body);
            return await http.SendAsync(request);
        }

        async Task<JsonElement> GetSummaryAsync(int days)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/analytics/pilot/summary?days={days}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token("erp"));
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        string Token(string audience)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()) };
            if (audience == "erp")
                claims.Add(new(ClaimTypes.Role, "Admin"));
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience,
                claims, expires: DateTime.UtcNow.AddMinutes(5),
                signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256)));
        }
    }

    [PilotAnalyticsPostgresFact]
    public async Task Los16EventosSeGuardanUnaVezConReintentosConcurrentesYAlimentanElResumen()
    {
        (string name, object? dimensions)[] catalog =
        [
            ("registro_iniciado", null), ("registro_completado", null), ("objetivo_elegido", null),
            ("plan_generado", null), ("paso_completado", new { paso = "vitals" }),
            ("protocolo_completado", null), ("cofre_abierto", null), ("bateria_pregunta_mostrada", null),
            ("bateria_completada", null), ("medicion_registrada", new { tipo = "weight", origen = "apple_health" }),
            ("sync_apple_ok", null), ("sync_apple_error", null), ("ia_consulta", new { modulo = "wellness" }),
            ("sos_activado", null), ("racha_perdida", null), ("nivel_subido", null),
        ];

        var firstUser = Guid.NewGuid();
        var events = catalog.Select((entry, index) => Event(entry.name, Now.AddHours(-2).AddSeconds(index), entry.dimensions)).ToArray();
        var batch = Batch([.. events, events[0]]);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RecordAsync(firstUser, batch)));
        await RecordAsync(firstUser, batch);

        await using var db = Context();
        var rows = await db.Set<PilotAnalyticsEvent>().OrderBy(row => row.OccurredAt).ToArrayAsync();
        Assert.Equal(catalog.Select(x => x.name), rows.Select(x => x.Name));
        var subject = Assert.Single(rows.Select(x => x.Subject).Distinct());
        Assert.Matches("^[a-f0-9]{64}$", subject);
        Assert.NotEqual(firstUser.ToString(), subject);
        Assert.Equal("vitals", rows[4].Step);
        Assert.Equal("weight", rows[9].MeasurementType);
        Assert.Equal("apple_health", rows[9].Source);
        Assert.Equal("wellness", rows[12].Module);

        // Un segundo usuario reutiliza el mismo UUID/timestamp sin colisionar.
        await RecordAsync(Guid.NewGuid(), Batch(events[0], events[3], Event("protocolo_completado", Now.AddHours(-3))));
        // Los eventos fuera de la ventana y los completados sin inicio no crean numeradores.
        await RecordAsync(Guid.NewGuid(), Batch(Event("registro_iniciado", Now.AddDays(-2)),
            Event("registro_completado", Now.AddHours(-1)), Event("protocolo_completado", Now.AddHours(-1))));

        var summary = new GetPilotAnalyticsSummaryHandler(new PilotAnalyticsStore(db), new Clock());
        var result = Assert.IsType<PilotAnalyticsSummary>(await summary.Handle(new(1), default));
        Assert.Equal(new PilotAnalyticsCounts(2, 1, 2, 1), result.Counts);
        Assert.Equal(0.5m, result.ActivationRate);
        Assert.Equal(0.5m, result.AdherenceRate);
    }

    [PilotAnalyticsPostgresFact]
    public async Task MigracionCreaIndicesYPermiteRevertirYVolverAAplicar()
    {
        await using var db = Context();
        Assert.Contains(Migration, await db.Database.GetAppliedMigrationsAsync());
        Assert.Contains(DeleteGrant, await db.Database.GetAppliedMigrationsAsync());
        var names = await db.Database.SqlQueryRaw<string>(
            """SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = 'analytics' AND tablename = 'pilot_events'""")
            .ToArrayAsync();

        Assert.Equal(new[] { "PK_pilot_events", "ix_pilot_events_occurred_at" }, names.Order(StringComparer.Ordinal));
        Assert.True(await db.Database.SqlQueryRaw<bool>("""
            SELECT (has_schema_privilege('app_user', 'analytics', 'USAGE')
                AND has_table_privilege('app_user', 'analytics.pilot_events', 'SELECT')
                AND has_table_privilege('app_user', 'analytics.pilot_events', 'INSERT')
                AND has_table_privilege('app_user', 'analytics.pilot_events', 'DELETE')) AS "Value"
            """).SingleAsync());

        var migrator = db.GetService<IMigrator>();
        var previous = db.Database.GetMigrations().TakeWhile(id => id != Migration).Last();
        await migrator.MigrateAsync(previous);
        Assert.False(await db.Database.SqlQueryRaw<bool>(
            """SELECT to_regclass('analytics.pilot_events') IS NOT NULL AS "Value" """).SingleAsync());
        await migrator.MigrateAsync();
        Assert.False(await db.Set<PilotAnalyticsEvent>().AnyAsync());
    }

    [PilotAnalyticsPostgresFact]
    public async Task PurgaBorraElSubjectExactoYLosEventosVencidos()
    {
        var now = DateTimeOffset.UtcNow;
        var deleting = new ApplicationUser { Id = Guid.NewGuid(), IsActive = false, PurgeAfter = now.UtcDateTime.AddDays(-1) };
        var active = new ApplicationUser { Id = Guid.NewGuid() };
        await using var services = new ServiceCollection()
            .AddDbContext<AuthDbContext>(options => options.UseNpgsql(ConnectionString(database)))
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var auth = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        auth.Users.AddRange(deleting, active);
        await auth.SaveChangesAsync();

        await RecordAsync(deleting.Id, Batch(Event("registro_iniciado", now.AddMinutes(-1))), now);
        await RecordAsync(active.Id, Batch(
            Event("plan_generado", now.AddMinutes(-1)), Event("cofre_abierto", now.AddDays(-91))), now);

        var configuration = new ConfigurationManager();
        using var service = new AccountPurgeService(services.GetRequiredService<IServiceScopeFactory>(),
            configuration, NullLogger<AccountPurgeService>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PurgeExpiredAsync(default));
        await auth.Entry(deleting).ReloadAsync();
        Assert.Null(deleting.PurgedAt);

        await using var db = Context();
        Assert.Equal(2, await db.Set<PilotAnalyticsEvent>().CountAsync());

        configuration["PilotAnalytics:PseudonymKey"] = Convert.ToBase64String(new byte[32]);
        Assert.Equal(1, await service.PurgeExpiredAsync(default));
        Assert.Equal(0, await service.PurgeExpiredAsync(default));
        await auth.Entry(deleting).ReloadAsync();
        Assert.NotNull(deleting.PurgedAt);
        Assert.Equal("plan_generado", await db.Set<PilotAnalyticsEvent>().Select(x => x.Name).SingleAsync());
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(server))
            return;

        await ExecuteAdminAsync($"""CREATE DATABASE "{database}" TEMPLATE template0""");
        created = true;

        await using var auth = new AuthDbContext(
            new DbContextOptionsBuilder<AuthDbContext>().UseNpgsql(ConnectionString(database)).Options);
        await auth.Database.ExecuteSqlRawAsync(auth.Database.GenerateCreateScript());
        await using var db = Context();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (created)
            await ExecuteAdminAsync($"""DROP DATABASE IF EXISTS "{database}" WITH (FORCE)""");
    }

    private async Task ExecuteAdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString("postgres"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private AppDbContext Context() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString(database)).Options);

    private string ConnectionString(string target) =>
        new NpgsqlConnectionStringBuilder(server!) { Database = target, Pooling = false }.ConnectionString;

    private async Task RecordAsync(Guid user, JsonElement batch, DateTimeOffset? now = null)
    {
        await using var db = Context();
        var handler = new RecordPilotAnalyticsBatchHandler(new PilotAnalyticsStore(db),
            new() { PseudonymKey = Convert.ToBase64String(new byte[32]) }, new Clock(now ?? Now));
        Assert.Equal(PilotAnalyticsIngestionResult.Accepted, await handler.Handle(new(user, batch), default));
    }

    private static JsonElement Batch(params JsonElement[] events) => JsonSerializer.SerializeToElement(new { events });

    private static JsonElement Event(string name, DateTimeOffset timestamp, object? properties = null)
    {
        var body = new Dictionary<string, object>
        {
            ["eventId"] = Guid.NewGuid(),
            ["name"] = name,
            ["occurredAt"] = timestamp.UtcDateTime,
        };
        if (properties is not null)
            body["properties"] = properties;
        return JsonSerializer.SerializeToElement(body);
    }

    private sealed class Clock : TimeProvider
    {
        private readonly DateTimeOffset _now;
        public Clock() : this(Now) { }
        public Clock(DateTimeOffset now) => _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}

public sealed class PilotAnalyticsPostgresFactAttribute : FactAttribute
{
    public PilotAnalyticsPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION")))
            Skip = "Requiere PostgreSQL aislado mediante COP_TEST_DB_CONNECTION.";
    }
}
