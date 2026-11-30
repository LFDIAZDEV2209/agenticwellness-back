using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Enums;
using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using NSubstitute;

namespace CoppAddresd.IntegrationTests;

public sealed partial class MotorCatalogPostgresTests : IAsyncLifetime
{
    private const string FoodKind = "food-catalog";
    private readonly string? server = Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION");
    private readonly string database = $"copp_kan154_test_{Guid.NewGuid():N}";
    private readonly Guid user = Guid.NewGuid();
    private bool created;

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(server)) return;
        await ExecuteAdminAsync($"""CREATE DATABASE "{database}" TEMPLATE template0""");
        created = true;
        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SCHEMA auth;
            CREATE TABLE auth."Users" ("Id" uuid PRIMARY KEY, "SecurityStamp" text NULL);
            """);

        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => created
        ? ExecuteAdminAsync($"""DROP DATABASE "{database}" WITH (FORCE)""")
        : Task.CompletedTask;

    [NutritionPostgresFact]
    public async Task VersionDuplicadoReferenciaYAuditoriaSonAtomicos()
    {
        var ct = CancellationToken.None;
        await using var db = Context();
        var editor = new MotorCatalogEditor(new MotorCatalogStore(db), new Motor365Store(db), TimeProvider.System);
        const string code = "apple-editor";
        var food = WellnessNutrition.Catalog["apple"];
        var input = new MotorCatalogContent(Food: new(food with { Es = "Manzana de prueba" }, "apple"));
        var createdItem = await editor.CreateAsync(FoodKind, code, input, ct);
        Assert.Equal(1, createdItem.Version);
        await ErrorAsync("catalog_duplicate", () => editor.CreateAsync(FoodKind, code, input, ct));
        await ErrorAsync("invalid_parameters", () => editor.UpdateAsync(FoodKind, code,
            new(1, new(Food: new(food with { Kcal = 880 }, "apple"))), ct));

        var unchanged = await editor.UpdateAsync(FoodKind, code, new(1, input), ct);
        Assert.Equal(1, unchanged.Version);
        var edited = await editor.UpdateAsync(FoodKind, code, new(1,
            new(Food: new(food with { Es = "Manzana revisada" }, "apple"))), ct);
        Assert.Equal(2, edited.Version);
        await ErrorAsync("version_conflict", () => editor.UpdateAsync(FoodKind, code, new(1, input), ct));
        await ErrorAsync("version_conflict", () => editor.DeleteAsync(FoodKind, code, 1, ct));
        await ErrorAsync("catalog_referenced", () => editor.DeleteAsync(FoodKind, "apple", 1, ct));

        var first = await editor.ListAsync(FoodKind, null, 2, ct);
        var next = await editor.ListAsync(FoodKind, first.Next!, 100, ct);
        Assert.Equal(WellnessNutrition.Catalog.Count + 1, first.Items.Concat(next.Items).Select(x => x.Code).Distinct().Count());
        Assert.Null(next.Next);

        var draft = new Motor365ParameterDraft
        {
            Id = Guid.NewGuid(), Area = "nutrition", ContentKind = FoodKind, BaseVersion = 1,
            EngineVersion = "5.2", ParametersJson = """{"foods":{"apple-editor":{}}}""", Hash = new string('a', 64),
            Reason = "Prueba de referencia", CreatedAt = DateTimeOffset.UtcNow, CreatedBy = user,
        };
        db.Add(draft);
        await db.SaveChangesAsync(ct);
        await ErrorAsync("catalog_referenced", () => editor.DeleteAsync(FoodKind, code, 2, ct));
        db.Remove(draft);
        await db.SaveChangesAsync(ct);

        Assert.True(await editor.DeleteAsync(FoodKind, code, 2, ct));
        await ErrorAsync("catalog_not_found", () => editor.GetAsync(FoodKind, code, ct));

        var audit = await db.Set<CoppAddresd.Domain.Entities.ActivityLog>()
            .Where(x => x.TableName == "catalog_motor365_items" && x.RecordId == code)
            .OrderBy(x => x.OccurredAt).ToListAsync(ct);
        Assert.Equal(new[] { AuditAction.Insert, AuditAction.Update, AuditAction.Delete }, audit.Select(x => x.Action));
        Assert.All(audit, x => Assert.Equal(user, x.UserId));
        Assert.Equal(1, audit[1].OldData!.Value.GetProperty("version").GetInt32());
        Assert.Equal(2, audit[1].NewData!.Value.GetProperty("version").GetInt32());
    }

    [NutritionPostgresFact]
    public async Task DownConservaLasTablasAnterioresYElHistorialDeAuditoria()
    {
        await using var db = Context();
        var ids = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(ids, id => id.EndsWith("_AddMotor365CatalogItems", StringComparison.Ordinal));
        Assert.True(index > 0);

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(ids[index - 1]);
        Assert.True(await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('app.catalog_motor365_items') IS NULL
                AND to_regclass('erp.motor365_parameter_drafts') IS NOT NULL
                AND to_regclass('audit.activity_logs') IS NOT NULL AS "Value"
            """).SingleAsync());
        await migrator.MigrateAsync(ids[index]);
        Assert.Equal(62, await db.Set<MotorCatalogItem>().CountAsync());
    }

    private AppDbContext Context()
    {
        var actor = Substitute.For<IAuditActorContext>();
        actor.ActorType.Returns(AuditActorType.User);
        actor.UserId.Returns(user);
        return new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(ConnectionString(database), o => o.CommandTimeout(90))
            .AddInterceptors(new AuditTriggerInterceptor(actor)).Options);
    }

    private string ConnectionString(string target) =>
        new NpgsqlConnectionStringBuilder(server!) { Database = target, Pooling = false }.ConnectionString;

    private async Task ExecuteAdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString("postgres"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ErrorAsync(string code, Func<Task> execute) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<MotorException>(execute)).Code);
}
